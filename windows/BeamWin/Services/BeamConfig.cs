using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace BeamWin.Services;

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

    [JsonPropertyName("agent_remote_token")]
    public string AgentRemoteToken { get; set; } = "";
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

    public static string ConfigDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "sonos-beam");

    public static string ConfigPath => Path.Combine(ConfigDir, "config.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static BeamConfigData Load()
    {
        lock (FileLock)
        {
            try
            {
                if (File.Exists(ConfigPath))
                {
                    var json = File.ReadAllText(ConfigPath);
                    var data = JsonSerializer.Deserialize<BeamConfigData>(json, JsonOpts);
                    if (data != null)
                    {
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
                        if (dirty) Save(data);
                        return data;
                    }
                }
            }
            catch
            {
                // Fall back to defaults on corrupt file
            }
            return new BeamConfigData();
        }
    }

    public static void Save(BeamConfigData data)
    {
        lock (FileLock)
        {
            try
            {
                Directory.CreateDirectory(ConfigDir);
                var json = JsonSerializer.Serialize(data, JsonOpts);
                File.WriteAllText(ConfigPath, json + Environment.NewLine);
            }
            catch
            {
                // Non-fatal
            }
        }
    }

    public static void Update(Action<BeamConfigData> mutate)
    {
        lock (FileLock)
        {
            var cfg = Load();
            mutate(cfg);
            Save(cfg);
        }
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
