using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Speech.Synthesis;
using System.Text;

namespace BeamWin.Services;

public sealed class LocalLosslessStreamServer : IDisposable
{
    public int Port { get; private set; }
    public Func<byte[]>? StatusProvider { get; set; }
    public Func<string, string, (int StatusCode, byte[] Body)>? BeamLinkHandler { get; set; }
    public Func<string, string, (int StatusCode, byte[] Body)>? PixelAudioHandler { get; set; }
    public Func<string, string, (int StatusCode, byte[] Body)>? KeepAliveHandler { get; set; }
    public Func<IPAddress, string?, bool>? PixelControlAuthorizer { get; set; }
    public Func<IPAddress, string?, bool>? AgentControlAuthorizer { get; set; }
    public Func<string, string, string, byte[], Dictionary<string, string>, Task<(int StatusCode, string ContentType, byte[] Body, Dictionary<string, string>? ExtraHeaders)>>? AgentHttpHandler { get; set; }
    public Func<string>? SseInitialStatusProvider { get; set; }
    private volatile TcpListener? _listener;
    private CancellationTokenSource? _cts;
    // Media published for the speaker. Keys are 128-bit random, entries are bound to the
    // speaker they were registered for, and expire (see RegisterFile / RegisterData).
    private sealed class MediaEntry
    {
        public string? FilePath;
        public byte[]? Data;
        public string Mime = "application/octet-stream";
        public IPAddress[] AllowedPeers = Array.Empty<IPAddress>();
        public long Seq;
        public TimeSpan Ttl;
        public long ExpiresUtcTicks;
    }
    private const int MaxFileEntries = 4;
    private const int MaxDataEntries = 8;
    private static readonly TimeSpan FileTtl = TimeSpan.FromHours(4);
    private static readonly TimeSpan DataTtl = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<string, MediaEntry> _media = new(StringComparer.Ordinal);
    private long _mediaSeq;
    private const string LocalTokenRequiredJson =
        "{\"ok\":false,\"error\":\"local_token_required\",\"hint\":\"Send Authorization: Bearer <contents of local-token next to config.json, e.g. ~/.config/sonos-beam/local-token>. The BeamWin CLI, BeamWin.exe --mcp and mcp/sonos_beam_mcp.py read it automatically; BeamWin.exe --mcp-config prints a client config that includes it.\"}";
    private const string LanTokenRefusedJson =
        "{\"ok\":false,\"error\":\"token_refused_on_lan\",\"hint\":\"Tokens travel in cleartext over plain-LAN HTTP, so they are accepted only from loopback and Tailscale (100.64.0.0/10). Connect over Tailscale, or set allow_lan_tokens: true in config.json to accept them on the LAN anyway.\"}";
    private readonly ConcurrentDictionary<long, (NetworkStream Stream, SemaphoreSlim WriteLock)> _sseClients = new();
    private long _sseIdSeq;

    public LocalLosslessStreamServer(int preferredPort = 18420)
    {
        Port = preferredPort;
    }

    /// <summary>
    /// Why the listener is not running on <see cref="Port"/> (for example another program holds it),
    /// or null while it is listening. Every client (CLI, MCP configs, Python proxy, phone) uses the
    /// fixed port, so the server never moves to another one; it keeps retrying instead.
    /// </summary>
    public string? BindError { get; private set; }
    /// <summary>Raised (on a background thread) whenever <see cref="BindError"/> changes.</summary>
    public event Action<string?>? BindErrorChanged;

    private const int BindRetryMs = 5000;
    // Deadlines per connection. Socket.ReceiveTimeout/SendTimeout do not apply to ReadAsync/WriteAsync,
    // so they are enforced with a per-connection CancellationTokenSource instead.
    private const int RequestReadTimeoutMs = 15000;   // whole request (headers and body)
    private const int SendIdleTimeoutMs = 15000;      // each control response write
    private const int MediaSendIdleTimeoutMs = 600000; // each media chunk (a paused speaker stops reading)
    private const int SseWriteTimeoutMs = 5000;
    // Size and concurrency caps against unauthenticated LAN clients. Loopback is exempt from the per-IP cap
    // (local tools and SSE subscribers) but counts toward the global one. The last LoopbackReservedConnections
    // slots are for loopback only, so a few LAN hosts holding slow connections cannot lock out local clients.
    private const int MaxHeaderBytes = 16384;
    private const int MaxBodyBytes = 262144;
    private const int MaxConnections = 64;
    private const int LoopbackReservedConnections = 16;
    private const int MaxConnectionsPerIp = 16;
    private int _activeConnections;
    private readonly ConcurrentDictionary<IPAddress, int> _connectionsPerIp = new();

    public void Start()
    {
        if (_cts != null) return;
        // Control routes require the per-install local secret even from loopback (see LocalControlGuard).
        LocalControlGuard.EnsureLocalToken();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        if (TryBind())
        {
            _ = Task.Run(() => AcceptLoopAsync(ct));
            return;
        }
        // Port taken (or still in TIME_WAIT after a restart): keep retrying, and say so meanwhile.
        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try { await Task.Delay(BindRetryMs, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                if (TryBind())
                {
                    await AcceptLoopAsync(ct).ConfigureAwait(false);
                    return;
                }
            }
        });
    }

    private bool TryBind()
    {
        var listener = new TcpListener(IPAddress.Any, Port);
        try
        {
            // Exclusive use: no other socket may co-bind this port (or one address on it) and split or
            // capture requests, tokens and media meant for this server.
            listener.ExclusiveAddressUse = true;
            listener.Start(16);
        }
        catch (SocketException ex) when (Port != 0)
        {
            try { listener.Stop(); } catch { }
            SetBindError(ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied
                ? $"Port {Port} is in use by another program, so MCP, REST, phone control and media push are off. " +
                  $"Find it with: netstat -ano | findstr :{Port}. BeamWin keeps retrying."
                : $"Could not listen on port {Port} ({ex.SocketErrorCode}), so MCP, REST, phone control and media push are off. BeamWin keeps retrying.");
            return false;
        }
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _listener = listener;
        SetBindError(null);
        return true;
    }

    private void SetBindError(string? error)
    {
        if (BindError == error) return;
        BindError = error;
        if (error != null) System.Diagnostics.Trace.WriteLine($"LocalLosslessStreamServer: {error}");
        try { BindErrorChanged?.Invoke(error); } catch { }
    }

    public static string GetLocalIpForPeer(string peerIp)
    {
        if (IPAddress.TryParse(peerIp, out var targetAddr) && targetAddr.AddressFamily == AddressFamily.InterNetwork)
        {
            var tb = targetAddr.GetAddressBytes();
            foreach (var (_, ip, mask) in SonosDiscovery.GetActiveLanInterfaces())
            {
                var ib = ip.GetAddressBytes();
                var mb = mask.GetAddressBytes();
                if ((ib[0] & mb[0]) == (tb[0] & mb[0]) &&
                    (ib[1] & mb[1]) == (tb[1] & mb[1]) &&
                    (ib[2] & mb[2]) == (tb[2] & mb[2]) &&
                    (ib[3] & mb[3]) == (tb[3] & mb[3]))
                {
                    return ip.ToString();
                }
            }
        }
        try
        {
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            s.Connect(peerIp, 1400);
            if (s.LocalEndPoint is IPEndPoint ep && !IPAddress.IsLoopback(ep.Address))
                return ep.Address.ToString();
        }
        catch { }

        var lan = SonosDiscovery.GetActiveLanInterfaces().FirstOrDefault();
        return lan.LocalIp?.ToString() ?? "127.0.0.1";
    }

    /// <summary>MIME type for the audio extensions the push feature accepts, or null.</summary>
    public static string? AudioMimeForPath(string filePath)
    {
        var ext = Path.GetExtension(filePath).TrimStart('.').ToLowerInvariant();
        return ext switch
        {
            "flac" => "audio/flac",
            "wav" => "audio/wav",
            "aif" or "aiff" => "audio/aiff",
            "m4a" or "alac" or "aac" => "audio/mp4",
            "mp3" => "audio/mpeg",
            "ogg" => "audio/ogg",
            _ => null
        };
    }

    public static bool IsSupportedAudioFile(string filePath) => AudioMimeForPath(filePath) != null;

    /// <summary>
    /// Publishes a local audio file for the speaker at <paramref name="peerIp"/> and returns its URL,
    /// or null when the file is missing or is not one of the supported audio types.
    /// The URL carries a random 128-bit key, is answered only for that speaker and loopback,
    /// and stops working after <see cref="FileTtl"/> without requests or after <see cref="RevokeAllMedia"/>.
    /// </summary>
    public string? RegisterFile(string filePath, string peerIp)
    {
        var mime = AudioMimeForPath(filePath);
        if (mime == null) return null;
        string fullPath;
        try { fullPath = Path.GetFullPath(filePath); }
        catch { return null; }
        if (!File.Exists(fullPath)) return null;

        var ext = Path.GetExtension(fullPath).TrimStart('.').ToLowerInvariant();
        var key = AddMedia(new MediaEntry { FilePath = fullPath, Mime = mime, Ttl = FileTtl }, peerIp, ext);
        return $"http://{GetLocalIpForPeer(peerIp)}:{Port}/{key}";
    }

    /// <summary>Publishes in-memory audio (chime, TTS) for the speaker at <paramref name="peerIp"/>.</summary>
    public string RegisterData(byte[] data, string peerIp, string ext = "wav", string mime = "audio/wav")
    {
        var key = AddMedia(new MediaEntry { Data = data, Mime = mime, Ttl = DataTtl }, peerIp, ext);
        return $"http://{GetLocalIpForPeer(peerIp)}:{Port}/{key}";
    }

    /// <summary>Stops serving everything registered so far (playback finished or was stopped).</summary>
    public void RevokeAllMedia() => _media.Clear();

    private string AddMedia(MediaEntry entry, string peerIp, string ext)
    {
        var safeExt = new string((ext ?? "").Where(char.IsAsciiLetterOrDigit).Take(8).ToArray()).ToLowerInvariant();
        if (safeExt.Length == 0) safeExt = "wav";
        entry.AllowedPeers = ResolvePeer(peerIp);
        entry.Seq = Interlocked.Increment(ref _mediaSeq);
        entry.ExpiresUtcTicks = (DateTime.UtcNow + entry.Ttl).Ticks;
        var key = $"media/{Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant()}.{safeExt}";
        _media[key] = entry;
        TrimMedia();
        return key;
    }

    private static IPAddress[] ResolvePeer(string peerIp)
    {
        if (string.IsNullOrWhiteSpace(peerIp)) return Array.Empty<IPAddress>();
        if (IPAddress.TryParse(peerIp.Trim(), out var addr)) return new[] { NormalizeIp(addr) };
        try { return Dns.GetHostAddresses(peerIp.Trim()).Select(NormalizeIp).ToArray(); }
        catch { return Array.Empty<IPAddress>(); }
    }

    private static IPAddress NormalizeIp(IPAddress addr) => addr.IsIPv4MappedToIPv6 ? addr.MapToIPv4() : addr;

    private void TrimMedia()
    {
        long now = DateTime.UtcNow.Ticks;
        foreach (var kv in _media)
        {
            if (Interlocked.Read(ref kv.Value.ExpiresUtcTicks) <= now) _media.TryRemove(kv.Key, out _);
        }
        var snapshot = _media.ToArray();
        foreach (var old in snapshot.Where(kv => kv.Value.FilePath != null).OrderByDescending(kv => kv.Value.Seq).Skip(MaxFileEntries))
            _media.TryRemove(old.Key, out _);
        foreach (var old in snapshot.Where(kv => kv.Value.FilePath == null).OrderByDescending(kv => kv.Value.Seq).Skip(MaxDataEntries))
            _media.TryRemove(old.Key, out _);
    }

    /// <summary>
    /// Looks up a media key for a request from <paramref name="remoteIp"/>. Returns null (served as 404)
    /// for unknown or expired keys and for any client other than loopback or the speaker the entry was
    /// registered for. A successful lookup extends the entry's lifetime, so long playback keeps working.
    /// </summary>
    private MediaEntry? LookupMedia(string key, IPAddress? remoteIp)
    {
        if (remoteIp == null || !_media.TryGetValue(key, out var entry)) return null;
        long now = DateTime.UtcNow.Ticks;
        if (Interlocked.Read(ref entry.ExpiresUtcTicks) <= now)
        {
            _media.TryRemove(key, out _);
            return null;
        }
        var remote = NormalizeIp(remoteIp);
        if (!IPAddress.IsLoopback(remote) && !entry.AllowedPeers.Any(p => p.Equals(remote))) return null;
        Interlocked.Exchange(ref entry.ExpiresUtcTicks, now + entry.Ttl.Ticks);
        return entry;
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        int failures = 0;
        while (!ct.IsCancellationRequested && _listener is { } listener)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                failures = 0;
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                // Transient accept errors (resource exhaustion, aborted handshakes): back off and keep
                // serving instead of stopping the server or spinning.
                failures++;
                System.Diagnostics.Trace.WriteLine($"LocalLosslessStreamServer: accept failed ({ex.Message})");
                try { await Task.Delay(Math.Min(2000, 50 * failures), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                continue;
            }
            var peer = (client.Client.RemoteEndPoint as IPEndPoint)?.Address is { } ra ? NormalizeIp(ra) : IPAddress.None;
            if (!TryAdmit(peer))
            {
                // Over the cap: drop the connection at once instead of queueing work for it.
                client.Dispose();
                continue;
            }
            _ = Task.Run(async () =>
            {
                try { await HandleClientAsync(client, ct).ConfigureAwait(false); }
                finally { ReleaseAdmission(peer); }
            });
        }
    }

    private bool TryAdmit(IPAddress peer)
    {
        int limit = IPAddress.IsLoopback(peer) ? MaxConnections : MaxConnections - LoopbackReservedConnections;
        if (Interlocked.Increment(ref _activeConnections) > limit)
        {
            Interlocked.Decrement(ref _activeConnections);
            return false;
        }
        int perIp = _connectionsPerIp.AddOrUpdate(peer, 1, (_, n) => n + 1);
        if (perIp > MaxConnectionsPerIp && !IPAddress.IsLoopback(peer))
        {
            ReleaseAdmission(peer);
            return false;
        }
        return true;
    }

    private void ReleaseAdmission(IPAddress peer)
    {
        Interlocked.Decrement(ref _activeConnections);
        while (_connectionsPerIp.TryGetValue(peer, out var n))
        {
            if (n <= 1 ? _connectionsPerIp.TryRemove(new KeyValuePair<IPAddress, int>(peer, n))
                       : _connectionsPerIp.TryUpdate(peer, n - 1, n))
                return;
        }
    }

    private static async Task WriteSimpleJsonAsync(NetworkStream stream, string status, string json, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(json);
        var hdr = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nCache-Control: no-store\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(hdr, ct).ConfigureAwait(false);
        await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public void BroadcastSseEvent(string eventName, string jsonData)
    {
        if (_sseClients.IsEmpty) return;
        var payload = Encoding.UTF8.GetBytes($"event: {eventName}\ndata: {jsonData.Replace("\r", "").Replace("\n", " ")}\n\n");
        foreach (var kv in _sseClients)
        {
            long id = kv.Key;
            var (stream, wlock) = kv.Value;
            _ = Task.Run(async () =>
            {
                if (!await wlock.WaitAsync(1500).ConfigureAwait(false)) return;
                try
                {
                    // A stalled client must not hold the write lock forever.
                    using var wcts = new CancellationTokenSource(SseWriteTimeoutMs);
                    await stream.WriteAsync(payload, wcts.Token).ConfigureAwait(false);
                    await stream.FlushAsync(wcts.Token).ConfigureAwait(false);
                }
                catch
                {
                    _sseClients.TryRemove(id, out _);
                    try { stream.Close(); } catch { }
                }
                finally
                {
                    wlock.Release();
                }
            });
        }
    }

    private async Task HandleSseClientAsync(NetworkStream stream, CancellationTokenSource connCts)
    {
        // The connection token has no deadline while idle; each write arms a short one.
        var ct = connCts.Token;
        connCts.CancelAfter(SseWriteTimeoutMs);
        if (_sseClients.Count >= 16)
        {
            var full = Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"too_many_sse_clients\"}");
            var fhdr = Encoding.ASCII.GetBytes($"HTTP/1.1 503 Service Unavailable\r\nContent-Type: application/json\r\nContent-Length: {full.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(fhdr, ct).ConfigureAwait(false);
            await stream.WriteAsync(full, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
            return;
        }

        var hdr = Encoding.ASCII.GetBytes(
            "HTTP/1.1 200 OK\r\n" +
            "Content-Type: text/event-stream; charset=utf-8\r\n" +
            "Cache-Control: no-cache, no-transform\r\n" +
            "Connection: keep-alive\r\n" +
            "X-Accel-Buffering: no\r\n\r\n");
        await stream.WriteAsync(hdr, ct).ConfigureAwait(false);

        if (SseInitialStatusProvider != null)
        {
            var initial = SseInitialStatusProvider();
            var initBytes = Encoding.UTF8.GetBytes($"event: status\ndata: {initial.Replace("\r", "").Replace("\n", " ")}\n\n");
            await stream.WriteAsync(initBytes, ct).ConfigureAwait(false);
        }
        await stream.FlushAsync(ct).ConfigureAwait(false);
        connCts.CancelAfter(Timeout.Infinite);

        long id = Interlocked.Increment(ref _sseIdSeq);
        var wlock = new SemaphoreSlim(1, 1);
        _sseClients[id] = (stream, wlock);
        var ping = Encoding.ASCII.GetBytes(": ping\n\n");
        try
        {
            while (!ct.IsCancellationRequested && _sseClients.ContainsKey(id))
            {
                await Task.Delay(20000, ct).ConfigureAwait(false);
                if (!await wlock.WaitAsync(2000, ct).ConfigureAwait(false)) break;
                try
                {
                    connCts.CancelAfter(SseWriteTimeoutMs);
                    await stream.WriteAsync(ping, ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                    connCts.CancelAfter(Timeout.Infinite);
                }
                finally
                {
                    wlock.Release();
                }
            }
        }
        catch { }
        finally
        {
            _sseClients.TryRemove(id, out _);
            // wlock is deliberately not disposed: a broadcast task may still hold it and call Release().
            // SemaphoreSlim owns no unmanaged handle unless AvailableWaitHandle is used.
        }
    }

    private static int FindHeaderEnd(byte[] buf, int count)
    {
        for (int i = 0; i <= count - 4; i++)
        {
            if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
                return i;
        }
        return -1;
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken serverCt)
    {
        using (client)
        {
            // All reads and writes below use this per-connection token. Its deadline is re-armed for each
            // phase: the whole request must arrive within RequestReadTimeoutMs, and each response write
            // must make progress within its idle timeout, so idle or half-open clients are dropped.
            using var connCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
            var ct = connCts.Token;
            connCts.CancelAfter(RequestReadTimeoutMs);
            try
            {
                client.ReceiveTimeout = 10000;
                client.SendTimeout = 15000;
                using var stream = client.GetStream();

                // Read HTTP headers (at most MaxHeaderBytes) + the full Content-Length body (at most MaxBodyBytes)
                using var reqMs = new MemoryStream();
                var reqChunk = new byte[8192];
                int headerEnd = -1;
                int contentLength = 0;

                while (true)
                {
                    int read = await stream.ReadAsync(reqChunk, ct).ConfigureAwait(false);
                    if (read <= 0) break;
                    reqMs.Write(reqChunk, 0, read);
                    var rawArr = reqMs.GetBuffer();
                    int totalLen = (int)reqMs.Length;
                    if (headerEnd < 0)
                    {
                        headerEnd = FindHeaderEnd(rawArr, totalLen);
                        if (headerEnd < 0)
                        {
                            if (totalLen > MaxHeaderBytes)
                            {
                                await WriteSimpleJsonAsync(stream, "431 Request Header Fields Too Large", "{\"ok\":false,\"error\":\"headers_too_large\"}", ct).ConfigureAwait(false);
                                return;
                            }
                            continue;
                        }
                        if (headerEnd > MaxHeaderBytes)
                        {
                            await WriteSimpleJsonAsync(stream, "431 Request Header Fields Too Large", "{\"ok\":false,\"error\":\"headers_too_large\"}", ct).ConfigureAwait(false);
                            return;
                        }
                        var hdrStr = Encoding.ASCII.GetString(rawArr, 0, headerEnd);
                        foreach (var hln in hdrStr.Split("\r\n").Skip(1))
                        {
                            if (!hln.StartsWith("content-length:", StringComparison.OrdinalIgnoreCase)) continue;
                            if (!int.TryParse(hln["content-length:".Length..].Trim(), System.Globalization.NumberStyles.None,
                                    System.Globalization.CultureInfo.InvariantCulture, out int cl))
                            {
                                await WriteSimpleJsonAsync(stream, "400 Bad Request", "{\"ok\":false,\"error\":\"bad_content_length\"}", ct).ConfigureAwait(false);
                                return;
                            }
                            if (cl > MaxBodyBytes)
                            {
                                await WriteSimpleJsonAsync(stream, "413 Content Too Large", "{\"ok\":false,\"error\":\"body_too_large\"}", ct).ConfigureAwait(false);
                                return;
                            }
                            contentLength = cl;
                            break;
                        }
                    }
                    if (totalLen >= headerEnd + 4 + contentLength)
                        break;
                }

                if (headerEnd < 0) return;
                connCts.CancelAfter(SendIdleTimeoutMs);
                var fullBuf = reqMs.ToArray();
                var headerText = Encoding.UTF8.GetString(fullBuf, 0, headerEnd);
                var bodyOffset = headerEnd + 4;
                var bodyLen = Math.Min(contentLength, Math.Max(0, fullBuf.Length - bodyOffset));
                var reqBody = bodyLen > 0 ? fullBuf[bodyOffset..(bodyOffset + bodyLen)] : Array.Empty<byte>();

                var lines = headerText.Split("\r\n");
                if (lines.Length == 0) return;
                var firstParts = lines[0].Split(' ');
                if (firstParts.Length < 2) return;

                var method = firstParts[0].ToUpperInvariant();
                var rawPath = firstParts[1];
                var qIdx = rawPath.IndexOf('?');
                var key = (qIdx >= 0 ? rawPath[..qIdx] : rawPath).TrimStart('/');
                var queryString = qIdx >= 0 ? rawPath[(qIdx + 1)..] : "";

                bool hasOriginHeader = false;
                string? authToken = null;
                string? bearerToken = null;
                var reqHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var ln in lines.Skip(1))
                {
                    if (string.IsNullOrEmpty(ln)) break;
                    int colon = ln.IndexOf(':');
                    if (colon > 0)
                    {
                        var hk = ln[..colon].Trim();
                        var hv = ln[(colon + 1)..].Trim();
                        reqHeaders[hk] = hv;
                    }
                    if (ln.StartsWith("origin:", StringComparison.OrdinalIgnoreCase))
                        hasOriginHeader = true;
                    else if (ln.StartsWith("x-beam-token:", StringComparison.OrdinalIgnoreCase))
                        authToken = ln["x-beam-token:".Length..].Trim();
                    else if (ln.StartsWith("authorization:", StringComparison.OrdinalIgnoreCase))
                    {
                        var av = ln["authorization:".Length..].Trim();
                        if (av.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                            bearerToken = av["Bearer ".Length..].Trim();
                    }
                }
                // Tokens are accepted in headers only (never ?token=, which leaks into logs and history),
                // and each header carries one kind: X-Beam-Token the phone's pixel_control_token,
                // Authorization: Bearer the local secret or agent_remote_token.
                var remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
                bool isLoopback = remoteIp != null && IPAddress.IsLoopback(remoteIp);

                // Plain HTTP on the LAN exposes tokens to any on-path observer: by default they count only
                // from loopback and Tailscale (allow_lan_tokens: true restores LAN use).
                bool remoteTokensAllowed = LocalControlGuard.RemoteTokensAllowed(remoteIp, BeamConfig.Load().AllowLanTokens);
                string? pixelToken = remoteTokensAllowed ? authToken : null;
                string? agentToken = remoteTokensAllowed ? bearerToken : null;
                bool lanTokenRefused = !remoteTokensAllowed && (!string.IsNullOrEmpty(authToken) || !string.IsNullOrEmpty(bearerToken));

                // DNS-rebinding and cross-site defence for every route, media included: the Host must
                // name this machine and a browser must not mark the request as coming from another site.
                reqHeaders.TryGetValue("Host", out var hostHeader);
                reqHeaders.TryGetValue("Sec-Fetch-Site", out var fetchSite);
                if (!LocalControlGuard.IsAllowedHost(hostHeader) || LocalControlGuard.IsCrossSiteBrowserRequest(fetchSite))
                {
                    var rejected = Encoding.UTF8.GetBytes(LocalControlGuard.IsAllowedHost(hostHeader)
                        ? "{\"ok\":false,\"error\":\"cross_site_forbidden\"}"
                        : "{\"ok\":false,\"error\":\"host_not_allowed\"}");
                    var rhdr = Encoding.ASCII.GetBytes($"HTTP/1.1 403 Forbidden\r\nContent-Type: application/json\r\nCache-Control: no-store\r\nContent-Length: {rejected.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(rhdr, ct).ConfigureAwait(false);
                    if (method != "HEAD") await stream.WriteAsync(rejected, ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                    return;
                }

                // Server proof for local clients (see LocalControlGuard.ComputeServerProof). Answered only on a
                // loopback-to-loopback connection, so a socket on a LAN address cannot be used to relay it.
                if (string.Equals(key, LocalControlGuard.ServerProofRoute, StringComparison.OrdinalIgnoreCase))
                {
                    var localIp = (client.Client.LocalEndPoint as IPEndPoint)?.Address;
                    reqHeaders.TryGetValue(LocalControlGuard.ServerChallengeHeader, out var challenge);
                    bool proofAllowed = isLoopback && localIp != null && IPAddress.IsLoopback(localIp) &&
                                        !hasOriginHeader && (method is "GET" or "HEAD");
                    var proof = proofAllowed ? LocalControlGuard.ComputeServerProof(challenge) : null;
                    var pbody = Encoding.UTF8.GetBytes(proof != null
                        ? $"{{\"ok\":true,\"proof\":\"{proof}\"}}"
                        : proofAllowed ? "{\"ok\":false,\"error\":\"bad_challenge\"}" : "{\"ok\":false,\"error\":\"loopback_only\"}");
                    var phdr = Encoding.ASCII.GetBytes($"HTTP/1.1 {(proof != null ? "200 OK" : proofAllowed ? "400 Bad Request" : "403 Forbidden")}\r\nContent-Type: application/json\r\nCache-Control: no-store\r\nContent-Length: {pbody.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(phdr, ct).ConfigureAwait(false);
                    if (method != "HEAD") await stream.WriteAsync(pbody, ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                    return;
                }

                // Embedded AI Agent & MCP routes: /mcp, /api/v1/*, /openapi.json, /.well-known/agent.json
                bool isAgentRoute =
                    string.Equals(key, "mcp", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(key, "openapi.json", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(key, ".well-known/agent.json", StringComparison.OrdinalIgnoreCase) ||
                    key.StartsWith("api/v1/", StringComparison.OrdinalIgnoreCase);

                // Loopback is not trusted on its own: other local users, tools and container port
                // proxies arrive from 127.0.0.1 too. Local callers prove themselves with the per-install
                // secret from ~/.config/sonos-beam/local-token (Authorization: Bearer <secret>).
                bool localAuthorized = isLoopback && LocalControlGuard.MatchesLocalToken(bearerToken);

                if (isAgentRoute && AgentHttpHandler != null)
                {
                    // The static discovery documents stay readable from loopback without the secret.
                    bool isDiscoveryDoc = key.Equals("openapi.json", StringComparison.OrdinalIgnoreCase) ||
                                          key.Equals(".well-known/agent.json", StringComparison.OrdinalIgnoreCase);
                    bool agentAllowed = !hasOriginHeader && (localAuthorized || (isLoopback && isDiscoveryDoc) ||
                        (remoteIp != null && (AgentControlAuthorizer?.Invoke(remoteIp, agentToken) ?? false)));
                    if (!agentAllowed)
                    {
                        bool needLocal = !hasOriginHeader && isLoopback;
                        var errJson = Encoding.UTF8.GetBytes(hasOriginHeader
                            ? "{\"ok\":false,\"error\":\"browser_origin_forbidden\"}"
                            : needLocal ? LocalTokenRequiredJson
                            : lanTokenRefused ? LanTokenRefusedJson : "{\"ok\":false,\"error\":\"loopback_or_token_required\"}");
                        var ehdr = Encoding.ASCII.GetBytes($"HTTP/1.1 {(needLocal ? "401 Unauthorized" : "403 Forbidden")}\r\nContent-Type: application/json\r\nCache-Control: no-store\r\nContent-Length: {errJson.Length}\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(ehdr, ct).ConfigureAwait(false);
                        if (method != "HEAD") await stream.WriteAsync(errJson, ct).ConfigureAwait(false);
                        await stream.FlushAsync(ct).ConfigureAwait(false);
                        return;
                    }

                    if (string.Equals(key, "api/v1/events", StringComparison.OrdinalIgnoreCase) && method == "GET")
                    {
                        if (!BeamConfig.Load().AgentMcpEnabled)
                        {
                            var dis = Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"agent_mcp_disabled\"}");
                            var dhdr = Encoding.ASCII.GetBytes($"HTTP/1.1 503 Service Unavailable\r\nContent-Type: application/json\r\nCache-Control: no-store\r\nContent-Length: {dis.Length}\r\nConnection: close\r\n\r\n");
                            await stream.WriteAsync(dhdr, ct).ConfigureAwait(false);
                            await stream.WriteAsync(dis, ct).ConfigureAwait(false);
                            await stream.FlushAsync(ct).ConfigureAwait(false);
                            return;
                        }
                        client.ReceiveTimeout = Timeout.Infinite;
                        client.SendTimeout = 5000;
                        await HandleSseClientAsync(stream, connCts).ConfigureAwait(false);
                        return;
                    }

                    // Tool calls may take a while (volume ramps, speaker round trips): no deadline while the
                    // handler runs, then a fresh one for writing the response.
                    connCts.CancelAfter(Timeout.Infinite);
                    var (code, contentType, body, extraHeaders) = await AgentHttpHandler(method, key.ToLowerInvariant(), queryString, reqBody, reqHeaders).ConfigureAwait(false);
                    connCts.CancelAfter(SendIdleTimeoutMs);
                    string statusText = code switch
                    {
                        200 => "200 OK",
                        202 => "202 Accepted",
                        204 => "204 No Content",
                        400 => "400 Bad Request",
                        403 => "403 Forbidden",
                        404 => "404 Not Found",
                        405 => "405 Method Not Allowed",
                        503 => "503 Service Unavailable",
                        _ => "500 Internal Server Error"
                    };
                    var sbHdr = new StringBuilder();
                    sbHdr.Append($"HTTP/1.1 {statusText}\r\n");
                    if (!string.IsNullOrEmpty(contentType))
                        sbHdr.Append($"Content-Type: {contentType}\r\n");
                    sbHdr.Append("Cache-Control: no-store\r\n");
                    if (extraHeaders != null)
                    {
                        foreach (var kv in extraHeaders)
                            sbHdr.Append($"{kv.Key}: {kv.Value}\r\n");
                    }
                    sbHdr.Append($"Content-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(sbHdr.ToString()), ct).ConfigureAwait(false);
                    if (method != "HEAD" && body.Length > 0)
                        await stream.WriteAsync(body, ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                    return;
                }

                if (string.Equals(key, "beamlink", StringComparison.OrdinalIgnoreCase) && StatusProvider != null)
                {
                    // Telemetry (peer names, peer and phone IPs, playback activity): only for loopback,
                    // the allowlisted phone (same check as /pixel-audio) or an agent token holder.
                    // Agent tokens lose this route too while the agent kill switch is off.
                    bool statusAllowed = !hasOriginHeader && (localAuthorized || (remoteIp != null &&
                        ((PixelControlAuthorizer?.Invoke(remoteIp, pixelToken) ?? false) ||
                         (BeamConfig.Load().AgentMcpEnabled && (AgentControlAuthorizer?.Invoke(remoteIp, agentToken) ?? false)))));
                    if (!statusAllowed)
                    {
                        bool needLocal = !hasOriginHeader && isLoopback;
                        var forbidden = Encoding.UTF8.GetBytes(hasOriginHeader
                            ? "{\"ok\":false,\"error\":\"browser_origin_forbidden\"}"
                            : needLocal ? LocalTokenRequiredJson
                            : lanTokenRefused ? LanTokenRefusedJson : "{\"ok\":false,\"error\":\"unauthorized\"}");
                        var fhdr = Encoding.ASCII.GetBytes($"HTTP/1.1 {(needLocal ? "401 Unauthorized" : "403 Forbidden")}\r\nContent-Type: application/json\r\nCache-Control: no-store\r\nContent-Length: {forbidden.Length}\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(fhdr, ct).ConfigureAwait(false);
                        if (method != "HEAD")
                            await stream.WriteAsync(forbidden, ct).ConfigureAwait(false);
                        await stream.FlushAsync(ct).ConfigureAwait(false);
                        return;
                    }
                    var body = StatusProvider();
                    var hdr = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nCache-Control: no-store\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(hdr, ct).ConfigureAwait(false);
                    if (method != "HEAD" && body.Length > 0)
                        await stream.WriteAsync(body, ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                    return;
                }

                if (key.StartsWith("beamlink/", StringComparison.OrdinalIgnoreCase))
                {
                    // Role control: loopback callers holding the local secret only. Agent and phone tokens
                    // never reach these routes.
                    if (!localAuthorized || hasOriginHeader)
                    {
                        bool needLocal = !hasOriginHeader && isLoopback;
                        var forbidden = Encoding.UTF8.GetBytes(needLocal ? LocalTokenRequiredJson : "{\"ok\":false,\"error\":\"loopback_only\"}");
                        var fhdr = Encoding.ASCII.GetBytes($"HTTP/1.1 {(needLocal ? "401 Unauthorized" : "403 Forbidden")}\r\nContent-Type: application/json\r\nCache-Control: no-store\r\nContent-Length: {forbidden.Length}\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(fhdr, ct).ConfigureAwait(false);
                        if (method != "HEAD")
                            await stream.WriteAsync(forbidden, ct).ConfigureAwait(false);
                        await stream.FlushAsync(ct).ConfigureAwait(false);
                        return;
                    }

                    if (BeamLinkHandler != null)
                    {
                        connCts.CancelAfter(Timeout.Infinite);
                        var (code, body) = BeamLinkHandler(method, key.ToLowerInvariant());
                        connCts.CancelAfter(SendIdleTimeoutMs);
                        string statusText = code switch
                        {
                            200 => "200 OK",
                            405 => "405 Method Not Allowed",
                            500 => "500 Internal Server Error",
                            _ => "400 Bad Request"
                        };
                        var bhdr = Encoding.ASCII.GetBytes($"HTTP/1.1 {statusText}\r\nContent-Type: application/json\r\nCache-Control: no-store\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(bhdr, ct).ConfigureAwait(false);
                        if (method != "HEAD" && body.Length > 0)
                            await stream.WriteAsync(body, ct).ConfigureAwait(false);
                        await stream.FlushAsync(ct).ConfigureAwait(false);
                        return;
                    }
                }

                if (string.Equals(key, "keepalive", StringComparison.OrdinalIgnoreCase) ||
                    key.StartsWith("keepalive/", StringComparison.OrdinalIgnoreCase))
                {
                    // Optical keep-alive for the CLI and Raycast (BeamWin.exe --keepalive): loopback callers
                    // holding the local secret only, like /beamlink/*. Not an agent route (agents use
                    // beam_audio_route), so the agent kill switch does not apply.
                    if (!localAuthorized || hasOriginHeader)
                    {
                        bool needLocal = !hasOriginHeader && isLoopback;
                        var forbidden = Encoding.UTF8.GetBytes(needLocal ? LocalTokenRequiredJson : "{\"ok\":false,\"error\":\"loopback_only\"}");
                        var fhdr = Encoding.ASCII.GetBytes($"HTTP/1.1 {(needLocal ? "401 Unauthorized" : "403 Forbidden")}\r\nContent-Type: application/json\r\nCache-Control: no-store\r\nContent-Length: {forbidden.Length}\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(fhdr, ct).ConfigureAwait(false);
                        if (method != "HEAD")
                            await stream.WriteAsync(forbidden, ct).ConfigureAwait(false);
                        await stream.FlushAsync(ct).ConfigureAwait(false);
                        return;
                    }

                    if (KeepAliveHandler != null)
                    {
                        connCts.CancelAfter(Timeout.Infinite);
                        var (code, body) = KeepAliveHandler(method, key.ToLowerInvariant());
                        connCts.CancelAfter(SendIdleTimeoutMs);
                        string statusText = code switch
                        {
                            200 => "200 OK",
                            405 => "405 Method Not Allowed",
                            409 => "409 Conflict",
                            500 => "500 Internal Server Error",
                            _ => "400 Bad Request"
                        };
                        var khdr = Encoding.ASCII.GetBytes($"HTTP/1.1 {statusText}\r\nContent-Type: application/json\r\nCache-Control: no-store\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(khdr, ct).ConfigureAwait(false);
                        if (method != "HEAD" && body.Length > 0)
                            await stream.WriteAsync(body, ct).ConfigureAwait(false);
                        await stream.FlushAsync(ct).ConfigureAwait(false);
                        return;
                    }
                }

                if (string.Equals(key, "pixel-audio", StringComparison.OrdinalIgnoreCase) ||
                    key.StartsWith("pixel-audio/", StringComparison.OrdinalIgnoreCase))
                {
                    bool authorized = !hasOriginHeader && (localAuthorized || (remoteIp != null && (PixelControlAuthorizer?.Invoke(remoteIp, pixelToken) ?? false)));
                    if (!authorized)
                    {
                        bool needLocal = !hasOriginHeader && isLoopback;
                        var forbidden = Encoding.UTF8.GetBytes(needLocal ? LocalTokenRequiredJson
                            : lanTokenRefused ? LanTokenRefusedJson : "{\"ok\":false,\"error\":\"unauthorized\"}");
                        var fhdr = Encoding.ASCII.GetBytes($"HTTP/1.1 {(needLocal ? "401 Unauthorized" : "403 Forbidden")}\r\nContent-Type: application/json\r\nCache-Control: no-store\r\nContent-Length: {forbidden.Length}\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(fhdr, ct).ConfigureAwait(false);
                        if (method != "HEAD")
                            await stream.WriteAsync(forbidden, ct).ConfigureAwait(false);
                        await stream.FlushAsync(ct).ConfigureAwait(false);
                        return;
                    }

                    if (PixelAudioHandler != null)
                    {
                        connCts.CancelAfter(Timeout.Infinite);
                        var (code, body) = PixelAudioHandler(method, key.ToLowerInvariant());
                        connCts.CancelAfter(SendIdleTimeoutMs);
                        string statusText = code switch
                        {
                            200 => "200 OK",
                            405 => "405 Method Not Allowed",
                            500 => "500 Internal Server Error",
                            _ => "400 Bad Request"
                        };
                        var phdr = Encoding.ASCII.GetBytes($"HTTP/1.1 {statusText}\r\nContent-Type: application/json\r\nCache-Control: no-store\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(phdr, ct).ConfigureAwait(false);
                        if (method != "HEAD" && body.Length > 0)
                            await stream.WriteAsync(body, ct).ConfigureAwait(false);
                        await stream.FlushAsync(ct).ConfigureAwait(false);
                        return;
                    }
                }

                // Range header (Sonos uses Range requests for FLAC/WAV/M4A seeking); resolved per item below.
                string? rangeHeader = lines.Skip(1)
                    .FirstOrDefault(ln => ln.StartsWith("range:", StringComparison.OrdinalIgnoreCase))?[6..];

                var media = LookupMedia(key, remoteIp);
                // Media writes may pause while the speaker's buffer is full, so they get a long idle timeout.
                connCts.CancelAfter(MediaSendIdleTimeoutMs);

                if (media?.Data is { } memData)
                {
                    long total = memData.Length;
                    var (kind, start, end) = ResolveByteRange(rangeHeader, total);
                    if (kind == ByteRangeKind.Unsatisfiable)
                    {
                        await stream.WriteAsync(BuildRangeNotSatisfiable(total), ct).ConfigureAwait(false);
                        await stream.FlushAsync(ct).ConfigureAwait(false);
                        return;
                    }
                    long len = Math.Max(0, end - start + 1);

                    var hdr = BuildHeaders(kind == ByteRangeKind.Partial, media.Mime, start, end, total, len);
                    await stream.WriteAsync(hdr, ct).ConfigureAwait(false);
                    if (method != "HEAD" && len > 0)
                    {
                        await stream.WriteAsync(memData.AsMemory((int)start, (int)len), ct).ConfigureAwait(false);
                    }
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                    return;
                }

                if (media?.FilePath is { } mediaPath && File.Exists(mediaPath))
                {
                    await using var fs = new FileStream(mediaPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
                    long total = fs.Length;
                    var (kind, start, end) = ResolveByteRange(rangeHeader, total);
                    if (kind == ByteRangeKind.Unsatisfiable)
                    {
                        await stream.WriteAsync(BuildRangeNotSatisfiable(total), ct).ConfigureAwait(false);
                        await stream.FlushAsync(ct).ConfigureAwait(false);
                        return;
                    }
                    long len = Math.Max(0, end - start + 1);

                    var hdr = BuildHeaders(kind == ByteRangeKind.Partial, media.Mime, start, end, total, len);
                    await stream.WriteAsync(hdr, ct).ConfigureAwait(false);
                    if (method != "HEAD" && len > 0)
                    {
                        fs.Seek(start, SeekOrigin.Begin);
                        var chunk = new byte[65536];
                        long remaining = len;
                        while (remaining > 0)
                        {
                            var toRead = (int)Math.Min(chunk.Length, remaining);
                            var n = await fs.ReadAsync(chunk.AsMemory(0, toRead), ct).ConfigureAwait(false);
                            if (n <= 0) break;
                            connCts.CancelAfter(MediaSendIdleTimeoutMs);
                            await stream.WriteAsync(chunk.AsMemory(0, n), ct).ConfigureAwait(false);
                            remaining -= n;
                        }
                    }
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                    return;
                }

                var notFound = Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(notFound, ct).ConfigureAwait(false);
            }
            catch
            {
                // Client disconnected
            }
        }
    }

    internal enum ByteRangeKind { Full, Partial, Unsatisfiable }

    /// <summary>
    /// Resolves a Range header value (after "Range:") against a representation of <paramref name="total"/>
    /// bytes, per RFC 9110 section 14: "N-M", open-ended "N-" and suffix "-N" byte ranges. A first byte at
    /// or past the end (or a zero-length suffix) is unsatisfiable (416). A missing, malformed or
    /// non-bytes header and multi-range requests get the full representation (200); RFC 9110 lets a
    /// server ignore Range. For Full, Start/End cover the whole body (End = total - 1).
    /// </summary>
    internal static (ByteRangeKind Kind, long Start, long End) ResolveByteRange(string? header, long total)
    {
        var full = (ByteRangeKind.Full, 0L, total - 1);
        var value = header?.Trim() ?? "";
        if (!value.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return full;
        var set = value[6..].Trim();
        if (set.Contains(',')) return full;
        int dash = set.IndexOf('-');
        if (dash < 0) return full;
        string first = set[..dash].Trim(), last = set[(dash + 1)..].Trim();

        static bool Digits(string s, out long v)
        {
            v = 0;
            return s.Length > 0 && s.All(char.IsAsciiDigit)
                && long.TryParse(s, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out v);
        }

        if (first.Length == 0)
        {
            if (!Digits(last, out long suffix)) return full;
            if (suffix == 0 || total == 0) return (ByteRangeKind.Unsatisfiable, 0, 0);
            return (ByteRangeKind.Partial, Math.Max(0, total - suffix), total - 1);
        }
        if (!Digits(first, out long start)) return full;
        long end = total - 1;
        if (last.Length > 0)
        {
            if (!Digits(last, out end) || end < start) return full;
        }
        if (start >= total) return (ByteRangeKind.Unsatisfiable, 0, 0);
        return (ByteRangeKind.Partial, start, Math.Min(end, total - 1));
    }

    private static byte[] BuildRangeNotSatisfiable(long total) => Encoding.ASCII.GetBytes(
        $"HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */{total}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");

    private static byte[] BuildHeaders(bool isRange, string mime, long start, long end, long total, long len)
    {
        var sb = new StringBuilder();
        sb.Append(isRange ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n");
        sb.Append("Content-Type: ").Append(mime).Append("\r\n");
        sb.Append("Accept-Ranges: bytes\r\n");
        sb.Append("Content-Length: ").Append(len).Append("\r\n");
        if (isRange)
        {
            sb.Append("Content-Range: bytes ").Append(start).Append('-').Append(end).Append('/').Append(total).Append("\r\n");
        }
        sb.Append("Connection: close\r\n\r\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    public static byte[] SynthesizeChimeWav()
    {
        const int sr = 48000;
        var nSamples = (int)(sr * 0.75);
        var pcmLen = nSamples * 4;
        using var ms = new MemoryStream(44 + pcmLen);
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

        bw.Write("RIFF"u8);
        bw.Write(36 + pcmLen);
        bw.Write("WAVEfmt "u8);
        bw.Write(16);
        bw.Write((short)1);
        bw.Write((short)2);
        bw.Write(sr);
        bw.Write(sr * 4);
        bw.Write((short)4);
        bw.Write((short)16);
        bw.Write("data"u8);
        bw.Write(pcmLen);

        for (int i = 0; i < nSamples; i++)
        {
            double t = (double)i / sr;
            double s = 0.0;
            if (t < 0.35)
            {
                double env = Math.Sin(Math.Min(1.0, t / 0.015) * Math.PI / 2.0) * Math.Exp(-t * 6.5);
                s += 0.35 * env * (Math.Sin(2.0 * Math.PI * 523.25 * t) + 0.3 * Math.Sin(2.0 * Math.PI * 1046.5 * t));
            }
            if (t >= 0.16)
            {
                double t2 = t - 0.16;
                double env2 = Math.Sin(Math.Min(1.0, t2 / 0.015) * Math.PI / 2.0) * Math.Exp(-t2 * 5.2);
                s += 0.38 * env2 * (Math.Sin(2.0 * Math.PI * 783.99 * t2) + 0.25 * Math.Sin(2.0 * Math.PI * 1567.98 * t2));
            }
            short sample = (short)Math.Clamp((int)(s * 32767.0), -32767, 32767);
            bw.Write(sample);
            bw.Write(sample);
        }

        bw.Flush();
        return ms.ToArray();
    }

    public static byte[] SynthesizeTtsWav(string text)
    {
        using var synth = new SpeechSynthesizer();
        synth.Rate = 1;
        using var ms = new MemoryStream();
        synth.SetOutputToWaveStream(ms);
        synth.Speak(text);
        synth.SetOutputToNull();
        return ms.ToArray();
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        _cts?.Dispose();
    }
}
