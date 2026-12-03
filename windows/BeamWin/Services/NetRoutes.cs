using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace BeamWin.Services;

/// <summary>
/// Route labels for speaker and BeamLink peer addresses. "Direct Ethernet" means the address is in
/// direct_link_cidr (a cable straight to the speaker or the other computer, empty by default) or is
/// IPv4 link-local (169.254.0.0/16). Mirrors SonosDiscovery.cidrContains and the route labels in
/// macos/BeamApp.
/// </summary>
public static class NetRoutes
{
    public const string DirectEthernet = "Direct Ethernet";

    /// <summary>Parses "a.b.c.d/n" (n 0..32; a bare address means /32). Host byte order.</summary>
    public static bool TryParseCidr(string? cidr, out uint network, out uint mask)
    {
        network = 0;
        mask = 0;
        if (string.IsNullOrWhiteSpace(cidr)) return false;
        var parts = cidr.Trim().Split('/');
        if (parts.Length > 2 || !TryParseIpv4(parts[0], out var addr)) return false;
        int bits = 32;
        if (parts.Length == 2 && (!int.TryParse(parts[1], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out bits) || bits < 0 || bits > 32))
            return false;
        mask = bits == 0 ? 0u : uint.MaxValue << (32 - bits);
        network = addr & mask;
        return true;
    }

    public static bool InCidr(string? ip, string? cidr) =>
        TryParseIpv4(ip, out var addr) && TryParseCidr(cidr, out var net, out var mask) && (addr & mask) == net;

    public static bool IsLinkLocal(string? ip) => TryParseIpv4(ip, out var addr) && (addr >> 16) == 0xA9FE;

    public static bool IsDirectLink(string? ip, string? directLinkCidr) => IsLinkLocal(ip) || InCidr(ip, directLinkCidr);

    public static string ClassifyRouteLabel(string ip, string? directLinkCidr)
    {
        if (IsDirectLink(ip, directLinkCidr)) return DirectEthernet;
        if (ip.StartsWith("100.", StringComparison.Ordinal)) return "Tailscale LAN";
        if (ip.StartsWith("192.168.", StringComparison.Ordinal) || ip.StartsWith("10.", StringComparison.Ordinal) || ip.StartsWith("172.", StringComparison.Ordinal)) return "LAN Wi-Fi";
        return "LAN";
    }

    /// <summary>True when a network adapter that is up has an IPv4 address inside <paramref name="cidr"/>.</summary>
    public static bool HasLocalAddressIn(string? cidr)
    {
        if (!TryParseCidr(cidr, out _, out _)) return false;
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork && InCidr(ua.Address.ToString(), cidr))
                        return true;
                }
            }
        }
        catch { }
        return false;
    }

    private static bool TryParseIpv4(string? text, out uint value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var t = text.Trim();
        if (t.Count(c => c == '.') != 3 || !IPAddress.TryParse(t, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        value = ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
        return true;
    }
}
