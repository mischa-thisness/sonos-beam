using System.Diagnostics;
using System.IO;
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

    [JsonPropertyName("optical_keepalive")]
    public bool OpticalKeepAlive { get; set; } = true;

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
    public const string ScheduledTaskName = "BeamWin-Tray";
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

    public static bool IsScheduledTaskInstalled()
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe", $"/Query /TN \"{ScheduledTaskName}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return false;
            proc.WaitForExit(2000);
            return proc.ExitCode == 0;
        }
        catch { return false; }
    }

    private static bool RunHiddenPowerShell(string script)
    {
        try
        {
            var psi = new ProcessStartInfo("powershell.exe", $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"{script.Replace("\"", "\\\"")}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            if (p == null) return false;
            p.WaitForExit(5000);
            return p.ExitCode == 0;
        }
        catch { return false; }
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

    public static bool GetStartWithWindows()
    {
        if (IsScheduledTaskInstalled()) return true;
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

    public static void SetStartWithWindows(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: true);
            if (enable)
            {
                var exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath)) return;

                // Prefer elevated interactive Scheduled Task so global volume-key hook works inside elevated apps
                if (IsElevated())
                {
                    string ps = $@"
$action = New-ScheduledTaskAction -Execute '{exePath.Replace("'", "''")}' -Argument '--tray'
$trigger = New-ScheduledTaskTrigger -AtLogOn -User ""$env:COMPUTERNAME\$env:USERNAME""
$principal = New-ScheduledTaskPrincipal -UserId ""$env:COMPUTERNAME\$env:USERNAME"" -LogonType Interactive -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
Register-ScheduledTask -TaskName '{ScheduledTaskName}' -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null";
                    if (RunHiddenPowerShell(ps))
                    {
                        key?.DeleteValue(RunValueName, throwOnMissingValue: false);
                        return;
                    }
                }
                key?.SetValue(RunValueName, $"\"{exePath}\" --tray");
            }
            else
            {
                key?.DeleteValue(RunValueName, throwOnMissingValue: false);
                if (IsScheduledTaskInstalled())
                {
                    RunHiddenPowerShell($"Unregister-ScheduledTask -TaskName '{ScheduledTaskName}' -Confirm:$false -ErrorAction SilentlyContinue");
                }
            }
        }
        catch
        {
            // Non-fatal
        }
    }
}
