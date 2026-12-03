using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace BeamWin.Services;

public sealed record DiscoveredSonos(
    string Ip,
    string Room,
    string Model,
    string ModelNumber,
    string Rincon,
    bool IsSoundbar);

public static class SonosDiscovery
{
    private static readonly byte[] SsdpSearchPacket = Encoding.ASCII.GetBytes(
        "M-SEARCH * HTTP/1.1\r\n" +
        "HOST: 239.255.255.250:1900\r\n" +
        "MAN: \"ssdp:discover\"\r\n" +
        "MX: 1\r\n" +
        "ST: urn:schemas-upnp-org:device:ZonePlayer:1\r\n\r\n");

    public static List<(string Name, IPAddress LocalIp, IPAddress Mask)> GetActiveLanInterfaces()
    {
        var list = new List<(string, IPAddress, IPAddress)>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            var desc = (nic.Description + " " + nic.Name).ToLowerInvariant();
            if (desc.Contains("tailscale") || desc.Contains("bluetooth") || desc.Contains("virtual") || desc.Contains("vethernet"))
                continue;

            foreach (var ua in nic.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var b = ua.Address.GetAddressBytes();
                if (b[0] == 169 && b[1] == 254) continue; // link-local APIPA
                if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) continue; // CGNAT / Tailscale
                list.Add((nic.Name, ua.Address, ua.IPv4Mask));
            }
        }
        return list;
    }

    public static async Task<DiscoveredSonos?> FetchDeviceInfoAsync(string ip, int timeoutMs = 1500, CancellationToken ct = default)
    {
        try
        {
            var client = new SonosUpnpClient(ip);
            var xml = await client.GetAsync("/xml/device_description.xml", timeoutMs, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(xml) || !xml.Contains("Sonos", StringComparison.OrdinalIgnoreCase))
                return null;

            var room = LanText.Sanitize(SonosUpnpClient.XmlTag("roomName", xml), "beam");
            var model = LanText.Sanitize(SonosUpnpClient.XmlTag("modelName", xml), "Sonos");
            var modelNum = SonosUpnpClient.XmlTag("modelNumber", xml) ?? "";
            var udn = SonosUpnpClient.XmlTag("UDN", xml) ?? "";
            var rincon = udn.StartsWith("uuid:", StringComparison.OrdinalIgnoreCase) ? udn[5..] : udn;
            var lower = model.ToLowerInvariant();
            var isBar = lower.Contains("beam") || lower.Contains("arc") || lower.Contains("ray") || lower.Contains("playbar") || lower.Contains("playbase");
            return new DiscoveredSonos(ip, room, model, modelNum, rincon, isBar);
        }
        catch
        {
            return null;
        }
    }

    public const string SpeakerIpFormatProblem =
        "set_ip must be an IPv4 address such as 192.168.1.20 (host names are not accepted).";
    public const string SpeakerIpNotLocalProblem =
        "set_ip must be a speaker on the local network: a private (10/8, 172.16/12, 192.168/16) or link-local address, or one on this computer's LAN subnet.";

    /// <summary>
    /// Null when <paramref name="ip"/> may be pinned as the speaker by an agent or the CLI, otherwise
    /// the reason. Accepted: an IPv4 literal (no host names) that is private (RFC 1918) or link-local,
    /// or inside the subnet of an active LAN interface. Keeps set_ip from pointing SOAP commands and
    /// media URLs at an arbitrary host. Mirrors speaker_ip_problem in mcp/sonos_beam_mcp.py and
    /// macos/cli/sonos-beam, and BeamAgentServer.speakerIPProblem in Swift.
    /// </summary>
    public static string? SpeakerIpProblem(string? ip) => SpeakerIpProblem(ip,
        GetActiveLanInterfaces().Select(i => (i.LocalIp, i.Mask)));

    public static string? SpeakerIpProblem(string? ip, IEnumerable<(IPAddress LocalIp, IPAddress Mask)> lanSubnets)
    {
        var parts = (ip ?? "").Trim().Split('.');
        // Leading zeros are refused: IPAddress.Parse, Uri and inet_aton read "010" as octal 8, so
        // "010.8.8.8" would pass as private 10/8 here and then connect to 8.8.8.8.
        if (parts.Length != 4 || parts.Any(p => p.Length is 0 or > 3 || !p.All(char.IsAsciiDigit) || (p.Length > 1 && p[0] == '0') || int.Parse(p) > 255))
            return SpeakerIpFormatProblem;
        var b = parts.Select(byte.Parse).ToArray();
        if (b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254))
            return null;
        uint v = ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
        foreach (var (localIp, mask) in lanSubnets)
        {
            if (localIp.AddressFamily != AddressFamily.InterNetwork || mask.AddressFamily != AddressFamily.InterNetwork) continue;
            uint m = IpToUint(mask);
            if (m != 0 && (IpToUint(localIp) & m) == (v & m)) return null;
        }
        return SpeakerIpNotLocalProblem;
    }

    /// <summary>
    /// Which discovered speaker may be written into config.json, or null to leave config alone.
    /// <paramref name="pin"/> true (explicit agent request): the best-ranked speaker. false: none
    /// (list only). null (automatic rediscovery, Rescan, agent without pin): only the configured
    /// speaker, matched on its RINCON, so it is followed to a new IP but never replaced by another
    /// room while it is offline. With no RINCON configured yet (first run): the speaker at the
    /// configured IP if it answered, otherwise the best-ranked one.
    /// </summary>
    public static DiscoveredSonos? SelectSpeaker(IReadOnlyList<DiscoveredSonos> found, string? configuredRincon,
        string? configuredIp, bool? pin = null)
    {
        if (found.Count == 0 || pin == false) return null;
        if (pin == true) return found[0];
        var want = (configuredRincon ?? "").Trim();
        if (want.Length > 0)
            return found.FirstOrDefault(d => string.Equals(d.Rincon.Trim(), want, StringComparison.OrdinalIgnoreCase));
        var ip = (configuredIp ?? "").Trim();
        return (ip.Length > 0 ? found.FirstOrDefault(d => d.Ip == ip) : null) ?? found[0];
    }

    /// <summary>
    /// Finds Sonos speakers: a probe of <paramref name="cachedIp"/>, SSDP on every LAN NIC and, when
    /// nothing answered and <paramref name="subnetSweep"/> is true, a TCP :1400 sweep of up to a /22
    /// per NIC. Automatic offline retries pass subnetSweep=false; the sweep is for an explicit Rescan
    /// and for first run.
    /// </summary>
    public static async Task<List<DiscoveredSonos>> DiscoverAsync(string? cachedIp = null, CancellationToken ct = default,
        bool subnetSweep = true)
    {
        var candidateIps = new ConcurrentDictionary<string, byte>();

        // 1. Direct fast probe of cached IP (if configured)
        if (!string.IsNullOrWhiteSpace(cachedIp))
        {
            if (await ProbePort1400Async(cachedIp.Trim(), 350, ct).ConfigureAwait(false))
                candidateIps.TryAdd(cachedIp.Trim(), 0);
        }

        // 2. Interface-bound SSDP M-SEARCH on every active Ethernet/Wi-Fi NIC (bypasses Tailscale)
        var ifaces = GetActiveLanInterfaces();
        await Task.WhenAll(ifaces.Select(async iface =>
        {
            try
            {
                using var udp = new UdpClient(new IPEndPoint(iface.LocalIp, 0));
                udp.Client.ReceiveTimeout = 1300;
                udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, iface.LocalIp.GetAddressBytes());
                var mcast = new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900);
                await udp.SendAsync(SsdpSearchPacket, SsdpSearchPacket.Length, mcast).ConfigureAwait(false);

                var deadline = DateTime.UtcNow.AddMilliseconds(1300);
                while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
                {
                    using var recvCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var rem = Math.Max(50, (int)(deadline - DateTime.UtcNow).TotalMilliseconds);
                    recvCts.CancelAfter(rem);
                    try
                    {
                        var res = await udp.ReceiveAsync(recvCts.Token).ConfigureAwait(false);
                        var txt = Encoding.ASCII.GetString(res.Buffer);
                        if (txt.Contains("Sonos", StringComparison.OrdinalIgnoreCase) ||
                            txt.Contains("ZonePlayer", StringComparison.OrdinalIgnoreCase))
                        {
                            candidateIps.TryAdd(res.RemoteEndPoint.Address.ToString(), 0);
                        }
                    }
                    catch
                    {
                        break;
                    }
                }
            }
            catch
            {
                // Ignore NIC errors
            }
        })).ConfigureAwait(false);

        // 3. Fallback parallel TCP:1400 subnet scan if SSDP found nothing (handles direct Ethernet & multicast-filtered Wi-Fi)
        if (subnetSweep && candidateIps.IsEmpty && ifaces.Count > 0)
        {
            var scanTargets = new List<string>();
            foreach (var (_, localIp, mask) in ifaces)
            {
                var ipInt = IpToUint(localIp);
                var maskInt = IpToUint(mask);
                var hostCount = (~maskInt);
                // Cap scan to /22 (1024 addresses) to stay under ~1.5s; otherwise scan /24 around localIp
                if (hostCount > 1024 || hostCount == 0)
                {
                    maskInt = 0xFFFFFF00u;
                    hostCount = 255;
                }
                var netStart = ipInt & maskInt;
                for (uint h = 1; h < hostCount; h++)
                {
                    var cand = netStart + h;
                    if (cand == ipInt) continue;
                    scanTargets.Add(UintToIp(cand));
                }
            }

            using var sem = new SemaphoreSlim(192);
            await Task.WhenAll(scanTargets.Select(async target =>
            {
                await sem.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (await ProbePort1400Async(target, 250, ct).ConfigureAwait(false))
                        candidateIps.TryAdd(target, 0);
                }
                finally
                {
                    sem.Release();
                }
            })).ConfigureAwait(false);
        }

        // 4. Fetch device_description.xml for all discovered IPs
        var results = new ConcurrentBag<DiscoveredSonos>();
        await Task.WhenAll(candidateIps.Keys.Select(async ip =>
        {
            var info = await FetchDeviceInfoAsync(ip, 1500, ct).ConfigureAwait(false);
            if (info != null) results.Add(info);
        })).ConfigureAwait(false);

        return results
            .OrderBy(d => d.Model.Contains("beam", StringComparison.OrdinalIgnoreCase) ? 0 : (d.IsSoundbar ? 1 : 2))
            .ThenBy(d => d.Room, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static async Task<bool> ProbePort1400Async(string ip, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var tcp = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);
            await tcp.ConnectAsync(ip, 1400, cts.Token).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static uint IpToUint(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
    }

    private static string UintToIp(uint v) =>
        $"{(v >> 24) & 0xFF}.{(v >> 16) & 0xFF}.{(v >> 8) & 0xFF}.{v & 0xFF}";
}
