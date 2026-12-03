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
    /// ("name.tailnet.ts.net"). A browser page that rebinds its own domain to 127.0.0.1 or a LAN IP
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
