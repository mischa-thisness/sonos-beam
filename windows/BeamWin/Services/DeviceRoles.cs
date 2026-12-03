using System.IO;
using System.Text.RegularExpressions;

namespace BeamWin.Services;

/// <summary>
/// Which output is the S/PDIF adapter that feeds the Beam, which are the speakers and which are
/// headphones. A device pinned by endpoint ID (device_role_spdif, device_role_speakers,
/// device_role_headphones) always wins; otherwise the name is matched against
/// spdif_device_match / speakers_device_match / headphones_device_match, or the built-in lists in
/// config/device-patterns.json when those keys are empty. The same rules, in the same order, are
/// in macos/BeamApp/DeviceRoles.swift and macos/cli/sonos-beam (docs/ARCHITECTURE.md, "Output
/// device roles"); tests/test_device_roles.py runs all of them on tests/fixtures/device-roles.json.
/// </summary>
public sealed class DeviceRolePolicy
{
    public const string Spdif = "spdif";
    public const string Speakers = "speakers";
    public const string Headphones = "headphones";
    public const string Virtual = "virtual";
    public const string HandsFree = "hands_free";
    public const string Other = "other";

    // Copies of config/device-patterns.json (tests/test_device_roles.py keeps them equal).
    public static readonly string[] BuiltinSpdif = { "spdif", "s/pdif", "optical", "toslink" };
    public static readonly string[] BuiltinSpeakers = { "speaker", "realtek" };
    public static readonly string[] BuiltinHeadphones =
    {
        "headphone", "headset", "earphone", "earbud", "buds", "airpods", "\\biems?\\b", "wh-1000", "wf-1000",
        "bose", "beats", "sennheiser", "jabra", "shokz", "fiio", "qudelix", "schiit", "audeze", "sundara"
    };
    public static readonly string[] BuiltinVirtual =
    {
        "blackhole", "virtual", "steam streaming", "soundflower", "loopback", "cable input", "vb-audio", "voicemeeter", "mirroring"
    };
    public static readonly string[] BuiltinHandsFree = { "hands-free", "\\bhfp\\b", "\\bag audio\\b" };

    private static readonly Regex[] VirtualPatterns = Compile(null, BuiltinVirtual);
    private static readonly Regex[] HandsFreePatterns = Compile(null, BuiltinHandsFree);

    private readonly Regex[] _spdif;
    private readonly Regex[] _speakers;
    private readonly Regex[] _headphones;
    private readonly HashSet<string> _pinnedHeadphones;

    public string PinnedSpdif { get; }
    public string PinnedSpeakers { get; }
    public IReadOnlyCollection<string> PinnedHeadphones => _pinnedHeadphones;

    public static readonly DeviceRolePolicy Default = new(null, null, null, null, null, null);

    public DeviceRolePolicy(IEnumerable<string>? spdifMatch, IEnumerable<string>? speakersMatch, IEnumerable<string>? headphonesMatch,
        string? pinnedSpdif, string? pinnedSpeakers, IEnumerable<string>? pinnedHeadphones)
    {
        _spdif = Compile(spdifMatch, BuiltinSpdif);
        _speakers = Compile(speakersMatch, BuiltinSpeakers);
        _headphones = Compile(headphonesMatch, BuiltinHeadphones);
        PinnedSpdif = (pinnedSpdif ?? "").Trim();
        PinnedSpeakers = (pinnedSpeakers ?? "").Trim();
        _pinnedHeadphones = new HashSet<string>(
            (pinnedHeadphones ?? Array.Empty<string>()).Select(s => (s ?? "").Trim()).Where(s => s.Length > 0),
            StringComparer.OrdinalIgnoreCase);
    }

    public static DeviceRolePolicy FromConfig(BeamConfigData cfg) => new(
        cfg.SpdifDeviceMatch, cfg.SpeakersDeviceMatch, cfg.HeadphonesDeviceMatch,
        cfg.DeviceRoleSpdif, cfg.DeviceRoleSpeakers, cfg.DeviceRoleHeadphones);

    public bool HasPins => PinnedSpdif.Length > 0 || PinnedSpeakers.Length > 0 || _pinnedHeadphones.Count > 0;

    /// <summary>The role the user pinned this endpoint ID to, or null.</summary>
    public string? PinnedRole(string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        if (string.Equals(id, PinnedSpdif, StringComparison.OrdinalIgnoreCase)) return Spdif;
        if (string.Equals(id, PinnedSpeakers, StringComparison.OrdinalIgnoreCase)) return Speakers;
        if (_pinnedHeadphones.Contains(id)) return Headphones;
        return null;
    }

    /// <summary>
    /// One role per device: spdif, speakers, headphones, virtual, hands_free or other. Pinned IDs
    /// first; a pinned S/PDIF or speakers device turns name matching off for that role, pinned
    /// headphones add to the name matches.
    /// </summary>
    public string Classify(string? name, string? id)
    {
        var pinned = PinnedRole(id);
        if (pinned != null) return pinned;
        string n = name ?? "";
        if (Matches(VirtualPatterns, n)) return Virtual;
        if (Matches(HandsFreePatterns, n)) return HandsFree;
        if (PinnedSpdif.Length == 0 && Matches(_spdif, n)) return Spdif;
        if (Matches(_headphones, n)) return Headphones;
        if (PinnedSpeakers.Length == 0 && Matches(_speakers, n)) return Speakers;
        return Other;
    }

    public static bool IsVirtualName(string? name) => Matches(VirtualPatterns, name ?? "");
    public static bool IsHandsFreeName(string? name) => Matches(HandsFreePatterns, name ?? "");

    private static bool Matches(Regex[] patterns, string name)
    {
        if (name.Length == 0) return false;
        foreach (var re in patterns)
        {
            try { if (re.IsMatch(name)) return true; }
            catch (RegexMatchTimeoutException) { }
        }
        return false;
    }

    /// <summary>
    /// Case-insensitive patterns; an empty or missing list means the built-in one. An entry that is
    /// not a valid regular expression is matched as plain text, so a typo never matches everything.
    /// </summary>
    private static Regex[] Compile(IEnumerable<string>? patterns, string[] builtin)
    {
        var list = (patterns ?? Array.Empty<string>()).Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        if (list.Count == 0) list = builtin.ToList();
        var opts = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        var timeout = TimeSpan.FromMilliseconds(50);
        var result = new List<Regex>(list.Count);
        foreach (var p in list)
        {
            try { result.Add(new Regex(p, opts, timeout)); }
            catch (ArgumentException) { result.Add(new Regex(Regex.Escape(p), opts, timeout)); }
        }
        return result.ToArray();
    }
}

/// <summary>
/// The policy in effect, reloaded whenever config.json changes, plus the names of the pinned
/// devices last seen, so checks that only have a device name (the link engine's active output, the
/// short "Beam" label) agree with the pins.
/// </summary>
public static class DeviceRoles
{
    private static readonly object Gate = new();
    private static DeviceRolePolicy _policy = DeviceRolePolicy.Default;
    private static DateTime _configStamp = DateTime.MinValue;
    private static long _configLength = -1;
    private static bool _loaded;
    private static Dictionary<string, string> _pinnedNames = new(StringComparer.OrdinalIgnoreCase);

    public static DeviceRolePolicy Policy
    {
        get
        {
            EnsureCurrent();
            lock (Gate) return _policy;
        }
    }

    /// <summary>Re-reads the role keys when config.json changed since the last look.</summary>
    public static void EnsureCurrent()
    {
        DateTime stamp = DateTime.MinValue;
        long length = -1;
        try
        {
            var fi = new FileInfo(BeamConfig.ConfigPath);
            if (fi.Exists) { stamp = fi.LastWriteTimeUtc; length = fi.Length; }
        }
        catch { }
        lock (Gate)
        {
            if (_loaded && stamp == _configStamp && length == _configLength) return;
        }
        DeviceRolePolicy next;
        try { next = DeviceRolePolicy.FromConfig(BeamConfig.Load()); }
        catch { next = DeviceRolePolicy.Default; }
        lock (Gate)
        {
            _policy = next;
            _configStamp = stamp;
            _configLength = length;
            _loaded = true;
        }
    }

    /// <summary>Forces a reload at the next use (after this process changed the role keys).</summary>
    public static void Invalidate()
    {
        lock (Gate) _loaded = false;
    }

    /// <summary>Records which present devices are pinned (name by role), from a device enumeration.</summary>
    public static void NotePinnedNames(Dictionary<string, string> nameToRole)
    {
        lock (Gate) _pinnedNames = new Dictionary<string, string>(nameToRole, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The role of a device known only by name.</summary>
    public static string RoleOfName(string? name)
    {
        var policy = Policy;
        if (string.IsNullOrEmpty(name)) return DeviceRolePolicy.Other;
        lock (Gate)
        {
            if (_pinnedNames.TryGetValue(name, out var role)) return role;
        }
        return policy.Classify(name, null);
    }
}
