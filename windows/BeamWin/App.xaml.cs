using System.IO;
using System.Text.Json;
using System.Windows;
using BeamWin.Services;
using BeamWin.UI;
using BeamWin.ViewModels;
using WinForms = System.Windows.Forms;

namespace BeamWin;

public partial class App : System.Windows.Application
{
    static App()
    {
        // Set before WPF MediaContext initializes so layered flyout windows and popups never bind
        // to a D3D9Ex hardware surface that can freeze on a stale bitmap after GPU TDR resets (nvlddmkm 14/153).
        System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
    }

    private const string MutexName = @"Local\BeamWin_SingleInstance_v1";
    private const string WakeEventName = @"Local\BeamWin_ShowFlyout_v1";

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _wakeEvent;
    private RegisteredWaitHandle? _wakeRegistration;
    private EventWaitHandle? _refreshEvent;
    private RegisteredWaitHandle? _refreshRegistration;
    private TrayIconHost? _trayHost;
    private BeamViewModel? _vm;
    private BeamWindow? _window;
    private VolumeKeyHook? _volumeHook;

    private (TrayOutputKind Kind, bool Online, bool Muted, bool Push, bool Mix, int Volume)? _lastIconKey;
    private bool _wasSendingAudio;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (BeamCliRunner.IsCliInvocation(e.Args))
        {
            int code = BeamCliRunner.Run(e.Args);
            Environment.Exit(code);
            return;
        }

        int icoIdx = Array.FindIndex(e.Args, a => string.Equals(a, "--export-icon", StringComparison.OrdinalIgnoreCase));
        if (icoIdx >= 0 && icoIdx + 1 < e.Args.Length)
        {
            TrayIconRenderer.SaveAppIconFile(e.Args[icoIdx + 1]);
            Shutdown();
            return;
        }

        if (e.Args.Any(a => string.Equals(a, "--smoke-test", StringComparison.OrdinalIgnoreCase)))
        {
            RunSmokeTest();
            Shutdown();
            return;
        }

        int rpIdx = Array.FindIndex(e.Args, a => string.Equals(a, "--render-preview", StringComparison.OrdinalIgnoreCase));
        if (rpIdx >= 0 && rpIdx + 1 < e.Args.Length)
        {
            RenderPreviewTabs(e.Args[rpIdx + 1]);
            TrayIconRenderer.SavePreviewIcons(e.Args[rpIdx + 1]);
            Shutdown();
            return;
        }

        _singleInstanceMutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            // An elevated second instance is most likely the legacy \BeamWin-Tray task losing the
            // race to the HKCU Run entry. The running instance cannot delete that task without
            // admin rights, so use this one's rights now; otherwise the task would keep starting
            // this user-writable exe elevated at every logon.
            if (BeamConfig.IsElevated())
            {
                try { BeamConfig.MigrateLegacyElevatedAutostart(); } catch { }
            }
            try
            {
                using var existing = EventWaitHandle.OpenExisting(WakeEventName);
                existing.Set();
            }
            catch { }
            Shutdown();
            return;
        }

        _wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, WakeEventName);
        _wakeRegistration = ThreadPool.RegisterWaitForSingleObject(
            _wakeEvent,
            (_, _) => Dispatcher.BeginInvoke(() => _window?.ShowFlyout(_trayHost?.TryGetAnchorPoint())),
            null,
            Timeout.Infinite,
            executeOnlyOnce: false);

        _refreshEvent = new EventWaitHandle(false, EventResetMode.AutoReset, BeamCliRunner.RefreshEventName);
        _refreshRegistration = ThreadPool.RegisterWaitForSingleObject(
            _refreshEvent,
            (_, _) => Dispatcher.BeginInvoke(() => { if (_vm != null) _ = _vm.RefreshAsync(fullOverride: true); }),
            null,
            Timeout.Infinite,
            executeOnlyOnce: false);

        _vm = new BeamViewModel(Dispatcher);
        _window = new BeamWindow(_vm);

        // Global rotary knob / media volume-key hook:
        // Intercept ONLY when Sonos Beam is the active destination (matches IsLocalOutputVolumeActive 1:1).
        // When Headphones or PC Speakers are selected locally, NEVER hijack volume keys — let Windows control them natively!
        _volumeHook = new VolumeKeyHook
        {
            ShouldIntercept = () => _vm != null && _vm.CaptureVolumeKeys && _vm.Online && !_vm.IsLocalOutputVolumeActive,
            OnVolumeStep = delta => _vm?.StepVolume(delta),
            OnToggleMute = () => Dispatcher.BeginInvoke(() => _vm?.ToggleMute())
        };
        _volumeHook.Install();

        _lastIconKey = (TrayOutputKind.Beam, false, false, false, false, 0);
        IntPtr initialHicon = TrayIconRenderer.CreateTrayHicon(TrayOutputKind.Beam, online: false, muted: false, pushActive: false, mixActive: false, volume: 0);
        _trayHost = new TrayIconHost(initialHicon, "BeamWin — Sonos Beam", BuildContextMenu());
        _trayHost.LeftClicked += anchor =>
        {
            if (_window == null || _window.WasJustHidden) return;
            _window.ToggleFlyout(anchor);
        };
        _trayHost.HotkeyPressed += anchor =>
        {
            if (_window == null) return;
            _window.ToggleFlyout(anchor);
        };

        _vm.TrayNeedsUpdate += UpdateTrayVisuals;
        UpdateTrayVisuals();
        WriteStartupDiagnostics();

        // Upgrade path: older builds registered an elevated BeamWin-Tray logon task. Remove it
        // (keeping autostart as the HKCU Run entry) in the background, after the tray icon is up.
        _ = Task.Run(() =>
        {
            var result = BeamConfig.MigrateLegacyElevatedAutostart();
            Dispatcher.BeginInvoke(() => _vm?.ApplyLegacyAutostartResult(result, reloadToggle: true));
        });

        bool startHidden = e.Args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase) || a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        if (!startHidden)
        {
            _window.ShowFlyout(_trayHost.TryGetAnchorPoint());
        }
    }

    private void WriteStartupDiagnostics()
    {
        try
        {
            var diag = _trayHost?.GetDiagnostics();
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "sonos-beam");
            Directory.CreateDirectory(dir);
            var payload = new
            {
                pid = Environment.ProcessId,
                elevated = BeamConfig.IsElevated(),
                started_utc = DateTime.UtcNow.ToString("O"),
                winsta = diag?.WinSta,
                desktop = diag?.Desktop,
                shell_tray_hwnd = diag?.ShellTrayHwnd,
                nim_add_ok = diag?.NimAddOk ?? false,
                nim_add_win32_error = diag?.NimAddWin32Error ?? -1,
                tray_rect_ok = diag?.RectOk ?? false,
                tray_rect = diag?.TrayRect,
                hotkey_ctrl_alt_b = diag?.HotkeyRegistered ?? false
            };
            File.WriteAllText(
                Path.Combine(dir, "beamwin-status.json"),
                JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    private WinForms.ContextMenuStrip BuildContextMenu()
    {
        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Open Beam Control Center (Ctrl+Alt+B)", null, (_, _) => _window?.ShowFlyout(_trayHost?.TryGetAnchorPoint()));
        menu.Items.Add(new WinForms.ToolStripSeparator());

        var outputMenu = new WinForms.ToolStripMenuItem("Audio Output (Peer + Android + PC)");
        menu.Items.Add(outputMenu);

        var muteItem = new WinForms.ToolStripMenuItem("Toggle Active Mute", null, (_, _) => _vm?.ToggleActiveMute());
        menu.Items.Add(muteItem);
        menu.Items.Add("Switch Beam to Optical TV", null, (_, _) => _vm?.ReturnToOpticalTv());

        var swapItem = new WinForms.ToolStripMenuItem("BeamLink: Swap Primary / Secondary", null, (_, _) => _vm?.SwapLinkRoles());
        menu.Items.Add(swapItem);

        var pixelItem = new WinForms.ToolStripMenuItem("Android / Pixel: Stream Audio", null, (_, _) => _vm?.TogglePixelAudio());
        menu.Items.Add(pixelItem);

        var presetsMenu = new WinForms.ToolStripMenuItem("EQ Presets");
        menu.Items.Add(presetsMenu);

        menu.Opening += (_, _) =>
        {
            outputMenu.DropDownItems.Clear();
            var audio = WindowsAudioHelper.Inspect(_vm?.KeepAliveRunning ?? false);
            foreach (var dev in audio.RenderDevices.Where(d => !d.IsVirtual))
            {
                var captured = dev;
                var item = new WinForms.ToolStripMenuItem(captured.Name)
                {
                    Checked = captured.IsDefault
                };
                item.Click += (_, _) => _vm?.SwitchOutputById(captured.Id);
                outputMenu.DropDownItems.Add(item);
            }
            if (outputMenu.DropDownItems.Count == 0)
            {
                outputMenu.DropDownItems.Add(new WinForms.ToolStripMenuItem("(No audio devices)") { Enabled = false });
            }

            if (_vm != null)
            {
                muteItem.Text = _vm.ActiveMuted ? "Unmute Active Output" : "Mute Active Output";
                string roleLabel = _vm.Link.ActiveRole switch
                {
                    "host" => "Primary",
                    "client" => "Secondary",
                    _ => "Standby"
                };
                swapItem.Text = $"BeamLink: Swap Roles ({roleLabel})";
                pixelItem.Text = _vm.PixelAudio.IsStreaming
                    ? $"Android / Pixel: Stop Audio ({_vm.PixelAudio.TransportLabel})"
                    : (_vm.PixelAudio.IsConnecting ? "Android / Pixel: Connecting…" : "Android / Pixel: Stream Audio");
                pixelItem.Checked = _vm.PixelAudio.IsStreaming;

                presetsMenu.DropDownItems.Clear();
                string activeId = _vm.ActivePresetId;
                foreach (var p in _vm.Presets)
                {
                    var preset = p;
                    var pi = new WinForms.ToolStripMenuItem(preset.Name)
                    {
                        Checked = string.Equals(activeId, preset.Id, StringComparison.OrdinalIgnoreCase)
                    };
                    pi.Click += (_, _) => _vm.ApplyPreset(preset);
                    presetsMenu.DropDownItems.Add(pi);
                }
            }
        };

        menu.Items.Add("Play Harmonic Chime", null, (_, _) => _vm?.PushChime());
        menu.Items.Add("Rescan Network for Beam", null, (_, _) => _ = _vm?.DiscoverSpeakerAsync(force: true));
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Quit BeamWin", null, (_, _) => Shutdown());
        return menu;
    }

    private void UpdateTrayVisuals()
    {
        if (_trayHost == null || _vm == null) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(UpdateTrayVisuals);
            return;
        }

        TrayOutputKind kind = _vm.IsLocalOutputVolumeActive
            ? (_vm.IsHeadphonesSelectedOnPc ? TrayOutputKind.Headphones : TrayOutputKind.Speakers)
            : TrayOutputKind.Beam;
        bool activeMuted = _vm.ActiveMuted;
        int activeVol = (int)Math.Round(_vm.ActiveVolume);
        bool mixActive = _vm.PixelAudio.IsStreaming || (_vm.Link.ActiveRole == "host" && _vm.Link.PeerOnline && _vm.Link.PeerRole == "client");

        var nextKey = (kind, _vm.Online, activeMuted, _vm.IsPushActive, mixActive, activeVol);
        string outPart = _vm.IsLocalOutputVolumeActive
            ? $"{_vm.PcAudio.DefaultShortName} · {(activeMuted ? "Mute" : $"{activeVol}%")}"
            : $"{_vm.RoomName} · {(activeMuted ? "Mute" : $"{activeVol}%")}";
        string srcPart = (_vm.Link.PeerOnline && _vm.Link.PeerRole == "client" ? $" · {_vm.Link.PeerName}" : "")
            + (_vm.PixelAudio.IsStreaming ? " · Android" : "");
        string tip = _vm.Online
            ? $"{outPart}{srcPart}"
            : $"Beam · Offline ({_vm.Ip}) · {outPart}{srcPart}";

        // BeamLink Secondary captures everything this PC plays: keep it visible in the tray tooltip
        // and announce each start with a Windows notification.
        bool sendingAudio = _vm.Link.ActiveRole == "client";
        if (sendingAudio)
        {
            tip = $"Sending PC audio → {_vm.Link.PeerName} · {tip}";
            if (!_wasSendingAudio)
            {
                _trayHost.ShowNotification(
                    "BeamLink is sending this PC's audio",
                    $"Everything this PC plays is streamed to {_vm.Link.PeerName}. Open BeamWin and choose Primary, Auto or Off to stop.");
            }
        }
        _wasSendingAudio = sendingAudio;

        if (_vm.HasListenerProblem)
            tip = $"Port {_vm.StreamServer.Port} in use: MCP/REST off · {tip}";

        if (_lastIconKey != nextKey)
        {
            _lastIconKey = nextKey;
            IntPtr hicon = TrayIconRenderer.CreateTrayHicon(kind, _vm.Online, activeMuted, _vm.IsPushActive, mixActive, activeVol);
            _trayHost.UpdateIconAndTooltip(hicon, tip);
        }
        else
        {
            _trayHost.UpdateTooltipOnly(tip);
        }
    }

    private static void RunSmokeTest()
    {
        var outPath = Path.Combine(Path.GetTempPath(), "beamwin-smoketest.json");
        try
        {
            var audio = WindowsAudioHelper.Inspect(false);
            var chime = LocalLosslessStreamServer.SynthesizeChimeWav();
            byte[] tts = Array.Empty<byte>();
            string? ttsErr = null;
            try { tts = LocalLosslessStreamServer.SynthesizeTtsWav("Beam Win ready."); }
            catch (Exception ex) { ttsErr = ex.ToString(); }

            using var icon = TrayIconRenderer.CreateTrayIcon(true, false, false, 42);
            using var srv = new LocalLosslessStreamServer(0);
            srv.Start();
            var url = srv.RegisterData(chime, "127.0.0.1");
            var localUrl = $"http://127.0.0.1:{srv.Port}{new Uri(url).AbsolutePath}";
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var fetched = http.GetByteArrayAsync(localUrl).GetAwaiter().GetResult();

            using var rangeReq = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, localUrl);
            rangeReq.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 43);
            using var rangeResp = http.Send(rangeReq);
            var rangeBytes = rangeResp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();

            // Media keys must be unguessable, non-audio files must be refused, and revoked media must 404.
            bool keyIsRandom = System.Text.RegularExpressions.Regex.IsMatch(new Uri(url).AbsolutePath, "^/media/[0-9a-f]{32}\\.wav$");
            using var legacyResp = http.GetAsync($"http://127.0.0.1:{srv.Port}/mem_1.wav").GetAwaiter().GetResult();
            bool nonAudioRejected = srv.RegisterFile(Environment.ProcessPath ?? "BeamWin.exe", "127.0.0.1") == null;
            srv.RevokeAllMedia();
            using var revokedResp = http.GetAsync(localUrl).GetAwaiter().GetResult();

            using var vm = new BeamViewModel(System.Windows.Application.Current.Dispatcher, startLinkEngine: false);
            var win = new BeamWindow(vm);
            win.Close();

            string roleTableFailures = BeamLinkEngine.RoleTableSelfCheck();
            string resamplerFailures = BeamLinkEngine.ResamplerSelfCheck();

            var report = new
            {
                ok = true,
                default_audio = audio.DefaultOutputName,
                spdif_connected = audio.SpdifConnected,
                virtual_cable = audio.HasVirtualCable ? audio.VirtualCableDeviceName : "(not installed)",
                speakers = audio.SpeakersDeviceName,
                headphones = audio.HeadphonesDeviceName,
                chime_bytes = chime.Length,
                tts_bytes = tts.Length,
                tts_error = ttsErr,
                stream_port = srv.Port,
                registered_url = url,
                stream_roundtrip_match = fetched.Length == chime.Length,
                range_206_ok = rangeResp.StatusCode == System.Net.HttpStatusCode.PartialContent && rangeBytes.Length == 44,
                media_key_random = keyIsRandom,
                counter_url_404 = legacyResp.StatusCode == System.Net.HttpStatusCode.NotFound,
                non_audio_rejected = nonAudioRejected,
                revoked_url_404 = revokedResp.StatusCode == System.Net.HttpStatusCode.NotFound,
                xaml_window_loaded = true,
                link_role_table_ok = roleTableFailures.Length == 0,
                link_role_table_failures = roleTableFailures,
                link_resampler_ok = resamplerFailures.Length == 0,
                link_resampler_failures = resamplerFailures,
                tray_icon_size = $"{icon.Width}x{icon.Height}"
            };
            File.WriteAllText(outPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            File.WriteAllText(outPath, JsonSerializer.Serialize(new { ok = false, error = ex.ToString() }, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    private static void RenderPreviewTabs(string outDir)
    {
        Directory.CreateDirectory(outDir);
        using var vm = new BeamViewModel(System.Windows.Application.Current.Dispatcher, startLinkEngine: false);
        var refreshTask = vm.RefreshAsync();
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (!refreshTask.IsCompleted && DateTime.UtcNow < deadline)
        {
            WinForms.Application.DoEvents();
            Thread.Sleep(30);
        }

        var win = new BeamWindow(vm)
        {
            ShowActivated = false,
            Topmost = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -32000,
            Top = -32000
        };
        win.Show();
        foreach (var (tab, name) in new[] { (BeamTab.Dsp, "tab_dsp.png"), (BeamTab.Link, "tab_link.png"), (BeamTab.Push, "tab_push.png"), (BeamTab.Hardware, "tab_hw.png") })
        {
            vm.SelectedTab = tab;
            win.Left = -32000;
            win.Top = -32000;
            win.UpdateLayout();
            WinForms.Application.DoEvents();
            Thread.Sleep(80);
            win.UpdateLayout();

            int pw = Math.Max(1, (int)Math.Ceiling(win.ActualWidth * 2));
            int ph = Math.Max(1, (int)Math.Ceiling(win.ActualHeight * 2));
            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(pw, ph, 192, 192, System.Windows.Media.PixelFormats.Pbgra32);
            rtb.Render(win);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
            using var fs = File.Create(Path.Combine(outDir, name));
            enc.Save(fs);
        }
        win.Close();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _volumeHook?.Dispose();
        _trayHost?.Dispose();
        _refreshRegistration?.Unregister(null);
        _refreshEvent?.Dispose();
        _wakeRegistration?.Unregister(null);
        _wakeEvent?.Dispose();
        _vm?.Dispose();
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
