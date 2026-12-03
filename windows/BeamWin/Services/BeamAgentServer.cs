using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeamWin.ViewModels;

namespace BeamWin.Services;

/// <summary>
/// Native AI Agent &amp; Model Context Protocol (MCP) server embedded inside BeamWin (:18420).
/// Exposes:
///   - POST /mcp (Streamable HTTP MCP JSON-RPC 2.0: 10 tools, 4 resources, 4 prompts, structured outputs)
///   - GET  /api/v1/{status|devices|config|events} (REST + SSE live state stream)
///   - POST /api/v1/{tool/&lt;name&gt;|sonos/volume|sonos/dsp|sonos/discover|sonos/hardware|audio/route|link|android|announce|scene}
///   - GET  /openapi.json (OpenAPI 3.1.0 schema)
///   - GET  /.well-known/agent.json (machine-readable agent discovery manifest)
///   - Static stdio MCP runner (`BeamWin.exe --mcp`) with live HTTP proxy + standalone UPnP fallback
/// </summary>
public sealed class BeamAgentServer
{
    /// <summary>Product version from the repository's VERSION file (windows/Directory.Build.props), without the
    /// "+commit" suffix the SDK adds to the informational version.</summary>
    public static readonly string ServerVersion = ProductVersion.Split('+')[0];

    /// <summary>Full informational version, e.g. "1.6.0+&lt;commit&gt;", printed by <c>BeamWin.exe --version</c>.</summary>
    public static string ProductVersion =>
        typeof(BeamAgentServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(BeamAgentServer).Assembly.GetName().Version?.ToString(3)
        ?? "0.0.0";

    private static readonly HashSet<string> SupportedProtocols = new(StringComparer.Ordinal)
    {
        "2024-11-05", "2025-03-26", "2025-06-18", "2025-11-25", "2026-01-26"
    };

    private static readonly JsonSerializerOptions CompactJson = new() { WriteIndented = false };
    private static readonly JsonSerializerOptions PrettyJson = new() { WriteIndented = true };

    private static readonly Dictionary<string, (string Name, int Bass, int Treble, int Height, bool Loudness, bool Night, bool Speech)> Presets =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["flat"]   = ("Flat",   0,  0, 0, false, false, false),
            ["music"]  = ("Music",  2,  2, 0, true,  false, false),
            ["cinema"] = ("Cinema", 3,  2, 4, true,  false, true),
            ["night"]  = ("Night", -2,  0, 0, false, true,  true),
            ["voice"]  = ("Voice", -2,  3, 0, false, false, true),
        };

    private readonly BeamViewModel _vm;
    private readonly string _sessionId = "beamwin-" + Guid.NewGuid().ToString("N")[..12];

    public BeamAgentServer(BeamViewModel vm)
    {
        _vm = vm;
    }

    /// <summary>
    /// True when <paramref name="token"/> is the configured agent_remote_token. Loopback callers are not
    /// authorized here by address alone; they use the local secret (see LocalControlGuard).
    /// </summary>
    public static bool AuthorizeAgentRequest(IPAddress remoteIp, string? token)
    {
        var expected = BeamConfig.Load().AgentRemoteToken?.Trim() ?? "";
        if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(token)) return false;
        return ConstantTimeEquals(token.Trim(), expected);
    }

    private static bool ConstantTimeEquals(string a, string b)
    {
        var ab = Encoding.UTF8.GetBytes(a);
        var bb = Encoding.UTF8.GetBytes(b);
        if (ab.Length != bb.Length || ab.Length == 0) return false;
        int diff = 0;
        for (int i = 0; i < ab.Length; i++) diff |= ab[i] ^ bb[i];
        return diff == 0;
    }

    public string BuildSseStatusJson()
    {
        var link = _vm.LinkEngine.GetSnapshot();
        var px = _vm.PixelAudioEngine.GetSnapshot();
        var cfg = BeamConfig.Load();
        var payload = new
        {
            ts_utc = DateTime.UtcNow.ToString("O"),
            platform = "windows",
            version = ServerVersion,
            untrusted_text = LanText.AgentNote,
            sonos = new
            {
                online = _vm.Online,
                ip = _vm.Ip,
                room = LanText.Sanitize(_vm.RoomName, "Beam"),
                audio_in = _vm.AudioInLabel,
                is_tv_source = _vm.IsTvSource,
                volume = (int)Math.Round(_vm.Volume),
                muted = _vm.Muted,
                preset = _vm.ActivePresetId,
                night_mode = _vm.NightMode,
                speech_enhancement = _vm.SpeechEnhancement,
                loudness = _vm.Loudness,
                sleep_timer = _vm.SleepTimer
            },
            host_audio = new
            {
                default_device = LanText.Sanitize(_vm.PcAudio.DefaultOutputName),
                default_short = LanText.Sanitize(_vm.PcAudio.DefaultShortName),
                local_volume = (int)Math.Round(_vm.LocalVolume),
                local_muted = _vm.LocalMuted,
                is_beam_selected = _vm.IsBeamSelectedOnPc,
                is_headphones_selected = _vm.IsHeadphonesSelectedOnPc,
                spdif_connected = _vm.PcAudio.SpdifConnected,
                keepalive_running = _vm.KeepAliveRunning
            },
            beamlink = new
            {
                mode = link.Mode,
                active_role = link.ActiveRole,
                host_output_mode = link.HostOutputMode,
                peer_name = link.PeerName,
                peer_online = link.PeerOnline,
                peer_role = link.PeerRole,
                route_label = link.ActiveRouteLabel,
                rtt_ms = link.RttMs
            },
            android_audio = new
            {
                state = px.State.ToString().ToLowerInvariant(),
                streaming = px.IsStreaming,
                transport = px.TransportLabel,
                output_route = px.OutputRouteLabel
            },
            agent = new
            {
                mcp_enabled = cfg.AgentMcpEnabled,
                max_volume = Math.Clamp(cfg.AgentMaxVolume, 10, 100)
            }
        };
        return JsonSerializer.Serialize(payload, CompactJson);
    }

    public async Task<(int StatusCode, string ContentType, byte[] Body, Dictionary<string, string>? ExtraHeaders)> HandleHttpAsync(
        string method,
        string routeKey,
        string queryString,
        byte[] body,
        Dictionary<string, string> headers)
    {
        var cfg = BeamConfig.Load();

        // Always allow reading the discovery manifest & OpenAPI schema on loopback even when MCP mutations are toggled off
        if (routeKey == ".well-known/agent.json")
        {
            if (method is not ("GET" or "HEAD")) return JsonResp(405, new { ok = false, error = "method_not_allowed" });
            return JsonResp(200, BuildAgentManifest(cfg));
        }

        if (routeKey == "openapi.json")
        {
            if (method is not ("GET" or "HEAD")) return JsonResp(405, new { ok = false, error = "method_not_allowed" });
            return JsonResp(200, BuildOpenApiSchema());
        }

        if (!cfg.AgentMcpEnabled)
        {
            return JsonResp(503, new
            {
                ok = false,
                error = "agent_mcp_disabled",
                hint = "Enable 'AI Agent / MCP Server' in the BeamWin Hardware tab or set agent_mcp_enabled=true in ~/.config/sonos-beam/config.json."
            });
        }

        // Streamable HTTP MCP endpoint: POST /mcp, DELETE /mcp. This server pushes nothing to clients,
        // so GET (the optional server-to-client SSE stream) is 405 as the transport spec requires;
        // endpoint metadata lives in /.well-known/agent.json.
        if (routeKey == "mcp")
        {
            var extra = new Dictionary<string, string> { ["Mcp-Session-Id"] = _sessionId };
            if (method == "DELETE")
                return (204, "", Array.Empty<byte>(), extra);
            if (method != "POST")
            {
                extra["Allow"] = "POST, DELETE";
                return (405, "application/json", Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"method_not_allowed\"}"), extra);
            }

            return await HandleMcpRpcHttpAsync(body, extra).ConfigureAwait(false);
        }

        // REST API v1
        if (routeKey == "api/v1/status" && method is ("GET" or "HEAD"))
        {
            var data = await BuildUnifiedStatusAsync(refreshLive: true).ConfigureAwait(false);
            return JsonResp(200, data);
        }

        if (routeKey == "api/v1/devices" && method is ("GET" or "HEAD"))
        {
            return JsonResp(200, BuildDevicesSnapshot());
        }

        if (routeKey == "api/v1/config" && method is ("GET" or "HEAD"))
        {
            return JsonResp(200, BuildSanitizedConfig());
        }

        if (method == "POST")
        {
            string? mappedTool = routeKey switch
            {
                "api/v1/sonos/volume" => "beam_volume",
                "api/v1/sonos/dsp" => "beam_eq_and_dsp",
                "api/v1/sonos/discover" => "beam_discover",
                "api/v1/sonos/hardware" => "beam_hardware",
                "api/v1/audio/route" => "beam_audio_route",
                "api/v1/link" => "beam_link",
                "api/v1/android" => "beam_android_audio",
                "api/v1/announce" => "beam_announce",
                "api/v1/scene" => "beam_scene",
                _ when routeKey.StartsWith("api/v1/tool/", StringComparison.Ordinal) => routeKey["api/v1/tool/".Length..],
                _ => null
            };

            if (mappedTool != null)
            {
                JsonObject args;
                try
                {
                    args = body.Length > 0
                        ? (JsonNode.Parse(body)?.AsObject() ?? new JsonObject())
                        : new JsonObject();
                }
                catch (Exception ex)
                {
                    return JsonResp(400, new { ok = false, error = "invalid_json", detail = ex.Message });
                }

                try
                {
                    var (ok, result) = await ExecuteToolAsync(mappedTool, args).ConfigureAwait(false);
                    return JsonResp(ok ? 200 : RestStatusFor(result), result);
                }
                catch (Exception ex)
                {
                    // ExecuteToolAsync already turns tool failures into payloads; this is the last
                    // guard so a REST caller always gets a JSON answer instead of a dropped connection.
                    return JsonResp(500, new { ok = false, error = "internal_error", tool = mappedTool, detail = ex.Message });
                }
            }
        }

        return JsonResp(404, new { ok = false, error = "not_found", path = "/" + routeKey });
    }

    private async Task<(int, string, byte[], Dictionary<string, string>?)> HandleMcpRpcHttpAsync(byte[] body, Dictionary<string, string> extra)
    {
        if (body.Length == 0)
            return (400, "application/json", JsonRpcErrorBytes(null, -32700, "Empty JSON-RPC payload"), extra);

        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(body);
        }
        catch (Exception ex)
        {
            return (400, "application/json", JsonRpcErrorBytes(null, -32700, $"Parse error: {ex.Message}"), extra);
        }

        if (parsed is not JsonObject req)
            return (400, "application/json", JsonRpcErrorBytes(null, -32600, "Invalid JSON-RPC request object"), extra);

        var resp = await ProcessJsonRpcAsync(req).ConfigureAwait(false);
        if (resp == null)
            return (202, "", Array.Empty<byte>(), extra);

        return (200, "application/json", Encoding.UTF8.GetBytes(resp.ToJsonString(CompactJson)), extra);
    }

    public async Task<JsonObject?> ProcessJsonRpcAsync(JsonObject req)
    {
        var method = NodeString(req["method"]) ?? "";
        var hasId = req.ContainsKey("id");
        JsonNode? idNode = hasId ? req["id"]?.DeepClone() : null;
        var paramObj = req["params"] as JsonObject ?? new JsonObject();

        if (!hasId || method.StartsWith("notifications/", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            switch (method)
            {
                case "initialize":
                {
                    var reqVer = NodeString(paramObj["protocolVersion"]) ?? "2025-11-25";
                    var negotiated = SupportedProtocols.Contains(reqVer) ? reqVer : "2025-11-25";
                    var result = new JsonObject
                    {
                        ["protocolVersion"] = negotiated,
                        ["capabilities"] = new JsonObject
                        {
                            ["tools"] = new JsonObject { ["listChanged"] = false },
                            ["resources"] = new JsonObject { ["subscribe"] = false, ["listChanged"] = false },
                            ["prompts"] = new JsonObject { ["listChanged"] = false }
                        },
                        ["serverInfo"] = new JsonObject
                        {
                            ["name"] = "sonos-beam",
                            ["title"] = "Sonos Beam, BeamLink & Android Audio Control",
                            ["version"] = ServerVersion
                        },
                        ["instructions"] =
                            "Controls local Sonos Beam (UPnP :1400), desktop audio routing, symmetrical dual-PC BeamLink (UDP :18422/:18423), " +
                            "Android raw-PCM streaming, and non-destructive Chime/TTS announcements. " +
                            "Always call beam_status first if state is unknown. Volume increases are capped at agent_max_volume; agents cannot override the cap, so if the user wants it louder, ask them to raise Max Agent Vol themselves."
                    };
                    return JsonRpcResult(idNode, result);
                }

                case "ping":
                    return JsonRpcResult(idNode, new JsonObject());

                case "tools/list":
                    return JsonRpcResult(idNode, new JsonObject { ["tools"] = BuildToolsList() });

                case "tools/call":
                {
                    var toolName = NodeString(paramObj["name"]) ?? "";
                    var args = paramObj["arguments"] as JsonObject ?? new JsonObject();
                    var (ok, payload) = await ExecuteToolAsync(toolName, args).ConfigureAwait(false);
                    var payloadNode = JsonSerializer.SerializeToNode(payload, CompactJson);
                    var textJson = payloadNode?.ToJsonString(PrettyJson) ?? "{}";
                    var result = new JsonObject
                    {
                        ["content"] = new JsonArray
                        {
                            new JsonObject { ["type"] = "text", ["text"] = textJson }
                        },
                        ["structuredContent"] = payloadNode,
                        ["isError"] = !ok
                    };
                    return JsonRpcResult(idNode, result);
                }

                case "resources/list":
                    return JsonRpcResult(idNode, new JsonObject { ["resources"] = BuildResourcesList() });

                case "resources/read":
                {
                    var uri = NodeString(paramObj["uri"]) ?? "";
                    var content = await ReadResourceAsync(uri).ConfigureAwait(false);
                    if (content == null)
                        return JsonRpcError(idNode, -32602, $"Unknown resource URI: {uri}");
                    return JsonRpcResult(idNode, new JsonObject
                    {
                        ["contents"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["uri"] = uri,
                                ["mimeType"] = "application/json",
                                ["text"] = content
                            }
                        }
                    });
                }

                case "prompts/list":
                    return JsonRpcResult(idNode, new JsonObject { ["prompts"] = BuildPromptsList() });

                case "prompts/get":
                {
                    var pname = NodeString(paramObj["name"]) ?? "";
                    var pargs = paramObj["arguments"] as JsonObject ?? new JsonObject();
                    var promptRes = GetPrompt(pname, pargs);
                    if (promptRes == null)
                        return JsonRpcError(idNode, -32602, $"Unknown prompt: {pname}");
                    return JsonRpcResult(idNode, promptRes);
                }

                default:
                    return JsonRpcError(idNode, -32601, $"Method not found: {method}");
            }
        }
        catch (Exception ex)
        {
            return JsonRpcError(idNode, -32603, ex.Message);
        }
    }

    // -----------------------------------------------------------------------
    // Tool Execution
    // -----------------------------------------------------------------------

    /// <summary>
    /// Runs one tool and never throws: a speaker that rejects a command, cannot be reached or a bad
    /// argument comes back as an ok=false payload (see <see cref="ToolFailure"/>), so agents are never
    /// told a change succeeded when it did not, and no caller loses its response.
    /// </summary>
    private async Task<(bool Ok, object Payload)> ExecuteToolAsync(string name, JsonObject args)
    {
        try
        {
            return await ExecuteToolCoreAsync(name, args).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // A wrong argument type is the caller's mistake, not something the speaker refused.
            if (ex is not ToolArgumentException) SpeakerErrorLog.Record($"agent {name}", ex);
            return (false, ToolFailure(name, ex));
        }
    }

    private async Task<(bool Ok, object Payload)> ExecuteToolCoreAsync(string name, JsonObject args)
    {
        switch (name)
        {
            case "beam_status":
            {
                bool refresh = GetBool(args, "refresh", true);
                var data = await BuildUnifiedStatusAsync(refresh).ConfigureAwait(false);
                return (true, data);
            }

            case "beam_discover":
            {
                var setIp = GetString(args, "set_ip")?.Trim();
                if (!string.IsNullOrWhiteSpace(setIp))
                {
                    var ipProblem = SonosDiscovery.SpeakerIpProblem(setIp);
                    if (ipProblem != null)
                        return (false, new { ok = false, error = "invalid_set_ip", ip = setIp, hint = ipProblem });
                    var info = await SonosDiscovery.FetchDeviceInfoAsync(setIp, 2000).ConfigureAwait(false);
                    if (info == null)
                        return (false, new { ok = false, error = "no_sonos_at_ip", ip = setIp, hint = "Verify speaker power, LAN subnet, and port 1400 reachability." });

                    BeamConfig.Update(c =>
                    {
                        c.BeamIp = info.Ip;
                        c.BeamRincon = info.Rincon;
                        c.BeamRoom = info.Room;
                        c.BeamModel = info.Model;
                    });
                    _vm.Client.Ip = info.Ip;
                    _vm.Client.Rincon = info.Rincon;
                    _ = _vm.RefreshAsync(fullOverride: true);
                    return (true, new { ok = true, pinned = info });
                }

                var found = await SonosDiscovery.DiscoverAsync(_vm.Ip).ConfigureAwait(false);
                // pin true: best-ranked speaker replaces the configured one. pin false: list only.
                // pin omitted: only the configured speaker (RINCON) is followed to a new IP.
                bool? pinArg = GetNullableBool(args, "pin");
                var cfgNow = BeamConfig.Load();
                var first = SonosDiscovery.SelectSpeaker(found,
                    string.IsNullOrWhiteSpace(cfgNow.BeamRincon) ? _vm.Client.Rincon : cfgNow.BeamRincon, cfgNow.BeamIp, pinArg);
                if (first != null)
                {
                    BeamConfig.Update(c =>
                    {
                        c.BeamIp = first.Ip;
                        c.BeamRincon = first.Rincon;
                        c.BeamRoom = first.Room;
                        c.BeamModel = first.Model;
                    });
                    _vm.Client.Ip = first.Ip;
                    _vm.Client.Rincon = first.Rincon;
                    _ = _vm.RefreshAsync(fullOverride: true);
                }
                return (true, new
                {
                    ok = true,
                    count = found.Count,
                    pinned = first,
                    speakers = found,
                    hint = found.Count == 0
                        ? "No Sonos speakers answered SSDP/LAN scan. Pass set_ip manually if speaker is on another VLAN."
                        : first == null && pinArg == null
                            ? "The configured speaker did not answer; other Sonos speakers did. Nothing was changed. Pass pin=true or set_ip to switch to another speaker."
                            : null
                });
            }

            case "beam_volume":
                return await ExecuteVolumeAsync(args).ConfigureAwait(false);

            case "beam_eq_and_dsp":
                return await ExecuteEqAndDspAsync(args).ConfigureAwait(false);

            case "beam_audio_route":
                return await ExecuteAudioRouteAsync(args).ConfigureAwait(false);

            case "beam_link":
                return ExecuteBeamLink(args);

            case "beam_android_audio":
                return ExecuteAndroidAudio(args);

            case "beam_announce":
                return await ExecuteAnnounceAsync(args).ConfigureAwait(false);

            case "beam_hardware":
                return await ExecuteHardwareAsync(args).ConfigureAwait(false);

            case "beam_scene":
                return await ExecuteSceneAsync(args).ConfigureAwait(false);

            default:
                return (false, new
                {
                    ok = false,
                    error = "unknown_tool",
                    tool = name,
                    hint = "Call tools/list to inspect supported tools."
                });
        }
    }

    /// <summary>Agents may set BeamLink / Android mix gain up to unity; above that only the user (UI, CLI).</summary>
    private const int AgentMaxGainPercent = 100;

    /// <summary>
    /// Agent volume ceiling: agent_max_volume for the speaker, and the lower of that and
    /// agent_max_local_volume for headphones / PC speakers (target local). Agents have no
    /// override: a caller-set flag is self-certification, so only the user raises the ceiling
    /// (Hardware tab or config.json). Turning the volume down is always allowed.
    /// </summary>
    internal static int AgentVolumeCeiling(BeamConfigData cfg, bool local)
    {
        int beamCap = Math.Clamp(cfg.AgentMaxVolume, 10, 100);
        return local ? Math.Min(beamCap, Math.Clamp(cfg.AgentMaxLocalVolume, 10, 100)) : beamCap;
    }

    private static (bool Allowed, object? Error) CheckVolumeCeiling(int targetVolume, bool local = false, int? currentVolume = null)
    {
        int maxVol = AgentVolumeCeiling(BeamConfig.Load(), local);
        if (targetVolume <= maxVol || (currentVolume is int cur && targetVolume <= cur))
            return (true, null);
        return (false, new
        {
            ok = false,
            error = "volume_exceeds_agent_max",
            requested = targetVolume,
            target = local ? "local" : "beam",
            agent_max_volume = maxVol,
            hint = local
                ? $"Safety ceiling for headphones / PC speakers is {maxVol}%. Use a value <= {maxVol}. Agents cannot override it; only the user can raise agent_max_local_volume in config.json."
                : $"Safety ceiling is {maxVol}%. Use a value <= {maxVol}. Agents cannot override it; only the user can raise Max Agent Vol in the Hardware tab."
        });
    }

    private async Task<(bool, object)> ExecuteVolumeAsync(JsonObject args)
    {
        var action = (GetString(args, "action") ?? "get").ToLowerInvariant();
        var target = (GetString(args, "target") ?? "active").ToLowerInvariant();

        bool useLocal = target switch
        {
            "local" => true,
            "beam" or "sonos" => false,
            _ => _vm.IsLocalOutputVolumeActive
        };

        if (useLocal)
        {
            var audio = WindowsAudioHelper.Inspect(_vm.KeepAliveRunning);
            if (action == "get")
            {
                return (true, new
                {
                    ok = true,
                    target = "local",
                    device = audio.DefaultOutputName,
                    volume = audio.DefaultVolumePercent,
                    muted = audio.DefaultMuted
                });
            }
            if (action is "mute" or "unmute" or "toggle_mute")
            {
                bool nextMute = action == "mute" || (action == "toggle_mute" && !audio.DefaultMuted);
                int? cappedTo = null;
                int localCap = AgentVolumeCeiling(BeamConfig.Load(), local: true);
                if (!nextMute && audio.DefaultMuted && audio.DefaultVolumePercent > localCap)
                {
                    // Unmuting would make a volume above the agent ceiling audible: bring it down first.
                    WindowsAudioHelper.SetDefaultOutputVolume(localCap);
                    cappedTo = localCap;
                }
                WindowsAudioHelper.SetDefaultOutputMute(nextMute);
                _ = _vm.RefreshAsync(fullOverride: false);
                return (true, new { ok = true, target = "local", device = audio.DefaultOutputName, muted = nextMute, volume_capped_to = cappedTo });
            }
            if (action is "set" or "step" or "ramp")
            {
                var rawVal = GetInt(args, "value");
                if (rawVal == null)
                    return (false, new { ok = false, error = "missing_value", hint = "Provide integer 'value' (0-100 for set/ramp, or signed delta for step)." });

                int desired = action == "step"
                    ? Math.Clamp(audio.DefaultVolumePercent + rawVal.Value, 0, 100)
                    : Math.Clamp(rawVal.Value, 0, 100);
                // A muted output is silent, so its stored level does not count as "current" for lowering.
                var (allowed, err) = CheckVolumeCeiling(desired, local: true, currentVolume: audio.DefaultMuted ? null : audio.DefaultVolumePercent);
                if (!allowed) return (false, err!);

                WindowsAudioHelper.SetDefaultOutputVolume(desired);
                if (desired > 0 && audio.DefaultMuted) WindowsAudioHelper.SetDefaultOutputMute(false);
                _ = _vm.RefreshAsync(fullOverride: false);
                return (true, new { ok = true, target = "local", device = audio.DefaultOutputName, volume = desired, muted = false });
            }
            return (false, new { ok = false, error = "invalid_action", action });
        }

        // Sonos Beam UPnP target
        if (string.IsNullOrWhiteSpace(_vm.Client.Ip))
            return (false, new { ok = false, error = "sonos_not_configured", hint = "Run beam_discover first to locate your Sonos Beam." });

        if (action == "get")
        {
            var snap = await _vm.Client.PollSnapshotAsync(full: false).ConfigureAwait(false);
            return (snap.Online, new
            {
                ok = snap.Online,
                target = "beam",
                room = snap.RoomName,
                ip = _vm.Client.Ip,
                volume = snap.Volume,
                muted = snap.Muted,
                agent_max_volume = Math.Clamp(BeamConfig.Load().AgentMaxVolume, 10, 100)
            });
        }

        if (action is "mute" or "unmute" or "toggle_mute")
        {
            bool nextMute;
            BeamStateSnapshot? snap = null;
            if (action == "mute")
            {
                nextMute = true;
            }
            else
            {
                snap = await _vm.Client.PollSnapshotAsync(full: false).ConfigureAwait(false);
                nextMute = action == "toggle_mute" && !snap.Muted;
            }
            int? cappedTo = null;
            int beamCap = AgentVolumeCeiling(BeamConfig.Load(), local: false);
            if (!nextMute && snap is { Online: true, Muted: true } && snap.Volume > beamCap)
            {
                // Unmuting would make a volume above the agent ceiling audible: bring it down first.
                await _vm.Client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetVolume",
                    $"<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredVolume>{beamCap}</DesiredVolume>").ConfigureAwait(false);
                cappedTo = beamCap;
            }
            await _vm.Client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetMute",
                $"<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredMute>{(nextMute ? 1 : 0)}</DesiredMute>").ConfigureAwait(false);
            _ = _vm.RefreshAsync(fullOverride: false);
            return (true, new { ok = true, target = "beam", muted = nextMute, volume_capped_to = cappedTo });
        }

        if (action is "set" or "step" or "ramp")
        {
            var rawVal = GetInt(args, "value");
            if (rawVal == null)
                return (false, new { ok = false, error = "missing_value", hint = "Provide integer 'value' (0-100 for set/ramp, or signed delta for step)." });

            int desired;
            int? current = null;
            if (action == "step")
            {
                var curSnap = await _vm.Client.PollSnapshotAsync(full: false).ConfigureAwait(false);
                desired = Math.Clamp(curSnap.Volume + rawVal.Value, 0, 100);
                // A muted speaker is silent, so its stored volume does not count as "current" for lowering.
                if (curSnap.Online && !curSnap.Muted) current = curSnap.Volume;
            }
            else
            {
                desired = Math.Clamp(rawVal.Value, 0, 100);
                if (desired > AgentVolumeCeiling(BeamConfig.Load(), local: false))
                {
                    // Above the ceiling is still fine when it lowers the current (audible) volume.
                    var curSnap = await _vm.Client.PollSnapshotAsync(full: false).ConfigureAwait(false);
                    if (curSnap.Online && !curSnap.Muted) current = curSnap.Volume;
                }
            }

            var (allowed, err) = CheckVolumeCeiling(desired, local: false, currentVolume: current);
            if (!allowed) return (false, err!);

            // Level first, unmute second: unmuting first would play a muted speaker at its old (possibly
            // loud) volume for one round trip. RampToVolume starts from zero, so unmuting after it is quiet.
            if (action == "ramp")
            {
                await _vm.Client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "RampToVolume",
                    $"<InstanceID>0</InstanceID><Channel>Master</Channel><RampType>SLEEP_TIMER_RAMP_TYPE</RampType><DesiredVolume>{desired}</DesiredVolume><ResetVolumeAfter>0</ResetVolumeAfter><ProgramURI></ProgramURI>").ConfigureAwait(false);
            }
            else
            {
                await _vm.Client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetVolume",
                    $"<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredVolume>{desired}</DesiredVolume>").ConfigureAwait(false);
            }

            if (desired > 0)
            {
                await _vm.Client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetMute",
                    "<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredMute>0</DesiredMute>").ConfigureAwait(false);
            }
            _ = _vm.RefreshAsync(fullOverride: false);
            return (true, new { ok = true, target = "beam", action, volume = desired, muted = false });
        }

        return (false, new { ok = false, error = "invalid_action", action });
    }

    private async Task<(bool, object)> ExecuteEqAndDspAsync(JsonObject args)
    {
        if (string.IsNullOrWhiteSpace(_vm.Client.Ip))
            return (false, new { ok = false, error = "sonos_not_configured", hint = "Run beam_discover first." });

        var applied = new Dictionary<string, object>();

        var presetKey = GetString(args, "preset");
        if (!string.IsNullOrWhiteSpace(presetKey))
        {
            if (!Presets.TryGetValue(presetKey, out var p))
                return (false, new { ok = false, error = "unknown_preset", preset = presetKey, supported = Presets.Keys });

            await _vm.Client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetBass", $"<InstanceID>0</InstanceID><DesiredBass>{p.Bass}</DesiredBass>").ConfigureAwait(false);
            await _vm.Client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetTreble", $"<InstanceID>0</InstanceID><DesiredTreble>{p.Treble}</DesiredTreble>").ConfigureAwait(false);
            await _vm.Client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetEQ", $"<InstanceID>0</InstanceID><EQType>HeightChannelLevel</EQType><DesiredValue>{p.Height}</DesiredValue>").ConfigureAwait(false);
            await _vm.Client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetLoudness", $"<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredLoudness>{(p.Loudness ? 1 : 0)}</DesiredLoudness>").ConfigureAwait(false);
            await _vm.Client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetEQ", $"<InstanceID>0</InstanceID><EQType>NightMode</EQType><DesiredValue>{(p.Night ? 1 : 0)}</DesiredValue>").ConfigureAwait(false);
            await _vm.Client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetEQ", $"<InstanceID>0</InstanceID><EQType>DialogLevel</EQType><DesiredValue>{(p.Speech ? 1 : 0)}</DesiredValue>").ConfigureAwait(false);
            applied["preset"] = p.Name;
        }

        var bass = GetInt(args, "bass");
        if (bass != null)
        {
            int v = Math.Clamp(bass.Value, -10, 10);
            await _vm.Client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetBass", $"<InstanceID>0</InstanceID><DesiredBass>{v}</DesiredBass>").ConfigureAwait(false);
            applied["bass"] = v;
        }
        var treble = GetInt(args, "treble");
        if (treble != null)
        {
            int v = Math.Clamp(treble.Value, -10, 10);
            await _vm.Client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetTreble", $"<InstanceID>0</InstanceID><DesiredTreble>{v}</DesiredTreble>").ConfigureAwait(false);
            applied["treble"] = v;
        }
        var height = GetInt(args, "height");
        if (height != null)
        {
            int v = Math.Clamp(height.Value, -10, 10);
            await _vm.Client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetEQ", $"<InstanceID>0</InstanceID><EQType>HeightChannelLevel</EQType><DesiredValue>{v}</DesiredValue>").ConfigureAwait(false);
            applied["height"] = v;
        }
        var dialog = GetInt(args, "dialog_sync");
        if (dialog != null)
        {
            int v = Math.Clamp(dialog.Value, 0, 5);
            await _vm.Client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetEQ", $"<InstanceID>0</InstanceID><EQType>AudioDelay</EQType><DesiredValue>{v}</DesiredValue>").ConfigureAwait(false);
            applied["dialog_sync"] = v;
        }
        var loud = GetNullableBool(args, "loudness");
        if (loud != null)
        {
            await _vm.Client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetLoudness", $"<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredLoudness>{(loud.Value ? 1 : 0)}</DesiredLoudness>").ConfigureAwait(false);
            applied["loudness"] = loud.Value;
        }
        var night = GetNullableBool(args, "night_mode");
        if (night != null)
        {
            await _vm.Client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetEQ", $"<InstanceID>0</InstanceID><EQType>NightMode</EQType><DesiredValue>{(night.Value ? 1 : 0)}</DesiredValue>").ConfigureAwait(false);
            applied["night_mode"] = night.Value;
        }
        var speech = GetNullableBool(args, "speech_enhancement");
        if (speech != null)
        {
            await _vm.Client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetEQ", $"<InstanceID>0</InstanceID><EQType>DialogLevel</EQType><DesiredValue>{(speech.Value ? 1 : 0)}</DesiredValue>").ConfigureAwait(false);
            applied["speech_enhancement"] = speech.Value;
        }

        _ = _vm.RefreshAsync(fullOverride: true);
        return (true, new { ok = true, applied });
    }

    private async Task<(bool, object)> ExecuteAudioRouteAsync(JsonObject args)
    {
        var applied = new Dictionary<string, object>();
        var output = GetString(args, "output");
        if (!string.IsNullOrWhiteSpace(output))
        {
            var audio = WindowsAudioHelper.Inspect(_vm.KeepAliveRunning);
            string low = output.ToLowerInvariant();
            string? targetId = low switch
            {
                "beam" or "tv" or "spdif" or "optical" => audio.SpdifDeviceId,
                "speakers" or "pc" => audio.SpeakersDeviceId,
                "headphones" or "phones" => audio.HeadphonesDeviceId,
                _ => audio.RenderDevices.FirstOrDefault(d => d.Name.Contains(output, StringComparison.OrdinalIgnoreCase))?.Id
            };
            if (string.IsNullOrEmpty(targetId))
                return (false, new { ok = false, error = "output_device_not_found", requested = output, available = audio.RenderDevices.Select(d => LanText.Sanitize(d.Name)).ToList() });

            WindowsAudioHelper.SetDefaultOutputDevice(targetId, unmuteIfSafe: low is "headphones" or "phones", pinNonBtMicIfBt: true);
            _vm.LinkEngine.NotifyDefaultOutputChanged();
            applied["output"] = audio.RenderDevices.FirstOrDefault(d => d.Id == targetId)?.Name ?? output;
        }

        bool wantsSpeaker = GetBool(args, "ungroup", false) || GetBool(args, "optical_tv", false);
        if (wantsSpeaker && string.IsNullOrWhiteSpace(_vm.Client.Ip))
            return (false, new { ok = false, error = "sonos_not_configured", applied, hint = "Run beam_discover first." });

        if (GetBool(args, "ungroup", false) && !string.IsNullOrWhiteSpace(_vm.Client.Ip))
        {
            await _vm.Client.SoapAsync("/MediaRenderer/AVTransport/Control", "AVTransport", "BecomeCoordinatorOfStandaloneGroup", "<InstanceID>0</InstanceID>").ConfigureAwait(false);
            applied["ungrouped"] = true;
        }

        if (GetBool(args, "optical_tv", false) && !string.IsNullOrWhiteSpace(_vm.Client.Ip))
        {
            if (string.IsNullOrWhiteSpace(_vm.Client.Rincon))
                await _vm.Client.PollSnapshotAsync(full: false).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(_vm.Client.Rincon))
            {
                await _vm.Client.SoapAsync("/MediaRenderer/AVTransport/Control", "AVTransport", "BecomeCoordinatorOfStandaloneGroup", "<InstanceID>0</InstanceID>").ConfigureAwait(false);
                var uri = SonosUpnpClient.OpticalUri(_vm.Client.Rincon);
                await _vm.Client.SoapAsync("/MediaRenderer/AVTransport/Control", "AVTransport", "SetAVTransportURI",
                    $"<InstanceID>0</InstanceID><CurrentURI>{uri}</CurrentURI><CurrentURIMetaData></CurrentURIMetaData>").ConfigureAwait(false);
                await _vm.Client.SoapAsync("/MediaRenderer/AVTransport/Control", "AVTransport", "Play",
                    "<InstanceID>0</InstanceID><Speed>1</Speed>").ConfigureAwait(false);
                await _vm.Client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetEQ",
                    "<InstanceID>0</InstanceID><EQType>AudioDelay</EQType><DesiredValue>0</DesiredValue>").ConfigureAwait(false);
                applied["optical_tv"] = true;
            }
            else
            {
                return (false, new { ok = false, error = "sonos_rincon_unknown", applied, hint = "The speaker's RINCON id is unknown and it did not answer; run beam_discover, then retry." });
            }
        }

        var ka = GetString(args, "keepalive")?.ToLowerInvariant();
        if (ka == "on")
        {
            // Same answer as Beam.app: with no adapter (or one that cannot be opened) nothing is
            // switched on and the agent is told so, instead of reporting keepalive=true.
            var audio = WindowsAudioHelper.Inspect(_vm.KeepAlive.IsRunning);
            var problem = _vm.KeepAlive.Enable(audio.SpdifConnected ? audio.SpdifDeviceId : "", audio.SpdifDeviceName);
            if (problem != null)
            {
                _ = _vm.RefreshAsync(fullOverride: true);
                return (false, new { ok = false, error = "keepalive_unavailable", applied, hint = "Optical keep-alive did not start: " + problem });
            }
            applied["keepalive"] = true;
        }
        else if (ka == "off")
        {
            _vm.KeepAlive.Disable();
            applied["keepalive"] = false;
        }

        _ = _vm.RefreshAsync(fullOverride: true);
        return (true, new { ok = true, applied });
    }

    private (bool, object) ExecuteBeamLink(JsonObject args)
    {
        var action = (GetString(args, "action") ?? "status").ToLowerInvariant();
        // Secondary (client) captures everything this computer plays and sends it to the peer.
        // An agent may not start that unless the user opted in with link_allow_remote_capture.
        bool startsCapture = action switch
        {
            "swap" => _vm.LinkEngine.SwapWouldStartCapture,
            "set_mode" or "configure" => string.Equals(GetString(args, "mode"), "client", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
        if (startsCapture && !_vm.LinkEngine.AllowRemoteCapture)
        {
            return (false, new
            {
                ok = false,
                error = "capture_needs_user",
                hint = "BeamLink Secondary sends all audio this computer plays to the peer, so only the user starts it (app, CLI or Raycast). Setting link_allow_remote_capture to true in config.json lets agents and the peer start it."
            });
        }
        switch (action)
        {
            case "status":
                break;
            case "swap":
                _vm.SwapLinkRoles();
                break;
            case "pull_to_headphones":
                _vm.PullPeerToHeadphones();
                break;
            case "set_mode":
            {
                var mode = (GetString(args, "mode") ?? "").ToLowerInvariant();
                if (mode is not ("auto" or "host" or "client" or "off"))
                    return (false, new { ok = false, error = "invalid_mode", supported = new[] { "auto", "host", "client", "off" } });
                _vm.SetLinkMode(mode);
                break;
            }
            case "set_output":
            {
                var ho = (GetString(args, "host_output") ?? "").ToLowerInvariant();
                if (ho is not ("follow" or "spdif"))
                    return (false, new { ok = false, error = "invalid_host_output", supported = new[] { "follow", "spdif" } });
                _vm.SetHostOutputMode(ho);
                break;
            }
            case "configure":
            {
                var mode = GetString(args, "mode")?.ToLowerInvariant();
                if (mode is "auto" or "host" or "client" or "off") _vm.SetLinkMode(mode);
                var ho = GetString(args, "host_output")?.ToLowerInvariant();
                if (ho is "follow" or "spdif") _vm.SetHostOutputMode(ho);
                var gainPct = GetInt(args, "remote_gain");
                if (gainPct != null) _vm.LinkEngine.SetRemoteGain(Math.Clamp(gainPct.Value, 0, AgentMaxGainPercent) / 100.0);
                var muted = GetNullableBool(args, "remote_mute");
                if (muted != null) _vm.LinkEngine.SetRemoteMuted(muted.Value);
                var buf = GetInt(args, "buffer_ms");
                if (buf is 6 or 10 or 16) _vm.SetLinkBufferMs(buf.Value);
                var autoPull = GetNullableBool(args, "auto_pull_headphones");
                if (autoPull != null) _vm.SetAutoPullHeadphones(autoPull.Value);
                break;
            }
            default:
                return (false, new { ok = false, error = "invalid_action", action });
        }

        var snap = _vm.LinkEngine.GetSnapshot();
        return (true, new { ok = true, beamlink = snap, auto_pull_headphones = _vm.AutoPullHeadphones });
    }

    private (bool, object) ExecuteAndroidAudio(JsonObject args)
    {
        var action = (GetString(args, "action") ?? "status").ToLowerInvariant();
        switch (action)
        {
            case "status":
                break;
            case "start":
                _vm.PixelAudioEngine.Start();
                break;
            case "beam":
                _vm.LinkEngine.SetHostOutputMode("spdif");
                _vm.PixelAudioEngine.Start();
                if (_vm.Online && !_vm.IsTvSource) _vm.ReturnToOpticalTv();
                break;
            case "stop":
                _vm.PixelAudioEngine.Stop();
                break;
            case "toggle":
                _vm.PixelAudioEngine.Toggle();
                break;
            case "configure":
            {
                var gainPct = GetInt(args, "gain");
                if (gainPct != null) _vm.LinkEngine.SetPixelGain(Math.Clamp(gainPct.Value, 0, AgentMaxGainPercent) / 100.0);
                var muted = GetNullableBool(args, "mute");
                if (muted != null) _vm.LinkEngine.SetPixelMuted(muted.Value);
                var buf = GetInt(args, "buffer_ms");
                if (buf is 35 or 50 or 80) _vm.SetPixelBufferMs(buf.Value);
                var dup = GetNullableBool(args, "dup");
                if (dup != null) _vm.PixelAudioEngine.SetDuplicateOnPixel(dup.Value);
                var autoHp = GetNullableBool(args, "auto_on_headphones");
                if (autoHp != null) _vm.SetAutoPixelOnHeadphones(autoHp.Value);
                break;
            }
            default:
                return (false, new { ok = false, error = "invalid_action", action });
        }

        return (true, new { ok = true, android_audio = _vm.PixelAudioEngine.GetSnapshot(), auto_on_headphones = _vm.AutoPixelOnHeadphones });
    }

    private async Task<(bool, object)> ExecuteAnnounceAsync(JsonObject args)
    {
        var action = (GetString(args, "action") ?? "chime").ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(_vm.Client.Ip))
            return (false, new { ok = false, error = "sonos_not_configured", hint = "Run beam_discover first." });

        var vol = GetInt(args, "volume");
        if (vol != null)
        {
            var clamped = Math.Clamp(vol.Value, 0, 100);
            var (allowed, err) = CheckVolumeCeiling(clamped);
            if (!allowed) return (false, err!);
            await _vm.Client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetVolume",
                $"<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredVolume>{clamped}</DesiredVolume>").ConfigureAwait(false);
        }

        var autoReturn = GetNullableBool(args, "auto_return_optical");
        if (autoReturn != null)
        {
            _vm.AutoReturnToOptical = autoReturn.Value;
        }

        switch (action)
        {
            case "chime":
                _vm.PushChime();
                return (true, new { ok = true, action = "chime", auto_return_optical = _vm.AutoReturnToOptical });
            case "tts":
            {
                var text = GetString(args, "text");
                if (string.IsNullOrWhiteSpace(text))
                    return (false, new { ok = false, error = "missing_text", hint = "Provide 'text' to speak on Sonos Beam." });
                _vm.PushTts(text);
                return (true, new { ok = true, action = "tts", text, auto_return_optical = _vm.AutoReturnToOptical });
            }
            case "push_file":
                // Removed from the agent surface: agents must not be able to publish local files over HTTP.
                return (false, new { ok = false, error = "push_file_not_available", hint = "Pushing local files is only possible from the app window (drag and drop / Choose File) or the CLI (--push)." });
            case "pause":
                await _vm.Client.SoapAsync("/MediaRenderer/AVTransport/Control", "AVTransport", "Pause", "<InstanceID>0</InstanceID>").ConfigureAwait(false);
                _ = _vm.RefreshAsync(fullOverride: true);
                return (true, new { ok = true, action = "pause" });
            case "resume":
                await _vm.Client.SoapAsync("/MediaRenderer/AVTransport/Control", "AVTransport", "Play", "<InstanceID>0</InstanceID><Speed>1</Speed>").ConfigureAwait(false);
                _ = _vm.RefreshAsync(fullOverride: true);
                return (true, new { ok = true, action = "resume" });
            case "stop":
                _vm.ReturnToOpticalTv();
                return (true, new { ok = true, action = "stop", returned_to_optical = true });
            default:
                return (false, new { ok = false, error = "invalid_action", action });
        }
    }

    private async Task<(bool, object)> ExecuteHardwareAsync(JsonObject args)
    {
        var applied = new Dictionary<string, object>();
        bool hasSpeaker = !string.IsNullOrWhiteSpace(_vm.Client.Ip);

        // Checked before anything is sent, so a bad value does not leave a half-applied change.
        var sleep = GetString(args, "sleep_timer");
        string? sleepNorm = sleep == null ? null : NormalizeSleepTimer(sleep);
        if (sleepNorm != null && sleepNorm.Length > 0 && !SonosUpnpClient.IsSleepDuration(sleepNorm))
            return (false, new { ok = false, error = "invalid_sleep_timer", sleep_timer = sleep, hint = "Use off, 15m, 30m, 60m / 1h, or a duration HH:MM:SS (for example 00:45:00)." });
        bool wantsSpeaker = sleepNorm != null || !string.IsNullOrWhiteSpace(GetString(args, "rename")) ||
            new[] { "led", "buttons_locked", "ir_repeater", "ir_led_feedback", "tv_autoplay" }.Any(k => GetNullableBool(args, k) != null);
        if (wantsSpeaker && !hasSpeaker)
            return (false, new { ok = false, error = "sonos_not_configured", hint = "Run beam_discover first." });

        var led = GetNullableBool(args, "led");
        if (led != null && hasSpeaker)
        {
            await _vm.Client.SoapAsync("/DeviceProperties/Control", "DeviceProperties", "SetLEDState",
                $"<DesiredLEDState>{(led.Value ? "On" : "Off")}</DesiredLEDState>").ConfigureAwait(false);
            applied["led"] = led.Value;
        }
        var btn = GetNullableBool(args, "buttons_locked");
        if (btn != null && hasSpeaker)
        {
            await _vm.Client.SoapAsync("/DeviceProperties/Control", "DeviceProperties", "SetButtonLockState",
                $"<DesiredButtonLockState>{(btn.Value ? "On" : "Off")}</DesiredButtonLockState>").ConfigureAwait(false);
            applied["buttons_locked"] = btn.Value;
        }
        var ir = GetNullableBool(args, "ir_repeater");
        if (ir != null && hasSpeaker)
        {
            await _vm.Client.SoapAsync("/HTControl/Control", "HTControl", "SetIRRepeaterState",
                $"<DesiredIRRepeaterState>{(ir.Value ? "On" : "Off")}</DesiredIRRepeaterState>").ConfigureAwait(false);
            applied["ir_repeater"] = ir.Value;
        }
        var irLed = GetNullableBool(args, "ir_led_feedback");
        if (irLed != null && hasSpeaker)
        {
            await _vm.Client.SoapAsync("/HTControl/Control", "HTControl", "SetLEDFeedbackState",
                $"<LEDFeedbackState>{(irLed.Value ? "On" : "Off")}</LEDFeedbackState>").ConfigureAwait(false);
            applied["ir_led_feedback"] = irLed.Value;
        }
        var autoplay = GetNullableBool(args, "tv_autoplay");
        if (autoplay != null && hasSpeaker)
        {
            string uuid = autoplay.Value ? _vm.Client.Rincon : "";
            await _vm.Client.SoapAsync("/DeviceProperties/Control", "DeviceProperties", "SetAutoplayRoomUUID",
                $"<RoomUUID>{SonosUpnpClient.XmlEscape(uuid)}</RoomUUID><Source>TV</Source>").ConfigureAwait(false);
            applied["tv_autoplay"] = autoplay.Value;
        }
        if (sleepNorm != null && hasSpeaker)
        {
            string norm = sleepNorm;
            await _vm.Client.SoapAsync("/MediaRenderer/AVTransport/Control", "AVTransport", "ConfigureSleepTimer",
                $"<InstanceID>0</InstanceID><NewSleepTimerDuration>{SecurityElement.Escape(norm)}</NewSleepTimerDuration>").ConfigureAwait(false);
            applied["sleep_timer"] = string.IsNullOrEmpty(norm) ? "off" : norm;
        }
        var rename = GetString(args, "rename");
        if (!string.IsNullOrWhiteSpace(rename) && hasSpeaker)
        {
            var esc = SecurityElement.Escape(rename.Trim()) ?? rename.Trim();
            await _vm.Client.SoapAsync("/DeviceProperties/Control", "DeviceProperties", "SetZoneAttributes",
                $"<DesiredZoneName>{esc}</DesiredZoneName><DesiredIcon>x-rincon-roomicon:living</DesiredIcon><DesiredConfiguration>1</DesiredConfiguration>").ConfigureAwait(false);
            BeamConfig.Update(c => c.BeamRoom = rename.Trim());
            applied["room"] = rename.Trim();
        }
        var autoMute = GetNullableBool(args, "auto_mute_on_sleep");
        if (autoMute != null)
        {
            _vm.AutoMuteOnSleep = autoMute.Value;
            applied["auto_mute_on_sleep"] = autoMute.Value;
        }
        var capKeys = GetNullableBool(args, "capture_volume_keys");
        if (capKeys != null)
        {
            _vm.CaptureVolumeKeys = capKeys.Value;
            applied["capture_volume_keys"] = capKeys.Value;
        }

        _ = _vm.RefreshAsync(fullOverride: true);
        return (true, new { ok = true, applied });
    }

    private async Task<(bool, object)> ExecuteSceneAsync(JsonObject args)
    {
        var scene = (GetString(args, "scene") ?? "").ToLowerInvariant();
        var vol = GetInt(args, "volume");

        if (vol != null)
        {
            var (allowed, err) = CheckVolumeCeiling(Math.Clamp(vol.Value, 0, 100));
            if (!allowed) return (false, err!);
        }

        // Every sub-step is recorded; the scene reports ok only when all of them succeeded.
        var steps = new List<object>();
        bool allOk = true;
        async Task Step(string stepName, Func<Task<(bool, object)>> run)
        {
            bool ok;
            object payload;
            try { (ok, payload) = await run().ConfigureAwait(false); }
            catch (Exception ex)
            {
                if (ex is not ToolArgumentException) SpeakerErrorLog.Record($"agent beam_scene {scene} / {stepName}", ex);
                ok = false;
                payload = ToolFailure(stepName, ex);
            }
            allOk &= ok;
            steps.Add(new { step = stepName, ok, result = payload });
        }
        (bool, object) Done(string summary, int? volumeCap = null)
        {
            var result = new JsonObject { ["ok"] = allOk, ["scene"] = scene, ["summary"] = summary };
            if (volumeCap is int cap) result["volume_cap"] = cap;
            if (!allOk)
            {
                result["error"] = "scene_step_failed";
                result["hint"] = "One or more steps failed; see steps[] for what the speaker rejected. The other steps were applied.";
            }
            result["steps"] = JsonSerializer.SerializeToNode(steps, CompactJson);
            return (allOk, result);
        }

        switch (scene)
        {
            case "cinema":
                await Step("beam_audio_route", () => ExecuteAudioRouteAsync(new JsonObject { ["optical_tv"] = true, ["ungroup"] = true }));
                await Step("beam_eq_and_dsp", () => ExecuteEqAndDspAsync(new JsonObject { ["preset"] = "cinema", ["dialog_sync"] = 0 }));
                if (vol != null) await Step("beam_volume", () => ExecuteVolumeAsync(new JsonObject { ["target"] = "beam", ["action"] = "set", ["value"] = vol.Value }));
                else await Step("beam_volume", () => ExecuteVolumeAsync(new JsonObject { ["target"] = "beam", ["action"] = "unmute" }));
                return Done("Optical TV + Cinema EQ + Dialog Sync 0ms");

            case "music":
                await Step("beam_audio_route", () => ExecuteAudioRouteAsync(new JsonObject { ["optical_tv"] = true }));
                await Step("beam_eq_and_dsp", () => ExecuteEqAndDspAsync(new JsonObject { ["preset"] = "music" }));
                if (vol != null) await Step("beam_volume", () => ExecuteVolumeAsync(new JsonObject { ["target"] = "beam", ["action"] = "set", ["value"] = vol.Value }));
                return Done("Optical TV + Music EQ");

            case "late_night":
            {
                int cap = vol ?? Math.Min(18, Math.Clamp(BeamConfig.Load().AgentMaxVolume, 10, 100));
                await Step("beam_eq_and_dsp", () => ExecuteEqAndDspAsync(new JsonObject { ["preset"] = "night" }));
                var snap = await _vm.Client.PollSnapshotAsync(full: false).ConfigureAwait(false);
                if (snap.Online && (vol != null || snap.Volume > cap))
                {
                    await Step("beam_volume", () => ExecuteVolumeAsync(new JsonObject { ["target"] = "beam", ["action"] = "ramp", ["value"] = cap }));
                }
                else if (!snap.Online)
                {
                    allOk = false;
                    steps.Add(new { step = "beam_volume", ok = false, result = new { ok = false, error = "sonos_unreachable", hint = "The speaker did not answer, so the volume cap was not applied." } });
                }
                return Done("Night preset + Night Mode + Speech Enhancement + gentle volume cap", cap);
            }

            case "focus_headphones":
                await Step("beam_audio_route", () => ExecuteAudioRouteAsync(new JsonObject { ["output"] = "headphones" }));
                _vm.PullPeerToHeadphones();
                return Done("Switched to Headphones + Follow Selected + pulled Peer/Android audio into Headphones");

            case "meeting_mute":
                if (!string.IsNullOrWhiteSpace(_vm.Client.Ip))
                    await Step("beam_volume", () => ExecuteVolumeAsync(new JsonObject { ["target"] = "beam", ["action"] = "mute" }));
                _vm.LinkEngine.SetRemoteMuted(true);
                _vm.LinkEngine.SetPixelMuted(true);
                return Done("Muted Sonos Beam, BeamLink peer mix, and Android mix");

            case "stealth_hardware":
                await Step("beam_hardware", () => ExecuteHardwareAsync(new JsonObject
                {
                    ["led"] = false,
                    ["buttons_locked"] = true,
                    ["ir_repeater"] = false,
                    ["ir_led_feedback"] = false
                }));
                return Done("Status LED off, touch buttons locked, IR repeater & LED feedback off");

            case "tv_reset":
                await Step("beam_audio_route", () => ExecuteAudioRouteAsync(new JsonObject { ["optical_tv"] = true, ["ungroup"] = true }));
                await Step("beam_eq_and_dsp", () => ExecuteEqAndDspAsync(new JsonObject { ["dialog_sync"] = 0 }));
                return Done("Ungrouped, returned to Optical TV, Dialog Sync 0ms");

            default:
                return (false, new
                {
                    ok = false,
                    error = "unknown_scene",
                    scene,
                    supported = new[] { "cinema", "music", "late_night", "focus_headphones", "meeting_mute", "stealth_hardware", "tv_reset" }
                });
        }
    }

    // -----------------------------------------------------------------------
    // Snapshots, Resources, Prompts, OpenAPI & Manifest
    // -----------------------------------------------------------------------

    private async Task<object> BuildUnifiedStatusAsync(bool refreshLive)
    {
        BeamStateSnapshot? liveSnap = null;
        if (refreshLive && !string.IsNullOrWhiteSpace(_vm.Client.Ip))
        {
            try { liveSnap = await _vm.Client.PollSnapshotAsync(full: true).ConfigureAwait(false); } catch { }
        }

        var audio = WindowsAudioHelper.Inspect(_vm.KeepAliveRunning);
        var link = _vm.LinkEngine.GetSnapshot();
        var px = _vm.PixelAudioEngine.GetSnapshot();
        var cfg = BeamConfig.Load();

        return new
        {
            ok = true,
            platform = "windows",
            version = ServerVersion,
            untrusted_text = LanText.AgentNote,
            sonos = new
            {
                online = liveSnap?.Online ?? _vm.Online,
                ip = _vm.Client.Ip,
                rincon = liveSnap?.Rincon ?? _vm.Client.Rincon,
                room = LanText.Sanitize(liveSnap?.RoomName ?? _vm.RoomName, "Beam"),
                firmware = liveSnap?.Firmware ?? _vm.Firmware,
                audio_in = liveSnap?.AudioInLabel ?? _vm.AudioInLabel,
                transport = liveSnap?.TransportState ?? _vm.TransportState,
                is_tv_source = liveSnap?.IsTvSource ?? _vm.IsTvSource,
                volume = liveSnap?.Volume ?? (int)Math.Round(_vm.Volume),
                muted = liveSnap?.Muted ?? _vm.Muted,
                bass = liveSnap?.Bass ?? (int)Math.Round(_vm.Bass),
                treble = liveSnap?.Treble ?? (int)Math.Round(_vm.Treble),
                height = liveSnap?.HeightLevel ?? (int)Math.Round(_vm.HeightLevel),
                dialog_sync = liveSnap?.DialogSync ?? _vm.DialogSync,
                loudness = liveSnap?.Loudness ?? _vm.Loudness,
                night_mode = liveSnap?.NightMode ?? _vm.NightMode,
                speech_enhancement = liveSnap?.SpeechEnhancement ?? _vm.SpeechEnhancement,
                led_on = liveSnap?.LedOn ?? _vm.LedOn,
                buttons_locked = liveSnap?.ButtonsLocked ?? _vm.ButtonsLocked,
                ir_repeater = liveSnap?.IrRepeaterOn ?? _vm.IrRepeaterOn,
                ir_led_feedback = liveSnap?.IrLedFeedbackOn ?? _vm.IrLedFeedbackOn,
                tv_autoplay = liveSnap?.TvAutoplay ?? _vm.TvAutoplay,
                sleep_timer = liveSnap?.SleepTimer ?? _vm.SleepTimer
            },
            // Last 20 speaker commands that failed (window, tray or agent), newest last.
            recent_speaker_errors = SpeakerErrorLog.ForJson(),
            host_audio = new
            {
                default_device = LanText.Sanitize(audio.DefaultOutputName),
                default_short = LanText.Sanitize(audio.DefaultShortName),
                local_volume = audio.DefaultVolumePercent,
                local_muted = audio.DefaultMuted,
                is_beam_selected = audio.IsBeamSelected,
                is_headphones_selected = audio.IsHeadphonesSelected,
                spdif_connected = audio.SpdifConnected,
                spdif_device = LanText.Sanitize(audio.SpdifDeviceName),
                spdif_sample_rate = audio.SpdifSampleRate,
                spdif_bits = audio.SpdifBits,
                virtual_cable_ready = audio.HasVirtualCable,
                keepalive_running = _vm.KeepAliveRunning,
                output_devices = audio.RenderDevices.Select(d => new { Name = LanText.Sanitize(d.Name), d.IsDefault, d.IsVirtual, d.IsSpdif, d.IsHeadphones }).ToList()
            },
            beamlink = link,
            android_audio = px,
            agent_safety = new
            {
                mcp_enabled = cfg.AgentMcpEnabled,
                agent_max_volume = Math.Clamp(cfg.AgentMaxVolume, 10, 100),
                agent_max_local_volume = AgentVolumeCeiling(cfg, local: true),
                remote_token_configured = !string.IsNullOrWhiteSpace(cfg.AgentRemoteToken),
                mcp_endpoint = $"http://127.0.0.1:{_vm.StreamServer.Port}/mcp",
                events_sse = $"http://127.0.0.1:{_vm.StreamServer.Port}/api/v1/events",
                openapi = $"http://127.0.0.1:{_vm.StreamServer.Port}/openapi.json"
            }
        };
    }

    private object BuildDevicesSnapshot()
    {
        var audio = WindowsAudioHelper.Inspect(_vm.KeepAliveRunning);
        return new
        {
            ok = true,
            platform = "windows",
            untrusted_text = LanText.AgentNote,
            sonos = new { ip = _vm.Client.Ip, rincon = _vm.Client.Rincon, room = LanText.Sanitize(_vm.RoomName, "Beam"), online = _vm.Online },
            default_output = LanText.Sanitize(audio.DefaultOutputName),
            render_devices = audio.RenderDevices.Select(d => d with { Name = LanText.Sanitize(d.Name), ShortName = LanText.Sanitize(d.ShortName) }).ToList()
        };
    }

    private object BuildSanitizedConfig()
    {
        var cfg = BeamConfig.Load();
        return new
        {
            beam_ip = cfg.BeamIp,
            beam_rincon = cfg.BeamRincon,
            beam_room = LanText.Sanitize(cfg.BeamRoom, "Beam"),
            beam_model = cfg.BeamModel,
            auto_mute_on_sleep = cfg.AutoMuteOnSleep,
            auto_return_optical = cfg.AutoReturnOptical,
            capture_volume_keys = cfg.CaptureVolumeKeys,
            link_mode = cfg.LinkMode,
            link_host_output = cfg.LinkHostOutput,
            link_auto_pull_headphones = cfg.LinkAutoPullHeadphones,
            link_buffer_ms = cfg.LinkBufferMs,
            link_remote_gain = cfg.LinkRemoteGain,
            link_local_name = LanText.Sanitize(cfg.LinkLocalName),
            link_peer_name = LanText.Sanitize(cfg.LinkPeerName),
            link_peer_ip = cfg.LinkPeerIp,
            link_peer_ips = cfg.LinkPeerIps,
            link_allow_remote_capture = cfg.LinkAllowRemoteCapture,
            link_key = string.IsNullOrWhiteSpace(cfg.LinkKey) ? "" : "***REDACTED***",
            link_allow_unauthenticated = cfg.LinkAllowUnauthenticated,
            pixel_gain = cfg.PixelGain,
            pixel_muted = cfg.PixelMuted,
            pixel_buffer_ms = cfg.PixelBufferMs,
            pixel_dup = cfg.PixelDup,
            pixel_auto_on_headphones = cfg.PixelAutoOnHeadphones,
            pixel_allowed_ips = cfg.PixelAllowedIps,
            pixel_control_token = string.IsNullOrWhiteSpace(cfg.PixelControlToken) ? "" : "***REDACTED***",
            agent_mcp_enabled = cfg.AgentMcpEnabled,
            agent_max_volume = Math.Clamp(cfg.AgentMaxVolume, 10, 100),
            agent_max_local_volume = Math.Clamp(cfg.AgentMaxLocalVolume, 10, 100),
            agent_remote_token = string.IsNullOrWhiteSpace(cfg.AgentRemoteToken) ? "" : "***REDACTED***",
            allow_lan_tokens = cfg.AllowLanTokens
        };
    }

    private async Task<string?> ReadResourceAsync(string uri)
    {
        return uri switch
        {
            "beam://status" => JsonSerializer.Serialize(await BuildUnifiedStatusAsync(refreshLive: true).ConfigureAwait(false), PrettyJson),
            "beam://devices" => JsonSerializer.Serialize(BuildDevicesSnapshot(), PrettyJson),
            "beam://link" => JsonSerializer.Serialize(new { untrusted_text = LanText.AgentNote, beamlink = _vm.LinkEngine.GetSnapshot(), android_audio = _vm.PixelAudioEngine.GetSnapshot() }, PrettyJson),
            "beam://config" => JsonSerializer.Serialize(BuildSanitizedConfig(), PrettyJson),
            _ => null
        };
    }

    private object BuildAgentManifest(BeamConfigData cfg) => new
    {
        name = "Sonos Beam Control Suite & BeamLink",
        version = ServerVersion,
        platform = "windows",
        license = "MIT",
        mcp = new
        {
            streamable_http = $"http://127.0.0.1:{_vm.StreamServer.Port}/mcp",
            transport = "streamable-http",
            stdio_command = new[] { Environment.ProcessPath ?? "BeamWin.exe", "--mcp" },
            enabled = cfg.AgentMcpEnabled,
            protocols = SupportedProtocols.ToArray()
        },
        rest = new
        {
            base_url = $"http://127.0.0.1:{_vm.StreamServer.Port}/api/v1",
            openapi = $"http://127.0.0.1:{_vm.StreamServer.Port}/openapi.json",
            events_sse = $"http://127.0.0.1:{_vm.StreamServer.Port}/api/v1/events"
        },
        safety = new
        {
            loopback_only_default = true,
            local_auth = "Authorization: Bearer <contents of local-token next to config.json>",
            browser_origin_blocked = true,
            agent_max_volume = Math.Clamp(cfg.AgentMaxVolume, 10, 100)
        }
    };

    private static JsonArray BuildToolsList()
    {
        // Every tool that changes state is destructiveHint=true, so MCP clients ask the user before
        // running it instead of treating it as safe to auto-approve. openWorldHint marks tools
        // that reach other devices on the network (LAN scan, peer PC, phone).
        JsonObject Tool(string name, string title, string desc, JsonObject props, string[]? required, bool readOnly, bool idempotent, bool openWorld = false)
        {
            var schema = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = props
            };
            if (required is { Length: > 0 })
            {
                var reqArr = new JsonArray();
                foreach (var r in required) reqArr.Add(r);
                schema["required"] = reqArr;
            }
            return new JsonObject
            {
                ["name"] = name,
                ["title"] = title,
                ["description"] = desc,
                ["inputSchema"] = schema,
                ["annotations"] = new JsonObject
                {
                    ["title"] = title,
                    ["readOnlyHint"] = readOnly,
                    ["destructiveHint"] = !readOnly,
                    ["idempotentHint"] = idempotent,
                    ["openWorldHint"] = openWorld
                }
            };
        }

        JsonObject Prop(string type, string desc, string[]? enumVals = null)
        {
            var o = new JsonObject { ["type"] = type, ["description"] = desc };
            if (enumVals != null)
            {
                var arr = new JsonArray();
                foreach (var e in enumVals) arr.Add(e);
                o["enum"] = arr;
            }
            return o;
        }

        return new JsonArray
        {
            Tool("beam_status", "Get Unified Audio & Sonos Status",
                "Fetch a complete live snapshot of Sonos Beam (online, volume, mute, audio format, EQ, sleep timer), local OS audio outputs, BeamLink dual-PC status, Android audio stream, and agent safety caps.",
                new JsonObject { ["refresh"] = Prop("boolean", "Live-poll Sonos UPnP before returning (default true).") },
                null, readOnly: true, idempotent: true),

            Tool("beam_discover", "Discover or Pin Sonos Beam",
                "Scan the local LAN via SSDP and TCP :1400 for Sonos speakers, or pin a speaker manually via set_ip.",
                new JsonObject
                {
                    ["pin"] = Prop("boolean", "true: pin the best-ranked speaker found, replacing the configured one. false: list only. Omitted: only the configured speaker is followed to a new IP (the best match is pinned on first run)."),
                    ["set_ip"] = Prop("string", "IPv4 address of a speaker to verify and pin directly: private (10/8, 172.16/12, 192.168/16), link-local or on this computer's LAN subnet. Host names are refused.")
                },
                null, readOnly: false, idempotent: true, openWorld: true),

            Tool("beam_volume", "Control Volume & Mute",
                "Get, set, step (+/- delta), smoothly ramp volume, or mute/unmute/toggle. Supports 'active' (context-aware), 'beam' (Sonos), or 'local' (Headphones/PC Speakers). Raising the volume is capped at agent_max_volume (and agent_max_local_volume for 'local'); agents cannot override the cap.",
                new JsonObject
                {
                    ["action"] = Prop("string", "Volume operation to perform.", new[] { "get", "set", "step", "ramp", "mute", "unmute", "toggle_mute" }),
                    ["target"] = Prop("string", "Target endpoint (default: active).", new[] { "active", "beam", "local" }),
                    ["value"] = Prop("integer", "Target volume 0-100 (for set/ramp) or signed delta like 5 / -5 (for step).")
                },
                new[] { "action" }, readOnly: false, idempotent: false),

            Tool("beam_eq_and_dsp", "Configure EQ Presets & DSP",
                "Apply a named EQ preset and/or batch-update Bass, Treble, Height, Dialog Sync, Loudness, Night Mode, and Speech Enhancement in one call.",
                new JsonObject
                {
                    ["preset"] = Prop("string", "Named EQ preset.", new[] { "flat", "music", "cinema", "night", "voice" }),
                    ["bass"] = Prop("integer", "Bass level (-10 to +10)."),
                    ["treble"] = Prop("integer", "Treble level (-10 to +10)."),
                    ["height"] = Prop("integer", "Atmos Height channel level (-10 to +10)."),
                    ["dialog_sync"] = Prop("integer", "TV Dialog Sync delay (0 to 5; 0 = minimum latency)."),
                    ["loudness"] = Prop("boolean", "Enable/disable Loudness compensation."),
                    ["night_mode"] = Prop("boolean", "Enable/disable Night Sound dynamic range compression."),
                    ["speech_enhancement"] = Prop("boolean", "Enable/disable Speech Enhancement.")
                },
                null, readOnly: false, idempotent: true),

            Tool("beam_audio_route", "Switch Audio Output & Optical TV",
                "Switch desktop default audio output (beam/headphones/speakers/device name), return Sonos Beam to Optical TV input, toggle optical keep-alive, or ungroup multi-room delay.",
                new JsonObject
                {
                    ["output"] = Prop("string", "Desktop output shortcut ('beam', 'headphones', 'speakers') or partial device name."),
                    ["optical_tv"] = Prop("boolean", "Switch Sonos Beam back to TV/Optical input and set Dialog Sync = 0."),
                    ["keepalive"] = Prop("string", "Control 48 kHz silent optical keep-alive.", new[] { "on", "off" }),
                    ["ungroup"] = Prop("boolean", "Ungroup Sonos Beam into a standalone coordinator to eliminate multi-room buffering.")
                },
                null, readOnly: false, idempotent: true),

            Tool("beam_link", "Control BeamLink Dual-PC Bridge",
                "Inspect or control symmetrical dual-PC UDP PCM audio streaming (swap Primary/Secondary roles, mode, Follow Selected vs Pin Beam, pull peer into Headphones, peer mix gain/mute/buffer).",
                new JsonObject
                {
                    ["action"] = Prop("string", "BeamLink action.", new[] { "status", "set_mode", "swap", "set_output", "pull_to_headphones", "configure" }),
                    ["mode"] = Prop("string", "Role mode.", new[] { "auto", "host", "client", "off" }),
                    ["host_output"] = Prop("string", "Primary output routing.", new[] { "follow", "spdif" }),
                    ["remote_gain"] = Prop("integer", "Peer audio mix gain percentage (0-100 for agents)."),
                    ["remote_mute"] = Prop("boolean", "Mute/unmute incoming peer audio mix."),
                    ["buffer_ms"] = Prop("integer", "Jitter buffer target in ms (6, 10, or 16)."),
                    ["auto_pull_headphones"] = Prop("boolean", "Auto-claim Primary (Follow Selected) when Headphones are plugged in/selected and return to Auto on unplug.")
                },
                new[] { "action" }, readOnly: false, idempotent: true, openWorld: true),

            Tool("beam_android_audio", "Control Android / Pixel Audio Mixer",
                "Start, stop, toggle, or configure raw 48 kHz stereo PCM audio streaming from a connected Android/Pixel device.",
                new JsonObject
                {
                    ["action"] = Prop("string", "Android audio action.", new[] { "status", "start", "beam", "stop", "toggle", "configure" }),
                    ["gain"] = Prop("integer", "Android audio mix gain percentage (0-100 for agents)."),
                    ["mute"] = Prop("boolean", "Mute/unmute Android audio mix."),
                    ["buffer_ms"] = Prop("integer", "Adaptive jitter buffer target in ms (35, 50, or 80)."),
                    ["dup"] = Prop("boolean", "Also play audio on the phone speaker while streaming."),
                    ["auto_on_headphones"] = Prop("boolean", "Auto-stream Pixel audio into Headphones when Headphones are plugged in/selected (stops on unplug).")
                },
                new[] { "action" }, readOnly: false, idempotent: true, openWorld: true),

            Tool("beam_announce", "Play Chime or TTS Announcement",
                "Play a harmonic chime or speak a TTS notification through Sonos Beam (with automatic return to Optical TV), or pause/resume/stop that playback.",
                new JsonObject
                {
                    ["action"] = Prop("string", "Playback/announcement action.", new[] { "chime", "tts", "pause", "resume", "stop" }),
                    ["text"] = Prop("string", "Text to speak aloud via TTS (for action='tts')."),
                    ["volume"] = Prop("integer", "Optional announcement volume 0-100 (capped at agent_max_volume)."),
                    ["auto_return_optical"] = Prop("boolean", "Automatically return Sonos Beam to Optical TV when finished (default true).")
                },
                new[] { "action" }, readOnly: false, idempotent: false),

            Tool("beam_hardware", "Configure Speaker Hardware & Automation",
                "Control Sonos Beam Status LED, Touch Button Lock, IR Repeater, IR LED Feedback, TV Autoplay, Sleep Timer, room rename, Auto-Mute on Sleep, and Capture Volume Keys.",
                new JsonObject
                {
                    ["led"] = Prop("boolean", "Status LED on/off."),
                    ["buttons_locked"] = Prop("boolean", "Lock/unlock top capacitive touch buttons."),
                    ["ir_repeater"] = Prop("boolean", "IR repeater on/off."),
                    ["ir_led_feedback"] = Prop("boolean", "IR LED feedback on/off."),
                    ["tv_autoplay"] = Prop("boolean", "Auto-switch to TV/Optical input on audio signal."),
                    ["sleep_timer"] = Prop("string", "Sleep timer duration ('off', '15m', '30m', '60m', or 'HH:MM:SS')."),
                    ["rename"] = Prop("string", "Rename the Sonos room."),
                    ["auto_mute_on_sleep"] = Prop("boolean", "Auto-mute Sonos Beam when this computer sleeps."),
                    ["capture_volume_keys"] = Prop("boolean", "Capture global volume keys / rotary knob for Sonos Beam.")
                },
                null, readOnly: false, idempotent: true),

            Tool("beam_scene", "Apply High-Level Audio Scene",
                "Execute a multi-step audio macro in one call: cinema, music, late_night, focus_headphones, meeting_mute, stealth_hardware, or tv_reset.",
                new JsonObject
                {
                    ["scene"] = Prop("string", "Scene macro name.", new[] { "cinema", "music", "late_night", "focus_headphones", "meeting_mute", "stealth_hardware", "tv_reset" }),
                    ["volume"] = Prop("integer", "Optional target volume 0-100 (capped at agent_max_volume).")
                },
                new[] { "scene" }, readOnly: false, idempotent: true)
        };
    }

    private static JsonArray BuildResourcesList() => new()
    {
        new JsonObject { ["uri"] = "beam://status", ["name"] = "Live Unified Status", ["description"] = "Complete live Sonos Beam, desktop audio, BeamLink, and Android mixer state.", ["mimeType"] = "application/json" },
        new JsonObject { ["uri"] = "beam://devices", ["name"] = "Audio Devices", ["description"] = "Local desktop audio outputs and pinned Sonos speaker info.", ["mimeType"] = "application/json" },
        new JsonObject { ["uri"] = "beam://link", ["name"] = "BeamLink & Android Telemetry", ["description"] = "Dual-PC UDP RTT, jitter buffer, active route, RMS meters, and Android audio status.", ["mimeType"] = "application/json" },
        new JsonObject { ["uri"] = "beam://config", ["name"] = "Sanitized Configuration", ["description"] = "Current ~/.config/sonos-beam/config.json with tokens redacted.", ["mimeType"] = "application/json" }
    };

    private static JsonArray BuildPromptsList() => new()
    {
        new JsonObject { ["name"] = "movie-night", ["description"] = "Prepare Sonos Beam and desktop routing for a movie (Optical TV, Cinema EQ, Dialog Sync 0ms, verify Dolby/PCM signal)." },
        new JsonObject { ["name"] = "late-night-listening", ["description"] = "Engage Night Sound & Speech Enhancement, gently cap volume, or pull dual-PC audio into Headphones." },
        new JsonObject { ["name"] = "diagnose-audio", ["description"] = "Run a comprehensive local diagnostic across Sonos UPnP, USB SPDIF 48 kHz lock, BeamLink RTT/underruns, and Android audio." },
        new JsonObject
        {
            ["name"] = "announce",
            ["description"] = "Speak a clear voice announcement on Sonos Beam and automatically return to Optical TV.",
            ["arguments"] = new JsonArray
            {
                new JsonObject { ["name"] = "message", ["description"] = "Text to announce aloud.", ["required"] = true }
            }
        }
    };

    private static JsonObject? GetPrompt(string name, JsonObject args)
    {
        string? text = name switch
        {
            "movie-night" =>
                "Check beam_status first, then apply the 'cinema' scene via beam_scene. Verify the Sonos Beam audio_in reports Stereo PCM 2.0 or Dolby (not Silence), and report the final volume and active BeamLink route.",
            "late-night-listening" =>
                "Inspect beam_status. If the user is on Speakers/Beam, apply beam_scene(scene='late_night') to engage Night Mode + Speech Enhancement and cap volume softly; if headphones are connected, offer beam_scene(scene='focus_headphones').",
            "diagnose-audio" =>
                "Read beam://status and beam://link. Diagnose: (1) Sonos UPnP reachability & TV/Optical lock (and recent_speaker_errors: commands the speaker refused), (2) USB SPDIF 48 kHz connection & keep-alive, (3) BeamLink peer RTT, active route, and underrun count, (4) Android audio bridge status. Summarize any faults with exact fixes.",
            "announce" =>
                $"Deliver a clear, non-destructive announcement via beam_announce(action='tts', text=\"{(GetString(args, "message") ?? "Hello from your AI assistant.").Replace("\"", "'")}\", auto_return_optical=true).",
            _ => null
        };
        if (text == null) return null;
        return new JsonObject
        {
            ["description"] = $"Sonos Beam workflow: {name}",
            ["messages"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonObject { ["type"] = "text", ["text"] = text }
                }
            }
        };
    }

    private object BuildOpenApiSchema() => new
    {
        openapi = "3.1.0",
        info = new
        {
            title = "Sonos Beam Control Suite & BeamLink Local Agent API",
            version = ServerVersion,
            description = "Zero-cloud local HTTP REST, SSE, and Streamable HTTP MCP API for Sonos Beam Gen 2, dual-PC BeamLink, and Android audio."
        },
        servers = new[] { new { url = $"http://127.0.0.1:{_vm.StreamServer.Port}" } },
        paths = new Dictionary<string, object>
        {
            ["/mcp"] = new { post = new { summary = "MCP Streamable HTTP JSON-RPC 2.0 endpoint (tools, resources, prompts)" }, delete = new { summary = "End the MCP session" } },
            ["/api/v1/status"] = new { get = new { summary = "Unified live JSON status (Sonos + Host Audio + BeamLink + Android + Safety)" } },
            ["/api/v1/devices"] = new { get = new { summary = "Local desktop audio outputs and pinned Sonos speaker" } },
            ["/api/v1/config"] = new { get = new { summary = "Sanitized ~/.config/sonos-beam/config.json (tokens redacted)" } },
            ["/api/v1/events"] = new { get = new { summary = "Server-Sent Events (SSE) real-time status push stream" } },
            ["/api/v1/sonos/volume"] = new { post = new { summary = "Control volume/mute/ramp (respects agent_max_volume)" } },
            ["/api/v1/sonos/dsp"] = new { post = new { summary = "Apply EQ preset or batch-update DSP settings" } },
            ["/api/v1/sonos/discover"] = new { post = new { summary = "Discover or pin Sonos speaker" } },
            ["/api/v1/sonos/hardware"] = new { post = new { summary = "Configure LED, button lock, IR, sleep timer, room name" } },
            ["/api/v1/audio/route"] = new { post = new { summary = "Switch desktop output, Optical TV, keep-alive, or ungroup" } },
            ["/api/v1/link"] = new { post = new { summary = "Control dual-PC BeamLink roles, routing, mix gain, and jitter buffer" } },
            ["/api/v1/android"] = new { post = new { summary = "Control Android/Pixel 48 kHz raw-PCM audio mixer" } },
            ["/api/v1/announce"] = new { post = new { summary = "Play harmonic chime or TTS voice announcement" } },
            ["/api/v1/scene"] = new { post = new { summary = "Run 1-call high-level scene macro (cinema, late_night, focus_headphones, etc.)" } }
        }
    };

    // -----------------------------------------------------------------------
    // Native Stdio MCP Runner (`BeamWin.exe --mcp`) & Config Snippet Generator
    // -----------------------------------------------------------------------

    public static string FormatMcpClientConfig(string client = "http")
    {
        var exe = Environment.ProcessPath ?? "BeamWin.exe";
        string c = (client ?? "http").Trim().ToLowerInvariant();
        return c switch
        {
            "claude" or "stdio" => JsonSerializer.Serialize(new
            {
                mcpServers = new Dictionary<string, object>
                {
                    ["sonos-beam"] = new { command = exe, args = new[] { "--mcp" } }
                }
            }, PrettyJson),
            "python" => JsonSerializer.Serialize(new
            {
                mcpServers = new Dictionary<string, object>
                {
                    ["sonos-beam"] = PythonStdioServer()
                }
            }, PrettyJson),
            "vscode" => JsonSerializer.Serialize(new
            {
                servers = new Dictionary<string, object>
                {
                    ["sonos-beam"] = new { type = "http", url = "http://127.0.0.1:18420/mcp", headers = LocalAuthHeaders() }
                }
            }, PrettyJson),
            _ => JsonSerializer.Serialize(new
            {
                mcpServers = new Dictionary<string, object>
                {
                    ["sonos-beam"] = new { url = "http://127.0.0.1:18420/mcp", headers = LocalAuthHeaders() }
                }
            }, PrettyJson)
        };
    }

    /// <summary>
    /// The `python` stdio config: an absolute path to mcp\sonos_beam_mcp.py (MCP clients start servers in
    /// their own working directory, so a relative path does not resolve) and the `py` launcher when it is
    /// on PATH (`python3` usually is not on Windows), else `python`.
    /// </summary>
    private static object PythonStdioServer()
    {
        string script = FindMcpScript() ?? @"<absolute path to sonos-beam>\mcp\sonos_beam_mcp.py";
        return FindOnPath("py.exe") != null
            ? new { command = "py", args = new[] { "-3", script } }
            : new { command = "python", args = new[] { script } };
    }

    /// <summary>
    /// mcp\sonos_beam_mcp.py next to BeamWin.exe (copied there by the build and publish), else the
    /// checkout a development build runs from (bin\Release\net10.0-windows or publish under
    /// windows\BeamWin). Null when neither exists.
    /// </summary>
    internal static string? FindMcpScript()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int depth = 0; dir != null && depth < 6; depth++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "mcp", "sonos_beam_mcp.py");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static string? FindOnPath(string fileName)
    {
        foreach (var part in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(part.Trim().Trim('"'), fileName);
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException) { }
        }
        return null;
    }

    /// <summary>
    /// Authorization header for HTTP MCP client configs: the local secret when BeamWin has created it,
    /// otherwise a placeholder that says where it will be. The stdio configs need no secret.
    /// </summary>
    private static Dictionary<string, string> LocalAuthHeaders() => new()
    {
        ["Authorization"] = LocalControlGuard.LocalAuthorizationHeader()
            ?? $"Bearer <start BeamWin once, then paste the contents of {LocalControlGuard.LocalTokenPath}>"
    };

    /// <summary>
    /// Whether SONOS_BEAM_TOKEN may be sent to <paramref name="baseUri"/>: over HTTPS, to loopback or to a
    /// Tailscale address / *.ts.net name, or anywhere when SONOS_BEAM_ALLOW_LAN_TOKEN=1.
    /// </summary>
    private static bool RemoteTokenAllowed(Uri? baseUri)
    {
        if (Environment.GetEnvironmentVariable("SONOS_BEAM_ALLOW_LAN_TOKEN")?.Trim() == "1") return true;
        if (baseUri == null) return false;
        if (baseUri.Scheme == Uri.UriSchemeHttps || baseUri.IsLoopback) return true;
        string host = baseUri.IdnHost.TrimEnd('.').ToLowerInvariant();
        if (host.EndsWith(".ts.net", StringComparison.Ordinal)) return true;
        return IPAddress.TryParse(host.Trim('[', ']'), out var ip) && LocalControlGuard.IsTailscaleAddress(ip);
    }

    public static async Task<int> RunStdioMcpAsync()
    {
        using var stdin = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
        using var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = true };
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        string baseUrl = Environment.GetEnvironmentVariable("SONOS_BEAM_URL")?.TrimEnd('/') ?? "http://127.0.0.1:18420";
        // SONOS_BEAM_TOKEN is the agent_remote_token for a remote desktop; local calls use the local
        // secret, which is never sent anywhere but loopback.
        string? remoteToken = Environment.GetEnvironmentVariable("SONOS_BEAM_TOKEN")?.Trim();
        bool baseIsLoopback = Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri) && baseUri.IsLoopback;
        if (!string.IsNullOrEmpty(remoteToken) && !RemoteTokenAllowed(baseUri))
        {
            // Plain HTTP to a LAN host would expose the token to any on-path observer (and the desktop
            // app refuses it there by default).
            Console.Error.WriteLine($"sonos-beam: not sending SONOS_BEAM_TOKEN over plain HTTP to {baseUrl}; use Tailscale or HTTPS, or set SONOS_BEAM_ALLOW_LAN_TOKEN=1");
            remoteToken = null;
        }
        if (!string.IsNullOrEmpty(remoteToken)) http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer " + remoteToken);
        // The local secret goes only to a loopback server that first proves it holds the same secret
        // (another program could own the port while BeamWin is not running).
        string? localAuth = string.IsNullOrEmpty(remoteToken) && baseIsLoopback ? LocalControlGuard.LocalAuthorizationHeader() : null;
        bool proofWarned = false;
        string? line;
        while ((line = await stdin.ReadLineAsync().ConfigureAwait(false)) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonObject? req;
            try { req = JsonNode.Parse(line) as JsonObject; }
            catch
            {
                await stdout.WriteLineAsync(Encoding.UTF8.GetString(JsonRpcErrorBytes(null, -32700, "Parse error"))).ConfigureAwait(false);
                continue;
            }
            if (req == null) continue;

            // Fast-path: proxy to live BeamWin tray server (:18420/mcp)
            try
            {
                if (localAuth != null && !await LocalControlGuard.VerifyLocalServerAsync(http, baseUrl).ConfigureAwait(false))
                {
                    if (!proofWarned)
                    {
                        proofWarned = true;
                        Console.Error.WriteLine("sonos-beam: " + LocalControlGuard.ServerProofFailedMessage + " Using the standalone fallback.");
                    }
                    throw new InvalidOperationException("server proof failed");
                }
                using var content = new StringContent(line, Encoding.UTF8, "application/json");
                using var postReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/mcp") { Content = content };
                if (localAuth != null) postReq.Headers.TryAddWithoutValidation("Authorization", localAuth);
                using var resp = await http.SendAsync(postReq).ConfigureAwait(false);
                if (resp.StatusCode == HttpStatusCode.Accepted) continue;
                var respText = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                var reply = ProxiedStdioReply(req, (int)resp.StatusCode, respText);
                if (reply != null)
                {
                    await stdout.WriteLineAsync(reply).ConfigureAwait(false);
                }
                continue;
            }
            catch
            {
                // Standalone fallback when tray app is closed
            }

            if (!req.ContainsKey("id") || (NodeString(req["method"]) ?? "").StartsWith("notifications/", StringComparison.Ordinal))
                continue;

            JsonObject? fallback;
            try
            {
                fallback = await HandleStandaloneStdioRpcAsync(req).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // One failed request (speaker offline, bad argument) must not end the session.
                fallback = JsonRpcError(req["id"]?.DeepClone(), -32603, ex.Message);
            }
            if (fallback != null)
            {
                await stdout.WriteLineAsync(fallback.ToJsonString(CompactJson)).ConfigureAwait(false);
            }
        }
        return 0;
    }

    /// <summary>
    /// The stdout line for a tray /mcp answer, or null when nothing is owed. JSON-RPC bodies pass
    /// through. The tray answers the kill switch (503), refused credentials (401/403) and similar with
    /// a plain {"ok":false,"error":...} body that has no jsonrpc or id, which an MCP client cannot match
    /// to its request, so those become a JSON-RPC error for the request's id. Notifications get no reply.
    /// </summary>
    internal static string? ProxiedStdioReply(JsonObject req, int status, string? body)
    {
        string text = (body ?? "").Trim();
        if (status == 202 || text.Length == 0) return null;
        JsonNode? parsed = null;
        try { parsed = JsonNode.Parse(text); } catch { }
        if (parsed is JsonObject po && NodeString(po["jsonrpc"]) == "2.0") return text;
        if (parsed is JsonArray pa && pa.Count > 0 && pa.All(n => n is JsonObject o && NodeString(o["jsonrpc"]) == "2.0")) return text;
        if (!req.ContainsKey("id")) return null;
        string message = $"Sonos Beam desktop app answered HTTP {status}";
        if (parsed is JsonObject eo)
        {
            string? detail = NodeString(eo["error"]) ?? NodeString(eo["message"]);
            if (!string.IsNullOrEmpty(detail)) message = $"{detail} (HTTP {status})";
        }
        var err = JsonRpcError(req["id"]?.DeepClone(), -32000, message);
        ((JsonObject)err["error"]!)["data"] = parsed?.DeepClone() ?? JsonValue.Create(text.Length > 2000 ? text[..2000] : text);
        return err.ToJsonString(CompactJson);
    }

    private static async Task<JsonObject?> HandleStandaloneStdioRpcAsync(JsonObject req)
    {
        var method = NodeString(req["method"]) ?? "";
        var idNode = req["id"]?.DeepClone();
        var paramObj = req["params"] as JsonObject ?? new JsonObject();

        switch (method)
        {
            case "initialize":
            {
                var reqVer = NodeString(paramObj["protocolVersion"]) ?? "2025-11-25";
                var negotiated = SupportedProtocols.Contains(reqVer) ? reqVer : "2025-11-25";
                return JsonRpcResult(idNode, new JsonObject
                {
                    ["protocolVersion"] = negotiated,
                    ["capabilities"] = new JsonObject
                    {
                        ["tools"] = new JsonObject { ["listChanged"] = false },
                        ["resources"] = new JsonObject { ["subscribe"] = false, ["listChanged"] = false },
                        ["prompts"] = new JsonObject { ["listChanged"] = false }
                    },
                    ["serverInfo"] = new JsonObject { ["name"] = "sonos-beam-standalone", ["version"] = ServerVersion }
                });
            }
            case "ping":
                return JsonRpcResult(idNode, new JsonObject());
            case "tools/list":
                return JsonRpcResult(idNode, new JsonObject { ["tools"] = BuildToolsList() });
            case "resources/list":
                return JsonRpcResult(idNode, new JsonObject { ["resources"] = BuildResourcesList() });
            case "prompts/list":
                return JsonRpcResult(idNode, new JsonObject { ["prompts"] = BuildPromptsList() });
            case "prompts/get":
            {
                var pr = GetPrompt(NodeString(paramObj["name"]) ?? "", paramObj["arguments"] as JsonObject ?? new JsonObject());
                return pr != null ? JsonRpcResult(idNode, pr) : JsonRpcError(idNode, -32602, "Unknown prompt");
            }
            case "tools/call":
            {
                var toolName = NodeString(paramObj["name"]) ?? "";
                var args = paramObj["arguments"] as JsonObject ?? new JsonObject();
                bool ok;
                object payload;
                try { (ok, payload) = await ExecuteStandaloneToolAsync(toolName, args).ConfigureAwait(false); }
                catch (Exception ex)
                {
                    if (ex is not ToolArgumentException) SpeakerErrorLog.Record($"agent {toolName}", ex);
                    (ok, payload) = (false, ToolFailure(toolName, ex));
                }
                var node = JsonSerializer.SerializeToNode(payload, CompactJson);
                return JsonRpcResult(idNode, new JsonObject
                {
                    ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = node?.ToJsonString(PrettyJson) ?? "{}" } },
                    ["structuredContent"] = node,
                    ["isError"] = !ok
                });
            }
            default:
                return JsonRpcError(idNode, -32601, $"Standalone mode does not support method '{method}' — start BeamWin.exe --tray for full features.");
        }
    }

    private static async Task<(bool, object)> ExecuteStandaloneToolAsync(string name, JsonObject args)
    {
        var cfg = BeamConfig.Load();
        // Same kill switch as the tray app's /mcp (503 agent_mcp_disabled): nothing reaches the
        // speaker or config.json while agents are switched off. A corrupt config loads as off.
        if (!cfg.AgentMcpEnabled)
        {
            return (false, new
            {
                ok = false,
                error = "agent_mcp_disabled",
                tool = name,
                hint = "AI agent access is switched off (agent_mcp_enabled=false). Turn on 'AI Agent / MCP' in the BeamWin Hardware tab or set agent_mcp_enabled=true in ~/.config/sonos-beam/config.json."
            });
        }
        var client = new SonosUpnpClient(cfg.BeamIp, cfg.BeamRincon);
        if (name == "beam_discover")
        {
            var found = await SonosDiscovery.DiscoverAsync(cfg.BeamIp).ConfigureAwait(false);
            var chosen = SonosDiscovery.SelectSpeaker(found, cfg.BeamRincon, cfg.BeamIp, GetNullableBool(args, "pin"));
            if (chosen != null)
            {
                BeamConfig.Update(c => { c.BeamIp = chosen.Ip; c.BeamRincon = chosen.Rincon; c.BeamRoom = chosen.Room; c.BeamModel = chosen.Model; });
            }
            return (true, new { ok = true, standalone = true, speakers = found, pinned = chosen });
        }
        if (name == "beam_status")
        {
            var snap = !string.IsNullOrWhiteSpace(client.Ip) ? await client.PollSnapshotAsync(full: true).ConfigureAwait(false) : new BeamStateSnapshot();
            var audio = WindowsAudioHelper.Inspect(false);
            // Same cleaning as the tray server: the speaker's current URI can be set by any LAN host,
            // and device names come from drivers and Bluetooth peers.
            snap.CurrentUri = LanText.Sanitize(snap.CurrentUri, "", 256);
            audio.DefaultOutputName = LanText.Sanitize(audio.DefaultOutputName);
            audio.SpdifDeviceName = LanText.Sanitize(audio.SpdifDeviceName);
            audio.SpeakersDeviceName = LanText.Sanitize(audio.SpeakersDeviceName);
            audio.HeadphonesDeviceName = LanText.Sanitize(audio.HeadphonesDeviceName);
            audio.VirtualCableDeviceName = LanText.Sanitize(audio.VirtualCableDeviceName);
            audio.RenderDevices = audio.RenderDevices.Select(d => d with { Name = LanText.Sanitize(d.Name), ShortName = LanText.Sanitize(d.ShortName) }).ToList();
            return (true, new { ok = true, standalone = true, tray_running = false, untrusted_text = LanText.AgentNote, sonos = snap, host_audio = audio, hint = "Launch BeamWin.exe --tray for BeamLink, Android audio, SSE events, and live Chime/TTS." });
        }
        if (name == "beam_volume" && !string.IsNullOrWhiteSpace(client.Ip))
        {
            var action = (GetString(args, "action") ?? "get").ToLowerInvariant();
            if (action == "set" && GetInt(args, "value") is int v)
            {
                int clamped = Math.Clamp(v, 0, 100);
                int maxVol = AgentVolumeCeiling(cfg, local: false);
                if (clamped > maxVol)
                    return (false, new { ok = false, error = "volume_exceeds_agent_max", requested = clamped, agent_max_volume = maxVol, hint = "Agents cannot override the ceiling; only the user can raise agent_max_volume." });
                await client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetVolume", $"<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredVolume>{clamped}</DesiredVolume>").ConfigureAwait(false);
                return (true, new { ok = true, standalone = true, volume = clamped });
            }
            if (action is "mute" or "unmute")
            {
                int? cappedTo = null;
                if (action == "unmute")
                {
                    // Unmuting would make a volume above the agent ceiling audible: bring it down first.
                    var cur = await client.PollSnapshotAsync(full: false).ConfigureAwait(false);
                    int maxVol = AgentVolumeCeiling(cfg, local: false);
                    if (cur.Online && cur.Muted && cur.Volume > maxVol)
                    {
                        await client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetVolume", $"<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredVolume>{maxVol}</DesiredVolume>").ConfigureAwait(false);
                        cappedTo = maxVol;
                    }
                }
                await client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetMute", $"<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredMute>{(action == "mute" ? 1 : 0)}</DesiredMute>").ConfigureAwait(false);
                return (true, new { ok = true, standalone = true, muted = action == "mute", volume_capped_to = cappedTo });
            }
        }
        return (false, new
        {
            ok = false,
            error = "tray_app_not_running",
            tool = name,
            hint = "Start BeamWin.exe --tray (or Beam.app on macOS) so http://127.0.0.1:18420/mcp is active for full BeamLink, Android audio, and announcement tools."
        });
    }

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    private static (int, string, byte[], Dictionary<string, string>?) JsonResp(int code, object obj) =>
        (code, "application/json", JsonSerializer.SerializeToUtf8Bytes(obj, CompactJson), null);

    private static JsonObject JsonRpcResult(JsonNode? id, JsonNode result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["result"] = result
    };

    private static JsonObject JsonRpcError(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
    };

    private static byte[] JsonRpcErrorBytes(JsonNode? id, int code, string message) =>
        Encoding.UTF8.GetBytes(JsonRpcError(id, code, message).ToJsonString(CompactJson));

    /// <summary>
    /// A string argument. Numbers and booleans are accepted as their JSON text (sleep_timer 0 means "0");
    /// an object or array is refused with <see cref="ToolArgumentException"/> (invalid_argument).
    /// </summary>
    private static string? GetString(JsonObject o, string key)
    {
        if (!o.TryGetPropertyValue(key, out var n) || n == null) return null;
        if (n is JsonValue v)
            return v.TryGetValue<string>(out var sv) ? sv : v.ToJsonString();
        throw new ToolArgumentException(key, "expected a string");
    }

    /// <summary>A JSON-RPC member that should be a string (method, name, uri, protocolVersion), or null if it is anything else.</summary>
    private static string? NodeString(JsonNode? n) =>
        n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>Sonos sleep-timer duration for an agent value: "" for off, the presets, or the value as given.</summary>
    private static string NormalizeSleepTimer(string value) => value.Trim().ToLowerInvariant() switch
    {
        "" or "off" or "0" => "",
        "15m" => "00:15:00",
        "30m" => "00:30:00",
        "60m" or "1h" => "01:00:00",
        _ => value.Trim()
    };

    /// <summary>A tool argument of the wrong JSON type.</summary>
    private sealed class ToolArgumentException : Exception
    {
        public string Argument { get; }
        public ToolArgumentException(string argument, string problem) : base($"Argument '{argument}': {problem}.") => Argument = argument;
    }

    /// <summary>
    /// The ok=false payload for an exception thrown while running a tool: the speaker rejected the
    /// command (sonos_soap_failed, with the UPnP error code), did not answer (sonos_unreachable), an
    /// argument had the wrong type (invalid_argument), or anything else (tool_failed).
    /// </summary>
    internal static object ToolFailure(string tool, Exception ex) => ex switch
    {
        SonosSoapException se => new
        {
            ok = false,
            error = "sonos_soap_failed",
            tool,
            action = se.Action,
            http_status = se.HttpStatus,
            upnp_error = se.UpnpErrorCode,
            upnp_error_description = se.UpnpErrorDescription,
            hint = "The speaker refused this command, so nothing changed for this step. Check the value, or call beam_status to see the current state."
        },
        ToolArgumentException ae => new { ok = false, error = "invalid_argument", tool, argument = ae.Argument, detail = ae.Message },
        TimeoutException or OperationCanceledException or System.Net.Sockets.SocketException or IOException => new
        {
            ok = false,
            error = "sonos_unreachable",
            tool,
            detail = ex.Message,
            hint = "The speaker did not answer. Check that it is powered on and on this network, or run beam_discover."
        },
        InvalidOperationException when ex.Message.Contains("not configured", StringComparison.OrdinalIgnoreCase) =>
            new { ok = false, error = "sonos_not_configured", tool, hint = "Run beam_discover first." },
        _ => new { ok = false, error = "tool_failed", tool, detail = ex.Message }
    };

    /// <summary>HTTP status for a failed REST tool call: 502 when the speaker failed, 500 for an internal error, otherwise 400.</summary>
    private static int RestStatusFor(object payload)
    {
        var error = (JsonSerializer.SerializeToNode(payload, CompactJson) as JsonObject)?["error"] is JsonValue ev &&
                    ev.TryGetValue<string>(out var e) ? e : null;
        return error switch
        {
            "sonos_soap_failed" or "sonos_unreachable" => 502,
            "tool_failed" => 500,
            _ => 400
        };
    }

    // Integer arguments beyond this are refused: far past any volume, EQ, gain or buffer value, and it keeps
    // later arithmetic (current volume + step) clear of int overflow.
    private const int ArgIntLimit = 1_000_000;

    private static int? GetInt(JsonObject o, string key)
    {
        if (!o.TryGetPropertyValue(key, out var n) || n == null) return null;
        int? val = null;
        if (n is JsonValue v)
        {
            if (v.TryGetValue<int>(out int iv)) val = iv;
            // (int) of NaN, infinity or 1e300 is undefined, so only finite in-range doubles are converted.
            else if (v.TryGetValue<double>(out double dv) && double.IsFinite(dv) && Math.Abs(dv) <= ArgIntLimit) val = (int)Math.Round(dv);
            else if (v.TryGetValue<string>(out var sv) && int.TryParse(sv, out int piv)) val = piv;
        }
        return val is { } x && Math.Abs((long)x) <= ArgIntLimit ? x : null;
    }

    private static bool GetBool(JsonObject o, string key, bool def) => GetNullableBool(o, key) ?? def;

    private static bool? GetNullableBool(JsonObject o, string key)
    {
        if (!o.TryGetPropertyValue(key, out var n) || n == null) return null;
        if (n is JsonValue v)
        {
            if (v.TryGetValue<bool>(out bool bv)) return bv;
            if (v.TryGetValue<string>(out var sv) && bool.TryParse(sv, out bool pbv)) return pbv;
        }
        return null;
    }
}
