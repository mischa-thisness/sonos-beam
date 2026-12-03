using System.IO;
using System.Net;

namespace BeamWin.Services;

/// <summary>
/// Request checks for the :18420 listener that do not depend on the route: the Host header
/// (DNS-rebinding defence) and the browser Fetch Metadata header (cross-site requests).
/// Mirrored in macos/BeamApp/BeamAgentServer.swift (BeamHTTPGuard).
/// </summary>
public static class LocalControlGuard
{
    private static readonly Lazy<string[]> OwnHostNames = new(() =>
    {
        var names = new List<string>();
        try { names.Add(Environment.MachineName); } catch { }
        try { names.Add(Dns.GetHostName()); } catch { }
        return names
            .Select(n => (n ?? "").Trim().TrimEnd('.').ToLowerInvariant())
            .Where(n => n.Length > 0)
            .Distinct()
            .ToArray();
    });

    /// <summary>
    /// True when the Host header names this machine: an IPv4 or IPv6 literal, "localhost", the
    /// machine's own host name (optionally with ".local") or its Tailscale MagicDNS name
    /// ("name.example.ts.net"). A browser page that rebinds its own domain to 127.0.0.1 or a LAN IP
    /// still sends its own domain here and is refused. A missing header (HTTP/1.0 tools) is allowed;
    /// browsers always send one.
    /// </summary>
    public static bool IsAllowedHost(string? hostHeader)
    {
        if (hostHeader == null) return true;
        string h = hostHeader.Trim();
        if (h.Length == 0) return false;

        string name;
        if (h.StartsWith('['))
        {
            int close = h.IndexOf(']');
            if (close < 0) return false;
            if (!IsPortSuffix(h[(close + 1)..])) return false;
            return IPAddress.TryParse(h[1..close], out var v6) && v6.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
        }
        int colon = h.LastIndexOf(':');
        if (colon >= 0)
        {
            if (!IsPortSuffix(h[colon..])) return false;
            name = h[..colon];
        }
        else
        {
            name = h;
        }

        name = name.TrimEnd('.').ToLowerInvariant();
        if (name.Length == 0) return false;
        if (name == "localhost" || IsDottedQuad(name)) return true;

        foreach (var own in OwnHostNames.Value)
        {
            if (name == own || name == own + ".local") return true;
            if (name.StartsWith(own + ".", StringComparison.Ordinal) && name.EndsWith(".ts.net", StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>
    /// True when a browser marked the request as coming from another site (Sec-Fetch-Site other than
    /// "none", a typed URL, or "same-origin"). Non-browser clients do not send the header.
    /// </summary>
    public static bool IsCrossSiteBrowserRequest(string? secFetchSite)
    {
        if (secFetchSite == null) return false;
        string v = secFetchSite.Trim().ToLowerInvariant();
        return v is not ("none" or "same-origin");
    }

    // -----------------------------------------------------------------------
    // Remote tokens: only where they cannot be sniffed
    // -----------------------------------------------------------------------

    /// <summary>
    /// True for Tailscale addresses (IPv4 CGNAT 100.64.0.0/10 and IPv6 fd7a:115c:a1e0::/48). Traffic
    /// from them arrived through the WireGuard tunnel, so a token it carried was not readable on the LAN.
    /// </summary>
    public static bool IsTailscaleAddress(IPAddress? ip)
    {
        if (ip == null) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        var b = ip.GetAddressBytes();
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            return b[0] == 100 && (b[1] & 0xC0) == 64;
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            return b[0] == 0xfd && b[1] == 0x7a && b[2] == 0x11 && b[3] == 0x5c && b[4] == 0xa1 && b[5] == 0xe0;
        return false;
    }

    /// <summary>
    /// Whether <c>X-Beam-Token</c> / <c>Authorization: Bearer</c> values from <paramref name="remoteIp"/>
    /// may be used. Plain HTTP on the LAN exposes them to any on-path observer, so by default they count
    /// only from loopback and Tailscale; <c>allow_lan_tokens: true</c> restores LAN use.
    /// </summary>
    public static bool RemoteTokensAllowed(IPAddress? remoteIp, bool allowLanTokens) =>
        remoteIp != null && (IPAddress.IsLoopback(remoteIp) || IsTailscaleAddress(remoteIp) || allowLanTokens);

    // -----------------------------------------------------------------------
    // Per-install local secret
    // -----------------------------------------------------------------------

    /// <summary>File next to config.json that holds the local secret (64 hex characters).</summary>
    public const string LocalTokenFileName = "local-token";

    public static string LocalTokenPath => Path.Combine(BeamConfig.ConfigDir, LocalTokenFileName);

    private static readonly object TokenLock = new();
    private static string? _cachedToken;

    /// <summary>
    /// Reads the local secret, or null when the file is missing, unreadable or malformed.
    /// Clients (CLI, <c>--mcp</c>, MCP config generator) use this and never create the file.
    /// </summary>
    public static string? TryReadLocalToken()
    {
        try
        {
            var path = LocalTokenPath;
            if (!File.Exists(path)) return null;
            var text = File.ReadAllText(path).Trim();
            return IsWellFormedToken(text) ? text.ToLowerInvariant() : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Server side, at start: makes sure the local secret exists. A new one is 256 random bits,
    /// written to a file whose DACL grants access to the current user only (no inherited entries).
    /// Returns the secret, or null when it could not be created (every control request is then refused).
    /// </summary>
    public static string? EnsureLocalToken()
    {
        lock (TokenLock)
        {
            var existing = TryReadLocalToken();
            if (existing != null)
            {
                _cachedToken = existing;
                return existing;
            }
            try
            {
                Directory.CreateDirectory(BeamConfig.ConfigDir);
                var path = LocalTokenPath;
                if (File.Exists(path)) File.Delete(path); // malformed: replace it
                var token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

                var security = new System.Security.AccessControl.FileSecurity();
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                var user = System.Security.Principal.WindowsIdentity.GetCurrent().User
                    ?? throw new InvalidOperationException("no user SID");
                security.SetOwner(user);
                security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                    user, System.Security.AccessControl.FileSystemRights.FullControl,
                    System.Security.AccessControl.AccessControlType.Allow));

                using (var fs = new FileInfo(path).Create(FileMode.CreateNew,
                           System.Security.AccessControl.FileSystemRights.Write | System.Security.AccessControl.FileSystemRights.ReadData,
                           FileShare.None, 4096, FileOptions.None, security))
                {
                    var bytes = System.Text.Encoding.ASCII.GetBytes(token + "\n");
                    fs.Write(bytes, 0, bytes.Length);
                }
                _cachedToken = token;
                return token;
            }
            catch (IOException)
            {
                // Another instance created it first.
                _cachedToken = TryReadLocalToken();
                return _cachedToken;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"LocalControlGuard: could not create {LocalTokenPath}: {ex.Message}");
                _cachedToken = null;
                return null;
            }
        }
    }

    /// <summary>Constant-time check of a presented bearer value against the local secret.</summary>
    public static bool MatchesLocalToken(string? presented)
    {
        if (string.IsNullOrWhiteSpace(presented)) return false;
        string? expected;
        lock (TokenLock)
        {
            expected = _cachedToken ??= TryReadLocalToken();
        }
        if (expected == null) return false;
        var a = System.Text.Encoding.UTF8.GetBytes(expected);
        var b = System.Text.Encoding.UTF8.GetBytes(presented.Trim().ToLowerInvariant());
        return a.Length == b.Length && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(a, b);
    }

    /// <summary>Value for an Authorization header carrying the local secret, or null when there is none.</summary>
    public static string? LocalAuthorizationHeader()
    {
        var token = TryReadLocalToken();
        return token == null ? null : "Bearer " + token;
    }

    // -----------------------------------------------------------------------
    // Server proof: local clients check that whatever answers on 127.0.0.1:18420 holds the local secret
    // before they send it (another process could have taken the port while the app was not running).
    // GET /local-proof with X-Beam-Challenge: <32..128 hex> returns {"ok":true,"proof":"<hex>"} where
    // proof = HMAC-SHA256(key: local secret as ASCII hex, message: ServerProofContext + challenge).
    // Mirrored in macos/BeamApp/BeamAgentServer.swift, mcp/sonos_beam_mcp.py and macos/cli/sonos-beam.
    // -----------------------------------------------------------------------

    public const string ServerProofRoute = "local-proof";
    public const string ServerChallengeHeader = "X-Beam-Challenge";
    public const string ServerProofContext = "sonos-beam-server-proof:";

    public static bool IsWellFormedChallenge(string? s) =>
        s != null && s.Length is >= 32 and <= 128 && s.All(char.IsAsciiHexDigit);

    /// <summary>Server side: the proof for <paramref name="challenge"/>, or null when it is malformed or there is no secret.</summary>
    public static string? ComputeServerProof(string? challenge)
    {
        if (!IsWellFormedChallenge(challenge)) return null;
        string? secret;
        lock (TokenLock)
        {
            secret = _cachedToken ??= TryReadLocalToken();
        }
        return secret == null ? null : ServerProofFor(secret, challenge!);
    }

    private static string ServerProofFor(string secret, string challenge)
    {
        var mac = System.Security.Cryptography.HMACSHA256.HashData(
            System.Text.Encoding.ASCII.GetBytes(secret),
            System.Text.Encoding.ASCII.GetBytes(ServerProofContext + challenge.ToLowerInvariant()));
        return Convert.ToHexString(mac).ToLowerInvariant();
    }

    /// <summary>
    /// Client side: asks the server at loopback <paramref name="baseUrl"/> to prove it holds the local
    /// secret. Call it before adding the secret to <paramref name="http"/> (no Authorization header is
    /// sent). False when there is no secret or the answer is missing or wrong; connection failures throw.
    /// </summary>
    public static async Task<bool> VerifyLocalServerAsync(System.Net.Http.HttpClient http, string baseUrl)
    {
        var secret = TryReadLocalToken();
        if (secret == null) return false;
        var challenge = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, baseUrl.TrimEnd('/') + "/" + ServerProofRoute);
        req.Headers.TryAddWithoutValidation(ServerChallengeHeader, challenge);
        using var resp = await http.SendAsync(req).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return false;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
            if (!doc.RootElement.TryGetProperty("proof", out var p) || p.ValueKind != System.Text.Json.JsonValueKind.String) return false;
            var got = System.Text.Encoding.ASCII.GetBytes((p.GetString() ?? "").Trim().ToLowerInvariant());
            var want = System.Text.Encoding.ASCII.GetBytes(ServerProofFor(secret, challenge));
            return got.Length == want.Length && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(got, want);
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    /// <summary>Shown when the loopback server could not prove it holds the local secret.</summary>
    public const string ServerProofFailedMessage =
        "Whatever answers on 127.0.0.1:18420 could not prove it holds the local secret, so the secret was not sent. " +
        "Another program may hold the port, or BeamWin / Beam.app is older than this client: update and restart it.";

    private static bool IsWellFormedToken(string s) =>
        s.Length == 64 && s.All(char.IsAsciiHexDigit);

    private static bool IsPortSuffix(string s)
    {
        if (s.Length == 0) return true;
        if (s[0] != ':' || s.Length == 1 || s.Length > 6) return false;
        for (int i = 1; i < s.Length; i++)
        {
            if (!char.IsAsciiDigit(s[i])) return false;
        }
        return true;
    }

    private static bool IsDottedQuad(string s)
    {
        var parts = s.Split('.');
        if (parts.Length != 4) return false;
        foreach (var p in parts)
        {
            if (p.Length is 0 or > 3 || !p.All(char.IsAsciiDigit) || int.Parse(p) > 255) return false;
        }
        return true;
    }
}
