using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BeamWin.Services;

// Native Android / Pixel Raw-PCM Audio Receiver (scrcpy-server -> BeamLinkEngine WASAPI Mixer)
//
// 1:1 parity with macOS Beam.app (BeamPixelAudioEngine.swift):
//   1. On-demand ADB resolution of the chosen phone only (pinned pixel_usb_serial, else the single USB
//      device or one at pixel_lan_ip / pixel_tailscale_ip; Wireless debugging via `adb mdns services`)
//      using ~/.config/sonos-beam/config.json (and the file pixel_bridge_config_path names, if any).
//   2. Pushes scrcpy-server to a dedicated path (/data/local/tmp/beam-scrcpy-server.jar)
//      so it never collides with PixelWin / scrcpy mirror sessions.
//   3. Connects via adb forward TCP socket to scrcpy-server's raw 48 kHz int16 LE stereo PCM stream
//      (\0raw codec, 1024 stereo frames / 21.33 ms per packet) and feeds BeamLinkEngine's pixelRing.

public enum PixelAudioState
{
    Idle,
    Connecting,
    Streaming,
    Error
}

public sealed class PixelAudioSnapshot
{
    public PixelAudioState State { get; init; } = PixelAudioState.Idle;
    public string Serial { get; init; } = "";
    public string TransportLabel { get; init; } = "Standby";
    public string OutputRouteLabel { get; init; } = "→ USB SPDIF";
    public double Gain { get; init; } = 1.0;
    public bool Muted { get; init; }
    public bool DuplicateOnPixel { get; init; }
    public int TargetBufferMs { get; init; } = 50;
    public double CurrentBufferMs { get; init; }
    public float RxRms { get; init; }
    public ulong PacketsRx { get; init; }
    public ulong Underruns { get; init; }
    public string StatusDetail { get; init; } = "Standby (on-demand)";

    public bool IsStreaming => State == PixelAudioState.Streaming;
    public bool IsConnecting => State == PixelAudioState.Connecting;

    public string StateKey => State switch
    {
        PixelAudioState.Connecting => "connecting",
        PixelAudioState.Streaming => "streaming",
        PixelAudioState.Error => "error",
        _ => "idle"
    };
}

public sealed class BeamPixelAudioEngine : IDisposable
{
    private const string RemoteJarPath = "/data/local/tmp/beam-scrcpy-server.jar";
    private const string DefaultServerVersion = "5.0.1";
    private const int MaxAutoReconnects = 3;

    private readonly BeamLinkEngine _linkEngine;
    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _opLock = new(1, 1);

    private PixelAudioState _state = PixelAudioState.Idle;
    private string _serial = "";
    private string _transportLabel = "Standby";
    private string _statusDetail = "Standby (on-demand)";
    private bool _duplicateOnPixel;
    private long _packetsRx;
    private bool _userWantsStreaming;
    private int _reconnectAttempt;

    // Live stream handles (guarded by _stateLock)
    private ulong _sessionToken;
    private Process? _serverProc;
    private Socket? _tcpSock;
    private int _forwardedPort;
    private string _forwardedSerial = "";
    private string _jarPushedForSerial = "";
    private string _lastEmittedKey = "";
    private bool _disposed;

    // Android/Pixel endpoints loaded from ~/.config/sonos-beam/config.json and, when pixel_bridge_config_path is set, that file
    private string _usbSerial = "";
    private string _tailscaleIp = "";
    private string _lanIp = "";
    // Why the last device pick found nothing usable (several phones, pinned phone missing), or null.
    private volatile string? _pickRefusal;

    public event Action<PixelAudioSnapshot>? StateChanged;
    public event Action? StreamStarted;

    public BeamPixelAudioEngine(BeamLinkEngine linkEngine)
    {
        _linkEngine = linkEngine;
        var cfg = BeamConfig.Load();
        _duplicateOnPixel = cfg.PixelDup;
        if (!string.IsNullOrWhiteSpace(cfg.PixelUsbSerial)) _usbSerial = cfg.PixelUsbSerial.Trim();
        if (!string.IsNullOrWhiteSpace(cfg.PixelLanIp)) _lanIp = cfg.PixelLanIp.Trim();
        if (!string.IsNullOrWhiteSpace(cfg.PixelTailscaleIp)) _tailscaleIp = cfg.PixelTailscaleIp.Trim();
        LoadPixelBridgeConfig();
        _linkEngine.DirectPixelUdpChanged += active =>
        {
            EmitSnapshot(force: true);
            if (active)
            {
                try { StreamStarted?.Invoke(); } catch { }
            }
        };
    }

    /// <summary>
    /// Phone serial and addresses from an external pixel-bridge config.json, only when
    /// pixel_bridge_config_path names one; its values override the pixel_* keys.
    /// </summary>
    private void LoadPixelBridgeConfig()
    {
        try
        {
            var path = BeamConfig.ExpandUserPath(BeamConfig.Load().PixelBridgeConfigPath);
            if (path.Length == 0 || !File.Exists(path)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (root.TryGetProperty("usb_serial", out var us) && !string.IsNullOrWhiteSpace(us.GetString()))
                _usbSerial = us.GetString()!.Trim();
            if (root.TryGetProperty("tailscale_ip", out var ts) && !string.IsNullOrWhiteSpace(ts.GetString()))
                _tailscaleIp = ts.GetString()!.Trim();
            if (root.TryGetProperty("lan_ip", out var lan) && !string.IsNullOrWhiteSpace(lan.GetString()))
                _lanIp = lan.GetString()!.Trim();
            // adb_port (legacy plaintext `adb tcpip` port) is no longer used: see ResolveOrReconnectAdb.
        }
        catch { }
    }

    // MARK: - Public Controls

    public void Start()
    {
        if (_disposed) return;
        lock (_stateLock)
        {
            if (_state == PixelAudioState.Connecting && _userWantsStreaming) return;
            _userWantsStreaming = true;
            _reconnectAttempt = 0;
            _state = PixelAudioState.Connecting;
            _statusDetail = "Connecting Pixel…";
        }
        EmitSnapshot(force: true);
        EnqueueOp(() => StartSync(isReconnect: false));
    }

    public void Stop()
    {
        lock (_stateLock)
        {
            _userWantsStreaming = false;
            _reconnectAttempt = 0;
            _sessionToken++;
            _state = PixelAudioState.Idle;
            _statusDetail = "Stopping…";
        }
        CloseActiveSocketOnly();
        EmitSnapshot(force: true);
        EnqueueOp(() => StopSync("Standby (on-demand)", asError: false));
    }

    public void Toggle()
    {
        bool active;
        lock (_stateLock)
        {
            active = _state is PixelAudioState.Streaming or PixelAudioState.Connecting;
        }
        if (active) Stop();
        else Start();
    }

    public void SetGain(double gain)
    {
        _linkEngine.SetPixelGain(gain);
        EmitSnapshot(force: true);
    }

    public void SetMuted(bool muted)
    {
        _linkEngine.SetPixelMuted(muted);
        EmitSnapshot(force: true);
    }

    public void SetTargetBufferMs(int ms)
    {
        _linkEngine.SetPixelTargetBufferMs(ms);
        EmitSnapshot(force: true);
    }

    public void SetDuplicateOnPixel(bool dup)
    {
        bool changed, wasActive;
        lock (_stateLock)
        {
            changed = _duplicateOnPixel != dup;
            _duplicateOnPixel = dup;
            wasActive = _state is PixelAudioState.Streaming or PixelAudioState.Connecting;
        }
        if (!changed) return;
        BeamConfig.Update(c => c.PixelDup = dup);
        EmitSnapshot(force: true);
        if (wasActive)
        {
            EnqueueOp(() => StartSync(isReconnect: false));
        }
    }

    public PixelAudioSnapshot GetSnapshot()
    {
        var mix = _linkEngine.GetPixelMixStats();
        var (udpActive, udpIp, udpPkts) = _linkEngine.GetDirectPixelUdpStats();
        lock (_stateLock)
        {
            bool useUdpView = udpActive && _state != PixelAudioState.Streaming && _state != PixelAudioState.Connecting;
            return new PixelAudioSnapshot
            {
                State = useUdpView ? PixelAudioState.Streaming : _state,
                Serial = useUdpView ? udpIp : _serial,
                TransportLabel = useUdpView ? "Direct UDP" : _transportLabel,
                OutputRouteLabel = mix.RouteLabel,
                Gain = mix.Gain,
                Muted = mix.Muted,
                DuplicateOnPixel = _duplicateOnPixel,
                TargetBufferMs = mix.TargetBufferMs,
                CurrentBufferMs = mix.FillMs,
                RxRms = mix.Rms,
                PacketsRx = useUdpView ? udpPkts : (ulong)Interlocked.Read(ref _packetsRx),
                Underruns = mix.Underruns,
                StatusDetail = useUdpView ? $"48kHz PCM · Direct UDP ({udpIp})" : _statusDetail
            };
        }
    }

    public byte[] GetStatusJsonBytes(bool ok = true)
    {
        var s = GetSnapshot();
        var (udpActive, udpIp, _) = _linkEngine.GetDirectPixelUdpStats();
        var payload = new
        {
            ok,
            state = s.StateKey,
            streaming = s.IsStreaming,
            connecting = s.IsConnecting,
            direct_udp_active = udpActive,
            direct_udp_ip = udpIp,
            serial = s.Serial,
            transport = s.TransportLabel,
            output_route = s.OutputRouteLabel,
            gain = Math.Round(s.Gain, 2),
            muted = s.Muted,
            duplicate_on_pixel = s.DuplicateOnPixel,
            target_buffer_ms = s.TargetBufferMs,
            current_buffer_ms = Math.Round(s.CurrentBufferMs, 1),
            rx_rms = Math.Round(s.RxRms, 4),
            packets_rx = s.PacketsRx,
            underruns = s.Underruns,
            status = s.StatusDetail
        };
        return JsonSerializer.SerializeToUtf8Bytes(payload);
    }

    public void Shutdown()
    {
        lock (_stateLock)
        {
            _userWantsStreaming = false;
            _sessionToken++;
        }

        // Immediately close socket to unblock ReadLoop even before acquiring _opLock
        CloseActiveSocketOnly();

        bool acquired = false;
        try
        {
            acquired = _opLock.Wait(2500);
            StopSync("Stopped", asError: false, suppressNotify: true);
        }
        catch { }
        finally
        {
            if (acquired) _opLock.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Shutdown();
        _opLock.Dispose();
    }

    // MARK: - Serialized Operation Queue

    private void EnqueueOp(Action action)
    {
        _ = Task.Run(() =>
        {
            if (_disposed) return;
            try { _opLock.Wait(); }
            catch { return; }
            try
            {
                if (_disposed) return;
                action();
            }
            catch (Exception ex)
            {
                SetError($"Pixel audio error: {Truncate(ex.Message, 56)}");
            }
            finally
            {
                try { _opLock.Release(); } catch { }
            }
        });
    }

    // MARK: - Stream Lifecycle (serialized under _opLock)

    private void StartSync(bool isReconnect)
    {
        StopSync(isReconnect ? $"Reconnecting Pixel ({_reconnectAttempt}/{MaxAutoReconnects})…" : "Connecting Pixel…",
            asError: false, suppressNotify: true);
        LoadPixelBridgeConfig();

        string? adbPath = ResolveAdbPath();
        if (string.IsNullOrEmpty(adbPath))
        {
            ClearWantsStreamingAndError("adb.exe missing (install Google Platform-Tools)");
            return;
        }

        var (jarPath, serverVersion, versionDetected) = ResolveScrcpyServer();
        if (string.IsNullOrEmpty(jarPath))
        {
            ClearWantsStreamingAndError("scrcpy-server missing (install scrcpy 5.x)");
            return;
        }

        ulong myToken;
        bool dup;
        lock (_stateLock)
        {
            if (!_userWantsStreaming || _disposed) return;
            _sessionToken++;
            myToken = _sessionToken;
            _state = PixelAudioState.Connecting;
            Interlocked.Exchange(ref _packetsRx, 0);
            _statusDetail = isReconnect
                ? $"Reconnecting Pixel ({_reconnectAttempt}/{MaxAutoReconnects})…"
                : "Finding Pixel (ADB / mDNS)…";
            dup = _duplicateOnPixel;
        }
        EmitSnapshot(force: true);

        string? targetSerial = ResolveOrReconnectAdb(adbPath);
        if (string.IsNullOrEmpty(targetSerial))
        {
            if (IsCurrentSession(myToken))
            {
                if (isReconnect && _reconnectAttempt < MaxAutoReconnects && ShouldAutoReconnect(myToken))
                {
                    ScheduleAutoReconnect(myToken, "Pixel unreachable — retrying…");
                }
                else
                {
                    ClearWantsStreamingAndError(_pickRefusal ?? "Pixel unreachable — check USB or Wireless ADB");
                }
            }
            return;
        }
        if (!IsCurrentSession(myToken)) return;

        string transport = targetSerial.Equals(_usbSerial, StringComparison.OrdinalIgnoreCase)
            ? "USB"
            : (targetSerial.StartsWith("100.", StringComparison.Ordinal) ? "Tailscale" : "Wi-Fi LAN");

        lock (_stateLock)
        {
            _serial = targetSerial;
            _transportLabel = transport;
            _statusDetail = $"Starting raw 48kHz PCM ({transport})…";
        }
        EmitSnapshot(force: true);

        // Push scrcpy-server jar once per serial (dedicated path avoids colliding with PixelWin mirror)
        if (!string.Equals(_jarPushedForSerial, targetSerial, StringComparison.OrdinalIgnoreCase))
        {
            var (pushCode, pushOut) = RunProcess(adbPath, new[] { "-s", targetSerial, "push", jarPath, RemoteJarPath }, timeoutMs: 8000);
            if (pushCode != 0)
            {
                if (IsCurrentSession(myToken))
                    ClearWantsStreamingAndError(string.IsNullOrWhiteSpace(pushOut) ? "Failed to push audio server to Pixel" : $"Push failed: {Truncate(pushOut, 48)}");
                return;
            }
            _jarPushedForSerial = targetSerial;
        }
        if (!IsCurrentSession(myToken)) return;

        // Pick unique 31-bit scid + free local loopback TCP port
        uint scid = (uint)Random.Shared.Next(1, int.MaxValue);
        string scidHex = scid.ToString("x8");
        string sockName = $"scrcpy_{scidHex}";
        int localPort = PickFreeLocalPort();

        var (fwdCode, _) = RunProcess(adbPath, new[] { "-s", targetSerial, "forward", $"tcp:{localPort}", $"localabstract:{sockName}" }, timeoutMs: 4000);
        if (fwdCode != 0)
        {
            if (IsCurrentSession(myToken))
                ClearWantsStreamingAndError("ADB port forward failed");
            return;
        }

        lock (_stateLock)
        {
            _forwardedPort = localPort;
            _forwardedSerial = targetSerial;
        }

        // Launch scrcpy-server in audio-only raw 48kHz S16LE stereo mode (exact 1:1 with macOS)
        var serverOpts = new List<string>
        {
            $"scid={scidHex}",
            "log_level=error",
            "video=false",
            "audio=true",
            "control=false",
            "cleanup=false",
            "audio_codec=raw",
            "tunnel_forward=true",
            "send_device_meta=false",
            "send_frame_meta=true",
            "send_dummy_byte=true"
        };
        if (dup)
        {
            serverOpts.Add("audio_source=playback");
            serverOpts.Add("audio_dup=true");
        }
        else
        {
            serverOpts.Add("audio_source=output");
        }

        string shellCmd = $"CLASSPATH={RemoteJarPath} app_process / com.genymobile.scrcpy.Server {serverVersion} {string.Join(" ", serverOpts)}";

        var psi = new ProcessStartInfo(adbPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("-s");
        psi.ArgumentList.Add(targetSerial);
        psi.ArgumentList.Add("shell");
        psi.ArgumentList.Add(shellCmd);

        var errBuf = new StringBuilder();
        var errLock = new object();
        Process proc;
        try
        {
            proc = new Process { StartInfo = psi };
            proc.OutputDataReceived += (_, _) => { }; // drain stdout so pipe never stalls
            proc.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                lock (errLock)
                {
                    if (errBuf.Length < 512)
                    {
                        if (errBuf.Length > 0) errBuf.Append(' ');
                        errBuf.Append(e.Data.Trim());
                    }
                }
            };
            proc.Start();
            try { proc.StandardInput.Close(); } catch { }
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
        }
        catch (Exception ex)
        {
            RemoveForwardSync(adbPath);
            if (IsCurrentSession(myToken))
                ClearWantsStreamingAndError($"Launch failed: {Truncate(ex.Message, 52)}");
            return;
        }

        lock (_stateLock)
        {
            _serverProc = proc;
        }

        // Connect loopback TCP socket & complete scrcpy-server handshake (1-byte dummy + 4-byte '\0raw' codec ID)
        Socket? connectedSock = null;
        var dummyBuf = new byte[1];
        for (int i = 0; i < 40; i++)
        {
            if (!IsCurrentSession(myToken) || proc.HasExited) break;
            var s = ConnectLoopbackTcp(localPort);
            if (s != null)
            {
                if (RecvExact(s, dummyBuf, 1))
                {
                    connectedSock = s;
                    break;
                }
                SafeCloseSocket(s);
            }
            Thread.Sleep(100);
        }

        if (connectedSock == null || !IsCurrentSession(myToken))
        {
            SafeCloseSocket(connectedSock);
            string errText;
            lock (errLock) errText = errBuf.ToString().Trim();
            if (IsCurrentSession(myToken))
            {
                // scrcpy-server aborts when the version argument differs from its own
                // ("The server version (x) does not match the client (y)").
                string msg = string.IsNullOrEmpty(errText)
                    ? "Audio handshake timed out (is mirror audio busy?)"
                    : errText.Contains("does not match", StringComparison.OrdinalIgnoreCase)
                        ? $"scrcpy version mismatch (sent {serverVersion}{(versionDetected ? "" : ", guessed")}) — run scrcpy --version"
                        : $"Pixel audio error: {Truncate(errText, 58)}";
                ClearWantsStreamingAndError(msg);
            }
            return;
        }

        var codecHdr = new byte[4];
        if (!RecvExact(connectedSock, codecHdr, 4) ||
            codecHdr[0] != 0x00 || codecHdr[1] != 0x72 || codecHdr[2] != 0x61 || codecHdr[3] != 0x77)
        {
            SafeCloseSocket(connectedSock);
            if (IsCurrentSession(myToken))
                ClearWantsStreamingAndError("Unexpected codec header from Pixel");
            return;
        }

        // Switch receive timeout to 15s for steady streaming (closing socket wakes Receive immediately)
        try { connectedSock.ReceiveTimeout = 15000; } catch { }

        lock (_stateLock)
        {
            _tcpSock = connectedSock;
            _state = PixelAudioState.Streaming;
            _reconnectAttempt = 0;
            _statusDetail = dup ? $"48kHz PCM · {transport} · +Speaker" : $"48kHz PCM · {transport}";
        }

        _linkEngine.SetPixelStreaming(true);
        EmitSnapshot(force: true);
        try { StreamStarted?.Invoke(); } catch { }

        // Dedicated real-time reader thread
        var readerThread = new Thread(() => ReadLoop(connectedSock, myToken))
        {
            IsBackground = true,
            Name = "BeamPixelAudioReader",
            Priority = ThreadPriority.AboveNormal
        };
        readerThread.Start();
    }

    private void ReadLoop(Socket sock, ulong token)
    {
        var hdr = new byte[12];
        var payload = new byte[16384];
        int consecutiveTimeouts = 0;

        while (IsCurrentSession(token))
        {
            var hdrStatus = RecvExactWithTimeoutCheck(sock, hdr, 12);
            if (hdrStatus == RecvStatus.Timeout)
            {
                consecutiveTimeouts++;
                if (consecutiveTimeouts >= 2) break;
                continue;
            }
            if (hdrStatus == RecvStatus.EofOrError) break;
            consecutiveTimeouts = 0;

            ulong ptsFlags = BinaryPrimitives.ReadUInt64BigEndian(hdr.AsSpan(0, 8));
            int pktLen = BinaryPrimitives.ReadInt32BigEndian(hdr.AsSpan(8, 4));

            if (pktLen == 0) continue;
            if (pktLen < 0 || pktLen > 262_144) break;
            if (payload.Length < pktLen)
            {
                payload = new byte[pktLen];
            }

            var bodyStatus = RecvExactWithTimeoutCheck(sock, payload, pktLen);
            if (bodyStatus != RecvStatus.Ok) break;

            bool isConfig = (ptsFlags & (1UL << 63)) != 0;
            if (!isConfig && pktLen >= 4)
            {
                int frames = pktLen / 4;
                _linkEngine.PushPixelPcm(payload.AsSpan(0, frames * 4), frames);
                Interlocked.Increment(ref _packetsRx);
            }
        }

        // If stream dropped unexpectedly while user still wants streaming, attempt clean auto-reconnect
        if (IsCurrentSession(token))
        {
            if (ShouldAutoReconnect(token))
            {
                ScheduleAutoReconnect(token, "Pixel stream interrupted — reconnecting…");
            }
            else
            {
                EnqueueOp(() =>
                {
                    if (!IsCurrentSession(token)) return;
                    StopSync("Pixel stream ended", asError: false);
                });
            }
        }
    }

    private bool ShouldAutoReconnect(ulong token)
    {
        lock (_stateLock)
        {
            return !_disposed && _sessionToken == token && _userWantsStreaming && _reconnectAttempt < MaxAutoReconnects;
        }
    }

    private void ScheduleAutoReconnect(ulong token, string note)
    {
        int attempt;
        lock (_stateLock)
        {
            if (_disposed || _sessionToken != token || !_userWantsStreaming) return;
            _reconnectAttempt++;
            attempt = _reconnectAttempt;
            _state = PixelAudioState.Connecting;
            _statusDetail = $"{note} ({attempt}/{MaxAutoReconnects})";
        }
        EmitSnapshot(force: true);

        EnqueueOp(() =>
        {
            if (!IsCurrentSession(token)) return;
            // Cleanly tear down dead handles before backoff wait (keep _userWantsStreaming true)
            StopSync($"Reconnecting Pixel ({attempt}/{MaxAutoReconnects})…", asError: false, suppressNotify: true);
            lock (_stateLock)
            {
                if (!_userWantsStreaming || _disposed) return;
                _state = PixelAudioState.Connecting;
                _jarPushedForSerial = ""; // re-verify jar on reconnect in case device rebooted
            }
            EmitSnapshot(force: true);

            int waitMs = attempt * 1500;
            int waited = 0;
            while (waited < waitMs)
            {
                lock (_stateLock)
                {
                    if (!_userWantsStreaming || _disposed) return;
                }
                Thread.Sleep(150);
                waited += 150;
            }
            StartSync(isReconnect: true);
        });
    }

    private void StopSync(string reason, bool asError, bool suppressNotify = false)
    {
        Socket? sock;
        Process? proc;
        lock (_stateLock)
        {
            _sessionToken++;
            sock = _tcpSock;
            _tcpSock = null;
            proc = _serverProc;
            _serverProc = null;
            _state = asError ? PixelAudioState.Error : PixelAudioState.Idle;
            _statusDetail = reason;
            if (!asError)
            {
                _transportLabel = "Standby";
            }
        }

        SafeCloseSocket(sock);

        if (proc != null)
        {
            try
            {
                if (!proc.HasExited)
                {
                    // Closing TCP socket causes remote scrcpy-server to see EOF and exit cleanly;
                    // wait briefly before force-killing adb shell so zero orphans remain.
                    if (!proc.WaitForExit(150))
                    {
                        proc.Kill(entireProcessTree: true);
                        proc.WaitForExit(500);
                    }
                }
            }
            catch { }
            finally
            {
                try { proc.Dispose(); } catch { }
            }
        }

        RemoveForwardSync(ResolveAdbPath());
        _linkEngine.SetPixelStreaming(false);

        if (!suppressNotify)
        {
            EmitSnapshot(force: true);
        }
    }

    private void ClearWantsStreamingAndError(string msg)
    {
        lock (_stateLock)
        {
            _userWantsStreaming = false;
            _reconnectAttempt = 0;
        }
        SetError(msg);
    }

    private void SetError(string msg) => StopSync(msg, asError: true);

    private void CloseActiveSocketOnly()
    {
        Socket? s;
        lock (_stateLock)
        {
            s = _tcpSock;
            _tcpSock = null;
        }
        SafeCloseSocket(s);
    }

    private void RemoveForwardSync(string? adbPath)
    {
        int port;
        string ser;
        lock (_stateLock)
        {
            port = _forwardedPort;
            ser = _forwardedSerial;
            _forwardedPort = 0;
            _forwardedSerial = "";
        }
        if (port <= 0 || string.IsNullOrEmpty(ser) || string.IsNullOrEmpty(adbPath)) return;
        RunProcess(adbPath, new[] { "-s", ser, "forward", "--remove", $"tcp:{port}" }, timeoutMs: 2500);
    }

    private bool IsCurrentSession(ulong token)
    {
        lock (_stateLock)
        {
            return !_disposed && _sessionToken == token;
        }
    }

    // MARK: - ADB On-Demand Discovery (USB -> Wireless -> `adb mdns services` at known addresses)
    //
    // Capture only ever starts on the phone the user chose: the pinned pixel_usb_serial (checked
    // against ro.serialno for network connections), or, with no pin, the only USB-attached device or
    // a device at the configured pixel_lan_ip / pixel_tailscale_ip. Never "whatever is online first",
    // never every _adb-tls-connect advertiser on the LAN, and no plaintext `adb connect <ip>:5555`.

    private string? ResolveOrReconnectAdb(string adbPath)
    {
        string? found = PickOnlineDevice(adbPath);
        if (!string.IsNullOrEmpty(found)) return found;

        // Android 11+ Wireless debugging (TLS, paired): rotating port, found via `adb mdns services`.
        // Only advertisers that are the pinned phone or sit at a configured phone address are tried.
        var (mdnsCode, mdnsOut) = RunProcess(adbPath, new[] { "mdns", "services" }, timeoutMs: 4000);
        if (mdnsCode == 0 && !string.IsNullOrWhiteSpace(mdnsOut))
        {
            var candidates = new List<(string Endpoint, string Port, bool MatchesPin)>();
            foreach (var rawLine in mdnsOut.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!rawLine.Contains("_adb-tls-connect._tcp", StringComparison.OrdinalIgnoreCase)) continue;
                var m = Regex.Match(rawLine, @"(\d{1,3}(?:\.\d{1,3}){3}):(\d{2,5})");
                if (!m.Success) continue;
                bool matchesPin = !string.IsNullOrEmpty(_usbSerial) &&
                                  rawLine.Contains(_usbSerial, StringComparison.OrdinalIgnoreCase);
                string ip = m.Groups[1].Value;
                bool atKnownAddress = (!string.IsNullOrEmpty(_lanIp) && ip == _lanIp) ||
                                      (!string.IsNullOrEmpty(_tailscaleIp) && ip == _tailscaleIp);
                if (matchesPin || atKnownAddress) candidates.Add((m.Value, m.Groups[2].Value, matchesPin));
            }

            foreach (var cand in candidates.OrderByDescending(c => c.MatchesPin))
            {
                RunProcess(adbPath, new[] { "connect", cand.Endpoint }, timeoutMs: 3000);
                found = PickOnlineDevice(adbPath);
                if (!string.IsNullOrEmpty(found)) return found;

                if (cand.MatchesPin && !string.IsNullOrEmpty(_tailscaleIp))
                {
                    RunProcess(adbPath, new[] { "connect", $"{_tailscaleIp}:{cand.Port}" }, timeoutMs: 3000);
                    found = PickOnlineDevice(adbPath);
                    if (!string.IsNullOrEmpty(found)) return found;
                }
            }
        }

        return null;
    }

    private string? PickOnlineDevice(string adbPath)
    {
        var (_, devOut) = RunProcess(adbPath, new[] { "devices" }, timeoutMs: 4000);
        var online = new List<string>();
        foreach (var line in devOut.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Skip(1))
        {
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && parts[1] == "device")
            {
                online.Add(parts[0]);
            }
        }
        var (pick, verify, refusal) = SelectAdbDevice(online, _usbSerial, _lanIp, _tailscaleIp);
        _pickRefusal = refusal;
        foreach (var candidate in verify)
        {
            // A network connection claims to be the pinned phone: ask it (a reused IP or another
            // phone's advertiser must not get the audio server or start capture).
            var (code, serialNo) = RunProcess(adbPath, new[] { "-s", candidate, "shell", "getprop", "ro.serialno" }, timeoutMs: 3000);
            if (code == 0 && serialNo.Trim().Equals(_usbSerial, StringComparison.OrdinalIgnoreCase))
            {
                _pickRefusal = null;
                return candidate;
            }
        }
        return pick;
    }

    /// <summary>adb serials of network connections: <c>ip:port</c> or an mDNS service name.</summary>
    internal static bool IsNetworkAdbSerial(string serial) =>
        serial.Contains(':') || serial.Contains("._adb", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Pure device choice (mirrored in Beam.app). With a pinned serial: that device, or network
    /// connections to be checked against ro.serialno (<c>Verify</c>), never anything else. Without a
    /// pin: the only USB device, else a device at the configured LAN / Tailscale address. Several USB
    /// devices without a pin is refused rather than guessed.
    /// </summary>
    internal static (string? Pick, IReadOnlyList<string> Verify, string? Refusal) SelectAdbDevice(
        IReadOnlyList<string> online, string pinnedSerial, string lanIp, string tailscaleIp)
    {
        var none = Array.Empty<string>();
        if (online.Count == 0) return (null, none, null);
        if (!string.IsNullOrEmpty(pinnedSerial))
        {
            var exact = online.FirstOrDefault(s => s.Equals(pinnedSerial, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return (exact, none, null);
            var verify = online.Where(IsNetworkAdbSerial).ToList();
            return (null, verify, "Pinned phone (pixel_usb_serial) is not connected");
        }
        var usb = online.Where(s => !IsNetworkAdbSerial(s)).ToList();
        if (usb.Count == 1) return (usb[0], none, null);
        if (usb.Count > 1) return (null, none, "Several Android devices attached — set pixel_usb_serial");
        foreach (var ip in new[] { lanIp, tailscaleIp })
        {
            if (string.IsNullOrEmpty(ip)) continue;
            var match = online.FirstOrDefault(s => s.StartsWith(ip + ":", StringComparison.Ordinal));
            if (match != null) return (match, none, null);
        }
        return (null, none, "Connected phone is not the configured one — set pixel_usb_serial or pixel_lan_ip");
    }

    // MARK: - Pinned WinGet Binary Resolution

    internal static string? ResolveAdbPath()
    {
        try
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string adbCmd = Path.Combine(home, ".local", "bin", "adb.cmd");
            if (File.Exists(adbCmd))
            {
                string txt = File.ReadAllText(adbCmd);
                var m = Regex.Match(txt, "\"([^\"]+adb\\.exe)\"", RegexOptions.IgnoreCase);
                if (m.Success && File.Exists(m.Groups[1].Value))
                    return m.Groups[1].Value;
            }

            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string wingetRoot = Path.Combine(localApp, "Microsoft", "WinGet", "Packages");
            if (Directory.Exists(wingetRoot))
            {
                foreach (var dir in Directory.GetDirectories(wingetRoot, "Google.PlatformTools*"))
                {
                    string candidate = Path.Combine(dir, "platform-tools", "adb.exe");
                    if (File.Exists(candidate)) return candidate;
                }
            }

            string? pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrEmpty(pathEnv))
            {
                foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    string candidate = Path.Combine(dir.Trim(), "adb.exe");
                    if (File.Exists(candidate)) return candidate;
                }
            }
        }
        catch { }
        return null;
    }

    /// <summary>
    /// Finds scrcpy-server and the scrcpy version it must be started with. The version comes from
    /// running <c>scrcpy.exe --version</c> next to the server (as macOS does), then from a
    /// <c>v1.2.3</c> install directory name; <c>VersionDetected</c> is false when neither worked and
    /// <see cref="DefaultServerVersion"/> is only a guess.
    /// </summary>
    internal static (string? JarPath, string Version, bool VersionDetected) ResolveScrcpyServer()
    {
        try
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string scrcpyCmd = Path.Combine(home, ".local", "bin", "scrcpy.cmd");
            if (File.Exists(scrcpyCmd))
            {
                string txt = File.ReadAllText(scrcpyCmd);
                var m = Regex.Match(txt, "\"([^\"]+scrcpy\\.exe)\"", RegexOptions.IgnoreCase);
                if (m.Success)
                {
                    string? dir = Path.GetDirectoryName(m.Groups[1].Value);
                    if (!string.IsNullOrEmpty(dir))
                    {
                        string server = Path.Combine(dir, "scrcpy-server");
                        if (File.Exists(server))
                            return WithScrcpyVersion(server, dir);
                    }
                }
            }

            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string wingetRoot = Path.Combine(localApp, "Microsoft", "WinGet", "Packages");
            if (Directory.Exists(wingetRoot))
            {
                foreach (var pkgDir in Directory.GetDirectories(wingetRoot, "Genymobile.scrcpy*").OrderByDescending(d => d))
                {
                    foreach (var sub in Directory.GetDirectories(pkgDir, "scrcpy-win*").OrderByDescending(d => d))
                    {
                        string server = Path.Combine(sub, "scrcpy-server");
                        if (File.Exists(server))
                            return WithScrcpyVersion(server, sub);
                    }
                }
            }

            string? pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrEmpty(pathEnv))
            {
                foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    string server = Path.Combine(dir.Trim(), "scrcpy-server");
                    if (File.Exists(server))
                        return WithScrcpyVersion(server, dir.Trim());
                }
            }
        }
        catch { }
        return (null, DefaultServerVersion, false);
    }

    private static (string? JarPath, string Version, bool VersionDetected) WithScrcpyVersion(string server, string dirPath)
    {
        string? version = null;
        string scrcpyExe = Path.Combine(dirPath, "scrcpy.exe");
        if (File.Exists(scrcpyExe))
        {
            var (code, output) = RunProcess(scrcpyExe, new[] { "--version" }, timeoutMs: 3000);
            if (code == 0) version = ParseScrcpyVersionOutput(output);
        }
        version ??= ParseScrcpyVersionFromPath(dirPath);
        return version != null ? (server, version, true) : (server, DefaultServerVersion, false);
    }

    /// <summary>First line of <c>scrcpy --version</c>, e.g. "scrcpy 3.1 &lt;https://...&gt;".</summary>
    internal static string? ParseScrcpyVersionOutput(string output)
    {
        var m = Regex.Match(output ?? "", @"\bscrcpy\s+v?(\d+\.\d+(?:\.\d+)?)\b", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>Version in an install directory name such as "scrcpy-win64-v3.1".</summary>
    internal static string? ParseScrcpyVersionFromPath(string dirPath)
    {
        var m = Regex.Match(dirPath ?? "", @"v(\d+\.\d+(?:\.\d+)?)", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : null;
    }

    // MARK: - Low-Level TCP & Process Helpers

    private enum RecvStatus
    {
        Ok,
        Timeout,
        EofOrError
    }

    private static int PickFreeLocalPort()
    {
        for (int i = 0; i < 20; i++)
        {
            int candidate = Random.Shared.Next(27200, 27501);
            try
            {
                using var probe = new TcpListener(IPAddress.Loopback, candidate);
                probe.Start();
                probe.Stop();
                return candidate;
            }
            catch { }
        }
        try
        {
            using var fallback = new TcpListener(IPAddress.Loopback, 0);
            fallback.Start();
            int port = ((IPEndPoint)fallback.LocalEndpoint).Port;
            fallback.Stop();
            return port;
        }
        catch
        {
            return 27219;
        }
    }

    private static Socket? ConnectLoopbackTcp(int port)
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            s.NoDelay = true;
            s.ReceiveTimeout = 1500;
            s.SendTimeout = 1500;
            s.Connect(IPAddress.Loopback, port);
            return s;
        }
        catch
        {
            SafeCloseSocket(s);
            return null;
        }
    }

    private static void SafeCloseSocket(Socket? s)
    {
        if (s == null) return;
        try { s.Shutdown(SocketShutdown.Both); } catch { }
        try { s.Close(); } catch { }
        try { s.Dispose(); } catch { }
    }

    private static bool RecvExact(Socket sock, byte[] dst, int count) =>
        RecvExactWithTimeoutCheck(sock, dst, count) == RecvStatus.Ok;

    private static RecvStatus RecvExactWithTimeoutCheck(Socket sock, byte[] dst, int count)
    {
        int got = 0;
        while (got < count)
        {
            try
            {
                int n = sock.Receive(dst, got, count - got, SocketFlags.None);
                if (n > 0)
                {
                    got += n;
                }
                else
                {
                    return RecvStatus.EofOrError;
                }
            }
            catch (SocketException sex)
            {
                if (sex.SocketErrorCode == SocketError.Interrupted) continue;
                if (sex.SocketErrorCode == SocketError.TimedOut)
                    return got == 0 ? RecvStatus.Timeout : RecvStatus.EofOrError;
                return RecvStatus.EofOrError;
            }
            catch
            {
                return RecvStatus.EofOrError;
            }
        }
        return RecvStatus.Ok;
    }

    private static (int ExitCode, string Output) RunProcess(string executable, IEnumerable<string> args, int timeoutMs)
    {
        try
        {
            var psi = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var a in args) psi.ArgumentList.Add(a);

            using var p = new Process { StartInfo = psi };
            var sb = new StringBuilder();
            var sbLock = new object();
            p.OutputDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                lock (sbLock) sb.AppendLine(e.Data);
            };
            p.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                lock (sbLock) sb.AppendLine(e.Data);
            };
            p.Start();
            try { p.StandardInput.Close(); } catch { }
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();

            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return (-2, "timed out");
            }
            p.WaitForExit(); // flush async output handlers
            lock (sbLock) return (p.ExitCode, sb.ToString());
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }

    private static string Truncate(string s, int maxLen)
    {
        var clean = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return clean.Length <= maxLen ? clean : clean[..maxLen] + "…";
    }

    // MARK: - State Notifications

    private void EmitSnapshot(bool force = false)
    {
        var snap = GetSnapshot();
        string key = $"{snap.StateKey}|{snap.Serial}|{snap.TransportLabel}|{snap.OutputRouteLabel}|{(int)Math.Round(snap.Gain * 100)}|{snap.Muted}|{snap.DuplicateOnPixel}|{snap.TargetBufferMs}|{snap.StatusDetail}";
        bool changed;
        lock (_stateLock)
        {
            changed = force || key != _lastEmittedKey;
            if (changed) _lastEmittedKey = key;
        }
        if (!changed) return;
        try { StateChanged?.Invoke(snap); } catch { }
    }
}
