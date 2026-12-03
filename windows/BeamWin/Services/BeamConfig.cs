using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace BeamWin.Services;

/// <summary>
/// Typed view of config.json. Key names, types and defaults are specified in
/// config/config.schema.json (tests/test_config_roundtrip.py checks this class against it).
/// </summary>
public sealed class BeamConfigData
{
    [JsonPropertyName("beam_ip")]
    public string BeamIp { get; set; } = "";

    [JsonPropertyName("beam_rincon")]
    public string BeamRincon { get; set; } = "";

    [JsonPropertyName("beam_room")]
    public string BeamRoom { get; set; } = "Beam";

    [JsonPropertyName("beam_model")]
    public string BeamModel { get; set; } = "Sonos Beam";

    [JsonPropertyName("auto_mute_on_sleep")]
    public bool AutoMuteOnSleep { get; set; } = false;

    [JsonPropertyName("auto_return_optical")]
    public bool AutoReturnOptical { get; set; } = true;

    [JsonPropertyName("capture_volume_keys")]
    public bool CaptureVolumeKeys { get; set; } = true;

    [JsonPropertyName("link_mode")]
    public string LinkMode { get; set; } = "auto";

    [JsonPropertyName("link_host_output")]
    public string LinkHostOutput { get; set; } = "follow"; // follow | spdif

    [JsonPropertyName("link_auto_pull_headphones")]
    public bool LinkAutoPullHeadphones { get; set; } = false;

    [JsonPropertyName("link_buffer_ms")]
    public int LinkBufferMs { get; set; } = 10;

    [JsonPropertyName("link_remote_gain")]
    public double LinkRemoteGain { get; set; } = 1.0;

    [JsonPropertyName("link_local_name")]
    public string LinkLocalName { get; set; } = "";

    [JsonPropertyName("link_peer_name")]
    public string LinkPeerName { get; set; } = "";

    [JsonPropertyName("link_peer_ip")]
    public string LinkPeerIp { get; set; } = "";

    [JsonPropertyName("link_peer_ips")]
    public List<string> LinkPeerIps { get; set; } = new();

    [JsonPropertyName("link_allow_remote_capture")]
    public bool LinkAllowRemoteCapture { get; set; } = false;

    [JsonPropertyName("link_key")]
    public string LinkKey { get; set; } = "";

    [JsonPropertyName("link_allow_unauthenticated")]
    public bool LinkAllowUnauthenticated { get; set; } = false;

    /// <summary>
    /// Endpoint ID of the default output before Secondary mode switched to VB-Cable. Written before
    /// the switch so a kill or crash while Secondary is undone at the next launch; cleared on restore.
    /// </summary>
    [JsonPropertyName("link_restore_output")]
    public string LinkRestoreOutput { get; set; } = "";

    [JsonPropertyName("pixel_gain")]
    public double PixelGain { get; set; } = 1.0;

    [JsonPropertyName("pixel_muted")]
    public bool PixelMuted { get; set; } = false;

    [JsonPropertyName("pixel_buffer_ms")]
    public int PixelBufferMs { get; set; } = 50;

    [JsonPropertyName("pixel_dup")]
    public bool PixelDup { get; set; } = false;

    [JsonPropertyName("pixel_auto_on_headphones")]
    public bool PixelAutoOnHeadphones { get; set; } = false;

    [JsonPropertyName("pixel_usb_serial")]
    public string PixelUsbSerial { get; set; } = "";

    [JsonPropertyName("pixel_lan_ip")]
    public string PixelLanIp { get; set; } = "";

    [JsonPropertyName("pixel_tailscale_ip")]
    public string PixelTailscaleIp { get; set; } = "";

    [JsonPropertyName("pixel_allowed_ips")]
    public List<string> PixelAllowedIps { get; set; } = new();

    [JsonPropertyName("pixel_control_token")]
    public string PixelControlToken { get; set; } = "";

    [JsonPropertyName("agent_mcp_enabled")]
    public bool AgentMcpEnabled { get; set; } = true;

    [JsonPropertyName("agent_max_volume")]
    public int AgentMaxVolume { get; set; } = 50;

    [JsonPropertyName("agent_max_local_volume")]
    public int AgentMaxLocalVolume { get; set; } = 35;

    [JsonPropertyName("agent_remote_token")]
    public string AgentRemoteToken { get; set; } = "";

    [JsonPropertyName("allow_lan_tokens")]
    public bool AllowLanTokens { get; set; } = false;

    // Output device roles (DeviceRoles.cs). Empty pattern lists mean the built-in lists in
    // config/device-patterns.json; the device_role_* keys pin a device by endpoint ID.
    [JsonPropertyName("spdif_device_match")]
    public List<string> SpdifDeviceMatch { get; set; } = new();

    [JsonPropertyName("speakers_device_match")]
    public List<string> SpeakersDeviceMatch { get; set; } = new();

    [JsonPropertyName("headphones_device_match")]
    public List<string> HeadphonesDeviceMatch { get; set; } = new();

    [JsonPropertyName("device_role_spdif")]
    public string DeviceRoleSpdif { get; set; } = "";

    [JsonPropertyName("device_role_speakers")]
    public string DeviceRoleSpeakers { get; set; } = "";

    [JsonPropertyName("device_role_headphones")]
    public List<string> DeviceRoleHeadphones { get; set; } = new();

    /// <summary>Subnet of a direct cable to the speaker or the BeamLink peer, e.g. "192.0.2.0/24". Empty: none.</summary>
    [JsonPropertyName("direct_link_cidr")]
    public string DirectLinkCidr { get; set; } = "";

    /// <summary>Optional path of an external pixel-bridge config.json to read phone addresses from. Empty: none.</summary>
    [JsonPropertyName("pixel_bridge_config_path")]
    public string PixelBridgeConfigPath { get; set; } = "";

    /// <summary>
    /// Keys this build does not know (added by a newer build or another platform). They are
    /// read here and written back unchanged, so saving from BeamWin never strips them.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? UnknownKeys { get; set; }
}

public static class BeamConfig
{
    private const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "BeamWin";

    /// <summary>
    /// Name of the RunLevel Highest logon task that builds up to 1.5.0 registered when
    /// "Start with Windows" was enabled from an elevated session. It is never created any more;
    /// the name is kept only so <see cref="RemoveLegacyElevatedTask"/> can delete it.
    /// </summary>
    public const string LegacyScheduledTaskName = "BeamWin-Tray";

    /// <summary>Command an administrator can run to delete the legacy task by hand.</summary>
    public const string LegacyTaskRemovalCommand = "schtasks /Delete /TN \"\\" + LegacyScheduledTaskName + "\" /F";

    private static readonly object FileLock = new();

    public static bool IsElevated()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    public enum LegacyTaskResult
    {
        /// <summary>No legacy task is registered (or the Task Scheduler could not be queried).</summary>
        Absent,
        /// <summary>The legacy task existed and has been deleted.</summary>
        Removed,
        /// <summary>The legacy task exists but this process is not allowed to delete it.</summary>
        NeedsElevation
    }

    private const int HResultFileNotFound = unchecked((int)0x80070002);
    private const int HResultPathNotFound = unchecked((int)0x80070003);
    private const int HResultAccessDenied = unchecked((int)0x80070005);

    /// <summary>
    /// Deletes the elevated "\BeamWin-Tray" logon task left behind by older builds. Uses the
    /// Task Scheduler COM API in-process, so no schtasks.exe / powershell.exe child is launched.
    /// The COM calls can take a moment: call this from a background thread, never the UI thread.
    /// </summary>
    public static LegacyTaskResult RemoveLegacyElevatedTask()
    {
        object? service = null;
        object? folder = null;
        object? task = null;
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service");
            if (type == null) return LegacyTaskResult.Absent;
            service = Activator.CreateInstance(type);
            if (service == null) return LegacyTaskResult.Absent;

            dynamic svc = service;
            svc.Connect();
            folder = svc.GetFolder("\\");
            dynamic root = folder!;

            try
            {
                task = root.GetTask(LegacyScheduledTaskName);
            }
            catch (Exception ex) when (ex.HResult == HResultFileNotFound || ex.HResult == HResultPathNotFound)
            {
                return LegacyTaskResult.Absent;
            }
            catch (Exception ex) when (ex.HResult == HResultAccessDenied)
            {
                // Present, but registered by an elevated session this process cannot read.
                return LegacyTaskResult.NeedsElevation;
            }

            try
            {
                root.DeleteTask(LegacyScheduledTaskName, 0);
                return LegacyTaskResult.Removed;
            }
            catch (Exception ex) when (ex.HResult == HResultFileNotFound || ex.HResult == HResultPathNotFound)
            {
                return LegacyTaskResult.Absent;
            }
            catch
            {
                return LegacyTaskResult.NeedsElevation;
            }
        }
        catch
        {
            return LegacyTaskResult.Absent;
        }
        finally
        {
            ReleaseCom(task);
            ReleaseCom(folder);
            ReleaseCom(service);
        }
    }

    private static void ReleaseCom(object? o)
    {
        try
        {
            if (o != null && Marshal.IsComObject(o)) Marshal.ReleaseComObject(o);
        }
        catch { }
    }

    /// <summary>
    /// One-time upgrade step: remove the legacy elevated logon task and, when it was removed,
    /// keep the user's choice by registering the standard-integrity HKCU Run entry instead.
    /// Call from a background thread.
    /// </summary>
    public static LegacyTaskResult MigrateLegacyElevatedAutostart()
    {
        var result = RemoveLegacyElevatedTask();
        if (result == LegacyTaskResult.Removed) SetStartWithWindows(true);
        return result;
    }

    /// <summary>Environment variable that overrides the config file location (tests, portable setups).</summary>
    public const string ConfigPathEnvVar = "SONOS_BEAM_CONFIG";

    private static readonly string ResolvedConfigPath = ResolveConfigPath();

    private static string ResolveConfigPath()
    {
        try
        {
            var overridePath = Environment.GetEnvironmentVariable(ConfigPathEnvVar);
            if (!string.IsNullOrWhiteSpace(overridePath))
                return Path.GetFullPath(Environment.ExpandEnvironmentVariables(overridePath.Trim()));
        }
        catch { }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "sonos-beam", "config.json");
    }

    public static string ConfigPath => ResolvedConfigPath;

    /// <summary>A path from config.json with a leading "~" expanded to the user profile; "" when empty.</summary>
    public static string ExpandUserPath(string? value)
    {
        var v = (value ?? "").Trim();
        if (v.Length == 0) return "";
        if (v == "~" || v.StartsWith("~/", StringComparison.Ordinal) || v.StartsWith(@"~\", StringComparison.Ordinal))
            v = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), v.Length > 2 ? v[2..] : "");
        return Environment.ExpandEnvironmentVariables(v);
    }

    public static string ConfigDir => Path.GetDirectoryName(ResolvedConfigPath) ?? ".";

    /// <summary>What the last read of config.json found.</summary>
    public enum ConfigFileState
    {
        /// <summary>The file parsed; saving is allowed.</summary>
        Ok,
        /// <summary>No file (or an empty one): defaults apply and the first save creates it.</summary>
        Missing,
        /// <summary>The file exists but is not valid config JSON. Nothing is saved until it is fixed.</summary>
        Corrupt,
        /// <summary>The file exists but could not be read (locked, access denied). Nothing is saved.</summary>
        Unreadable
    }

    private const int MaxCorruptBackups = 10;

    // Tolerant on read (hand-edited files): trailing commas, comments, numbers written as strings.
    private static readonly JsonSerializerOptions ReadOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        Converters = { new LenientInt32Converter() }
    };

    private static readonly JsonSerializerOptions WriteOpts = new()
    {
        WriteIndented = true
    };

    private static ConfigFileState _state = ConfigFileState.Missing;
    private static string? _problem;
    private static string? _lastGoodJson;
    private static string? _lastBadText;
    private static int _fileLockDepth;

    /// <summary>Result of the most recent read of config.json.</summary>
    public static ConfigFileState State { get { lock (FileLock) return _state; } }

    /// <summary>
    /// Human-readable description of why config.json is not being used (and not being saved),
    /// or null when the file is fine. Never contains file contents.
    /// </summary>
    public static string? Problem { get { lock (FileLock) return _problem; } }

    /// <summary>Raised (on the calling thread) whenever <see cref="Problem"/> changes.</summary>
    public static event Action<string?>? ProblemChanged;

    /// <summary>
    /// Reads config.json. A missing file yields defaults. A file that cannot be parsed or read is
    /// never replaced by defaults on disk: the last good in-memory config is returned (or, when
    /// there is none, defaults with the agent API switched off), a copy of the bad file is kept as
    /// config.json.corrupt-&lt;timestamp&gt;, and <see cref="Update"/> refuses to write until it is fixed.
    /// </summary>
    public static BeamConfigData Load()
    {
        lock (FileLock)
        {
            return ReadLocked();
        }
    }

    /// <summary>
    /// Writes <paramref name="data"/> atomically. Returns false (and writes nothing) while the
    /// file on disk is corrupt or unreadable.
    /// </summary>
    public static bool Save(BeamConfigData data)
    {
        lock (FileLock)
        {
            using var fileLock = AcquireFileLock();
            ReadLocked();
            if (_state is ConfigFileState.Corrupt or ConfigFileState.Unreadable) return false;
            return WriteLocked(data);
        }
    }

    /// <summary>
    /// Load, mutate, save as one step, serialized against other threads and (through
    /// config.json.lock) other processes. Returns false and leaves the file untouched while it is
    /// corrupt or unreadable; <paramref name="mutate"/> is not called in that case.
    /// </summary>
    public static bool Update(Action<BeamConfigData> mutate)
    {
        lock (FileLock)
        {
            using var fileLock = AcquireFileLock();
            var cfg = ReadLocked();
            if (_state is ConfigFileState.Corrupt or ConfigFileState.Unreadable) return false;
            mutate(cfg);
            return WriteLocked(cfg);
        }
    }

    /// <summary>The config keys this build knows, in file order.</summary>
    public static IReadOnlyList<string> KnownKeys { get; } = typeof(BeamConfigData).GetProperties()
        .Select(p => (p.GetCustomAttributes(typeof(JsonPropertyNameAttribute), false).FirstOrDefault() as JsonPropertyNameAttribute)?.Name)
        .Where(n => !string.IsNullOrEmpty(n))
        .Select(n => n!)
        .ToList();

    /// <summary>Current value of one known key as JSON, or null when the key is not known.</summary>
    public static JsonNode? GetValue(string key)
    {
        if (!KnownKeys.Contains(key)) return null;
        var node = JsonSerializer.SerializeToNode(Load(), WriteOpts) as JsonObject;
        return node != null && node.TryGetPropertyValue(key, out var value) ? value : null;
    }

    public enum SetValueResult { Saved, UnknownKey, InvalidValue, NotSaved }

    /// <summary>
    /// Sets one known key from text (parsed as JSON when it is valid JSON, otherwise taken as a
    /// string), so settings can be changed without hand-editing the file. The value must fit the
    /// key's type; nothing is written otherwise, or while the file is corrupt or unreadable.
    /// </summary>
    public static SetValueResult SetValue(string key, string rawValue, out string? error)
    {
        error = null;
        if (!KnownKeys.Contains(key))
        {
            error = $"Unknown config key '{key}'.";
            return SetValueResult.UnknownKey;
        }

        lock (FileLock)
        {
            using var fileLock = AcquireFileLock();
            var cfg = ReadLocked();
            if (_state is ConfigFileState.Corrupt or ConfigFileState.Unreadable)
            {
                error = _problem;
                return SetValueResult.NotSaved;
            }

            JsonNode? value;
            bool isJson = true;
            try { value = JsonNode.Parse(rawValue); }
            catch (JsonException) { value = JsonValue.Create(rawValue); isJson = false; }

            BeamConfigData? next = null;
            foreach (bool asText in isJson ? new[] { false, true } : new[] { true })
            {
                try
                {
                    var node = JsonSerializer.SerializeToNode(cfg, WriteOpts)!.AsObject();
                    node[key] = asText ? JsonValue.Create(rawValue) : value;
                    next = node.Deserialize<BeamConfigData>(ReadOpts);
                    if (next != null) break;
                }
                catch (JsonException) { next = null; }
            }
            if (next == null)
            {
                error = $"Value does not fit the type of '{key}'.";
                return SetValueResult.InvalidValue;
            }
            if (!WriteLocked(next))
            {
                error = $"Could not write {ConfigPath}.";
                return SetValueResult.NotSaved;
            }
            return SetValueResult.Saved;
        }
    }

    private static BeamConfigData ReadLocked()
    {
        string? text;
        try
        {
            text = ReadFileText();
        }
        catch (Exception ex)
        {
            SetState(ConfigFileState.Unreadable,
                $"Could not read {ConfigPath} ({ex.GetType().Name}: {ex.Message}). Settings are not being saved.");
            return Fallback();
        }

        BeamConfigData? data = null;
        string? error = null;
        bool parsed = text != null && !string.IsNullOrWhiteSpace(text) && TryParse(text, out data, out error);

        if (!parsed && text != null && !string.Equals(text, _lastBadText, StringComparison.Ordinal))
        {
            // Writers that are not atomic (older builds, editors) can be caught mid-write:
            // look once more before deciding the file is empty or broken.
            Thread.Sleep(120);
            try
            {
                text = ReadFileText();
            }
            catch (Exception ex)
            {
                SetState(ConfigFileState.Unreadable,
                    $"Could not read {ConfigPath} ({ex.GetType().Name}: {ex.Message}). Settings are not being saved.");
                return Fallback();
            }
            parsed = text != null && !string.IsNullOrWhiteSpace(text) && TryParse(text, out data, out error);
        }

        if (text == null || (!parsed && string.IsNullOrWhiteSpace(text)))
        {
            // No file, or an empty one: nothing to lose, defaults apply.
            _lastGoodJson = null;
            _lastBadText = text;
            SetState(ConfigFileState.Missing, null);
            return new BeamConfigData();
        }

        if (!parsed || data == null)
        {
            if (!string.Equals(text, _lastBadText, StringComparison.Ordinal))
            {
                _lastBadText = text;
                string? backup = BackupCorruptFile();
                SetState(ConfigFileState.Corrupt,
                    $"{ConfigPath} is not valid config JSON ({error}). Settings are not being saved and the agent API stays off "
                    + "until the file is fixed (or deleted to start over)."
                    + (backup != null ? $" A copy was kept as {Path.GetFileName(backup)}." : ""));
            }
            return Fallback();
        }

        bool dirty = false;
        if (data.BeamRincon.Contains('\r') || data.BeamRincon.Contains('\n'))
        {
            var m = System.Text.RegularExpressions.Regex.Match(data.BeamRincon, @"RINCON_[A-Za-z0-9]+");
            data.BeamRincon = m.Success ? m.Value : "";
            dirty = true;
        }
        if (data.BeamModel.Contains('\r') || data.BeamModel.Contains('\n'))
        {
            data.BeamModel = "Sonos Beam";
            dirty = true;
        }

        _lastBadText = null;
        _lastGoodJson = text;
        SetState(ConfigFileState.Ok, null);
        if (dirty)
        {
            using var fileLock = AcquireFileLock();
            WriteLocked(data);
        }
        return data;
    }

    /// <summary>Config to run on while the file is corrupt or unreadable.</summary>
    private static BeamConfigData Fallback()
    {
        if (_lastGoodJson != null)
        {
            try
            {
                var last = JsonSerializer.Deserialize<BeamConfigData>(_lastGoodJson, ReadOpts);
                if (last != null)
                {
                    Normalize(last);
                    return last;
                }
            }
            catch { }
        }
        // Nothing trustworthy to go on: do not fail open on the agent kill switch.
        return new BeamConfigData { AgentMcpEnabled = false };
    }

    private static bool TryParse(string text, out BeamConfigData? data, out string? error)
    {
        data = null;
        error = null;
        try
        {
            data = JsonSerializer.Deserialize<BeamConfigData>(text, ReadOpts);
            if (data == null)
            {
                error = "the top-level value must be a JSON object";
                return false;
            }
            Normalize(data);
            return true;
        }
        catch (JsonException ex)
        {
            data = null;
            // Location only (path, line, column): never echo file contents, which may hold tokens.
            error = $"{(string.IsNullOrEmpty(ex.Path) ? "$" : ex.Path)}, line {(ex.LineNumber ?? 0) + 1}, column {(ex.BytePositionInLine ?? 0) + 1}";
            return false;
        }
        catch (Exception ex)
        {
            data = null;
            error = ex.GetType().Name;
            return false;
        }
    }

    /// <summary>Explicit JSON nulls must not leave null strings or lists behind.</summary>
    private static void Normalize(BeamConfigData d)
    {
        var defaults = new BeamConfigData();
        d.BeamIp ??= defaults.BeamIp;
        d.BeamRincon ??= defaults.BeamRincon;
        d.BeamRoom ??= defaults.BeamRoom;
        d.BeamModel ??= defaults.BeamModel;
        d.LinkMode ??= defaults.LinkMode;
        d.LinkHostOutput ??= defaults.LinkHostOutput;
        d.LinkLocalName ??= defaults.LinkLocalName;
        d.LinkPeerName ??= defaults.LinkPeerName;
        d.LinkPeerIp ??= defaults.LinkPeerIp;
        d.LinkRestoreOutput ??= defaults.LinkRestoreOutput;
        d.PixelUsbSerial ??= defaults.PixelUsbSerial;
        d.PixelLanIp ??= defaults.PixelLanIp;
        d.PixelTailscaleIp ??= defaults.PixelTailscaleIp;
        d.PixelControlToken ??= defaults.PixelControlToken;
        d.AgentRemoteToken ??= defaults.AgentRemoteToken;
        d.LinkPeerIps = (d.LinkPeerIps ?? new List<string>()).Where(x => x != null).ToList();
        d.PixelAllowedIps = (d.PixelAllowedIps ?? new List<string>()).Where(x => x != null).ToList();
    }

    /// <summary>Returns the file text, or null when the file does not exist. Throws when it cannot be read.</summary>
    private static string? ReadFileText()
    {
        const int attempts = 4;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                // Share everything so a concurrent atomic replace by another writer is not blocked.
                using var fs = new FileStream(ConfigPath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(fs, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                return reader.ReadToEnd();
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= attempts) throw;
                Thread.Sleep(30);
            }
        }
    }

    /// <summary>
    /// Keeps a copy of the unparseable file next to it (named after its modification time, so the
    /// same bad file is copied once). The original stays in place for the user to fix.
    /// </summary>
    private static string? BackupCorruptFile()
    {
        try
        {
            string stamp = File.GetLastWriteTime(ConfigPath).ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
            string backup = ConfigPath + ".corrupt-" + stamp;
            if (File.Exists(backup)) return backup;
            if (Directory.GetFiles(ConfigDir, Path.GetFileName(ConfigPath) + ".corrupt-*").Length >= MaxCorruptBackups) return null;
            File.Copy(ConfigPath, backup, overwrite: false);
            return backup;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Temp file in the same directory, flushed, then renamed over config.json.</summary>
    private static bool WriteLocked(BeamConfigData data)
    {
        string? tmp = null;
        try
        {
            Normalize(data);
            Directory.CreateDirectory(ConfigDir);
            string json = JsonSerializer.Serialize(data, WriteOpts);
            byte[] bytes = new System.Text.UTF8Encoding(false).GetBytes(json + Environment.NewLine);
            tmp = Path.Combine(ConfigDir, $"{Path.GetFileName(ConfigPath)}.tmp-{Environment.ProcessId}-{Guid.NewGuid():N}");
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }

            const int attempts = 12;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(tmp, ConfigPath, overwrite: true);
                    break;
                }
                catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < attempts)
                {
                    // A reader without delete sharing has the file open for a moment.
                    Thread.Sleep(25);
                }
            }

            tmp = null;
            _lastGoodJson = json;
            _lastBadText = null;
            SetState(ConfigFileState.Ok, null);
            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"BeamConfig: could not write {ConfigPath}: {ex.Message}");
            return false;
        }
        finally
        {
            if (tmp != null)
            {
                try { File.Delete(tmp); } catch { }
            }
        }
    }

    private static void SetState(ConfigFileState state, string? problem)
    {
        _state = state;
        if (string.Equals(_problem, problem, StringComparison.Ordinal)) return;
        _problem = problem;
        if (problem != null) System.Diagnostics.Debug.WriteLine("BeamConfig: " + problem);
        try { ProblemChanged?.Invoke(problem); } catch { }
    }

    /// <summary>
    /// Advisory cross-process lock: byte 0 of config.json.lock, the same region the Python
    /// scripts lock with msvcrt.locking. Released when the handle closes, so a crashed writer
    /// cannot leave it stuck. If it cannot be taken in time the write still goes ahead (the
    /// rename stays atomic); only the read-modify-write window is then unprotected.
    /// </summary>
    private static IDisposable? AcquireFileLock()
    {
        if (_fileLockDepth > 0)
        {
            _fileLockDepth++;
            return new FileLockHandle(null);
        }

        FileStream? fs = null;
        try
        {
            Directory.CreateDirectory(ConfigDir);
            fs = new FileStream(ConfigPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.ReadWrite | FileShare.Delete);
            for (int attempt = 0; attempt < 80; attempt++)
            {
                try
                {
                    fs.Lock(0, 1);
                    _fileLockDepth = 1;
                    return new FileLockHandle(fs);
                }
                catch (IOException)
                {
                    Thread.Sleep(25);
                }
            }
        }
        catch { }
        try { fs?.Dispose(); } catch { }
        return null;
    }

    private sealed class FileLockHandle : IDisposable
    {
        private FileStream? _fs;
        private bool _disposed;

        public FileLockHandle(FileStream? fs) => _fs = fs;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            // Always called with BeamConfig.FileLock held (using blocks inside lock statements).
            _fileLockDepth--;
            if (_fs == null) return;
            try { _fs.Unlock(0, 1); } catch { }
            try { _fs.Dispose(); } catch { }
            _fs = null;
        }
    }

    /// <summary>Accepts 50, 50.0 and "50" for integer settings (other writers may emit any of them).</summary>
    private sealed class LenientInt32Converter : JsonConverter<int>
    {
        public override int Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Number)
            {
                if (reader.TryGetInt32(out int i)) return i;
                double d = reader.GetDouble();
                if (double.IsFinite(d) && d >= int.MinValue && d <= int.MaxValue) return (int)Math.Round(d);
                throw new JsonException("Number out of range for an integer setting.");
            }
            if (reader.TokenType == JsonTokenType.String)
            {
                string? s = reader.GetString();
                if (double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double d)
                    && double.IsFinite(d) && d >= int.MinValue && d <= int.MaxValue)
                    return (int)Math.Round(d);
            }
            throw new JsonException("Expected a number.");
        }

        public override void Write(Utf8JsonWriter writer, int value, JsonSerializerOptions options) => writer.WriteNumberValue(value);
    }

    /// <summary>
    /// True when the per-user HKCU Run entry exists. Registry read only (no process launch),
    /// so it is cheap enough for the view-model constructor.
    /// </summary>
    public static bool GetStartWithWindows()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: false);
            var val = key?.GetValue(RunValueName) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Adds or removes the HKCU Run entry. Autostart always runs at standard integrity: no
    /// scheduled task is registered, even when the app is currently running elevated.
    /// </summary>
    public static void SetStartWithWindows(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunRegistryPath, writable: true);
            if (enable)
            {
                var exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath)) return;
                key?.SetValue(RunValueName, $"\"{exePath}\" --tray");
            }
            else
            {
                key?.DeleteValue(RunValueName, throwOnMissingValue: false);
            }
        }
        catch
        {
            // Non-fatal
        }
    }
}
