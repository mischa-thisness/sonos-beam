using System.Runtime.InteropServices;
using System.Text.Json;

namespace BeamWin.Services;

/// <summary>
/// Fast headless CLI runner embedded in BeamWin.exe for Raycast Script Commands and shell automation.
/// Works directly over local UPnP/SOAP whether or not the tray instance is already running,
/// and signals any running tray instance to refresh immediately.
/// </summary>
public static class BeamCliRunner
{
    public const string RefreshEventName = @"Local\BeamWin_Refresh_v1";

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    private static readonly Dictionary<string, (string Name, int Bass, int Treble, int Height, bool Loudness, bool Night, bool Speech)> Presets =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["flat"]   = ("Flat",   0,  0, 0, false, false, false),
            ["music"]  = ("Music",  2,  2, 0, true,  false, false),
            ["cinema"] = ("Cinema", 3,  2, 4, true,  false, true),
            ["night"]  = ("Night", -2,  0, 0, false, true,  true),
            ["voice"]  = ("Voice", -2,  3, 0, false, false, true),
        };

    public static bool IsCliInvocation(string[] args)
    {
        if (args.Length == 0) return false;
        string first = args[0].ToLowerInvariant();
        return first is "--status" or "--mute" or "--vol" or "--volume" or "--ramp" or "--preset"
            or "--night" or "--speech" or "--loudness" or "--optical" or "--tv"
            or "--output" or "--chime" or "--tts" or "--push"
            or "--bass" or "--treble" or "--height" or "--dialog" or "--autoplay" or "--ungroup"
            or "--led" or "--buttons" or "--ir" or "--sleep" or "--rename" or "--discover" or "--set-ip"
            or "--pixel-audio" or "--pixel"
            or "--beamlink" or "--link"
            or "--mcp" or "--mcp-config" or "--config" or "--devices"
            or "--help" or "-h";
    }

    public static int Run(string[] args)
    {
        if (!Console.IsOutputRedirected)
        {
            AttachConsole(-1); // ATTACH_PARENT_PROCESS for interactive terminal runs
        }
        else
        {
            try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch { }
        }
        // A config.json that cannot be parsed is never overwritten; say so instead of failing silently.
        BeamConfig.ProblemChanged += problem =>
        {
            if (problem != null) Console.Error.WriteLine("BeamWin: " + problem);
        };
        try
        {
            // Run on ThreadPool so awaits never deadlock against WPF's DispatcherSynchronizationContext
            return Task.Run(() => RunAsync(args)).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"BeamWin CLI error: {ex.Message}");
            return 1;
        }
        finally
        {
            try { Console.Out.Flush(); Console.Error.Flush(); } catch { }
        }
    }

    /// <summary>
    /// --config: inspect and edit config.json without hand-editing it. Touches only the config
    /// file (no speaker, no network). Exit codes: 0 ok, 2 usage / unknown key / bad value,
    /// 3 the file is corrupt or unreadable (nothing was written).
    /// </summary>
    private static int RunConfigCli(List<string> args, bool asJson)
    {
        string sub = args.Count > 0 ? args[0].ToLowerInvariant() : "check";
        switch (sub)
        {
            case "path":
                Console.WriteLine(BeamConfig.ConfigPath);
                return 0;

            case "check":
            {
                BeamConfig.Load();
                var state = BeamConfig.State;
                string? problem = BeamConfig.Problem;
                bool usable = state is BeamConfig.ConfigFileState.Ok or BeamConfig.ConfigFileState.Missing;
                if (asJson)
                {
                    Console.WriteLine(JsonSerializer.Serialize(
                        new { ok = usable, path = BeamConfig.ConfigPath, state = state.ToString().ToLowerInvariant(), problem },
                        new JsonSerializerOptions { WriteIndented = true }));
                }
                else
                {
                    Console.WriteLine(state switch
                    {
                        BeamConfig.ConfigFileState.Ok => $"OK: {BeamConfig.ConfigPath}",
                        BeamConfig.ConfigFileState.Missing => $"No config yet (defaults apply): {BeamConfig.ConfigPath}",
                        _ => $"NOT USABLE ({state.ToString().ToLowerInvariant()}): {BeamConfig.ConfigPath}"
                    });
                }
                return usable ? 0 : 3;
            }

            case "get":
            {
                if (args.Count < 2)
                {
                    Console.Error.WriteLine("Usage: --config get <key>");
                    return 2;
                }
                if (!BeamConfig.KnownKeys.Contains(args[1]))
                {
                    Console.Error.WriteLine($"Unknown config key '{args[1]}'. Known keys: {string.Join(", ", BeamConfig.KnownKeys)}");
                    return 2;
                }
                var value = BeamConfig.GetValue(args[1]);
                Console.WriteLine(value?.ToJsonString() ?? "null");
                return BeamConfig.State is BeamConfig.ConfigFileState.Ok or BeamConfig.ConfigFileState.Missing ? 0 : 3;
            }

            case "set":
            {
                if (args.Count < 3)
                {
                    Console.Error.WriteLine("Usage: --config set <key> <value>   (value is JSON, or plain text for strings)");
                    return 2;
                }
                var result = BeamConfig.SetValue(args[1], args[2], out string? error);
                switch (result)
                {
                    case BeamConfig.SetValueResult.Saved:
                        Console.WriteLine($"Saved {args[1]} to {BeamConfig.ConfigPath} (restart BeamWin to apply)");
                        return 0;
                    case BeamConfig.SetValueResult.NotSaved:
                        Console.Error.WriteLine($"Not saved: {error}");
                        return 3;
                    default:
                        Console.Error.WriteLine(error + (result == BeamConfig.SetValueResult.UnknownKey
                            ? $" Known keys: {string.Join(", ", BeamConfig.KnownKeys)}" : ""));
                        return 2;
                }
            }

            default:
                Console.Error.WriteLine("Usage: --config [check|path|get <key>|set <key> <value>] [--json]");
                return 2;
        }
    }

    /// <summary>
    /// --devices: the output devices with their roles (S/PDIF adapter, speakers, headphones), how
    /// each was decided (pinned by ID or matched by name) and the endpoint IDs to pin with
    /// --config set device_role_spdif "&lt;id&gt;". Read-only.
    /// --devices classify: reads {"config": {...}, "devices": [{"id": "...", "name": "..."}]} on stdin
    /// and prints each device's role, without touching audio hardware (tests/test_device_roles.py).
    /// </summary>
    private static int RunDevicesCli(List<string> args, bool asJson)
    {
        string sub = args.Count > 0 ? args[0].ToLowerInvariant() : "list";
        var printOpts = new JsonSerializerOptions { WriteIndented = true };
        if (sub == "classify")
        {
            try
            {
                using var doc = JsonDocument.Parse(Console.In.ReadToEnd());
                var root = doc.RootElement;
                var cfg = root.TryGetProperty("config", out var cfgEl) && cfgEl.ValueKind == JsonValueKind.Object
                    ? JsonSerializer.Deserialize<BeamConfigData>(cfgEl.GetRawText()) ?? new BeamConfigData()
                    : new BeamConfigData();
                var policy = DeviceRolePolicy.FromConfig(cfg);
                var result = new List<object>();
                if (root.TryGetProperty("devices", out var devs) && devs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var d in devs.EnumerateArray())
                    {
                        string id = d.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                        string name = d.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                        result.Add(new { id, role = policy.Classify(name, id) });
                    }
                }
                Console.WriteLine(JsonSerializer.Serialize(result, printOpts));
                return 0;
            }
            catch (JsonException ex)
            {
                Console.Error.WriteLine($"--devices classify: invalid JSON on stdin ({ex.Message})");
                return 2;
            }
        }
        if (sub != "list")
        {
            Console.Error.WriteLine("Usage: --devices [list|classify] [--json]");
            return 2;
        }

        var roles = DeviceRoles.Policy;
        var audio = WindowsAudioHelper.Inspect(false);
        var rows = audio.RenderDevices.Select(d => new
        {
            id = d.Id,
            name = d.Name,
            role = d.IsSpdif ? DeviceRolePolicy.Spdif : d.IsHeadphones ? DeviceRolePolicy.Headphones
                : d.IsSpeakers ? DeviceRolePolicy.Speakers : d.IsVirtual ? DeviceRolePolicy.Virtual : DeviceRolePolicy.Other,
            pinned = roles.PinnedRole(d.Id) != null,
            is_default = d.IsDefault
        }).ToList();
        if (asJson)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                devices = rows,
                spdif = new { id = audio.SpdifDeviceId, name = audio.SpdifDeviceName, pinned = roles.PinnedSpdif.Length > 0 },
                speakers = new { id = audio.SpeakersDeviceId, name = audio.SpeakersDeviceName, pinned = roles.PinnedSpeakers.Length > 0 },
                headphones = new { id = audio.HeadphonesDeviceId, name = audio.HeadphonesDeviceName, pinned = roles.PinnedHeadphones.Count > 0 }
            }, printOpts));
            return 0;
        }
        foreach (var r in rows)
        {
            Console.WriteLine($"{(r.is_default ? "*" : " ")} {r.role,-10} {(r.pinned ? "pinned " : "by name")}  {r.name}");
            Console.WriteLine($"      {r.id}");
        }

        Console.WriteLine();
        Console.WriteLine($"Beam (S/PDIF): {(audio.SpdifConnected ? audio.SpdifDeviceName : "none")}{(roles.PinnedSpdif.Length > 0 ? " [pinned]" : "")}");
        Console.WriteLine($"Speakers:      {(string.IsNullOrEmpty(audio.SpeakersDeviceName) ? "none" : audio.SpeakersDeviceName)}{(roles.PinnedSpeakers.Length > 0 ? " [pinned]" : "")}");
        Console.WriteLine($"Headphones:    {(audio.HasHeadphones ? audio.HeadphonesDeviceName : "none")}");
        Console.WriteLine("Pin a role: BeamWin.exe --config set device_role_spdif \"<id>\" (or device_role_speakers, device_role_headphones [\"<id>\"]).");
        return 0;
    }

    private static async Task<int> RunAsync(string[] args)
    {
        bool asJson = args.Any(a => a.Equals("--json", StringComparison.OrdinalIgnoreCase));
        var filtered = args.Where(a => !a.Equals("--json", StringComparison.OrdinalIgnoreCase)).ToList();
        string cmd = filtered[0].ToLowerInvariant();
        string? arg1 = filtered.Count > 1 ? filtered[1] : null;

        if (cmd is "--help" or "-h")
        {
            Console.WriteLine(
                "BeamWin CLI: --status [--json] | --discover [--json] | --set-ip <ip> | --rename <name> | " +
                "--vol [N|+N|-N] | --ramp <N> | --mute [on|off|toggle] | " +
                "--preset <flat|music|cinema|night|voice> | --bass <-10..10> | --treble <-10..10> | --height <-10..10> | " +
                "--dialog <0..5> | --night [on|off|toggle] | --speech [on|off|toggle] | --loudness [on|off|toggle] | " +
                "--led <on|off> | --buttons <lock|unlock> | --ir <on|off> | --autoplay <on|off> | --ungroup | --sleep <off|HH:MM:SS> | " +
                "--optical | --output <beam|speakers|headphones|<name>> | --chime | --tts <text> | --push <file> | " +
                "--beamlink [status|mode <auto|host|client|off>|swap|output <follow|spdif>] [--json] | " +
                "--pixel-audio [status|on|off|start|beam|stop|toggle|gain <0..150>|mute [on|off|toggle]|buffer <35|50|80>|dup [on|off|toggle]] [--json] | " +
                "--mcp (stdio MCP server) | --mcp-config [http|claude|stdio|vscode|python] | " +
                "--config [check|path|get <key>|set <key> <value>] [--json] | " +
                "--devices [list|classify] [--json]");
            return 0;
        }

        if (cmd == "--devices")
        {
            return RunDevicesCli(filtered.Skip(1).ToList(), asJson);
        }

        if (cmd == "--config")
        {
            return RunConfigCli(filtered.Skip(1).ToList(), asJson);
        }

        if (cmd == "--mcp")
        {
            return await BeamAgentServer.RunStdioMcpAsync();
        }

        if (cmd == "--mcp-config")
        {
            Console.WriteLine(BeamAgentServer.FormatMcpClientConfig(arg1 ?? "http"));
            return 0;
        }

        if (cmd is "--pixel-audio" or "--pixel")
        {
            return await RunPixelAudioCliAsync(filtered.Skip(1).ToList(), asJson);
        }

        if (cmd is "--beamlink" or "--link")
        {
            return await RunBeamLinkCliAsync(filtered.Skip(1).ToList(), asJson);
        }

        if (cmd == "--discover")
        {
            var cfgDisc = BeamConfig.Load();
            var speakers = await SonosDiscovery.DiscoverAsync(cfgDisc.BeamIp);
            if (speakers.Count > 0)
            {
                var b = speakers[0];
                BeamConfig.Update(c =>
                {
                    c.BeamIp = b.Ip;
                    c.BeamRincon = b.Rincon;
                    c.BeamRoom = b.Room;
                    c.BeamModel = b.Model;
                });
            }
            if (asJson)
            {
                Console.WriteLine(JsonSerializer.Serialize(new { speakers }, new JsonSerializerOptions { WriteIndented = true }));
            }
            else if (speakers.Count == 0)
            {
                Console.WriteLine("No Sonos speakers found on LAN.");
            }
            else
            {
                Console.WriteLine($"Found {speakers.Count} Sonos speaker(s):");
                foreach (var s in speakers)
                    Console.WriteLine($"  * {s.Room} ({s.Model}) - {s.Ip} [{s.Rincon}]");
            }
            return speakers.Count > 0 ? 0 : 1;
        }

        if (cmd == "--set-ip")
        {
            if (string.IsNullOrWhiteSpace(arg1))
            {
                Console.Error.WriteLine("Usage: --set-ip <beam_ip>");
                return 2;
            }
            var ipProblem = SonosDiscovery.SpeakerIpProblem(arg1.Trim());
            if (ipProblem != null)
            {
                Console.Error.WriteLine(ipProblem.Replace("set_ip", "--set-ip"));
                return 2;
            }
            var info = await SonosDiscovery.FetchDeviceInfoAsync(arg1.Trim(), 2000);
            if (info == null)
            {
                Console.Error.WriteLine($"No Sonos speaker reachable at http://{arg1.Trim()}:1400");
                return 1;
            }
            BeamConfig.Update(c =>
            {
                c.BeamIp = info.Ip;
                c.BeamRincon = info.Rincon;
                c.BeamRoom = info.Room;
                c.BeamModel = info.Model;
            });
            Console.WriteLine($"Pinned {info.Room} ({info.Model}) at {info.Ip}");
            try { using var ev = EventWaitHandle.OpenExisting(RefreshEventName); ev.Set(); } catch { }
            return 0;
        }

        var cfg = BeamConfig.Load();
        string ip = cfg.BeamIp?.Trim() ?? "";
        string rincon = cfg.BeamRincon?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(ip))
        {
            var found = await SonosDiscovery.DiscoverAsync().ConfigureAwait(false);
            if (found.Count > 0)
            {
                var beam = found[0];
                ip = beam.Ip;
                rincon = beam.Rincon;
                BeamConfig.Update(c =>
                {
                    c.BeamIp = beam.Ip;
                    c.BeamRincon = beam.Rincon;
                    c.BeamRoom = beam.Room;
                    c.BeamModel = beam.Model;
                });
            }
            else if (cmd is not ("--output" or "--beamlink" or "--pixel-audio"))
            {
                Console.Error.WriteLine("No Sonos speaker configured or discovered. Run 'BeamWin.exe --discover' or '--set-ip <ip>'.");
                return 1;
            }
        }
        var client = new SonosUpnpClient(ip, rincon);

        bool mutated = false;

        switch (cmd)
        {
            case "--status":
            {
                var snap = await client.PollSnapshotAsync();
                var pc = WindowsAudioHelper.Inspect(false);
                if (asJson)
                {
                    Console.WriteLine(JsonSerializer.Serialize(new
                    {
                        online = snap.Online,
                        ip = client.Ip,
                        rincon = client.Rincon,
                        room = snap.RoomName,
                        firmware = snap.Firmware,
                        volume = snap.Volume,
                        muted = snap.Muted,
                        audio_in = snap.AudioInLabel,
                        transport = snap.TransportState,
                        bass = snap.Bass,
                        treble = snap.Treble,
                        height = snap.HeightLevel,
                        dialog_sync = snap.DialogSync,
                        loudness = snap.Loudness,
                        night = snap.NightMode,
                        speech = snap.SpeechEnhancement,
                        led = snap.LedOn,
                        buttons_locked = snap.ButtonsLocked,
                        tv_autoplay = snap.TvAutoplay,
                        sleep_timer = snap.SleepTimer,
                        pc_output = pc.DefaultOutputName
                    }, new JsonSerializerOptions { WriteIndented = true }));
                }
                else if (!snap.Online)
                {
                    Console.WriteLine($"Beam Offline ({client.Ip}) | PC: {pc.DefaultOutputName}");
                }
                else
                {
                    var modes = new List<string>();
                    if (snap.Loudness) modes.Add("Loudness");
                    if (snap.NightMode) modes.Add("Night");
                    if (snap.SpeechEnhancement) modes.Add("Speech");
                    string modeStr = modes.Count > 0 ? $" | {string.Join("+", modes)}" : "";
                    string volStr = snap.Muted ? "Muted" : $"{snap.Volume}%";
                    Console.WriteLine($"{snap.RoomName} | {volStr} | {snap.AudioInLabel}{modeStr} | Bass {snap.Bass:+0;-0;0} Treble {snap.Treble:+0;-0;0} Height {snap.HeightLevel:+0;-0;0} | {client.Ip}");
                }
                return snap.Online ? 0 : 2;
            }

            case "--mute":
            {
                string mode = (arg1 ?? "toggle").ToLowerInvariant();
                bool target;
                if (mode is "on" or "1" or "true") target = true;
                else if (mode is "off" or "0" or "false") target = false;
                else
                {
                    var cur = await client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "GetMute",
                        "<InstanceID>0</InstanceID><Channel>Master</Channel>");
                    target = SonosUpnpClient.XmlTag("CurrentMute", cur) != "1";
                }
                await client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetMute",
                    $"<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredMute>{(target ? 1 : 0)}</DesiredMute>");
                Console.WriteLine(target ? "Beam muted" : "Beam unmuted");
                mutated = true;
                break;
            }

            case "--vol":
            case "--volume":
            {
                var curXml = await client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "GetVolume",
                    "<InstanceID>0</InstanceID><Channel>Master</Channel>");
                int curVol = int.TryParse(SonosUpnpClient.XmlTag("CurrentVolume", curXml), out var cv) ? cv : 0;
                if (string.IsNullOrWhiteSpace(arg1))
                {
                    Console.WriteLine($"{curVol}%");
                    return 0;
                }

                int target;
                if ((arg1.StartsWith('+') || arg1.StartsWith('-')) && int.TryParse(arg1, out var delta))
                {
                    target = Math.Clamp(curVol + delta, 0, 100);
                }
                else if (int.TryParse(arg1.TrimEnd('%'), out var abs))
                {
                    target = Math.Clamp(abs, 0, 100);
                }
                else
                {
                    Console.Error.WriteLine($"Invalid volume value: {arg1}");
                    return 2;
                }

                // Level first, unmute second, so a muted speaker never plays at its old volume.
                await client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetVolume",
                    $"<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredVolume>{target}</DesiredVolume>");
                if (target > curVol)
                {
                    await client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetMute",
                        "<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredMute>0</DesiredMute>");
                }
                Console.WriteLine($"Beam volume: {target}%");
                mutated = true;
                break;
            }

            case "--ramp":
            {
                if (!int.TryParse(arg1?.TrimEnd('%'), out var target))
                {
                    Console.Error.WriteLine("Usage: --ramp <0..100>");
                    return 2;
                }
                target = Math.Clamp(target, 0, 100);
                // The ramp starts from zero, so unmuting after it (not before) is quiet.
                await client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "RampToVolume",
                    $"<InstanceID>0</InstanceID><Channel>Master</Channel><RampType>AUTOPLAY_RAMP_TYPE</RampType><DesiredVolume>{target}</DesiredVolume><ResetVolumeAfter>0</ResetVolumeAfter><ProgramURI></ProgramURI>");
                await client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetMute",
                    "<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredMute>0</DesiredMute>");
                Console.WriteLine($"Beam ramping to {target}%");
                mutated = true;
                break;
            }

            case "--preset":
            {
                if (string.IsNullOrWhiteSpace(arg1) || !Presets.TryGetValue(arg1.Trim(), out var p))
                {
                    Console.Error.WriteLine("Usage: --preset <flat|music|cinema|night|voice>");
                    return 2;
                }
                await Task.WhenAll(
                    client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetBass", $"<InstanceID>0</InstanceID><DesiredBass>{p.Bass}</DesiredBass>"),
                    client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetTreble", $"<InstanceID>0</InstanceID><DesiredTreble>{p.Treble}</DesiredTreble>"),
                    client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetLoudness", $"<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredLoudness>{(p.Loudness ? 1 : 0)}</DesiredLoudness>"),
                    client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetEQ", $"<InstanceID>0</InstanceID><EQType>HeightChannelLevel</EQType><DesiredValue>{p.Height}</DesiredValue>"),
                    client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetEQ", $"<InstanceID>0</InstanceID><EQType>NightMode</EQType><DesiredValue>{(p.Night ? 1 : 0)}</DesiredValue>"),
                    client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetEQ", $"<InstanceID>0</InstanceID><EQType>DialogLevel</EQType><DesiredValue>{(p.Speech ? 1 : 0)}</DesiredValue>")
                );
                Console.WriteLine($"Beam EQ preset: {p.Name} (Bass {p.Bass:+0;-0;0}, Treble {p.Treble:+0;-0;0}, Height {p.Height:+0;-0;0})");
                mutated = true;
                break;
            }

            case "--night":
            case "--speech":
            case "--loudness":
            {
                bool isLoudness = cmd == "--loudness";
                string eqType = cmd == "--night" ? "NightMode" : "DialogLevel";
                string label = cmd == "--night" ? "Night Sound" : (cmd == "--speech" ? "Speech Enhancement" : "Loudness");
                string mode = (arg1 ?? "toggle").ToLowerInvariant();
                bool target;
                if (mode is "on" or "1" or "true") target = true;
                else if (mode is "off" or "0" or "false") target = false;
                else if (isLoudness)
                {
                    var xml = await client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "GetLoudness",
                        "<InstanceID>0</InstanceID><Channel>Master</Channel>");
                    target = SonosUpnpClient.XmlTag("CurrentLoudness", xml) != "1";
                }
                else
                {
                    var xml = await client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "GetEQ",
                        $"<InstanceID>0</InstanceID><EQType>{eqType}</EQType>");
                    target = SonosUpnpClient.XmlTag("CurrentValue", xml) != "1";
                }

                if (isLoudness)
                {
                    await client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetLoudness",
                        $"<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredLoudness>{(target ? 1 : 0)}</DesiredLoudness>");
                }
                else
                {
                    await client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetEQ",
                        $"<InstanceID>0</InstanceID><EQType>{eqType}</EQType><DesiredValue>{(target ? 1 : 0)}</DesiredValue>");
                }
                Console.WriteLine($"{label}: {(target ? "On" : "Off")}");
                mutated = true;
                break;
            }

            case "--optical":
            case "--tv":
            {
                var uri = SonosUpnpClient.OpticalUri(client.Rincon);
                await client.SoapAsync("/MediaRenderer/AVTransport/Control", "AVTransport", "SetAVTransportURI",
                    $"<InstanceID>0</InstanceID><CurrentURI>{uri}</CurrentURI><CurrentURIMetaData></CurrentURIMetaData>");
                await client.SoapAsync("/MediaRenderer/AVTransport/Control", "AVTransport", "Play",
                    "<InstanceID>0</InstanceID><Speed>1</Speed>");
                Console.WriteLine("Beam switched to Optical TV");
                mutated = true;
                break;
            }

            case "--output":
            {
                string mode = string.Join(" ", filtered.Skip(1)).Trim();
                string lower = mode.ToLowerInvariant();
                var audio = WindowsAudioHelper.Inspect(false);
                string? targetId = lower switch
                {
                    "beam" or "tv" or "spdif" => audio.SpdifDeviceId,
                    "pc" or "speakers" => audio.SpeakersDeviceId,
                    "phones" or "headphones" => audio.HeadphonesDeviceId,
                    _ => audio.RenderDevices
                        .FirstOrDefault(d => d.Name.Contains(mode, StringComparison.OrdinalIgnoreCase))?.Id
                };
                if (string.IsNullOrEmpty(targetId))
                {
                    Console.Error.WriteLine($"Audio output '{mode}' not connected/found.");
                    return 2;
                }
                bool isPhones = lower is "phones" or "headphones";
                WindowsAudioHelper.SetDefaultOutputDevice(targetId, unmuteIfSafe: isPhones, pinNonBtMicIfBt: true);
                if (lower is "beam" or "tv" or "spdif")
                {
                    var uri = SonosUpnpClient.OpticalUri(client.Rincon);
                    await client.SoapAsync("/MediaRenderer/AVTransport/Control", "AVTransport", "SetAVTransportURI",
                        $"<InstanceID>0</InstanceID><CurrentURI>{uri}</CurrentURI><CurrentURIMetaData></CurrentURIMetaData>");
                    await client.SoapAsync("/MediaRenderer/AVTransport/Control", "AVTransport", "Play",
                        "<InstanceID>0</InstanceID><Speed>1</Speed>");
                }
                string chosenName = audio.RenderDevices.FirstOrDefault(d => d.Id == targetId)?.Name ?? mode;
                Console.WriteLine($"Windows output switched to {chosenName}");
                mutated = true;
                break;
            }

            case "--chime":
            case "--tts":
            {
                string text = cmd == "--tts" ? string.Join(" ", filtered.Skip(1)).Trim() : "";
                if (cmd == "--tts" && string.IsNullOrEmpty(text))
                {
                    Console.Error.WriteLine("Usage: --tts <message text>");
                    return 2;
                }

                byte[] wav = cmd == "--chime"
                    ? LocalLosslessStreamServer.SynthesizeChimeWav()
                    : LocalLosslessStreamServer.SynthesizeTtsWav(text);
                string title = cmd == "--chime" ? "Chime" : "Announcement";

                using var srv = new LocalLosslessStreamServer(0);
                srv.Start();
                string streamUrl = srv.RegisterData(wav, client.Ip, "wav", "audio/wav");
                string escapedUri = SonosUpnpClient.XmlEscape(streamUrl);
                string didl = SonosUpnpClient.XmlEscape(
                    $"<DIDL-Lite xmlns:dc=\"http://purl.org/dc/elements/1.1/\" xmlns:upnp=\"urn:schemas-upnp-org:metadata-1-0/upnp/\" xmlns=\"urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/\">" +
                    $"<item id=\"1\" parentID=\"0\" restricted=\"1\"><dc:title>{title}</dc:title><upnp:class>object.item.audioItem.musicTrack</upnp:class></item></DIDL-Lite>");

                await client.SoapAsync("/MediaRenderer/AVTransport/Control", "AVTransport", "SetAVTransportURI",
                    $"<InstanceID>0</InstanceID><CurrentURI>{escapedUri}</CurrentURI><CurrentURIMetaData>{didl}</CurrentURIMetaData>");
                await client.SoapAsync("/MediaRenderer/AVTransport/Control", "AVTransport", "Play",
                    "<InstanceID>0</InstanceID><Speed>1</Speed>");

                // Keep ephemeral HTTP server alive until playback completes (max 25s)
                bool sawPlaying = false;
                var deadline = DateTime.UtcNow.AddSeconds(25);
                while (DateTime.UtcNow < deadline)
                {
                    await Task.Delay(500);
                    try
                    {
                        var ti = await client.SoapAsync("/MediaRenderer/AVTransport/Control", "AVTransport", "GetTransportInfo", "<InstanceID>0</InstanceID>", 1500);
                        var st = SonosUpnpClient.XmlTag("CurrentTransportState", ti) ?? "";
                        if (st is "PLAYING" or "TRANSITIONING") sawPlaying = true;
                        else if (sawPlaying && st == "STOPPED") break;
                    }
                    catch { break; }
                }

                if (cfg.AutoReturnOptical)
                {
                    var tvUri = SonosUpnpClient.OpticalUri(client.Rincon);
                    await client.SoapAsync("/MediaRenderer/AVTransport/Control", "AVTransport", "SetAVTransportURI",
                        $"<InstanceID>0</InstanceID><CurrentURI>{tvUri}</CurrentURI><CurrentURIMetaData></CurrentURIMetaData>");
                    await client.SoapAsync("/MediaRenderer/AVTransport/Control", "AVTransport", "Play",
                        "<InstanceID>0</InstanceID><Speed>1</Speed>");
                }

                Console.WriteLine(cmd == "--chime" ? "Played harmonic chime on Beam" : $"Spoke on Beam: \"{text}\"");
                mutated = true;
                break;
            }

            case "--push":
            {
                string filePath = string.Join(" ", filtered.Skip(1)).Trim().Trim('"');
                if (string.IsNullOrEmpty(filePath) || !System.IO.File.Exists(filePath))
                {
                    Console.Error.WriteLine("Usage: --push <path-to-audio-file>");
                    return 2;
                }
                string title = System.IO.Path.GetFileNameWithoutExtension(filePath);
                using var srv = new LocalLosslessStreamServer(0);
                srv.Start();
                string? streamUrl = srv.RegisterFile(filePath, client.Ip);
                if (streamUrl == null)
                {
                    Console.Error.WriteLine("Unsupported file type. --push accepts FLAC, WAV, AIFF, M4A/ALAC/AAC, MP3 and OGG files.");
                    return 2;
                }
                string escapedUri = SonosUpnpClient.XmlEscape(streamUrl);
                string safeTitle = SonosUpnpClient.XmlEscape(title);
                string didl = SonosUpnpClient.XmlEscape(
                    $"<DIDL-Lite xmlns:dc=\"http://purl.org/dc/elements/1.1/\" xmlns:upnp=\"urn:schemas-upnp-org:metadata-1-0/upnp/\" xmlns=\"urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/\">" +
                    $"<item id=\"1\" parentID=\"0\" restricted=\"1\"><dc:title>{safeTitle}</dc:title><upnp:class>object.item.audioItem.musicTrack</upnp:class></item></DIDL-Lite>");

                await client.SoapAsync("/MediaRenderer/AVTransport/Control", "AVTransport", "SetAVTransportURI",
                    $"<InstanceID>0</InstanceID><CurrentURI>{escapedUri}</CurrentURI><CurrentURIMetaData>{didl}</CurrentURIMetaData>");
                await client.SoapAsync("/MediaRenderer/AVTransport/Control", "AVTransport", "Play",
                    "<InstanceID>0</InstanceID><Speed>1</Speed>");
                Console.WriteLine($"Streaming \"{title}\" to Beam (Ctrl+C to stop)...");

                bool sawPlaying = false;
                while (true)
                {
                    await Task.Delay(750);
                    try
                    {
                        var ti = await client.SoapAsync("/MediaRenderer/AVTransport/Control", "AVTransport", "GetTransportInfo", "<InstanceID>0</InstanceID>", 1500);
                        var mi = await client.SoapAsync("/MediaRenderer/AVTransport/Control", "AVTransport", "GetMediaInfo", "<InstanceID>0</InstanceID>", 1500);
                        var st = SonosUpnpClient.XmlTag("CurrentTransportState", ti) ?? "";
                        var cur = SonosUpnpClient.XmlTag("CurrentURI", mi) ?? "";
                        if (!string.Equals(cur, streamUrl, StringComparison.Ordinal)) break;
                        if (st is "PLAYING" or "TRANSITIONING") sawPlaying = true;
                        else if (sawPlaying && st == "STOPPED") break;
                    }
                    catch { break; }
                }
                if (cfg.AutoReturnOptical)
                {
                    var tvUri = SonosUpnpClient.OpticalUri(client.Rincon);
                    await client.SoapAsync("/MediaRenderer/AVTransport/Control", "AVTransport", "SetAVTransportURI",
                        $"<InstanceID>0</InstanceID><CurrentURI>{tvUri}</CurrentURI><CurrentURIMetaData></CurrentURIMetaData>");
                    await client.SoapAsync("/MediaRenderer/AVTransport/Control", "AVTransport", "Play",
                        "<InstanceID>0</InstanceID><Speed>1</Speed>");
                }
                mutated = true;
                break;
            }

            case "--bass":
            case "--treble":
            case "--height":
            {
                if (!int.TryParse(arg1, out int rawVal))
                {
                    Console.Error.WriteLine($"Usage: {cmd} <-10..10>");
                    return 2;
                }
                int v = Math.Clamp(rawVal, -10, 10);
                if (cmd == "--bass")
                    await client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetBass", $"<InstanceID>0</InstanceID><DesiredBass>{v}</DesiredBass>");
                else if (cmd == "--treble")
                    await client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetTreble", $"<InstanceID>0</InstanceID><DesiredTreble>{v}</DesiredTreble>");
                else
                    await client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetEQ", $"<InstanceID>0</InstanceID><EQType>HeightChannelLevel</EQType><DesiredValue>{v}</DesiredValue>");
                Console.WriteLine($"Beam {cmd.TrimStart('-')}: {v:+0;-0;0}");
                mutated = true;
                break;
            }

            case "--dialog":
            {
                if (!int.TryParse(arg1, out int lvl) || lvl < 0 || lvl > 5)
                {
                    Console.Error.WriteLine("Usage: --dialog <0..5>");
                    return 2;
                }
                await client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetEQ",
                    $"<InstanceID>0</InstanceID><EQType>AudioDelay</EQType><DesiredValue>{lvl}</DesiredValue>");
                Console.WriteLine($"Beam TV Dialog Sync: {lvl}");
                mutated = true;
                break;
            }

            case "--autoplay":
            {
                string mode = (arg1 ?? "").ToLowerInvariant();
                if (mode is not ("on" or "off"))
                {
                    Console.Error.WriteLine("Usage: --autoplay <on|off>");
                    return 2;
                }
                string uuid = mode == "on" ? client.Rincon : "";
                await client.SoapAsync("/DeviceProperties/Control", "DeviceProperties", "SetAutoplayRoomUUID",
                    $"<RoomUUID>{SonosUpnpClient.XmlEscape(uuid)}</RoomUUID><Source>TV</Source>");
                Console.WriteLine($"Beam TV Autoplay: {mode.ToUpperInvariant()}");
                mutated = true;
                break;
            }

            case "--ungroup":
            {
                await client.SoapAsync("/MediaRenderer/AVTransport/Control", "AVTransport", "BecomeCoordinatorOfStandaloneGroup", "<InstanceID>0</InstanceID>");
                Console.WriteLine("Beam ungrouped (standalone low-latency mode)");
                mutated = true;
                break;
            }

            case "--led":
            {
                string mode = (arg1 ?? "").ToLowerInvariant();
                if (mode is not ("on" or "off"))
                {
                    Console.Error.WriteLine("Usage: --led <on|off>");
                    return 2;
                }
                string val = mode == "on" ? "On" : "Off";
                await client.SoapAsync("/DeviceProperties/Control", "DeviceProperties", "SetLEDState", $"<DesiredLEDState>{val}</DesiredLEDState>");
                Console.WriteLine($"Beam Status LED: {val}");
                mutated = true;
                break;
            }

            case "--buttons":
            {
                string mode = (arg1 ?? "").ToLowerInvariant();
                if (mode is not ("lock" or "unlock"))
                {
                    Console.Error.WriteLine("Usage: --buttons <lock|unlock>");
                    return 2;
                }
                string val = mode == "lock" ? "On" : "Off";
                await client.SoapAsync("/DeviceProperties/Control", "DeviceProperties", "SetButtonLockState", $"<DesiredButtonLockState>{val}</DesiredButtonLockState>");
                Console.WriteLine($"Beam Touch Buttons: {(mode == "lock" ? "LOCKED" : "UNLOCKED")}");
                mutated = true;
                break;
            }

            case "--ir":
            {
                string mode = (arg1 ?? "").ToLowerInvariant();
                if (mode is not ("on" or "off"))
                {
                    Console.Error.WriteLine("Usage: --ir <on|off>");
                    return 2;
                }
                string val = mode == "on" ? "On" : "Off";
                await client.SoapAsync("/HTControl/Control", "HTControl", "SetIRRepeaterState", $"<DesiredIRRepeaterState>{val}</DesiredIRRepeaterState>");
                await client.SoapAsync("/HTControl/Control", "HTControl", "SetLEDFeedbackState", $"<LEDFeedbackState>{val}</LEDFeedbackState>");
                Console.WriteLine($"Beam IR Repeater & LED Feedback: {val}");
                mutated = true;
                break;
            }

            case "--sleep":
            {
                if (string.IsNullOrWhiteSpace(arg1))
                {
                    Console.Error.WriteLine("Usage: --sleep <off|HH:MM:SS>");
                    return 2;
                }
                string dur = arg1.Equals("off", StringComparison.OrdinalIgnoreCase) ? "" : arg1.Trim();
                if (dur.Length > 0 && !SonosUpnpClient.IsSleepDuration(dur))
                {
                    Console.Error.WriteLine("Usage: --sleep <off|HH:MM:SS>");
                    return 2;
                }
                await client.SoapAsync("/MediaRenderer/AVTransport/Control", "AVTransport", "ConfigureSleepTimer",
                    $"<InstanceID>0</InstanceID><NewSleepTimerDuration>{SonosUpnpClient.XmlEscape(dur)}</NewSleepTimerDuration>");
                Console.WriteLine($"Beam Sleep Timer: {(string.IsNullOrEmpty(dur) ? "OFF" : dur)}");
                mutated = true;
                break;
            }

            case "--rename":
            {
                string newName = string.Join(" ", filtered.Skip(1)).Trim();
                if (string.IsNullOrEmpty(newName))
                {
                    Console.Error.WriteLine("Usage: --rename <new_name>");
                    return 2;
                }
                string escaped = SonosUpnpClient.XmlEscape(newName);
                await client.SoapAsync("/DeviceProperties/Control", "DeviceProperties", "SetZoneAttributes",
                    $"<DesiredZoneName>{escaped}</DesiredZoneName><DesiredIcon>x-rincon-roomicon:living</DesiredIcon><DesiredConfiguration>1</DesiredConfiguration>");
                BeamConfig.Update(c => c.BeamRoom = newName);
                Console.WriteLine($"Renamed Sonos Beam -> {newName}");
                mutated = true;
                break;
            }
        }

        if (mutated)
        {
            try
            {
                using var ev = EventWaitHandle.OpenExisting(RefreshEventName);
                ev.Set();
            }
            catch { }
        }

        return 0;
    }

    /// <summary>
    /// Adds the local secret to <paramref name="http"/> only after the loopback server proves it holds it.
    /// Returns false (after printing why) when the proof fails; connection failures throw to the caller's
    /// "tray not running" path.
    /// </summary>
    private static async Task<bool> VerifyAndAuthorizeAsync(System.Net.Http.HttpClient http, string baseUrl, string? localAuth, bool asJson)
    {
        if (localAuth == null) return true; // no secret yet: the server answers 401 local_token_required
        if (!await LocalControlGuard.VerifyLocalServerAsync(http, baseUrl).ConfigureAwait(false))
        {
            if (asJson) Console.WriteLine(JsonSerializer.Serialize(new { ok = false, error = "server_proof_failed", hint = LocalControlGuard.ServerProofFailedMessage }));
            else Console.Error.WriteLine(LocalControlGuard.ServerProofFailedMessage);
            return false;
        }
        http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", localAuth);
        return true;
    }

    private static async Task<int> RunPixelAudioCliAsync(List<string> subArgs, bool asJson)
    {
        string action = subArgs.Count > 0 ? subArgs[0].ToLowerInvariant() : "status";
        string? val = subArgs.Count > 1 ? subArgs[1].ToLowerInvariant() : null;

        string route;
        bool isPost = false;
        bool waitForSettle = false;
        switch (action)
        {
            case "status":
                route = "pixel-audio";
                break;
            case "on":
            case "start":
                route = "pixel-audio/start";
                isPost = true;
                waitForSettle = true;
                break;
            case "beam":
                route = "pixel-audio/beam";
                isPost = true;
                waitForSettle = true;
                break;
            case "off":
            case "stop":
                route = "pixel-audio/stop";
                isPost = true;
                break;
            case "toggle":
                route = "pixel-audio/toggle";
                isPost = true;
                waitForSettle = true;
                break;
            case "gain":
                if (string.IsNullOrWhiteSpace(val))
                {
                    Console.Error.WriteLine("Usage: --pixel-audio gain <0..150>");
                    return 2;
                }
                route = $"pixel-audio/gain/{Uri.EscapeDataString(val.TrimEnd('%'))}";
                isPost = true;
                break;
            case "mute":
                route = $"pixel-audio/mute/{Uri.EscapeDataString(val ?? "toggle")}";
                isPost = true;
                break;
            case "buffer":
                if (string.IsNullOrWhiteSpace(val))
                {
                    Console.Error.WriteLine("Usage: --pixel-audio buffer <35|50|80>");
                    return 2;
                }
                route = $"pixel-audio/buffer/{Uri.EscapeDataString(val.TrimEnd('m', 's'))}";
                isPost = true;
                break;
            case "dup":
            case "duplicate":
                route = $"pixel-audio/dup/{Uri.EscapeDataString(val ?? "toggle")}";
                isPost = true;
                break;
            default:
                Console.Error.WriteLine("Usage: --pixel-audio [status|on|off|start|stop|toggle|gain <0..150>|mute [on|off|toggle]|buffer <35|50|80>|dup [on|off|toggle]] [--json]");
                return 2;
        }

        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(4) };
        string baseUrl = "http://127.0.0.1:18420/";
        string? localAuth = LocalControlGuard.LocalAuthorizationHeader();
        string jsonText;
        try
        {
            if (!await VerifyAndAuthorizeAsync(http, baseUrl, localAuth, asJson).ConfigureAwait(false)) return 2;
            using var req = new System.Net.Http.HttpRequestMessage(
                isPost ? System.Net.Http.HttpMethod.Post : System.Net.Http.HttpMethod.Get,
                baseUrl + route);
            using var resp = await http.SendAsync(req).ConfigureAwait(false);
            jsonText = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                if (asJson) Console.WriteLine(jsonText);
                else Console.Error.WriteLine($"Pixel audio request failed ({(int)resp.StatusCode}): {jsonText}");
                return 2;
            }

            if (waitForSettle)
            {
                var deadline = DateTime.UtcNow.AddSeconds(7);
                while (DateTime.UtcNow < deadline)
                {
                    using var doc = JsonDocument.Parse(jsonText);
                    string st = doc.RootElement.TryGetProperty("state", out var stEl) ? (stEl.GetString() ?? "") : "";
                    if (st != "connecting") break;
                    await Task.Delay(250).ConfigureAwait(false);
                    jsonText = await http.GetStringAsync(baseUrl + "pixel-audio").ConfigureAwait(false);
                }
            }
            else if (action is "off" or "stop")
            {
                await Task.Delay(200).ConfigureAwait(false);
                try { jsonText = await http.GetStringAsync(baseUrl + "pixel-audio").ConfigureAwait(false); } catch { }
            }
        }
        catch (Exception)
        {
            if (asJson)
            {
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    ok = false,
                    state = "offline",
                    streaming = false,
                    error = "BeamWin tray is not running on 127.0.0.1:18420"
                }, new JsonSerializerOptions { WriteIndented = true }));
            }
            else
            {
                Console.Error.WriteLine("Pixel Audio unavailable: BeamWin tray instance is not running on 127.0.0.1:18420.");
            }
            return 2;
        }

        if (asJson)
        {
            using var doc = JsonDocument.Parse(jsonText);
            Console.WriteLine(JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions { WriteIndented = true }));
        }
        else
        {
            using var doc = JsonDocument.Parse(jsonText);
            var r = doc.RootElement;
            string st = r.TryGetProperty("state", out var stEl) ? (stEl.GetString() ?? "idle") : "idle";
            string status = r.TryGetProperty("status", out var sEl) ? (sEl.GetString() ?? "") : "";
            string routeLabel = r.TryGetProperty("output_route", out var rEl) ? (rEl.GetString() ?? "") : "";
            double gain = r.TryGetProperty("gain", out var gEl) ? gEl.GetDouble() : 1.0;
            bool muted = r.TryGetProperty("muted", out var mEl) && mEl.GetBoolean();
            bool dup = r.TryGetProperty("duplicate_on_pixel", out var dEl) && dEl.GetBoolean();
            int buf = r.TryGetProperty("target_buffer_ms", out var bEl) ? bEl.GetInt32() : 50;
            double fill = r.TryGetProperty("current_buffer_ms", out var fEl) ? fEl.GetDouble() : 0;
            ulong drops = r.TryGetProperty("underruns", out var uEl) ? uEl.GetUInt64() : 0;

            string gainStr = muted ? $"Muted ({(int)Math.Round(gain * 100)}%)" : $"{(int)Math.Round(gain * 100)}%";
            string bufStr = st == "streaming" ? $"{buf}ms ({fill:0.0}ms fill, {drops} drop)" : $"{buf}ms";
            string cleanStatus = status.Replace("·", "-").Replace("…", "...");
            string cleanRoute = routeLabel.Replace("→", "->").Trim();
            Console.WriteLine($"Pixel Audio: {st} | {cleanStatus} | Route: {cleanRoute} | Mix {gainStr} | Buffer {bufStr} | Dup {(dup ? "On" : "Off")}");
        }

        using var finalDoc = JsonDocument.Parse(jsonText);
        string finalState = finalDoc.RootElement.TryGetProperty("state", out var fSt) ? (fSt.GetString() ?? "") : "";
        return finalState == "error" ? 1 : 0;
    }

    private static async Task<int> RunBeamLinkCliAsync(List<string> subArgs, bool asJson)
    {
        string action = subArgs.Count > 0 ? subArgs[0].ToLowerInvariant() : "status";
        string? val = subArgs.Count > 1 ? subArgs[1].ToLowerInvariant() : null;

        string route;
        bool isPost = false;
        switch (action)
        {
            case "status":
                route = "beamlink";
                break;
            case "mode":
                if (val is not ("auto" or "host" or "client" or "off"))
                {
                    Console.Error.WriteLine("Usage: --beamlink mode <auto|host|client|off>");
                    return 2;
                }
                route = $"beamlink/mode/{val}";
                isPost = true;
                break;
            case "swap":
                route = "beamlink/swap";
                isPost = true;
                break;
            case "output":
            case "route":
                if (val is not ("follow" or "spdif" or "beam"))
                {
                    Console.Error.WriteLine("Usage: --beamlink output <follow|spdif>");
                    return 2;
                }
                route = $"beamlink/output/{(val == "beam" ? "spdif" : val)}";
                isPost = true;
                break;
            default:
                Console.Error.WriteLine("Usage: --beamlink [status|mode <auto|host|client|off>|swap|output <follow|spdif>] [--json]");
                return 2;
        }

        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(4) };
        string baseUrl = "http://127.0.0.1:18420/";
        string? localAuth = LocalControlGuard.LocalAuthorizationHeader();
        try
        {
            if (!await VerifyAndAuthorizeAsync(http, baseUrl, localAuth, asJson).ConfigureAwait(false)) return 2;
            using var req = new System.Net.Http.HttpRequestMessage(
                isPost ? System.Net.Http.HttpMethod.Post : System.Net.Http.HttpMethod.Get,
                baseUrl + route);
            using var resp = await http.SendAsync(req).ConfigureAwait(false);
            string jsonText = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                if (asJson) Console.WriteLine(jsonText);
                else Console.Error.WriteLine($"BeamLink request failed ({(int)resp.StatusCode}): {jsonText}");
                return 2;
            }
            if (isPost)
            {
                await Task.Delay(150).ConfigureAwait(false);
                try { jsonText = await http.GetStringAsync(baseUrl + "beamlink").ConfigureAwait(false); } catch { }
            }

            if (asJson)
            {
                using var doc = JsonDocument.Parse(jsonText);
                Console.WriteLine(JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions { WriteIndented = true }));
            }
            else
            {
                using var doc = JsonDocument.Parse(jsonText);
                var r = doc.RootElement;
                string role = r.TryGetProperty("active_role", out var rEl) ? (rEl.GetString() ?? "idle") : "idle";
                string mode = r.TryGetProperty("mode", out var mEl) ? (mEl.GetString() ?? "auto") : "auto";
                string hostOut = r.TryGetProperty("host_output_mode", out var hEl) ? (hEl.GetString() ?? "follow") : "follow";
                string outShort = r.TryGetProperty("output_short", out var oEl) ? (oEl.GetString() ?? "") : "";
                string detail = r.TryGetProperty("status_detail", out var dEl) ? (dEl.GetString() ?? "") : "";
                bool peerOn = r.TryGetProperty("peer_online", out var pEl) && pEl.GetBoolean();
                double rtt = r.TryGetProperty("rtt_ms", out var rtEl) ? rtEl.GetDouble() : 0;
                Console.WriteLine($"BeamLink: {role} (mode={mode}, route={hostOut}, out={outShort}) | Peer {(peerOn ? $"online {rtt:0.0}ms" : "offline")} | {detail.Replace("→", "->")}");
            }
            return 0;
        }
        catch
        {
            if (asJson) Console.WriteLine("{\"ok\":false,\"error\":\"BeamWin tray not running on 127.0.0.1:18420\"}");
            else Console.Error.WriteLine("BeamLink unavailable: BeamWin tray instance is not running on 127.0.0.1:18420.");
            return 2;
        }
    }
}
