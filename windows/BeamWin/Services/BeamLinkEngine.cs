using System.Runtime.InteropServices;
using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace BeamWin.Services;

// Symmetrical Low-Latency UDP PCM Audio Bridge (Windows WASAPI)
// Exact 1:1 Wire Protocol v2 parity with macOS Beam.app (BeamLinkEngine.swift) and BeamPixel:
//   every datagram is AES-256-GCM sealed under the shared link_key (layout in BeamLinkCrypto.cs)
//   UDP :18422 Audio "BLNK": interleaved int16 LE stereo 48 kHz (flags 0 desktop peer, 1 Android Direct UDP)
//   UDP :18423 Control "BLNC": heartbeat JSON (1 Hz RTT probing across Direct Ethernet > LAN Wi-Fi > Tailscale + remote role swap)
// Legacy unauthenticated v1 (16-byte "BLNK" ver=1 header, plain JSON control) is spoken only when
// link_key is empty and the user set link_allow_unauthenticated.

public sealed class BeamLinkSnapshot
{
    public string Mode { get; init; } = "auto";
    public string HostOutputMode { get; init; } = "follow"; // follow | spdif
    public string ActiveRole { get; init; } = "idle";
    public string PeerName { get; init; } = "Peer";
    public bool PeerOnline { get; init; }
    public bool PeerHasSpdif { get; init; }
    public string PeerRole { get; init; } = "idle";
    public string ActiveRouteIp { get; init; } = "";
    public string ActiveRouteLabel { get; init; } = "Peer offline";
    public string ActiveOutDeviceName { get; init; } = "";
    public string ActiveOutDeviceShortName { get; init; } = "Beam";
    public bool IsOutputtingToSpdif { get; init; }
    public double RttMs { get; init; }
    public int TargetBufferMs { get; init; } = 10;
    public double CurrentBufferMs { get; init; }
    public double RemoteGain { get; init; } = 1.0;
    public bool RemoteMuted { get; init; }
    public float RxRms { get; init; }
    public float TxRms { get; init; }
    public ulong PacketsRx { get; init; }
    public ulong PacketsTx { get; init; }
    public ulong Underruns { get; init; }
    public bool VirtualCableReady { get; init; }
    public string StatusDetail { get; init; } = "Standby";
}

internal sealed class AdaptiveAudioRingBuffer
{
    private readonly int _capacity;
    private readonly int _maxCreepFrames;
    private readonly float[] _left;
    private readonly float[] _right;
    private readonly object _lock = new();

    private int _writeIdx;
    private double _readPos;
    private int _availableFrames;
    private double _avgFill;
    private bool _primed;
    private int _fadeInRemaining;
    private float _lastL;
    private float _lastR;

    public int TargetFrames { get; set; }
    public ulong UnderrunCount { get; private set; }
    public float CurrentRms { get; private set; }

    public AdaptiveAudioRingBuffer(int capacity = 8192, int targetFrames = 480, int maxCreepFrames = 1920)
    {
        _capacity = capacity;
        TargetFrames = targetFrames;
        _maxCreepFrames = maxCreepFrames;
        _avgFill = targetFrames;
        _left = new float[capacity];
        _right = new float[capacity];
    }

    public void Reset()
    {
        lock (_lock)
        {
            _writeIdx = 0;
            _readPos = 0.0;
            _availableFrames = 0;
            _primed = false;
            _fadeInRemaining = 0;
            _avgFill = TargetFrames;
            _lastL = 0f;
            _lastR = 0f;
            CurrentRms = 0f;
            UnderrunCount = 0;
        }
    }

    public void PushInt16Stereo(ReadOnlySpan<byte> pcmBytes, int frameCount)
    {
        if (frameCount <= 0 || pcmBytes.Length < frameCount * 4) return;
        lock (_lock)
        {
            int cap = _capacity;
            int maxAllowed = Math.Min(cap - 256, TargetFrames + _maxCreepFrames);
            if (_availableFrames + frameCount > maxAllowed)
            {
                int drop = (_availableFrames + frameCount) - TargetFrames;
                int actualDrop = Math.Min(drop, _availableFrames);
                _readPos = (_readPos + actualDrop) % cap;
                _availableFrames -= actualDrop;
            }

            const float scale = 1.0f / 32768.0f;
            float sumSq = 0f;
            for (int i = 0; i < frameCount; i++)
            {
                short sL = BinaryPrimitives.ReadInt16LittleEndian(pcmBytes.Slice(i * 4, 2));
                short sR = BinaryPrimitives.ReadInt16LittleEndian(pcmBytes.Slice(i * 4 + 2, 2));
                float l = sL * scale;
                float r = sR * scale;
                _left[_writeIdx] = l;
                _right[_writeIdx] = r;
                _writeIdx++;
                if (_writeIdx >= cap) _writeIdx = 0;
                sumSq += l * l + r * r;
            }
            _availableFrames += frameCount;
            if (!_primed && _availableFrames >= TargetFrames)
            {
                _primed = true;
                _fadeInRemaining = 96; // 2 ms de-click ramp
            }
            float rms = MathF.Sqrt(sumSq / Math.Max(1, frameCount * 2));
            CurrentRms = CurrentRms * 0.7f + rms * 0.3f;
        }
    }

    private static float SoftClip(float x)
    {
        const float knee = 0.90f;
        float a = MathF.Abs(x);
        if (a <= knee) return x;
        float excess = a - knee;
        float shaped = knee + 0.10f * (excess / (0.10f + excess));
        return x < 0f ? -shaped : shaped;
    }

    public double PullFloatStereo(float[] outBuf, int offset, int frameCount, float gain, bool muted)
    {
        lock (_lock)
        {
            int cap = _capacity;
            int availNow = _availableFrames;
            if (!_primed || availNow < 4)
            {
                if (_primed)
                {
                    _primed = false;
                    // Only count genuine audible dropouts, never clean silence-gate pauses
                    if (CurrentRms >= 5e-4f || MathF.Abs(_lastL) >= 5e-4f || MathF.Abs(_lastR) >= 5e-4f)
                        UnderrunCount++;
                }
                float l = _lastL;
                float r = _lastR;
                for (int i = 0; i < frameCount; i++)
                {
                    l *= 0.92f;
                    r *= 0.92f;
                    outBuf[offset + i * 2] = l;
                    outBuf[offset + i * 2 + 1] = r;
                }
                _lastL = MathF.Abs(l) < 1e-5f ? 0f : l;
                _lastR = MathF.Abs(r) < 1e-5f ? 0f : r;
                CurrentRms *= 0.85f;
                if (CurrentRms < 1e-4f) CurrentRms = 0f;
                return 0.0;
            }

            _avgFill = _avgFill * 0.992 + availNow * 0.008;
            double err = _avgFill - TargetFrames;
            double step = 1.0 + Math.Clamp(err / 480_000.0, -0.0015, 0.0015);
            if (Math.Abs(err) < 48.0) step = 1.0;

            float effectiveGain = muted ? 0f : gain;
            int consumed = 0;
            double rp = _readPos;
            bool didUnderrunThisBlock = false;

            for (int i = 0; i < frameCount; i++)
            {
                if (_availableFrames - consumed < 2)
                {
                    _lastL *= 0.88f;
                    _lastR *= 0.88f;
                    outBuf[offset + i * 2] = _lastL;
                    outBuf[offset + i * 2 + 1] = _lastR;
                    if (!didUnderrunThisBlock && _primed)
                    {
                        didUnderrunThisBlock = true;
                        _primed = false;
                        if (CurrentRms >= 5e-4f || MathF.Abs(_lastL) >= 5e-4f || MathF.Abs(_lastR) >= 5e-4f)
                            UnderrunCount++;
                    }
                    continue;
                }

                int idx0 = ((int)rp) % cap;
                int idx1 = (idx0 + 1) % cap;
                float frac = (float)(rp - Math.Floor(rp));
                float l = (_left[idx0] * (1f - frac) + _left[idx1] * frac) * effectiveGain;
                float r = (_right[idx0] * (1f - frac) + _right[idx1] * frac) * effectiveGain;

                if (_fadeInRemaining > 0)
                {
                    float f = (96 - _fadeInRemaining) / 96.0f;
                    l *= f;
                    r *= f;
                    _fadeInRemaining--;
                }

                l = SoftClip(l);
                r = SoftClip(r);

                outBuf[offset + i * 2] = l;
                outBuf[offset + i * 2 + 1] = r;
                _lastL = l;
                _lastR = r;

                int prevFloor = (int)Math.Floor(rp);
                rp += step;
                int newFloor = (int)Math.Floor(rp);
                consumed += (newFloor - prevFloor);
                if (rp >= cap) rp -= cap;
            }

            _readPos = rp;
            _availableFrames = Math.Max(0, _availableFrames - consumed);
            return _availableFrames / 48.0;
        }
    }

    /// <summary>
    /// Zero-allocation additive mixer into an already-populated float stereo buffer (with smooth soft-clip knee).
    /// </summary>
    public double PullAndMixFloatStereo(float[] outBuf, int offset, int frameCount, float gain, bool muted)
    {
        lock (_lock)
        {
            int cap = _capacity;
            int availNow = _availableFrames;
            if (!_primed || availNow < 4)
            {
                if (_primed)
                {
                    _primed = false;
                    if (CurrentRms >= 5e-4f || MathF.Abs(_lastL) >= 5e-4f || MathF.Abs(_lastR) >= 5e-4f)
                        UnderrunCount++;
                }
                if (_lastL != 0f || _lastR != 0f)
                {
                    float l = _lastL;
                    float r = _lastR;
                    for (int i = 0; i < frameCount; i++)
                    {
                        l *= 0.92f;
                        r *= 0.92f;
                        outBuf[offset + i * 2] = SoftClip(outBuf[offset + i * 2] + l);
                        outBuf[offset + i * 2 + 1] = SoftClip(outBuf[offset + i * 2 + 1] + r);
                    }
                    _lastL = MathF.Abs(l) < 1e-5f ? 0f : l;
                    _lastR = MathF.Abs(r) < 1e-5f ? 0f : r;
                }
                CurrentRms *= 0.85f;
                if (CurrentRms < 1e-4f) CurrentRms = 0f;
                return 0.0;
            }

            _avgFill = _avgFill * 0.992 + availNow * 0.008;
            double err = _avgFill - TargetFrames;
            double step = 1.0 + Math.Clamp(err / 480_000.0, -0.0015, 0.0015);
            if (Math.Abs(err) < 48.0) step = 1.0;

            float effectiveGain = muted ? 0f : gain;
            int consumed = 0;
            double rp = _readPos;
            bool didUnderrunThisBlock = false;

            for (int i = 0; i < frameCount; i++)
            {
                if (_availableFrames - consumed < 2)
                {
                    _lastL *= 0.88f;
                    _lastR *= 0.88f;
                    outBuf[offset + i * 2] = SoftClip(outBuf[offset + i * 2] + _lastL);
                    outBuf[offset + i * 2 + 1] = SoftClip(outBuf[offset + i * 2 + 1] + _lastR);
                    if (!didUnderrunThisBlock && _primed)
                    {
                        didUnderrunThisBlock = true;
                        _primed = false;
                        if (CurrentRms >= 5e-4f || MathF.Abs(_lastL) >= 5e-4f || MathF.Abs(_lastR) >= 5e-4f)
                            UnderrunCount++;
                    }
                    continue;
                }

                int idx0 = ((int)rp) % cap;
                int idx1 = (idx0 + 1) % cap;
                float frac = (float)(rp - Math.Floor(rp));
                float l = (_left[idx0] * (1f - frac) + _left[idx1] * frac) * effectiveGain;
                float r = (_right[idx0] * (1f - frac) + _right[idx1] * frac) * effectiveGain;

                if (_fadeInRemaining > 0)
                {
                    float f = (96 - _fadeInRemaining) / 96.0f;
                    l *= f;
                    r *= f;
                    _fadeInRemaining--;
                }

                _lastL = l;
                _lastR = r;

                outBuf[offset + i * 2] = SoftClip(outBuf[offset + i * 2] + l);
                outBuf[offset + i * 2 + 1] = SoftClip(outBuf[offset + i * 2 + 1] + r);

                int prevFloor = (int)Math.Floor(rp);
                rp += step;
                int newFloor = (int)Math.Floor(rp);
                consumed += (newFloor - prevFloor);
                if (rp >= cap) rp -= cap;
            }

            _readPos = rp;
            _availableFrames = Math.Max(0, _availableFrames - consumed);
            return _availableFrames / 48.0;
        }
    }
}

internal sealed class LowLatencyLoopbackCapture : WasapiCapture
{
    public LowLatencyLoopbackCapture(MMDevice captureDevice)
        : base(captureDevice, useEventSync: false, audioBufferMillisecondsLength: 8)
    { }

    protected override AudioClientStreamFlags GetAudioClientStreamFlags() =>
        AudioClientStreamFlags.Loopback | base.GetAudioClientStreamFlags();
}

internal sealed class SilenceSampleProvider : ISampleProvider
{
    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);

    public int Read(float[] buffer, int offset, int count)
    {
        Array.Clear(buffer, offset, count);
        return count;
    }
}

internal sealed class RingSampleProvider : ISampleProvider
{
    private readonly AdaptiveAudioRingBuffer _ring;
    private readonly AdaptiveAudioRingBuffer _pixelRing;
    private readonly Func<(float Gain, bool Muted)> _gainProvider;
    private readonly Func<(float Gain, bool Muted)> _pixelGainProvider;
    private readonly Action<double> _onFillMs;
    private readonly Action<double> _onPixelFillMs;

    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);

    public RingSampleProvider(
        AdaptiveAudioRingBuffer ring,
        AdaptiveAudioRingBuffer pixelRing,
        Func<(float Gain, bool Muted)> gainProvider,
        Func<(float Gain, bool Muted)> pixelGainProvider,
        Action<double> onFillMs,
        Action<double> onPixelFillMs)
    {
        _ring = ring;
        _pixelRing = pixelRing;
        _gainProvider = gainProvider;
        _pixelGainProvider = pixelGainProvider;
        _onFillMs = onFillMs;
        _onPixelFillMs = onPixelFillMs;
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int frames = count / 2;
        var (gain, muted) = _gainProvider();
        double fillMs = _ring.PullFloatStereo(buffer, offset, frames, gain, muted);
        _onFillMs(fillMs);

        var (pxGain, pxMuted) = _pixelGainProvider();
        double pxFillMs = _pixelRing.PullAndMixFloatStereo(buffer, offset, frames, pxGain, pxMuted);
        _onPixelFillMs(pxFillMs);
        return frames * 2;
    }
}

public sealed class BeamLinkEngine : IDisposable
{
    public const int AudioPort = 18422;
    public const int CtrlPort = 18423;
    public const int SampleRate = 48000;
    public const int PacketFrames = 192; // 4.0 ms @ 48 kHz -> 784 bytes UDP

    private string LocalPeerName = Environment.MachineName;
    private string RemotePeerName = "Peer";

    private readonly List<(string Ip, string Label)> _candidateIps = new();

    private readonly Dictionary<string, (double RttMs, DateTime LastSeen, string Label)> _routeStats = new();
    private readonly object _stateLock = new();
    private readonly object _roleLock = new();
    private readonly AdaptiveAudioRingBuffer _ring = new();
    private readonly AdaptiveAudioRingBuffer _pixelRing = new(capacity: 16384, targetFrames: 2400, maxCreepFrames: 4800);

    private string _mode = "auto"; // auto | host | client | off
    // Client (Secondary) role captures everything this PC plays and sends it to the peer. Unless the
    // user opts in (link_allow_remote_capture), only the user's own choice of "client" starts it:
    // Auto mode never follows the peer into it and a peer's set_mode "client" request is refused.
    private readonly bool _allowRemoteCapture;
    private string _hostOutputMode = "follow"; // follow | spdif
    private string _activeRole = "idle"; // idle | host | client
    private bool _localHasSpdif;
    private bool _virtualCableReady;
    private bool _peerHasSpdif;
    private string _peerRole = "idle";
    private string _peerMode = ""; // peer's advertised link mode; "" = not sent (older build)
    private DateTime _peerLastSeen = DateTime.MinValue;
    private string _activeRouteIp = "";
    private string _activeRouteLabel = "Peer offline";
    private double _activeRttMs;
    private IPEndPoint? _txAudioEndPoint;

    private volatile float _remoteGain = 1.0f;
    private volatile bool _remoteMuted;
    private int _targetBufferMs = 10;
    private double _currentBufferMs;
    private long _packetsRx;
    private long _packetsTx;
    private uint _txSeq;
    private volatile float _txRms;
    private string _statusDetail = "Standby";
    // Set when :18422/:18423 could not be bound exclusively (another program holds them); shown instead of _statusDetail.
    private volatile string? _udpBindError;

    // Native Android / Pixel raw PCM mixer state (1:1 parity with BeamLinkEngine.swift)
    // Supports BOTH ADB scrcpy-server PCM and Direct BeamLink UDP (flags == 1 on UDP :18422)
    private volatile bool _pixelStreaming;
    private volatile float _pixelGain = 1.0f;
    private volatile bool _pixelMuted;
    private int _pixelTargetBufferMs = 50;
    private double _pixelBufferMs;
    private DateTime _lastPixelRxTime = DateTime.MinValue;
    private DateTime _lastDirectPixelUdpTime = DateTime.MinValue;
    private string _directPixelUdpSourceIp = "";
    private long _directPixelUdpPacketsRx;
    private volatile bool _directPixelUdpActiveFlag;
    private DateTime _lastAudioRxTime = DateTime.MinValue;
    private readonly HashSet<string> _allowedPixelIps = new(StringComparer.OrdinalIgnoreCase);

    // BeamLink v2 security: datagrams are sealed with the pairing key (link_key). Without a key
    // BeamLink UDP stays silent unless the user opted into legacy v1 (link_allow_unauthenticated).
    private readonly BeamLinkCodec? _codec;
    private readonly bool _legacyV1;
    private readonly string _linkKeyProblem = "";
    private readonly BeamLinkSender _audioSender = new();
    private readonly BeamLinkSender _ctrlSender = new();
    private readonly BeamLinkReplayWindow _peerAudioReplay = new();
    private readonly BeamLinkReplayWindow _pixelAudioReplay = new();
    private readonly BeamLinkReplayWindow _ctrlReplay = new();
    private bool LinkUdpEnabled => _codec != null || _legacyV1;

    private Socket? _audioSock;
    private Socket? _ctrlSock;
    private CancellationTokenSource? _cts;
    private bool _running;
    private volatile bool _uiActive;
    private bool _directEthUpCached;
    private DateTime _lastEthCheckUtc = DateTime.MinValue;
    private bool _lastHbPeerAlive;
    private AudioDeviceWatcher? _deviceWatcher;
    private DateTime _lastWatcherTriggerUtc = DateTime.MinValue;

    public void SetUiActive(bool active) => _uiActive = active;

    private static bool IsDirectEthernetLinkUp()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork &&
                        ua.Address.ToString().StartsWith("10.99.", StringComparison.Ordinal))
                        return true;
                }
            }
        }
        catch { }
        return false;
    }

    private WasapiOut? _wasapiOut;
    private MMDevice? _activeOutDevice;
    private string _activeOutDeviceId = "";
    private string _activeOutDeviceName = "";
    private string _preferredFollowOutName = "";
    private LowLatencyLoopbackCapture? _loopback;
    private MMDevice? _activeCaptureDevice;
    private WasapiOut? _clientSilentKeepAlive;
    private MMDevice? _clientSilentDevice;
    private string _activeCaptureDeviceId = "";
    // Set from PlaybackStopped / RecordingStopped when WASAPI stops the engine with an error
    // (AUDCLNT_E_DEVICE_INVALIDATED after a format change, audio service restart or sleep/resume).
    // EvaluateRoleSerial treats the engine as dead when the reference still matches the active one.
    private volatile WasapiOut? _faultedOut;
    private volatile LowLatencyLoopbackCapture? _faultedCapture;
    private DateTime _lastEngineRetry = DateTime.MinValue; // heartbeat loop, under _stateLock
    private bool _timerPeriodActive;
    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint uPeriod);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint uPeriod);
    private string? _previousOutputBeforeClient;

    // Packetizer + resampler state (owned exclusively by WASAPI DataAvailable callback)
    private readonly short[] _txAccum = new short[PacketFrames * 2];
    private readonly byte[] _txPacketBuf = new byte[16 + PacketFrames * 4];
    private readonly byte[] _txSealBuf = new byte[BeamLinkWire.Overhead + PacketFrames * 4];
    private float[] _txFloatBuf = new float[2048];
    private float[] _txInBuf = new float[2048]; // decoded stereo input before resampling
    private int _txAccumFrames;
    private int _txSilentFrames;
    private double _resamplePhase;
    private float _prevResampleL;
    private float _prevResampleR;

    public event Action<BeamLinkSnapshot>? StateChanged;
    public event Action? AudioDevicesChanged;
    public event Action<bool>? DirectPixelUdpChanged;

    public BeamLinkEngine()
    {
        var cfg = BeamConfig.Load();
        if (cfg.LinkMode is "auto" or "host" or "client" or "off")
            _mode = cfg.LinkMode;
        if (cfg.LinkHostOutput is "follow" or "spdif")
            _hostOutputMode = cfg.LinkHostOutput;
        _allowRemoteCapture = cfg.LinkAllowRemoteCapture;
        if (cfg.LinkBufferMs is 6 or 10 or 16)
        {
            _targetBufferMs = cfg.LinkBufferMs;
            _ring.TargetFrames = cfg.LinkBufferMs * 48;
        }
        _remoteGain = (float)Math.Clamp(cfg.LinkRemoteGain, 0.0, 1.5);
        _pixelGain = (float)Math.Clamp(cfg.PixelGain, 0.0, 1.5);
        _pixelMuted = cfg.PixelMuted;
        if (cfg.PixelBufferMs is 35 or 50 or 80)
        {
            _pixelTargetBufferMs = cfg.PixelBufferMs;
            _pixelRing.TargetFrames = cfg.PixelBufferMs * 48;
        }
        if (!string.IsNullOrWhiteSpace(cfg.LinkLocalName))
            LocalPeerName = cfg.LinkLocalName.Trim();
        if (!string.IsNullOrWhiteSpace(cfg.LinkPeerName))
            RemotePeerName = LanText.Sanitize(cfg.LinkPeerName, "Peer");

        var seenPeerIps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddPeerCandidate(string? rawIp)
        {
            if (string.IsNullOrWhiteSpace(rawIp)) return;
            var ip = rawIp.Trim();
            if (seenPeerIps.Add(ip))
                _candidateIps.Add((ip, ClassifyRouteLabel(ip)));
        }
        AddPeerCandidate(cfg.LinkPeerIp);
        if (cfg.LinkPeerIps != null)
        {
            foreach (var ip in cfg.LinkPeerIps)
                AddPeerCandidate(ip);
        }

        RefreshAllowedPixelIps(cfg);

        var key = BeamLinkWire.DeriveKey(cfg.LinkKey);
        if (key != null)
        {
            try { _codec = new BeamLinkCodec(key); }
            catch (Exception ex) { _linkKeyProblem = $"BeamLink off · AES-GCM unavailable ({ex.GetType().Name})"; }
            CryptographicOperations.ZeroMemory(key);
        }
        else if (!string.IsNullOrWhiteSpace(cfg.LinkKey))
        {
            _linkKeyProblem = $"BeamLink off · link_key needs {BeamLinkWire.MinKeyChars}+ characters";
        }
        else if (cfg.LinkAllowUnauthenticated)
        {
            _legacyV1 = true;
        }
        else
        {
            _linkKeyProblem = "BeamLink off · set link_key (same on both computers)";
        }
    }

    public void RefreshAllowedPixelIps(BeamConfigData? cfg = null)
    {
        cfg ??= BeamConfig.Load();
        // No implicit 127.0.0.1: Direct UDP comes from the phone's own address, and the adb bridge
        // hands its PCM to the mixer in-process (PushPixelPcm), not over UDP.
        var ips = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(cfg.PixelLanIp)) ips.Add(cfg.PixelLanIp.Trim());
        if (!string.IsNullOrWhiteSpace(cfg.PixelTailscaleIp)) ips.Add(cfg.PixelTailscaleIp.Trim());
        if (cfg.PixelAllowedIps != null)
        {
            foreach (var ip in cfg.PixelAllowedIps)
            {
                if (!string.IsNullOrWhiteSpace(ip)) ips.Add(ip.Trim());
            }
        }
        try
        {
            var bridgePath = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".config", "pixel-bridge", "config.json");
            if (System.IO.File.Exists(bridgePath))
            {
                using var doc = JsonDocument.Parse(System.IO.File.ReadAllText(bridgePath));
                var root = doc.RootElement;
                if (root.TryGetProperty("lan_ip", out var lan) && !string.IsNullOrWhiteSpace(lan.GetString()))
                    ips.Add(lan.GetString()!.Trim());
                if (root.TryGetProperty("tailscale_ip", out var ts) && !string.IsNullOrWhiteSpace(ts.GetString()))
                    ips.Add(ts.GetString()!.Trim());
            }
        }
        catch { }

        lock (_stateLock)
        {
            _allowedPixelIps.Clear();
            foreach (var ip in ips) _allowedPixelIps.Add(ip);
        }
    }

    public bool IsAllowedPixelIp(string ip)
    {
        if (string.IsNullOrWhiteSpace(ip)) return false;
        lock (_stateLock)
        {
            return _allowedPixelIps.Contains(ip);
        }
    }

    public bool IsDirectPixelUdpActive
    {
        get
        {
            lock (_stateLock)
            {
                return (DateTime.UtcNow - _lastDirectPixelUdpTime).TotalSeconds < 3.5;
            }
        }
    }

    public (bool Active, string SourceIp, ulong PacketsRx) GetDirectPixelUdpStats()
    {
        lock (_stateLock)
        {
            bool active = (DateTime.UtcNow - _lastDirectPixelUdpTime).TotalSeconds < 3.5;
            return (active, active ? _directPixelUdpSourceIp : "", (ulong)Interlocked.Read(ref _directPixelUdpPacketsRx));
        }
    }

    private bool IsAnyPixelStreamingLocked(DateTime nowUtc) =>
        _pixelStreaming || (nowUtc - _lastDirectPixelUdpTime).TotalSeconds < 3.5;

    public void Start()
    {
        lock (_stateLock)
        {
            if (_running) return;
            _running = true;
        }
        _cts = new CancellationTokenSource();
        _audioSock = TryMakeUdpSocket(AudioPort);
        _ctrlSock = TryMakeUdpSocket(CtrlPort);
        _udpBindError = _audioSock == null || _ctrlSock == null
            ? $"BeamLink off · UDP :{AudioPort}/:{CtrlPort} is in use by another program (restart BeamWin once it is free)"
            : null;

        _deviceWatcher = new AudioDeviceWatcher();
        _deviceWatcher.DefaultRenderDeviceChanged += _ => OnAudioSystemChanged();
        _deviceWatcher.DevicesChanged += OnAudioSystemChanged;

        var ct = _cts.Token;
        _ = Task.Factory.StartNew(() => AudioRecvLoop(ct), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        _ = Task.Factory.StartNew(() => CtrlRecvLoop(ct), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        _ = Task.Factory.StartNew(() => HeartbeatLoop(ct), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        EvaluateRoleAsync();
    }

    public void Stop()
    {
        lock (_stateLock)
        {
            if (!_running) return;
            _running = false;
        }
        try { _deviceWatcher?.Dispose(); } catch { }
        _deviceWatcher = null;
        try { _cts?.Cancel(); } catch { }
        lock (_roleLock)
        {
            StopAudioEngines(restoreOutput: true);
        }
        try { _audioSock?.Close(); _audioSock?.Dispose(); } catch { }
        try { _ctrlSock?.Close(); _ctrlSock?.Dispose(); } catch { }
        _audioSock = null;
        _ctrlSock = null;
        _cts?.Dispose();
        _cts = null;
    }

    private void OnAudioSystemChanged()
    {
        // Debounce rapid Windows CoreAudio multi-role notifications (Console + Multimedia + Communications)
        var now = DateTime.UtcNow;
        lock (_stateLock)
        {
            if ((now - _lastWatcherTriggerUtc).TotalMilliseconds < 120) return;
            _lastWatcherTriggerUtc = now;
        }
        _ = Task.Run(async () =>
        {
            await Task.Delay(60).ConfigureAwait(false);
            var st = WindowsAudioHelper.Inspect(false);
            lock (_stateLock)
            {
                _localHasSpdif = st.SpdifConnected;
                _virtualCableReady = st.HasVirtualCable;
                if (!string.IsNullOrWhiteSpace(st.DefaultOutputName) && !WindowsAudioState.IsVirtualOrMirrorName(st.DefaultOutputName))
                    _preferredFollowOutName = st.DefaultOutputName;
            }
            EvaluateRoleSerial();
            try { AudioDevicesChanged?.Invoke(); } catch { }
        });
    }

    public void NotifyDefaultOutputChanged() => EvaluateRoleAsync();

    /// <summary>Called on resume from sleep: endpoints may have been invalidated while suspended.</summary>
    public void NotifyPowerResumed() => EvaluateRoleAsync();

    public void SetHostOutputMode(string newOutputMode)
    {
        string normalized = newOutputMode is "spdif" or "beam" ? "spdif" : "follow";
        bool changed;
        lock (_stateLock)
        {
            changed = _hostOutputMode != normalized;
            _hostOutputMode = normalized;
        }
        BeamConfig.Update(c => c.LinkHostOutput = normalized);
        if (changed) EvaluateRoleAsync();
        else EmitSnapshot();
    }

    public bool IsRoutingToSpdif
    {
        get
        {
            lock (_stateLock)
            {
                if (_activeRole == "client") return false;
                if (!string.IsNullOrEmpty(_activeOutDeviceName))
                    return WindowsAudioState.IsSpdifName(_activeOutDeviceName);
                if (_hostOutputMode == "spdif")
                    return _localHasSpdif;
                if (!string.IsNullOrEmpty(_preferredFollowOutName))
                    return WindowsAudioState.IsSpdifName(_preferredFollowOutName);
                return false;
            }
        }
    }

    public void SetMode(string newMode, bool syncPeer = false)
    {
        if (newMode is not ("auto" or "host" or "client" or "off")) return;
        string peerMode;
        lock (_stateLock)
        {
            _mode = newMode;
            peerMode = _peerMode;
        }
        BeamConfig.Update(c => c.LinkMode = newMode);
        if (syncPeer)
        {
            if (newMode == "host") SendPeerCommand("set_mode", "client");
            else if (newMode == "client") SendPeerCommand("set_mode", "host");
            else if (newMode == "auto") SendPeerCommand("set_mode", "auto");
            // Switching off: a peer that may be sending to us (client or auto, or an older build that
            // does not report its mode) goes back to auto and re-evaluates now. A peer the user set
            // to Primary or Off keeps that choice; it never sends audio here anyway.
            else if (newMode == "off" && peerMode is not ("host" or "off")) SendPeerCommand("set_mode", "auto");
        }
        EvaluateRoleAsync();
    }

    public void SwapRoles()
    {
        string cur;
        lock (_stateLock) cur = _activeRole;
        if (cur == "host") SetMode("client", syncPeer: true);
        else SetMode("host", syncPeer: true);
    }

    /// <summary>True when link_allow_remote_capture lets peers and agents start client capture.</summary>
    public bool AllowRemoteCapture => _allowRemoteCapture;

    /// <summary>True when SwapRoles() would turn this computer into the capturing client.</summary>
    public bool SwapWouldStartCapture
    {
        get { lock (_stateLock) return _activeRole == "host"; }
    }

    public void SetTargetBufferMs(int ms)
    {
        int clamped = (ms is 6 or 10 or 16) ? ms : 10;
        lock (_stateLock)
        {
            _targetBufferMs = clamped;
            _ring.TargetFrames = clamped * 48;
        }
        BeamConfig.Update(c => c.LinkBufferMs = clamped);
        EmitSnapshot();
    }

    public void SetRemoteGain(double gain)
    {
        float g = (float)Math.Clamp(gain, 0.0, 1.5);
        _remoteGain = g;
        BeamConfig.Update(c => c.LinkRemoteGain = Math.Round(g, 2));
        EmitSnapshot();
    }

    public void SetRemoteMuted(bool muted)
    {
        _remoteMuted = muted;
        EmitSnapshot();
    }

    // MARK: Native Android / Pixel Raw-PCM Mixer Input (True BeamLink Parity)

    public void PushPixelPcm(ReadOnlySpan<byte> pcmBytes, int frameCount)
    {
        if (frameCount <= 0 || pcmBytes.Length < frameCount * 4) return;
        bool needHostStart;
        lock (_stateLock)
        {
            _lastPixelRxTime = DateTime.UtcNow;
            needHostStart = _running && _activeRole != "client" && _wasapiOut == null;
        }
        if (needHostStart)
        {
            EnsureHostReceiverActiveAsync(allowWhenIdle: true);
        }
        _pixelRing.PushInt16Stereo(pcmBytes, frameCount);
    }

    public void SetPixelStreaming(bool active)
    {
        lock (_stateLock)
        {
            _pixelStreaming = active;
            if (active) _lastPixelRxTime = DateTime.UtcNow;
        }
        if (active)
        {
            EnsureHostReceiverActiveAsync(allowWhenIdle: true);
            EvaluateRoleAsync();
        }
        else
        {
            _pixelRing.Reset();
            _pixelBufferMs = 0;
            EvaluateRoleAsync();
        }
        EmitSnapshot();
    }

    public void SetPixelGain(double gain)
    {
        float g = (float)Math.Clamp(gain, 0.0, 1.5);
        _pixelGain = g;
        BeamConfig.Update(c => c.PixelGain = Math.Round(g, 2));
    }

    public void SetPixelMuted(bool muted)
    {
        _pixelMuted = muted;
        BeamConfig.Update(c => c.PixelMuted = muted);
    }

    public void SetPixelTargetBufferMs(int ms)
    {
        int clamped = (ms is 35 or 50 or 80) ? ms : 50;
        lock (_stateLock)
        {
            _pixelTargetBufferMs = clamped;
            _pixelRing.TargetFrames = clamped * 48;
        }
        BeamConfig.Update(c => c.PixelBufferMs = clamped);
    }

    public (float Rms, double FillMs, ulong Underruns, double Gain, bool Muted, int TargetBufferMs, string RouteLabel) GetPixelMixStats()
    {
        string role, outName, followName, hostMode;
        bool spdif;
        int tgt;
        double fill;
        lock (_stateLock)
        {
            role = _activeRole;
            outName = _activeOutDeviceName;
            followName = _preferredFollowOutName;
            hostMode = _hostOutputMode;
            spdif = _localHasSpdif;
            tgt = _pixelTargetBufferMs;
            fill = _pixelBufferMs;
        }

        string route;
        if (role == "client")
            route = $"→ {RemotePeerName} (BeamLink)";
        else if (!string.IsNullOrEmpty(outName))
            route = $"→ {WindowsAudioState.ShortenDeviceName(outName)}";
        else if (hostMode == "spdif" && spdif)
            route = "→ Beam";
        else if (!string.IsNullOrEmpty(followName))
            route = $"→ {WindowsAudioState.ShortenDeviceName(followName)}";
        else
            route = "→ Selected Output";

        return (_pixelRing.CurrentRms, fill, _pixelRing.UnderrunCount, _pixelGain, _pixelMuted, tgt, route);
    }

    private const string SpdifPlaceholderName = "S/PDIF adapter";

    public void NotifyLocalHardware(bool hasSpdif, bool hasVirtualCable, string? defaultOutputName = null)
    {
        bool changed;
        lock (_stateLock)
        {
            string nextFollow = (!string.IsNullOrWhiteSpace(defaultOutputName) && !WindowsAudioState.IsVirtualOrMirrorName(defaultOutputName))
                ? defaultOutputName
                : _preferredFollowOutName;
            changed = (_localHasSpdif != hasSpdif) || (_virtualCableReady != hasVirtualCable) || (_preferredFollowOutName != nextFollow);
            _localHasSpdif = hasSpdif;
            _virtualCableReady = hasVirtualCable;
            _preferredFollowOutName = nextFollow;
        }
        if (changed) EvaluateRoleAsync();
    }

    public BeamLinkSnapshot GetSnapshot()
    {
        lock (_stateLock)
        {
            var now = DateTime.UtcNow;
            bool peerAlive = (now - _peerLastSeen).TotalSeconds < 6.5;
            // No output open yet: name the S/PDIF adapter generically when that is where the mix goes.
            bool spdifPlaceholder = string.IsNullOrEmpty(_activeOutDeviceName) && _localHasSpdif &&
                (_hostOutputMode == "spdif" || string.IsNullOrEmpty(_preferredFollowOutName));
            string effOutName = !string.IsNullOrEmpty(_activeOutDeviceName)
                ? _activeOutDeviceName
                : (spdifPlaceholder ? SpdifPlaceholderName : _preferredFollowOutName);
            string shortOut = !string.IsNullOrEmpty(effOutName)
                ? WindowsAudioState.ShortenDeviceName(effOutName, spdifPlaceholder ? true : null)
                : "Output";
            bool isSpdifOut = spdifPlaceholder || (!string.IsNullOrEmpty(effOutName)
                ? WindowsAudioState.IsSpdifName(effOutName)
                : (_hostOutputMode == "spdif" && _localHasSpdif));

            return new BeamLinkSnapshot
            {
                Mode = _mode,
                HostOutputMode = _hostOutputMode,
                ActiveRole = _activeRole,
                PeerName = RemotePeerName,
                PeerOnline = peerAlive,
                PeerHasSpdif = _peerHasSpdif,
                PeerRole = _peerRole,
                ActiveRouteIp = _activeRouteIp,
                ActiveRouteLabel = peerAlive ? _activeRouteLabel : "Peer offline",
                ActiveOutDeviceName = effOutName,
                ActiveOutDeviceShortName = shortOut,
                IsOutputtingToSpdif = isSpdifOut,
                RttMs = peerAlive ? _activeRttMs : 0,
                TargetBufferMs = _targetBufferMs,
                CurrentBufferMs = _currentBufferMs,
                RemoteGain = _remoteGain,
                RemoteMuted = _remoteMuted,
                RxRms = _ring.CurrentRms,
                TxRms = _txRms,
                PacketsRx = (ulong)Interlocked.Read(ref _packetsRx),
                PacketsTx = (ulong)Interlocked.Read(ref _packetsTx),
                Underruns = _ring.UnderrunCount,
                VirtualCableReady = _virtualCableReady,
                StatusDetail = _udpBindError ?? _statusDetail
            };
        }
    }

    public byte[] GetStatusJsonBytes()
    {
        var s = GetSnapshot();
        var (pxUdpActive, pxUdpIp, pxUdpPkts) = GetDirectPixelUdpStats();
        var payload = new
        {
            local_peer = LocalPeerName,
            remote_peer = s.PeerName,
            mode = s.Mode,
            host_output_mode = s.HostOutputMode,
            active_role = s.ActiveRole,
            peer_online = s.PeerOnline,
            peer_has_spdif = s.PeerHasSpdif,
            peer_role = s.PeerRole,
            route_ip = s.ActiveRouteIp,
            route_label = s.ActiveRouteLabel,
            output_device = s.ActiveOutDeviceName,
            output_short = s.ActiveOutDeviceShortName,
            output_is_spdif = s.IsOutputtingToSpdif,
            rtt_ms = Math.Round(s.RttMs, 1),
            target_buffer_ms = s.TargetBufferMs,
            current_buffer_ms = Math.Round(s.CurrentBufferMs, 1),
            remote_gain = Math.Round(s.RemoteGain, 2),
            remote_muted = s.RemoteMuted,
            rx_rms = Math.Round(s.RxRms, 4),
            tx_rms = Math.Round(s.TxRms, 4),
            packets_rx = s.PacketsRx,
            packets_tx = s.PacketsTx,
            underruns = s.Underruns,
            virtual_cable_ready = s.VirtualCableReady,
            pixel_direct_udp_active = pxUdpActive,
            pixel_direct_udp_ip = pxUdpIp,
            pixel_direct_udp_packets = pxUdpPkts,
            link_protocol = _codec != null ? "v2-aes-gcm" : (_legacyV1 ? "v1-unauthenticated" : "off"),
            status_detail = s.StatusDetail
        };
        return JsonSerializer.SerializeToUtf8Bytes(payload);
    }

    private void EmitSnapshot()
    {
        var snap = GetSnapshot();
        StateChanged?.Invoke(snap);
    }

    /// <summary>
    /// Role this computer should take ("idle" | "host" | "client") from its own link mode and the peer's
    /// last heartbeat. Pure, so the decision table can be checked without sockets (see RoleTableSelfCheck).
    /// </summary>
    internal static string DecideRole(string mode, bool localSpdif, bool peerAlive, bool peerSpdif,
                                      string peerRole, string peerMode, bool allowRemoteCapture)
    {
        // A peer whose BeamLink is Off drops every PC audio packet, so never send to it. Older builds
        // do not report their mode (""), and an Off machine on this build also advertises
        // has_spdif=false and role idle, so they are covered by the checks below as well.
        bool peerReceives = peerAlive && peerMode != "off";
        // Auto mode becomes the capturing client only with link_allow_remote_capture; otherwise the
        // peer's heartbeat claims (has_spdif / role) never start capture on their own.
        bool peerWantsAudio = PeerWantsAudio(peerAlive, peerSpdif, peerRole, peerMode);
        return mode switch
        {
            "off" => "idle",
            "host" => "host",
            "client" => peerReceives ? "client" : "idle",
            _ => localSpdif ? "host" : (peerWantsAudio && allowRemoteCapture ? "client" : "idle")
        };
    }

    /// <summary>True when the peer is online, not Off, and asks for audio (has SPDIF or is Primary).</summary>
    internal static bool PeerWantsAudio(bool peerAlive, bool peerSpdif, string peerRole, string peerMode) =>
        peerAlive && peerMode != "off" && (peerSpdif || peerRole == "host");

    /// <summary>Decision-table check for DecideRole, reported by --smoke-test. Returns failing rows ("" = all pass).</summary>
    internal static string RoleTableSelfCheck()
    {
        var rows = new (string Mode, bool Spdif, bool Alive, bool PSpdif, string PRole, string PMode, bool Allow, string Want)[]
        {
            ("off",    true,  true,  true,  "host", "auto", true,  "idle"),
            ("host",   false, false, false, "idle", "",     false, "host"),
            ("auto",   true,  true,  true,  "host", "auto", true,  "host"),
            ("auto",   false, true,  true,  "idle", "auto", true,  "client"),
            ("auto",   false, true,  false, "host", "host", true,  "client"),
            ("auto",   false, true,  true,  "idle", "",     true,  "client"),  // older peer without mode
            ("auto",   false, true,  true,  "idle", "auto", false, "idle"),    // remote capture not allowed
            ("auto",   false, false, true,  "host", "auto", true,  "idle"),    // peer offline
            ("auto",   false, true,  true,  "idle", "off",  true,  "idle"),    // ENG-V1: peer is Off
            ("auto",   false, true,  false, "idle", "off",  true,  "idle"),
            ("client", false, true,  false, "idle", "auto", false, "client"),
            ("client", false, false, false, "idle", "auto", false, "idle"),
            ("client", false, true,  true,  "idle", "off",  false, "idle"),    // ENG-V1: peer is Off
        };
        var failed = new List<string>();
        foreach (var r in rows)
        {
            string got = DecideRole(r.Mode, r.Spdif, r.Alive, r.PSpdif, r.PRole, r.PMode, r.Allow);
            if (got != r.Want) failed.Add($"{r.Mode}/{r.PMode}:{got}!={r.Want}");
        }
        return string.Join(", ", failed);
    }

    private void EvaluateRoleAsync()
    {
        _ = Task.Run(EvaluateRoleSerial);
    }

    private void EvaluateRoleSerial()
    {
        lock (_roleLock)
        {
            string m, pRole, pMode, oldRole;
            bool isRunning, spdif, pAlive, pSpdif, pxActive;
            double audioIdleSec;
            var now = DateTime.UtcNow;
            lock (_stateLock)
            {
                isRunning = _running;
                m = _mode;
                spdif = _localHasSpdif;
                pAlive = (now - _peerLastSeen).TotalSeconds < 6.5;
                pSpdif = _peerHasSpdif;
                pRole = _peerRole;
                pMode = _peerMode;
                oldRole = _activeRole;
                pxActive = IsAnyPixelStreamingLocked(now);
                audioIdleSec = (now - _lastAudioRxTime).TotalSeconds;
            }
            if (!isRunning) return;

            // An engine WASAPI stopped with an error is dead even though the reference is still set:
            // recreate it on the same endpoint instead of keeping the role "active" and silent.
            bool outFaulted = _wasapiOut != null && ReferenceEquals(_faultedOut, _wasapiOut);
            bool captureFaulted = _loopback != null && ReferenceEquals(_faultedCapture, _loopback);

            bool peerWantsAudio = PeerWantsAudio(pAlive, pSpdif, pRole, pMode);
            string desired = DecideRole(m, spdif, pAlive, pSpdif, pRole, pMode, _allowRemoteCapture);

            if (desired == oldRole)
            {
                bool deviceChanged = false;
                if (desired == "host")
                {
                    if (_wasapiOut != null)
                    {
                        // Lazy Host standby (1:1 parity with macOS): release WASAPI output after 8s idle
                        // so headphones/Bluetooth aren't held awake and idle audio CPU drops to 0%.
                        if (!pxActive && audioIdleSec > 8.0)
                        {
                            StopAudioEngines(restoreOutput: false);
                            lock (_stateLock)
                            {
                                _statusDetail = "Standby (UDP :18422 on-demand)";
                                _currentBufferMs = 0;
                            }
                            deviceChanged = true;
                        }
                        else
                        {
                            var target = FindPreferredHostDevice();
                            if (target != null)
                            {
                                if (outFaulted || !string.Equals(target.ID, _activeOutDeviceId, StringComparison.OrdinalIgnoreCase))
                                {
                                    StartHostReceiver(target);
                                    deviceChanged = true;
                                }
                                else
                                {
                                    target.Dispose();
                                    UpdateHostStatusDetailLocked();
                                }
                            }
                            else if (outFaulted)
                            {
                                StopAudioEngines(restoreOutput: false);
                                lock (_stateLock) _statusDetail = "No WASAPI output device";
                                deviceChanged = true;
                            }
                            else
                            {
                                UpdateHostStatusDetailLocked();
                            }
                        }
                    }
                    else if (pxActive || audioIdleSec <= 8.0)
                    {
                        var target = FindPreferredHostDevice();
                        if (target != null)
                        {
                            StartHostReceiver(target);
                            deviceChanged = true;
                        }
                    }
                }
                else if (desired == "idle")
                {
                    if (pxActive)
                    {
                        var target = FindPreferredHostDevice();
                        if (target != null)
                        {
                            if (_wasapiOut == null || outFaulted || !string.Equals(target.ID, _activeOutDeviceId, StringComparison.OrdinalIgnoreCase))
                            {
                                StartHostReceiver(target);
                                deviceChanged = true;
                            }
                            else
                            {
                                target.Dispose();
                                UpdateHostStatusDetailLocked();
                            }
                        }
                        else if (outFaulted)
                        {
                            StopAudioEngines(restoreOutput: false);
                            lock (_stateLock) _statusDetail = "No WASAPI output device";
                            deviceChanged = true;
                        }
                        else if (_wasapiOut != null)
                        {
                            UpdateHostStatusDetailLocked();
                        }
                    }
                    else if (_wasapiOut != null)
                    {
                        StopAudioEngines(restoreOutput: false);
                        lock (_stateLock)
                        {
                            _statusDetail = IdleStatusLocked(m, peerWantsAudio);
                            _currentBufferMs = 0;
                        }
                        deviceChanged = true;
                    }
                    else
                    {
                        lock (_stateLock)
                        {
                            string idleStatus = IdleStatusLocked(m, peerWantsAudio);
                            if (_statusDetail != idleStatus)
                            {
                                _statusDetail = idleStatus;
                                deviceChanged = true;
                            }
                        }
                    }
                }
                else if (desired == "client")
                {
                    // A capture that died with an error (or a restart that failed) is started again.
                    if (_loopback == null || captureFaulted)
                    {
                        StartClientSender();
                        deviceChanged = true;
                    }
                    // If capturing default Windows output (no VB-Cable) and user changed Windows default, re-bind loopback
                    else if (!_virtualCableReady)
                    {
                        var curAudio = WindowsAudioHelper.Inspect(false);
                        if (!string.IsNullOrEmpty(curAudio.DefaultOutputId) &&
                            !string.Equals(curAudio.DefaultOutputId, _activeCaptureDeviceId, StringComparison.OrdinalIgnoreCase))
                        {
                            StartClientSender();
                            deviceChanged = true;
                        }
                    }
                    SyncClientSilentKeepAlive(pxActive);
                }

                if (_uiActive || deviceChanged) EmitSnapshot();
                return;
            }

            StopAudioEngines(restoreOutput: oldRole == "client");

            lock (_stateLock) _activeRole = desired;

            if (desired == "host")
            {
                if (pxActive || audioIdleSec <= 8.0)
                {
                    var dev = FindPreferredHostDevice();
                    if (dev != null) StartHostReceiver(dev);
                    else lock (_stateLock) _statusDetail = "No WASAPI output device";
                }
                else
                {
                    // On-demand Host standby: zero WASAPI interrupts until UDP or Pixel audio arrives!
                    lock (_stateLock)
                    {
                        _statusDetail = "Standby (UDP :18422 on-demand)";
                        _currentBufferMs = 0;
                    }
                }
            }
            else if (desired == "client")
            {
                StartClientSender();
                if (pxActive) SyncClientSilentKeepAlive(true);
            }
            else
            {
                if (pxActive)
                {
                    var dev = FindPreferredHostDevice();
                    if (dev != null) StartHostReceiver(dev);
                    else lock (_stateLock) _statusDetail = "No WASAPI output device";
                }
                else
                {
                    lock (_stateLock)
                    {
                        _statusDetail = IdleStatusLocked(m, peerWantsAudio);
                        _txRms = 0f;
                        _currentBufferMs = 0;
                    }
                }
            }
            EmitSnapshot();
        }
    }

    /// <summary>Status text for the idle role. Caller holds _stateLock.</summary>
    private string IdleStatusLocked(string mode, bool peerWantsAudio)
    {
        if (mode == "off") return "Disabled";
        if (!LinkUdpEnabled) return _linkKeyProblem;
        if (mode == "client")
            return _peerMode == "off" && (DateTime.UtcNow - _peerLastSeen).TotalSeconds < 6.5
                ? $"{RemotePeerName} has BeamLink off"
                : $"Waiting for {RemotePeerName}…";
        if (peerWantsAudio && !_allowRemoteCapture) return $"{RemotePeerName} is Primary · choose Secondary to send audio";
        return "Waiting for peer / USB SPDIF";
    }

    private void EnsureHostReceiverActiveAsync(bool allowWhenIdle)
    {
        _ = Task.Run(() =>
        {
            lock (_roleLock)
            {
                bool canStart;
                var now = DateTime.UtcNow;
                lock (_stateLock)
                {
                    canStart = _running && (_activeRole == "host" || (allowWhenIdle && _activeRole == "idle" && IsAnyPixelStreamingLocked(now)));
                }
                if (!canStart) return;
                if (_wasapiOut != null)
                {
                    UpdateHostStatusDetailLocked();
                    EmitSnapshot();
                    return;
                }
                var dev = FindPreferredHostDevice();
                if (dev != null)
                {
                    StartHostReceiver(dev);
                    EmitSnapshot();
                }
            }
        });
    }

    private void UpdateHostStatusDetailLocked()
    {
        lock (_stateLock)
        {
            var now = DateTime.UtcNow;
            string devLabel = string.IsNullOrEmpty(_activeOutDeviceName)
                ? "Beam"
                : WindowsAudioState.ShortenDeviceName(_activeOutDeviceName);
            bool peerAlive = (now - _peerLastSeen).TotalSeconds < 6.5;
            bool peerLinked = _activeRole == "host" && peerAlive && (_peerRole == "client" || (now - _lastAudioRxTime).TotalSeconds < 8.0);
            bool pxActive = IsAnyPixelStreamingLocked(now);
            if (pxActive && peerLinked)
                _statusDetail = $"{RemotePeerName} + Pixel → {devLabel}";
            else if (pxActive)
                _statusDetail = $"Pixel → {devLabel}";
            else if (peerLinked)
                _statusDetail = $"{RemotePeerName} → {devLabel}";
            else
                _statusDetail = $"Ready → {devLabel}";
        }
    }

    private void SyncClientSilentKeepAlive(bool needed)
    {
        if (needed && _clientSilentKeepAlive == null && !string.IsNullOrEmpty(_activeCaptureDeviceId))
        {
            MMDevice? dev = null;
            try
            {
                using var en = new MMDeviceEnumerator();
                dev = en.GetDevice(_activeCaptureDeviceId);
                var silentOut = new WasapiOut(dev, AudioClientShareMode.Shared, useEventSync: true, latency: 20);
                silentOut.Init(new SilenceSampleProvider());
                silentOut.Play();
                _clientSilentKeepAlive = silentOut;
                _clientSilentDevice = dev;
                dev = null;
            }
            catch
            {
                try { dev?.Dispose(); } catch { }
            }
        }
        else if (!needed && _clientSilentKeepAlive != null)
        {
            try { _clientSilentKeepAlive.Stop(); } catch { }
            try { _clientSilentKeepAlive.Dispose(); } catch { }
            _clientSilentKeepAlive = null;
            try { _clientSilentDevice?.Dispose(); } catch { }
            _clientSilentDevice = null;
        }
    }

    /// <summary>
    /// Selects the host mixer render endpoint cleanly with zero COM leaks:
    /// - "follow" (default): follows the user's selected Windows output (Headphones, Beam/USB SPDIF, PC Speakers, Bluetooth, DAC)
    ///   so Peer + Android + local PC all pipe into Headphones whenever Headphones are selected!
    ///   Never selects virtual loopback sinks (VB-Cable/Steam) to guarantee zero feedback loops.
    /// - "spdif" (Pin to Beam): prefers the S/PDIF adapter (DeviceRoles), falling back to default physical output.
    /// </summary>
    private MMDevice? FindPreferredHostDevice()
    {
        string hostMode;
        lock (_stateLock) hostMode = _hostOutputMode;

        try
        {
            using var en = new MMDeviceEnumerator();

            if (hostMode == "follow")
            {
                try
                {
                    var def = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                    if (def != null)
                    {
                        string defName = def.FriendlyName ?? "";
                        if (!WindowsAudioState.IsVirtualOrMirrorName(defName))
                            return def;
                        def.Dispose();
                    }
                }
                catch { }
            }

            MMDevice? spdifDev = null;
            MMDevice? hpDev = null;
            MMDevice? fallbackDev = null;

            var roles = DeviceRoles.Policy;
            var col = en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            foreach (var d in col)
            {
                string name = d.FriendlyName ?? "";
                string role = roles.Classify(name, d.ID);
                if (spdifDev == null && role == DeviceRolePolicy.Spdif)
                {
                    spdifDev = d;
                    continue;
                }
                if (hpDev == null && role == DeviceRolePolicy.Headphones)
                {
                    hpDev = d;
                    continue;
                }
                if (fallbackDev == null && role is not (DeviceRolePolicy.Virtual or DeviceRolePolicy.HandsFree))
                {
                    fallbackDev = d;
                    continue;
                }
                d.Dispose();
            }

            MMDevice? chosen = spdifDev ?? hpDev ?? fallbackDev;
            if (spdifDev != null && !ReferenceEquals(spdifDev, chosen)) spdifDev.Dispose();
            if (hpDev != null && !ReferenceEquals(hpDev, chosen)) hpDev.Dispose();
            if (fallbackDev != null && !ReferenceEquals(fallbackDev, chosen)) fallbackDev.Dispose();
            if (chosen != null) return chosen;

            return en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        }
        catch
        {
            return null;
        }
    }

    private void StartHostReceiver(MMDevice dev)
    {
        StopAudioEngines(restoreOutput: false);
        _ring.Reset();
        try
        {
            var provider = new RingSampleProvider(
                _ring,
                _pixelRing,
                () => (_remoteGain, _remoteMuted),
                () => (_pixelGain, _pixelMuted),
                fillMs => _currentBufferMs = fillMs,
                pxFillMs => _pixelBufferMs = pxFillMs);
            string devName = dev.FriendlyName ?? "Output";
            int latencyMs = WindowsAudioState.IsBluetoothHeadphoneName(devName) ? 24 : 10;
            var wout = new WasapiOut(dev, AudioClientShareMode.Shared, useEventSync: true, latency: latencyMs);
            wout.PlaybackStopped += (_, args) =>
            {
                if (args.Exception != null && _running)
                {
                    _faultedOut = wout;
                    EvaluateRoleAsync();
                }
            };
            wout.Init(provider);
            wout.Play();
            _wasapiOut = wout;
            _activeOutDevice = dev;
            _activeOutDeviceId = dev.ID;
            lock (_stateLock) _activeOutDeviceName = devName;
            UpdateHostStatusDetailLocked();
        }
        catch (Exception ex)
        {
            try { dev.Dispose(); } catch { }
            lock (_stateLock) _statusDetail = $"WASAPI out err: {ex.Message}";
        }
    }

    private void StartClientSender()
    {
        StopAudioEngines(restoreOutput: false);
        MMDevice? captureDev = null;
        try
        {
            var audio = WindowsAudioHelper.Inspect(false);
            bool usingCable = false;

            using var en = new MMDeviceEnumerator();
            if (audio.HasVirtualCable && !string.IsNullOrEmpty(audio.VirtualCableDeviceId))
            {
                if (!audio.IsVirtualCableSelected && !string.IsNullOrEmpty(audio.DefaultOutputId))
                    RememberRestoreOutput(audio.DefaultOutputId);

                WindowsAudioHelper.SetDefaultOutputDevice(audio.VirtualCableDeviceId, unmuteIfSafe: false, pinNonBtMicIfBt: false);
                WindowsAudioHelper.SetDeviceUnityVolume(audio.VirtualCableDeviceId);
                try
                {
                    captureDev = en.GetDevice(audio.VirtualCableDeviceId);
                    usingCable = true;
                }
                catch { }
            }

            captureDev ??= en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var devName = captureDev.FriendlyName;
            _activeCaptureDevice = captureDev;
            _activeCaptureDeviceId = captureDev.ID;

            if (!_timerPeriodActive) { try { timeBeginPeriod(1); _timerPeriodActive = true; } catch { } }
            var cap = new LowLatencyLoopbackCapture(captureDev);
            _txAccumFrames = 0;
            _txSilentFrames = 0;
            _resamplePhase = 0.0;
            _prevResampleL = 0f;
            _prevResampleR = 0f;

            cap.DataAvailable += (_, e) => OnLoopbackAudio(e.Buffer, e.BytesRecorded, cap.WaveFormat);
            cap.RecordingStopped += (_, args) =>
            {
                _txRms = 0f;
                if (args.Exception != null && _running)
                {
                    _faultedCapture = cap;
                    EvaluateRoleAsync();
                }
            };
            cap.StartRecording();
            _loopback = cap;

            lock (_stateLock)
            {
                _virtualCableReady = usingCable;
                _statusDetail = usingCable
                    ? $"VB-Cable → {RemotePeerName}"
                    : $"{WindowsAudioState.ShortenDeviceName(devName)} → {RemotePeerName}";
            }
        }
        catch (Exception ex)
        {
            if (_activeCaptureDevice == null) { try { captureDev?.Dispose(); } catch { } }
            lock (_stateLock) _statusDetail = $"Loopback err: {ex.Message}";
        }
    }

    private void OnLoopbackAudio(byte[] buffer, int bytesRecorded, WaveFormat wf)
    {
        if (bytesRecorded <= 0) return;
        int channels = Math.Max(1, wf.Channels);
        int bytesPerSample = Math.Max(1, wf.BitsPerSample / 8);
        int blockAlign = Math.Max(1, channels * bytesPerSample);
        int inFrames = bytesRecorded / blockAlign;
        if (inFrames <= 0) return;

        bool isFloat = wf.Encoding == WaveFormatEncoding.IeeeFloat || (wf.Encoding == WaveFormatEncoding.Extensible && wf.BitsPerSample == 32);
        bool isPcm16 = wf.BitsPerSample == 16 && !isFloat;

        // Convert/resample captured Windows loopback audio to 48 kHz float stereo into _txFloatBuf
        int outFrames;
        if (wf.SampleRate == SampleRate)
        {
            int needed = inFrames * 2;
            if (_txFloatBuf.Length < needed) _txFloatBuf = new float[needed];
            DecodeToStereo(buffer, inFrames, channels, bytesPerSample, isFloat, isPcm16, _txFloatBuf);
            outFrames = inFrames;
        }
        else
        {
            if (_txInBuf.Length < inFrames * 2) _txInBuf = new float[inFrames * 2];
            DecodeToStereo(buffer, inFrames, channels, bytesPerSample, isFloat, isPcm16, _txInBuf);
            double ratio = (double)wf.SampleRate / SampleRate;
            int estOut = (int)Math.Ceiling(inFrames / ratio) + 8;
            if (_txFloatBuf.Length < estOut * 2) _txFloatBuf = new float[estOut * 2];
            outFrames = ResampleLinearStereo(_txInBuf, inFrames, ratio,
                ref _resamplePhase, ref _prevResampleL, ref _prevResampleR, ref _txFloatBuf);
        }

        if (outFrames <= 0) return;

        // When Secondary (Client), mix Android/Pixel raw PCM into the outbound stream -> Primary peer!
        _pixelBufferMs = _pixelRing.PullAndMixFloatStereo(_txFloatBuf, 0, outFrames, _pixelGain, _pixelMuted);

        float peak = 0f;
        float sumSq = 0f;
        int totalSamples = outFrames * 2;
        for (int i = 0; i < totalSamples; i++)
        {
            float v = _txFloatBuf[i];
            float a = MathF.Abs(v);
            if (a > peak) peak = a;
            sumSq += v * v;
        }

        float rms = MathF.Sqrt(sumSq / Math.Max(1, totalSamples));
        _txRms = _txRms * 0.7f + rms * 0.3f;

        if (peak < 1e-4f)
        {
            _txSilentFrames += outFrames;
            if (_txSilentFrames > SampleRate * 3 / 2) // 1.5s silence gate @ 48 kHz
            {
                _txAccumFrames = 0;
                return;
            }
        }
        else
        {
            _txSilentFrames = 0;
        }

        for (int f = 0; f < outFrames; f++)
        {
            PushTxSample(_txFloatBuf[f * 2], _txFloatBuf[f * 2 + 1]);
        }
    }

    private const float DownmixGain = 0.70710677f; // -3 dB for center and surrounds (ITU-R BS.775 style)

    /// <summary>
    /// Decodes interleaved float32 or int16 frames to float stereo in <paramref name="dst"/>.
    /// Quad, 5.1 and 7.1 layouts (WAVE channel order FL FR [C LFE] BL BR [SL SR]) are folded down
    /// so center dialogue and surrounds are not lost; LFE is dropped. Other formats yield silence.
    /// </summary>
    internal static void DecodeToStereo(byte[] buffer, int inFrames, int channels, int bytesPerSample,
        bool isFloat, bool isPcm16, float[] dst)
    {
        int blockAlign = channels * bytesPerSample;
        for (int f = 0; f < inFrames; f++)
        {
            float l = 0f, r = 0f;
            if (isFloat || isPcm16)
            {
                int idx = f * blockAlign;
                float S(int ch) => isFloat
                    ? BitConverter.ToSingle(buffer, idx + ch * 4)
                    : BitConverter.ToInt16(buffer, idx + ch * 2) / 32768.0f;
                l = S(0);
                r = channels >= 2 ? S(1) : l;
                if (channels == 4)
                {
                    l += DownmixGain * S(2);
                    r += DownmixGain * S(3);
                }
                else if (channels >= 6)
                {
                    float c = DownmixGain * S(2);
                    l += c + DownmixGain * S(4);
                    r += c + DownmixGain * S(5);
                    if (channels >= 8)
                    {
                        l += DownmixGain * S(6);
                        r += DownmixGain * S(7);
                    }
                }
            }
            dst[f * 2] = l;
            dst[f * 2 + 1] = r;
        }
    }

    /// <summary>
    /// Linear-interpolating resampler for float stereo, continuous across blocks. <paramref name="phase"/>
    /// is the next output position in input frames relative to this block, and may be in [-1, 0): then
    /// the first output interpolates between the previous block's last frame (<paramref name="prevL"/>,
    /// <paramref name="prevR"/>) and this block's first frame. Returns the number of frames written.
    /// </summary>
    internal static int ResampleLinearStereo(float[] src, int inFrames, double ratio,
        ref double phase, ref float prevL, ref float prevR, ref float[] dst)
    {
        if (inFrames <= 0) return 0;
        int outFrames = 0;
        double pos = phase;
        while (pos < inFrames - 1)
        {
            int i0 = (int)Math.Floor(pos);
            float frac = (float)(pos - i0);
            float l0, r0;
            if (i0 < 0) { l0 = prevL; r0 = prevR; }
            else { l0 = src[i0 * 2]; r0 = src[i0 * 2 + 1]; }
            float l1 = src[(i0 + 1) * 2];
            float r1 = src[(i0 + 1) * 2 + 1];
            if (outFrames * 2 + 2 > dst.Length)
                Array.Resize(ref dst, Math.Max(16, dst.Length * 2));
            dst[outFrames * 2] = l0 * (1f - frac) + l1 * frac;
            dst[outFrames * 2 + 1] = r0 * (1f - frac) + r1 * frac;
            outFrames++;
            pos += ratio;
        }
        prevL = src[(inFrames - 1) * 2];
        prevR = src[(inFrames - 1) * 2 + 1];
        phase = pos - inFrames; // >= -1, so the next block starts between our last frame and its first
        return outFrames;
    }

    /// <summary>Resampler and downmix check, reported by --smoke-test. Returns failures ("" = all pass).</summary>
    internal static string ResamplerSelfCheck()
    {
        var failed = new List<string>();

        // 1. Splitting the input into arbitrary blocks must give exactly the same output as one block.
        const int inRate = 44100;
        const int total = 4410;
        double ratio = (double)inRate / SampleRate;
        var src = new float[total * 2];
        for (int i = 0; i < total; i++)
        {
            float v = 0.5f * MathF.Sin(2f * MathF.PI * 1000f * i / inRate);
            src[i * 2] = v;
            src[i * 2 + 1] = -v;
        }

        float[] Run(int[] blocks)
        {
            var output = new List<float>();
            double phase = 0; float pl = 0f, pr = 0f;
            var dst = new float[64];
            int at = 0;
            int bi = 0;
            while (at < total)
            {
                int n = Math.Min(blocks[bi++ % blocks.Length], total - at);
                var chunk = new float[n * 2];
                Array.Copy(src, at * 2, chunk, 0, n * 2);
                int got = ResampleLinearStereo(chunk, n, ratio, ref phase, ref pl, ref pr, ref dst);
                for (int k = 0; k < got * 2; k++) output.Add(dst[k]);
                at += n;
            }
            return output.ToArray();
        }

        var whole = Run(new[] { total });
        var split = Run(new[] { 441, 1, 2, 383, 1000, 7 });
        if (whole.Length != split.Length)
            failed.Add($"split length {split.Length}!={whole.Length}");
        else
        {
            for (int k = 0; k < whole.Length; k++)
            {
                if (MathF.Abs(whole[k] - split[k]) > 1e-5f) { failed.Add($"split differs at {k / 2}"); break; }
            }
        }
        int expectFrames = (int)Math.Ceiling((total - 1) / ratio);
        if (Math.Abs(whole.Length / 2 - expectFrames) > 1) failed.Add($"frames {whole.Length / 2}!={expectFrames}");
        for (int k = 0; k < whole.Length / 2; k++)
        {
            float want = 0.5f * MathF.Sin(2f * MathF.PI * 1000f * (float)(k * ratio) / inRate);
            if (MathF.Abs(whole[k * 2] - want) > 0.01f) { failed.Add($"interp error at {k}"); break; }
        }

        // 2. 5.1 center-only and 7.1 side-only frames must reach both / the matching stereo channel.
        var six = new byte[6 * 4];
        BitConverter.GetBytes(1f).CopyTo(six, 2 * 4);
        var outSix = new float[2];
        DecodeToStereo(six, 1, 6, 4, true, false, outSix);
        if (MathF.Abs(outSix[0] - DownmixGain) > 1e-4f || MathF.Abs(outSix[1] - DownmixGain) > 1e-4f)
            failed.Add("5.1 center lost");
        var eight = new byte[8 * 2];
        BitConverter.GetBytes((short)16384).CopyTo(eight, 6 * 2);
        var outEight = new float[2];
        DecodeToStereo(eight, 1, 8, 2, false, true, outEight);
        if (MathF.Abs(outEight[0] - 0.5f * DownmixGain) > 1e-4f || MathF.Abs(outEight[1]) > 1e-6f)
            failed.Add("7.1 side-left lost");

        return string.Join(", ", failed);
    }

    private void PushTxSample(float l, float r)
    {
        float cl = Math.Clamp(l, -1f, 1f);
        float cr = Math.Clamp(r, -1f, 1f);
        _txAccum[_txAccumFrames * 2] = (short)(cl * 32767.0f);
        _txAccum[_txAccumFrames * 2 + 1] = (short)(cr * 32767.0f);
        _txAccumFrames++;
        if (_txAccumFrames >= PacketFrames)
        {
            SendAudioPacket(PacketFrames);
            _txAccumFrames = 0;
        }
    }

    private void SendAudioPacket(int frames)
    {
        var sock = _audioSock;
        var ep = _txAudioEndPoint;
        if (sock == null || ep == null || !LinkUdpEnabled) return;

        int totalBytes = 16 + frames * 4;
        _txPacketBuf[0] = 0x42; _txPacketBuf[1] = 0x4C; _txPacketBuf[2] = 0x4E; _txPacketBuf[3] = 0x4B; // "BLNK"
        _txPacketBuf[4] = 1; // ver
        _txPacketBuf[5] = 0; // int16 stereo
        BinaryPrimitives.WriteUInt16LittleEndian(_txPacketBuf.AsSpan(6, 2), (ushort)frames);
        BinaryPrimitives.WriteUInt32LittleEndian(_txPacketBuf.AsSpan(8, 4), _txSeq++);
        BinaryPrimitives.WriteUInt32LittleEndian(_txPacketBuf.AsSpan(12, 4), SampleRate);

        for (int i = 0; i < frames * 2; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(_txPacketBuf.AsSpan(16 + i * 2, 2), _txAccum[i]);
        }

        try
        {
            if (_codec != null)
            {
                int sealedBytes = _codec.Seal(BeamLinkWire.AudioMagic, 0, (ushort)frames, _audioSender,
                    _txPacketBuf.AsSpan(16, frames * 4), _txSealBuf, BeamLinkWire.NowUnixSeconds());
                sock.SendTo(_txSealBuf, 0, sealedBytes, SocketFlags.None, ep);
            }
            else
            {
                sock.SendTo(_txPacketBuf, 0, totalBytes, SocketFlags.None, ep);
            }
            Interlocked.Increment(ref _packetsTx);
        }
        catch { }
    }

    private void StopAudioEngines(bool restoreOutput)
    {
        SyncClientSilentKeepAlive(false);
        if (_wasapiOut != null)
        {
            try { _wasapiOut.Stop(); } catch { }
            try { _wasapiOut.Dispose(); } catch { }
            _wasapiOut = null;
            _activeOutDeviceId = "";
            lock (_stateLock) _activeOutDeviceName = "";
        }
        if (_activeOutDevice != null)
        {
            try { _activeOutDevice.Dispose(); } catch { }
            _activeOutDevice = null;
        }
        if (_loopback != null)
        {
            try { _loopback.StopRecording(); } catch { }
            try { _loopback.Dispose(); } catch { }
            _loopback = null;
            _activeCaptureDeviceId = "";
        }
        if (_activeCaptureDevice != null)
        {
            try { _activeCaptureDevice.Dispose(); } catch { }
            _activeCaptureDevice = null;
        }
        if (_timerPeriodActive) { try { timeEndPeriod(1); } catch { } _timerPeriodActive = false; }
        _ring.Reset();

        if (restoreOutput)
        {
            // Only restore previous output if Windows is STILL on VB-Cable (never clobber newly plugged-in Headphones!)
            RestoreOutputIfStillOnVirtualCable(_previousOutputBeforeClient);
            _previousOutputBeforeClient = null;
        }
    }

    /// <summary>
    /// Remembers the default output before the switch to VB-Cable, in memory and in config.json
    /// (link_restore_output), so a kill or crash while Secondary is undone at the next launch.
    /// </summary>
    private void RememberRestoreOutput(string deviceId)
    {
        _previousOutputBeforeClient = deviceId;
        try
        {
            if (!string.Equals(BeamConfig.Load().LinkRestoreOutput, deviceId, StringComparison.Ordinal))
                BeamConfig.Update(c => c.LinkRestoreOutput = deviceId);
        }
        catch { }
    }

    /// <summary>
    /// Leaves VB-Cable when it is still the default output and a restore target is known (in memory
    /// or persisted). The persisted target is cleared afterwards either way.
    /// </summary>
    internal static void RestoreOutputIfStillOnVirtualCable(string? rememberedId)
    {
        string persisted = "";
        try { persisted = BeamConfig.Load().LinkRestoreOutput ?? ""; } catch { }
        string previous = string.IsNullOrEmpty(rememberedId) ? persisted : rememberedId;
        if (!string.IsNullOrEmpty(previous))
        {
            var audio = WindowsAudioHelper.Inspect(false);
            if (audio.IsVirtualCableSelected)
            {
                string? target = PickRestoreTarget(audio, previous);
                if (target != null)
                    WindowsAudioHelper.SetDefaultOutputDevice(target, unmuteIfSafe: false, pinNonBtMicIfBt: false);
            }
        }
        if (!string.IsNullOrEmpty(persisted))
        {
            try { BeamConfig.Update(c => c.LinkRestoreOutput = ""); } catch { }
        }
    }

    /// <summary>Call once at start-up, before the engine runs. No-op when nothing was saved.</summary>
    public static void RestoreOutputLeftByPreviousRun()
    {
        if (string.IsNullOrEmpty(BeamConfig.Load().LinkRestoreOutput)) return;
        RestoreOutputIfStillOnVirtualCable(null);
    }

    /// <summary>
    /// Output to return to when Secondary ends: the S/PDIF adapter (the Beam), else the remembered
    /// endpoint if it is still present, else the PC speakers, else the first real (non-virtual,
    /// non-hands-free) output. Null when there is nothing better than the virtual cable.
    /// </summary>
    internal static string? PickRestoreTarget(WindowsAudioState audio, string? previousId)
    {
        if (audio.SpdifConnected && !string.IsNullOrEmpty(audio.SpdifDeviceId)) return audio.SpdifDeviceId;
        bool Usable(AudioRenderDeviceInfo d) =>
            !d.IsVirtual && !d.IsHfpHandsFree &&
            !string.Equals(d.Id, audio.VirtualCableDeviceId, StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(previousId))
        {
            var prev = audio.RenderDevices.FirstOrDefault(d => string.Equals(d.Id, previousId, StringComparison.OrdinalIgnoreCase));
            if (prev != null && !prev.IsVirtual && !string.Equals(prev.Id, audio.VirtualCableDeviceId, StringComparison.OrdinalIgnoreCase))
                return prev.Id;
        }
        if (!string.IsNullOrEmpty(audio.SpeakersDeviceId) &&
            !string.Equals(audio.SpeakersDeviceId, audio.VirtualCableDeviceId, StringComparison.OrdinalIgnoreCase))
            return audio.SpeakersDeviceId;
        return audio.RenderDevices.FirstOrDefault(Usable)?.Id;
    }

    private static Socket? TryMakeUdpSocket(int port)
    {
        try { return MakeUdpSocket(port); }
        catch (SocketException ex)
        {
            System.Diagnostics.Trace.WriteLine($"BeamLinkEngine: cannot bind UDP :{port} ({ex.SocketErrorCode})");
            return null;
        }
    }

    private static Socket MakeUdpSocket(int port)
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        // Exclusive use: no other socket may co-bind the BeamLink ports and receive or race for datagrams.
        s.ExclusiveAddressUse = true;
        s.ReceiveBufferSize = 262144;
        s.ReceiveTimeout = 1000;
        // Prevent ICMP Port Unreachable from throwing WSAECONNRESET on UDP sockets on Windows
        try
        {
            const int SIO_UDP_CONNRESET = -1744830452;
            s.IOControl((IOControlCode)SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
        }
        catch { }
        try { s.Bind(new IPEndPoint(IPAddress.Any, port)); }
        catch { s.Dispose(); throw; }
        return s;
    }

    private bool IsAllowedPeerIp(string ip)
    {
        // No implicit 127.0.0.1: every peer, local test setups included, is listed in link_peer_ips.
        lock (_stateLock)
        {
            foreach (var c in _candidateIps)
            {
                if (string.Equals(c.Ip, ip, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    private void AudioRecvLoop(CancellationToken ct)
    {
        var buf = new byte[4096];
        var plain = new byte[4096];
        EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
        while (!ct.IsCancellationRequested)
        {
            var sock = _audioSock;
            if (sock == null) { Thread.Sleep(100); continue; }
            int n;
            try
            {
                n = sock.ReceiveFrom(buf, ref remote);
            }
            catch (SocketException)
            {
                continue;
            }
            catch
            {
                if (ct.IsCancellationRequested) break;
                continue;
            }

            if (n < 20 || remote is not IPEndPoint srcEp) continue;
            if (buf[0] != 0x42 || buf[1] != 0x4C || buf[2] != 0x4E || buf[3] != 0x4B) continue;
            byte flags = buf[5];
            string srcIp = srcEp.Address.ToString();
            // Cheap source filter first (the header is cleartext), then authentication.
            if (flags == 1 ? !IsAllowedPixelIp(srcIp) : !IsAllowedPeerIp(srcIp)) continue;

            int frames;
            byte[] pcmBuf;
            int pcmOffset;
            if (_codec != null)
            {
                long now = BeamLinkWire.NowUnixSeconds();
                if (!_codec.TryOpen(BeamLinkWire.AudioMagic, buf.AsSpan(0, n), plain, now, out var hdr)) continue;
                frames = hdr.Frames;
                if (frames <= 0 || frames * 4 != hdr.PayloadLength) continue;
                if (_audioSender.IsOwnId(hdr.SenderId)) continue; // our own packet reflected back
                if (!(flags == 1 ? _pixelAudioReplay : _peerAudioReplay).Accept(hdr, now)) continue;
                pcmBuf = plain;
                pcmOffset = 0;
            }
            else if (_legacyV1)
            {
                if (buf[4] != 1) continue;
                frames = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(6, 2));
                if (frames <= 0 || 16 + frames * 4 > n) continue;
                pcmBuf = buf;
                pcmOffset = 16;
            }
            else
            {
                continue;
            }

            // flags == 1: Direct Pixel UDP stream (BeamPixel Android app -> pixelRing, zero ADB required)
            if (flags == 1)
            {
                bool becameActive = false;
                bool needHostStart = false;
                bool needClientKeepAlive = false;
                var now = DateTime.UtcNow;
                lock (_stateLock)
                {
                    if (!_directPixelUdpActiveFlag)
                    {
                        _directPixelUdpActiveFlag = true;
                        becameActive = true;
                    }
                    _lastDirectPixelUdpTime = now;
                    _lastPixelRxTime = now;
                    _directPixelUdpSourceIp = srcIp;
                    needHostStart = _running && _activeRole != "client" && _wasapiOut == null;
                    needClientKeepAlive = _running && _activeRole == "client" && _clientSilentKeepAlive == null;
                }
                if (needHostStart)
                {
                    EnsureHostReceiverActiveAsync(allowWhenIdle: true);
                }
                else if (needClientKeepAlive)
                {
                    EvaluateRoleAsync();
                }
                _pixelRing.PushInt16Stereo(pcmBuf.AsSpan(pcmOffset, frames * 4), frames);
                Interlocked.Increment(ref _directPixelUdpPacketsRx);
                if (becameActive)
                {
                    try { DirectPixelUdpChanged?.Invoke(true); } catch { }
                    EmitSnapshot();
                }
                continue;
            }

            // flags == 0: Symmetrical Peer PC BeamLink UDP audio

            string role;
            bool needStart = false;
            lock (_stateLock)
            {
                role = _activeRole;
                if (role == "host")
                {
                    _lastAudioRxTime = DateTime.UtcNow;
                    needStart = (_wasapiOut == null);
                }
            }
            if (role == "host")
            {
                if (needStart) EnsureHostReceiverActiveAsync(allowWhenIdle: false);
                _ring.PushInt16Stereo(pcmBuf.AsSpan(pcmOffset, frames * 4), frames);
                Interlocked.Increment(ref _packetsRx);
            }
        }
    }

    private void CtrlRecvLoop(CancellationToken ct)
    {
        var buf = new byte[2048];
        var plain = new byte[2048];
        EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
        while (!ct.IsCancellationRequested)
        {
            var sock = _ctrlSock;
            if (sock == null) { Thread.Sleep(100); continue; }
            int n;
            try
            {
                n = sock.ReceiveFrom(buf, ref remote);
            }
            catch (SocketException)
            {
                continue;
            }
            catch
            {
                if (ct.IsCancellationRequested) break;
                continue;
            }
            if (n <= 0 || remote is not IPEndPoint srcEp) continue;
            string srcIp = srcEp.Address.ToString();
            if (!IsAllowedPeerIp(srcIp)) continue;

            ReadOnlyMemory<byte> json;
            if (_codec != null)
            {
                long nowSec = BeamLinkWire.NowUnixSeconds();
                if (!_codec.TryOpen(BeamLinkWire.ControlMagic, buf.AsSpan(0, n), plain, nowSec, out var hdr)) continue;
                // Our own hb/pong/cmd reflected back (one key serves both directions) would otherwise be
                // obeyed, e.g. our "set_mode auto" sent while switching Off would switch us back on.
                if (_ctrlSender.IsOwnId(hdr.SenderId)) continue;
                if (!_ctrlReplay.Accept(hdr, nowSec)) continue;
                json = plain.AsMemory(0, hdr.PayloadLength);
            }
            else if (_legacyV1)
            {
                json = buf.AsMemory(0, n);
            }
            else
            {
                continue;
            }

            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (!root.TryGetProperty("t", out var tEl)) continue;
                var kind = tEl.GetString();
                var now = DateTime.UtcNow;

                if (kind == "hb")
                {
                    double ts = root.TryGetProperty("ts", out var tsEl) ? tsEl.GetDouble() : 0;
                    bool pSpdif = root.TryGetProperty("has_spdif", out var spEl) && spEl.GetBoolean();
                    string pRole = LanText.Sanitize(root.TryGetProperty("role", out var rEl) ? rEl.GetString() : null, "idle", 16);
                    string pMode = ReadPeerMode(root);
                    string? pName = LanText.Sanitize(root.TryGetProperty("peer", out var pnEl) ? pnEl.GetString() : null);

                    bool localSpdif, roleInputsChanged;
                    string localRole, localMode;
                    lock (_stateLock)
                    {
                        bool wasAlive = (now - _peerLastSeen).TotalSeconds < 6.5;
                        roleInputsChanged = !wasAlive || _peerHasSpdif != pSpdif || _peerRole != pRole || _peerMode != pMode;
                        _peerLastSeen = now;
                        _peerHasSpdif = pSpdif;
                        _peerRole = pRole;
                        _peerMode = pMode;
                        if (!string.IsNullOrWhiteSpace(pName)) RemotePeerName = pName;
                        if (string.IsNullOrEmpty(_activeRouteIp))
                        {
                            _activeRouteIp = srcIp;
                            _activeRouteLabel = LabelForIp(srcIp);
                            if (IPAddress.TryParse(srcIp, out var parsedIp))
                                _txAudioEndPoint = new IPEndPoint(parsedIp, AudioPort);
                            roleInputsChanged = true;
                        }
                        localSpdif = AdvertisedSpdifLocked();
                        localRole = _activeRole;
                        localMode = _mode;
                    }

                    var pong = JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        t = "pong",
                        peer = LocalPeerName,
                        has_spdif = localSpdif,
                        role = localRole,
                        mode = localMode,
                        echo_ts = ts
                    });
                    SendCtrl(sock, pong, srcIp);
                    if (roleInputsChanged) EvaluateRoleAsync();
                    else if (_uiActive) EmitSnapshot();
                }
                else if (kind == "pong")
                {
                    double echoTs = root.TryGetProperty("echo_ts", out var eEl) ? eEl.GetDouble() : 0;
                    double nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    double rtt = Math.Clamp(nowMs - echoTs, 0.1, 500.0);
                    bool pSpdif = root.TryGetProperty("has_spdif", out var spEl) && spEl.GetBoolean();
                    string pRole = LanText.Sanitize(root.TryGetProperty("role", out var rEl) ? rEl.GetString() : null, "idle", 16);
                    string pMode = ReadPeerMode(root);
                    string? pName = LanText.Sanitize(root.TryGetProperty("peer", out var pnEl) ? pnEl.GetString() : null);

                    bool roleInputsChanged;
                    lock (_stateLock)
                    {
                        bool wasAlive = (now - _peerLastSeen).TotalSeconds < 6.5;
                        string prevRoute = _activeRouteIp;
                        roleInputsChanged = !wasAlive || _peerHasSpdif != pSpdif || _peerRole != pRole || _peerMode != pMode;
                        _peerLastSeen = now;
                        _peerHasSpdif = pSpdif;
                        _peerRole = pRole;
                        _peerMode = pMode;
                        if (!string.IsNullOrWhiteSpace(pName)) RemotePeerName = pName;
                        _routeStats[srcIp] = (rtt, now, LabelForIp(srcIp));
                        PickBestRouteLocked(now);
                        if (_activeRouteIp != prevRoute) roleInputsChanged = true;
                    }
                    if (roleInputsChanged) EvaluateRoleAsync();
                    else if (_uiActive) EmitSnapshot();
                }
                else if (kind == "cmd")
                {
                    if (root.TryGetProperty("cmd", out var cEl) && cEl.GetString() == "set_mode" &&
                        root.TryGetProperty("value", out var vEl) && vEl.GetString() is string val)
                    {
                        // A peer may hand this PC the receiving side, but it may not make it start
                        // capturing its audio unless the user opted in (link_allow_remote_capture).
                        if (val == "client" && !_allowRemoteCapture)
                        {
                            lock (_stateLock)
                            {
                                if (_activeRole != "client")
                                    _statusDetail = $"{RemotePeerName} asked this PC to send its audio · choose Secondary to allow";
                            }
                            EmitSnapshot();
                        }
                        else
                        {
                            SetMode(val, syncPeer: false);
                        }
                    }
                }
            }
            catch { }
        }
    }

    private static string ClassifyRouteLabel(string ip)
    {
        if (ip.StartsWith("10.99.", StringComparison.Ordinal) || ip.StartsWith("169.254.", StringComparison.Ordinal)) return "Direct Ethernet";
        if (ip.StartsWith("100.", StringComparison.Ordinal)) return "Tailscale LAN";
        if (ip.StartsWith("192.168.", StringComparison.Ordinal) || ip.StartsWith("10.", StringComparison.Ordinal) || ip.StartsWith("172.", StringComparison.Ordinal)) return "LAN Wi-Fi";
        return "LAN";
    }

    private string LabelForIp(string ip)
    {
        foreach (var c in _candidateIps)
            if (c.Ip == ip) return c.Label;
        return ClassifyRouteLabel(ip);
    }

    private void PickBestRouteLocked(DateTime now)
    {
        KeyValuePair<string, (double RttMs, DateTime LastSeen, string Label)>? best = null;
        foreach (var kv in _routeStats)
        {
            if ((now - kv.Value.LastSeen).TotalSeconds >= 4.0) continue;
            if (best == null || kv.Value.RttMs < best.Value.Value.RttMs)
                best = kv;
        }
        if (best != null)
        {
            _activeRouteIp = best.Value.Key;
            _activeRouteLabel = best.Value.Value.Label;
            _activeRttMs = Math.Round(best.Value.Value.RttMs, 1);
            if (IPAddress.TryParse(best.Value.Key, out var parsedIp))
                _txAudioEndPoint = new IPEndPoint(parsedIp, AudioPort);
        }
    }

    /// <summary>Peer's advertised link mode from hb/pong; "" when absent (older build) or not a known mode.</summary>
    private static string ReadPeerMode(JsonElement root)
    {
        string? m = root.TryGetProperty("mode", out var mEl) && mEl.ValueKind == JsonValueKind.String ? mEl.GetString() : null;
        return m is "auto" or "host" or "client" or "off" ? m : "";
    }

    /// <summary>
    /// has_spdif as sent to the peer. With BeamLink Off this PC receives nothing, so it must not invite
    /// an Auto peer to send it audio (older peers ignore the mode field). Call with _stateLock held.
    /// </summary>
    private bool AdvertisedSpdifLocked() => _localHasSpdif && _mode != "off";

    private void SendPeerCommand(string cmd, string value)
    {
        var sock = _ctrlSock;
        if (sock == null) return;
        var data = JsonSerializer.SerializeToUtf8Bytes(new { t = "cmd", cmd, value });
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lock (_stateLock)
        {
            if (!string.IsNullOrEmpty(_activeRouteIp)) targets.Add(_activeRouteIp);
            foreach (var c in _candidateIps)
            {
                if (_directEthUpCached || !c.Ip.StartsWith("10.99.", StringComparison.Ordinal))
                    targets.Add(c.Ip);
            }
        }
        foreach (var ip in targets) SendCtrl(sock, data, ip);
    }

    private void HeartbeatLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            int sleepMs = 2000;
            var sock = _ctrlSock;
            if (sock != null)
            {
                var now = DateTime.UtcNow;
                if ((now - _lastEthCheckUtc).TotalSeconds >= 15.0)
                {
                    _directEthUpCached = IsDirectEthernetLinkUp();
                    _lastEthCheckUtc = now;
                }

                double nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                byte[] hb;
                List<string> cands;
                bool shouldEvaluate;
                bool directUdpExpired = false;
                lock (_stateLock)
                {
                    hb = JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        t = "hb",
                        peer = LocalPeerName,
                        has_spdif = AdvertisedSpdifLocked(),
                        role = _activeRole,
                        mode = _mode,
                        ts = nowMs
                    });
                    cands = _candidateIps
                        .Where(c => _directEthUpCached || !c.Ip.StartsWith("10.99.", StringComparison.Ordinal))
                        .Select(c => c.Ip)
                        .ToList();
                    PickBestRouteLocked(now);
                    bool peerAliveNow = (now - _peerLastSeen).TotalSeconds < 6.5;
                    bool pxUdpActiveNow = (now - _lastDirectPixelUdpTime).TotalSeconds < 3.5;
                    if (_directPixelUdpActiveFlag && !pxUdpActiveNow)
                    {
                        _directPixelUdpActiveFlag = false;
                        directUdpExpired = true;
                        _pixelRing.Reset();
                        _pixelBufferMs = 0;
                    }
                    bool pxAny = _pixelStreaming || pxUdpActiveNow;
                    bool hostIdleNeedTeardown = _wasapiOut != null && !pxAny &&
                        (_activeRole != "host" || (now - _lastAudioRxTime).TotalSeconds > 8.0);
                    shouldEvaluate = (peerAliveNow != _lastHbPeerAlive) || directUdpExpired || hostIdleNeedTeardown;
                    // Retry a faulted WASAPI engine, or a Secondary capture whose restart failed, every 3 s.
                    bool engineNeedsRestart = (_wasapiOut != null && ReferenceEquals(_faultedOut, _wasapiOut)) ||
                        (_loopback != null && ReferenceEquals(_faultedCapture, _loopback)) ||
                        (_activeRole == "client" && _loopback == null);
                    if (engineNeedsRestart && (now - _lastEngineRetry).TotalSeconds >= 3.0)
                    {
                        _lastEngineRetry = now;
                        shouldEvaluate = true;
                    }
                    _lastHbPeerAlive = peerAliveNow;
                    sleepMs = (_uiActive || peerAliveNow || _wasapiOut != null || _loopback != null || pxAny) ? 1000 : 3000;
                }
                if (LinkUdpEnabled)
                {
                    foreach (var ip in cands) SendCtrl(sock, hb, ip);
                }
                if (directUdpExpired)
                {
                    try { DirectPixelUdpChanged?.Invoke(false); } catch { }
                }
                if (shouldEvaluate) EvaluateRoleAsync();
            }
            ct.WaitHandle.WaitOne(sleepMs);
        }
    }

    /// <summary>Sends one control message: sealed (v2) with a fresh nonce per datagram, or plain JSON in legacy v1.</summary>
    private void SendCtrl(Socket sock, byte[] json, string ip)
    {
        if (_codec != null)
        {
            byte[] sealedMsg;
            try { sealedMsg = _codec.SealControl(_ctrlSender, json, BeamLinkWire.NowUnixSeconds()); }
            catch { return; }
            SendUdp(sock, sealedMsg, ip, CtrlPort);
        }
        else if (_legacyV1)
        {
            SendUdp(sock, json, ip, CtrlPort);
        }
    }

    private static void SendUdp(Socket sock, byte[] data, string ip, int port)
    {
        try
        {
            if (IPAddress.TryParse(ip, out var addr))
                sock.SendTo(data, new IPEndPoint(addr, port));
        }
        catch { }
    }

    public void Dispose()
    {
        Stop();
        _codec?.Dispose();
    }
}
