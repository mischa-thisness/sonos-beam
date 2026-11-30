using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Speech.Synthesis;
using System.Text;

namespace BeamWin.Services;

public sealed class LocalLosslessStreamServer : IDisposable
{
    public int Port { get; private set; }
    public Func<byte[]>? StatusProvider { get; set; }
    public Func<string, string, (int StatusCode, byte[] Body)>? BeamLinkHandler { get; set; }
    public Func<string, string, (int StatusCode, byte[] Body)>? PixelAudioHandler { get; set; }
    public Func<IPAddress, string?, bool>? PixelControlAuthorizer { get; set; }
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private readonly ConcurrentDictionary<string, (string FilePath, string Mime)> _fileMap = new();
    private readonly ConcurrentDictionary<string, (byte[] Data, string Mime)> _dataMap = new();
    private int _counter;

    public LocalLosslessStreamServer(int preferredPort = 18420)
    {
        Port = preferredPort;
    }

    public void Start()
    {
        if (_listener != null) return;
        _cts = new CancellationTokenSource();
        try
        {
            _listener = new TcpListener(IPAddress.Any, Port);
            _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _listener.Start(16);
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        }
        catch
        {
            _listener = new TcpListener(IPAddress.Any, 0);
            _listener.Start(16);
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        }

        _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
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

    public string RegisterFile(string filePath, string peerIp)
    {
        var ext = Path.GetExtension(filePath).TrimStart('.').ToLowerInvariant();
        var mime = ext switch
        {
            "flac" => "audio/flac",
            "wav" => "audio/wav",
            "aif" or "aiff" => "audio/aiff",
            "m4a" or "alac" or "aac" => "audio/mp4",
            "mp3" => "audio/mpeg",
            "ogg" => "audio/ogg",
            _ => "application/octet-stream"
        };
        var n = Interlocked.Increment(ref _counter);
        var key = $"track_{n}.{(string.IsNullOrEmpty(ext) ? "wav" : ext)}";
        _fileMap[key] = (filePath, mime);
        TrimDict(_fileMap, 12);
        return $"http://{GetLocalIpForPeer(peerIp)}:{Port}/{key}";
    }

    public string RegisterData(byte[] data, string peerIp, string ext = "wav", string mime = "audio/wav")
    {
        var n = Interlocked.Increment(ref _counter);
        var key = $"mem_{n}.{ext}";
        _dataMap[key] = (data, mime);
        TrimDict(_dataMap, 8);
        return $"http://{GetLocalIpForPeer(peerIp)}:{Port}/{key}";
    }

    private static void TrimDict<T>(ConcurrentDictionary<string, T> dict, int maxCount)
    {
        if (dict.Count <= maxCount) return;
        static int ExtractNum(string k)
        {
            int us = k.IndexOf('_');
            int dot = k.IndexOf('.');
            if (us >= 0 && dot > us && int.TryParse(k[(us + 1)..dot], out int num))
                return num;
            return 0;
        }
        foreach (var oldKey in dict.Keys.OrderBy(ExtractNum).Take(dict.Count - maxCount))
        {
            dict.TryRemove(oldKey, out _);
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener != null)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                break;
            }
            _ = Task.Run(() => HandleClientAsync(client, ct), ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 10000;
                client.SendTimeout = 15000;
                using var stream = client.GetStream();
                var reqBuf = new byte[8192];
                var read = await stream.ReadAsync(reqBuf, ct).ConfigureAwait(false);
                if (read <= 0) return;

                var reqText = Encoding.UTF8.GetString(reqBuf, 0, read);
                var lines = reqText.Split("\r\n");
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
                foreach (var ln in lines.Skip(1))
                {
                    if (string.IsNullOrEmpty(ln)) break;
                    if (ln.StartsWith("origin:", StringComparison.OrdinalIgnoreCase))
                        hasOriginHeader = true;
                    else if (ln.StartsWith("x-beam-token:", StringComparison.OrdinalIgnoreCase))
                        authToken = ln["x-beam-token:".Length..].Trim();
                }
                if (string.IsNullOrEmpty(authToken) && !string.IsNullOrEmpty(queryString))
                {
                    foreach (var part in queryString.Split('&', StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (part.StartsWith("token=", StringComparison.OrdinalIgnoreCase))
                        {
                            authToken = Uri.UnescapeDataString(part[6..]);
                            break;
                        }
                    }
                }

                var remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
                bool isLoopback = remoteIp != null && IPAddress.IsLoopback(remoteIp);

                if (string.Equals(key, "beamlink", StringComparison.OrdinalIgnoreCase) && StatusProvider != null)
                {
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
                    if (!isLoopback || hasOriginHeader)
                    {
                        var forbidden = Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"loopback_only\"}");
                        var fhdr = Encoding.ASCII.GetBytes($"HTTP/1.1 403 Forbidden\r\nContent-Type: application/json\r\nCache-Control: no-store\r\nContent-Length: {forbidden.Length}\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(fhdr, ct).ConfigureAwait(false);
                        if (method != "HEAD")
                            await stream.WriteAsync(forbidden, ct).ConfigureAwait(false);
                        await stream.FlushAsync(ct).ConfigureAwait(false);
                        return;
                    }

                    if (BeamLinkHandler != null)
                    {
                        var (code, body) = BeamLinkHandler(method, key.ToLowerInvariant());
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

                if (string.Equals(key, "pixel-audio", StringComparison.OrdinalIgnoreCase) ||
                    key.StartsWith("pixel-audio/", StringComparison.OrdinalIgnoreCase))
                {
                    bool authorized = !hasOriginHeader && (isLoopback || (remoteIp != null && (PixelControlAuthorizer?.Invoke(remoteIp, authToken) ?? false)));
                    if (!authorized)
                    {
                        var forbidden = Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"unauthorized\"}");
                        var fhdr = Encoding.ASCII.GetBytes($"HTTP/1.1 403 Forbidden\r\nContent-Type: application/json\r\nCache-Control: no-store\r\nContent-Length: {forbidden.Length}\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(fhdr, ct).ConfigureAwait(false);
                        if (method != "HEAD")
                            await stream.WriteAsync(forbidden, ct).ConfigureAwait(false);
                        await stream.FlushAsync(ct).ConfigureAwait(false);
                        return;
                    }

                    if (PixelAudioHandler != null)
                    {
                        var (code, body) = PixelAudioHandler(method, key.ToLowerInvariant());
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

                long rangeStart = 0;
                long? rangeEnd = null;
                bool isRange = false;
                foreach (var ln in lines.Skip(1))
                {
                    if (ln.StartsWith("range:", StringComparison.OrdinalIgnoreCase))
                    {
                        var val = ln[6..].Trim();
                        if (val.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                        {
                            var spec = val[6..].Split('-');
                            if (spec.Length == 2)
                            {
                                long.TryParse(spec[0], out rangeStart);
                                if (!string.IsNullOrWhiteSpace(spec[1]) && long.TryParse(spec[1], out var re))
                                    rangeEnd = re;
                                isRange = true;
                            }
                        }
                    }
                }

                if (_dataMap.TryGetValue(key, out var mem))
                {
                    long total = mem.Data.Length;
                    long start = Math.Clamp(rangeStart, 0, Math.Max(0, total - 1));
                    long end = Math.Min(rangeEnd ?? (total - 1), Math.Max(0, total - 1));
                    long len = Math.Max(0, end - start + 1);

                    var hdr = BuildHeaders(isRange, mem.Mime, start, end, total, len);
                    await stream.WriteAsync(hdr, ct).ConfigureAwait(false);
                    if (method != "HEAD" && len > 0)
                    {
                        await stream.WriteAsync(mem.Data.AsMemory((int)start, (int)len), ct).ConfigureAwait(false);
                    }
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                    return;
                }

                if (_fileMap.TryGetValue(key, out var f) && File.Exists(f.FilePath))
                {
                    await using var fs = new FileStream(f.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
                    long total = fs.Length;
                    long start = Math.Clamp(rangeStart, 0, Math.Max(0, total - 1));
                    long end = Math.Min(rangeEnd ?? (total - 1), Math.Max(0, total - 1));
                    long len = Math.Max(0, end - start + 1);

                    var hdr = BuildHeaders(isRange, f.Mime, start, end, total, len);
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
