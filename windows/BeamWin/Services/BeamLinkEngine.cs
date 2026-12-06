using System.Runtime.InteropServices;
using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace BeamWin.Services;

// Symmetrical Low-Latency UDP PCM Audio Bridge (Windows WASAPI)
// Exact 1:1 Wire Protocol v1 parity with macOS Beam.app (BeamLinkEngine.swift):
//   UDP :18422 Audio: 16-byte header ["BLNK"(4), ver=1(1), flags=0(1), frames(u16LE), seq(u32LE), sr(u32LE)] + interleaved int16 LE stereo
//   UDP :18423 Control/Heartbeat JSON (1 Hz RTT probing across Direct Ethernet > LAN Wi-Fi > Tailscale + remote role swap)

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
    public ulong PacketsLost { get; init; }
    public ulong Underruns { get; init; }
    public int WireBits { get; init; } = 16;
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
    private int _pullQuantumFrames;
    private int _prevPullFrames;
    private double _avgFill;
    private bool _primed;
    private int _fadeInRemaining;
    private float _lastL;
    private float _lastR;

    public int TargetFrames { get; set; }
    public ulong UnderrunCount { get; private set; }
    public float CurrentRms { get; private set; }

    public AdaptiveAudioRingBuffer(int capacity = 8192, int targetFrames = 480, int maxCreepFrames = 1920, int pullQuantumFrames = 480)
    {
        _capacity = capacity;
        TargetFrames = targetFrames;
        _maxCreepFrames = maxCreepFrames;
        _pullQuantumFrames = Math.Clamp(pullQuantumFrames, 32, 960);
        _avgFill = targetFrames;
        _left = new float[capacity];
        _right = new float[capacity];
    }

    public void SetPullQuantumFrames(int frames)
    {
        lock (_lock)
        {
            _pullQuantumFrames = Math.Clamp(frames, 32, 960);
            _prevPullFrames = 0;
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            Array.Clear(_left, 0, _capacity);
            Array.Clear(_right, 0, _capacity);
            _writeIdx = 0;
            _readPos = 0.0;
            _availableFrames = 0;
            _prevPullFrames = 0;
            _primed = false;
            _fadeInRemaining = 0;
            _avgFill = TargetFrames;
            _lastL = 0f;
            _lastR = 0f;
            CurrentRms = 0f;
            UnderrunCount = 0;
        }
    }

    private void PreparePushLocked(int frameCount)
    {
        int cap = _capacity;
        int effectiveTarget = TargetFrames + _pullQuantumFrames;
        int maxAllowed = Math.Min(cap - 256, effectiveTarget + _maxCreepFrames);
        if (_availableFrames + frameCount > maxAllowed)
        {
            int drop = (_availableFrames + frameCount) - effectiveTarget;
            int actualDrop = Math.Min(drop, _availableFrames);
            _readPos = (_readPos + actualDrop) % cap;
            _availableFrames -= actualDrop;
        }
    }

    private void FinishPushLocked(int frameCount, float sumSq)
    {
        _availableFrames += frameCount;
        int primeThreshold = TargetFrames + _pullQuantumFrames;
        if (!_primed && _availableFrames >= primeThreshold)
        {
            _primed = true;
            _avgFill = TargetFrames;
            _fadeInRemaining = 96; // 2 ms de-click ramp
        }
        float rms = MathF.Sqrt(sumSq / Math.Max(1, frameCount * 2));
        CurrentRms = CurrentRms * 0.7f + rms * 0.3f;
    }

    public void PushInt16Stereo(ReadOnlySpan<byte> pcmBytes, int frameCount)
    {
        if (frameCount <= 0 || pcmBytes.Length < frameCount * 4) return;
        lock (_lock)
        {
            int cap = _capacity;
            PreparePushLocked(frameCount);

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
            FinishPushLocked(frameCount, sumSq);
        }
    }

    public void PushInt24Stereo(ReadOnlySpan<byte> pcmBytes, int frameCount)
    {
        if (frameCount <= 0 || pcmBytes.Length < frameCount * 6) return;
        lock (_lock)
        {
            int cap = _capacity;
            PreparePushLocked(frameCount);

            const float scale = 1.0f / 8388608.0f;
            float sumSq = 0f;
            unchecked
            {
                for (int i = 0; i < frameCount; i++)
                {
                    int o = i * 6;
                    int rawL = (pcmBytes[o] << 8) | (pcmBytes[o + 1] << 16) | (pcmBytes[o + 2] << 24);
                    int rawR = (pcmBytes[o + 3] << 8) | (pcmBytes[o + 4] << 16) | (pcmBytes[o + 5] << 24);
                    float l = (rawL >> 8) * scale;
                    float r = (rawR >> 8) * scale;
                    _left[_writeIdx] = l;
                    _right[_writeIdx] = r;
                    _writeIdx++;
                    if (_writeIdx >= cap) _writeIdx = 0;
                    sumSq += l * l + r * r;
                }
            }
            FinishPushLocked(frameCount, sumSq);
        }
    }

    private static float SoftClip(float x)
    {
        // Bit-transparent up to -0.17 dBFS (0.98); smoothly catches mixed-stream overs < 1.0
        const float knee = 0.98f;
        float a = MathF.Abs(x);
        if (a <= knee) return x;
        float excess = a - knee;
        float shaped = knee + 0.019f * (excess / (0.019f + excess));
        return x < 0f ? -shaped : shaped;
    }

    private static float CubicHermite(float ym1, float y0, float y1, float y2, float t)
    {
        float c1 = 0.5f * (y1 - ym1);
        float c2 = ym1 - 2.5f * y0 + 2.0f * y1 - 0.5f * y2;
        float c3 = 0.5f * (y2 - ym1) + 1.5f * (y0 - y1);
        return ((c3 * t + c2) * t + c1) * t + y0;
    }

    private double ComputeDriftStepLocked(int availNow, int frameCount)
    {
        // Regulate POST-PULL headroom (availNow - frameCount) to TargetFrames so 10ms WASAPI pulls
        // always retain TargetFrames of genuine jitter cushion instead of draining to 0ms.
        int predictedPostAvail = Math.Max(0, availNow - frameCount);
        double dt = Math.Clamp(frameCount / 48000.0, 0.0005, 0.05);
        double alpha = 1.0 - Math.Exp(-dt / 0.5); // callback-size-invariant 500ms EMA
        _avgFill += (predictedPostAvail - _avgFill) * alpha;
        double err = _avgFill - TargetFrames;
        if (Math.Abs(err) < 72.0) return 1.0; // +/- 1.5ms unity deadband
        return 1.0 + Math.Clamp(err / 1_200_000.0, -0.0006, 0.0006); // +/- 600 ppm pitch-transparent lock
    }

    private void ObservePullQuantumLocked(int frameCount)
    {
        if (frameCount >= 32 && frameCount <= 960)
        {
            if (frameCount == _prevPullFrames)
                _pullQuantumFrames = frameCount;
            _prevPullFrames = frameCount;
        }
    }

    public double PullFloatStereo(float[] outBuf, int offset, int frameCount, float gain, bool muted)
    {
        lock (_lock)
        {
            ObservePullQuantumLocked(frameCount);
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

            double step = ComputeDriftStepLocked(availNow, frameCount);
            float effectiveGain = muted ? 0f : gain;
            int consumed = 0;
            double rp = _readPos;
            bool didUnderrunThisBlock = false;

            for (int i = 0; i < frameCount; i++)
            {
                int rem = _availableFrames - consumed;
                if (rem < 2)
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
                float frac = (float)(rp - Math.Floor(rp));
                float l, r;
                if (frac < 1e-6f)
                {
                    l = _left[idx0] * effectiveGain;
                    r = _right[idx0] * effectiveGain;
                }
                else if (rem >= 3)
                {
                    int idxM1 = idx0 == 0 ? cap - 1 : idx0 - 1;
                    int idx1 = idx0 + 1 == cap ? 0 : idx0 + 1;
                    int idx2 = idx1 + 1 == cap ? 0 : idx1 + 1;
                    l = CubicHermite(_left[idxM1], _left[idx0], _left[idx1], _left[idx2], frac) * effectiveGain;
                    r = CubicHermite(_right[idxM1], _right[idx0], _right[idx1], _right[idx2], frac) * effectiveGain;
                }
                else
                {
                    int idx1 = idx0 + 1 == cap ? 0 : idx0 + 1;
                    l = (_left[idx0] * (1f - frac) + _left[idx1] * frac) * effectiveGain;
                    r = (_right[idx0] * (1f - frac) + _right[idx1] * frac) * effectiveGain;
                }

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
            ObservePullQuantumLocked(frameCount);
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

            double step = ComputeDriftStepLocked(availNow, frameCount);
            float effectiveGain = muted ? 0f : gain;
            int consumed = 0;
            double rp = _readPos;
            bool didUnderrunThisBlock = false;

            for (int i = 0; i < frameCount; i++)
            {
                int rem = _availableFrames - consumed;
                if (rem < 2)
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
                float frac = (float)(rp - Math.Floor(rp));
                float l, r;
                if (frac < 1e-6f)
                {
                    l = _left[idx0] * effectiveGain;
                    r = _right[idx0] * effectiveGain;
                }
                else if (rem >= 3)
                {
                    int idxM1 = idx0 == 0 ? cap - 1 : idx0 - 1;
                    int idx1 = idx0 + 1 == cap ? 0 : idx0 + 1;
                    int idx2 = idx1 + 1 == cap ? 0 : idx1 + 1;
                    l = CubicHermite(_left[idxM1], _left[idx0], _left[idx1], _left[idx2], frac) * effectiveGain;
                    r = CubicHermite(_right[idxM1], _right[idx0], _right[idx1], _right[idx2], frac) * effectiveGain;
                }
                else
                {
                    int idx1 = idx0 + 1 == cap ? 0 : idx0 + 1;
                    l = (_left[idx0] * (1f - frac) + _left[idx1] * frac) * effectiveGain;
                    r = (_right[idx0] * (1f - frac) + _right[idx1] * frac) * effectiveGain;
                }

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
    private bool _mmcssAttempted;
    private IntPtr _mmcssHandle;

    [DllImport("avrt.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr AvSetMmThreadCharacteristicsW(string taskName, ref uint taskIndex);
    [DllImport("avrt.dll")]
    private static extern bool AvRevertMmThreadCharacteristics(IntPtr avrtHandle);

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
        if (!_mmcssAttempted)
        {
            _mmcssAttempted = true;
            try
            {
                uint taskIdx = 0;
                _mmcssHandle = AvSetMmThreadCharacteristicsW("Pro Audio", ref taskIdx);
            }
            catch { }
        }
        int frames = count / 2;
        var (gain, muted) = _gainProvider();
        double fillMs = _ring.PullFloatStereo(buffer, offset, frames, gain, muted);
        _onFillMs(fillMs);

        var (pxGain, pxMuted) = _pixelGainProvider();
        double pxFillMs = _pixelRing.PullAndMixFloatStereo(buffer, offset, frames, pxGain, pxMuted);
        _onPixelFillMs(pxFillMs);
        return frames * 2;
    }

    public void RevertMmcss()
    {
        var h = Interlocked.Exchange(ref _mmcssHandle, IntPtr.Zero);
        if (h != IntPtr.Zero)
        {
            try { AvRevertMmThreadCharacteristics(h); } catch { }
        }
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
    private string _hostOutputMode = "follow"; // follow | spdif
    private string _activeRole = "idle"; // idle | host | client
    private bool _localHasSpdif;
    private bool _virtualCableReady;
    private bool _peerHasSpdif;
    private string _peerRole = "idle";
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
    private long _packetsLost;
    private uint _txSeq;
    private bool _hasRxSeq;
    private uint _expectedRxSeq;
    private DateTime _lastPeerPktUtc = DateTime.MinValue;
    private volatile bool _peerSupportsPcm24;
    private volatile int _activeWireBits = 16;
    private volatile float _txRms;
    private string _statusDetail = "Standby";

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
    private readonly HashSet<string> _allowedPixelIps = new(StringComparer.OrdinalIgnoreCase)
    {
        "127.0.0.1"
    };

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
    private RingSampleProvider? _activeRingProvider;
    private volatile bool _wasapiOutFaulted;
    private MMDevice? _activeOutDevice;
    private string _activeOutDeviceId = "";
    private string _activeOutDeviceName = "";
    private string _preferredFollowOutName = "";
    private LowLatencyLoopbackCapture? _loopback;
    private volatile bool _loopbackFaulted;
    private MMDevice? _activeCaptureDevice;
    private WasapiOut? _clientSilentKeepAlive;
    private MMDevice? _clientSilentDevice;
    private string _activeCaptureDeviceId = "";
    private bool _timerPeriodActive;
    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint uPeriod);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint uPeriod);
    private string? _previousOutputBeforeClient;

    // Packetizer + resampler state (owned exclusively by WASAPI DataAvailable callback)
    private readonly float[] _txAccum = new float[PacketFrames * 2];
    private readonly byte[] _txPacketBuf = new byte[16 + PacketFrames * 6];
    private float[] _txFloatBuf = new float[2048];
    private int _txAccumFrames;
    private int _txSilentFrames;
    private uint _ditherRng = 0x9E3779B9u;
    private double _resamplePhase;
    private float _prevResampleL;
    private float _prevResampleR;

    public event Action<BeamLinkSnapshot>? StateChanged;
    public event Action? AudioDevicesChanged;
    public event Action<bool>? DirectPixelUdpChanged;
    public event Action? HostAudioWoke;

    public bool IsReceivingActiveAudio
    {
        get
        {
            lock (_stateLock)
            {
                var now = DateTime.UtcNow;
                bool peerAudio = _activeRole == "host" && (now - _lastAudioRxTime).TotalSeconds < 2.0 && _ring.CurrentRms >= 5e-4f;
                bool pixelAudio = IsAnyPixelStreamingLocked(now) && _pixelRing.CurrentRms >= 5e-4f;
                return peerAudio || pixelAudio;
            }
        }
    }

    public BeamLinkEngine()
    {
        var cfg = BeamConfig.Load();
        if (cfg.LinkMode is "auto" or "host" or "client" or "off")
            _mode = cfg.LinkMode;
        if (cfg.LinkHostOutput is "follow" or "spdif")
            _hostOutputMode = cfg.LinkHostOutput;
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
            RemotePeerName = cfg.LinkPeerName.Trim();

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
    }

    public void RefreshAllowedPixelIps(BeamConfigData? cfg = null)
    {
        cfg ??= BeamConfig.Load();
        var ips = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "127.0.0.1"
        };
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
        _audioSock = MakeUdpSocket(AudioPort);
        _ctrlSock = MakeUdpSocket(CtrlPort);

        _deviceWatcher = new AudioDeviceWatcher();
        _deviceWatcher.DefaultRenderDeviceChanged += _ => OnAudioSystemChanged();
        _deviceWatcher.DevicesChanged += OnAudioSystemChanged;

        var ct = _cts.Token;
        new Thread(() => AudioRecvLoop(ct)) { IsBackground = true, Name = "BeamLink-AudioRx", Priority = ThreadPriority.Highest }.Start();
        new Thread(() => CtrlRecvLoop(ct)) { IsBackground = true, Name = "BeamLink-CtrlRx", Priority = ThreadPriority.AboveNormal }.Start();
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
        lock (_stateLock) _mode = newMode;
        BeamConfig.Update(c => c.LinkMode = newMode);
        if (syncPeer)
        {
            if (newMode == "host") SendPeerCommand("set_mode", "client");
            else if (newMode == "client") SendPeerCommand("set_mode", "host");
            else if (newMode == "auto") SendPeerCommand("set_mode", "auto");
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
            string effOutName = !string.IsNullOrEmpty(_activeOutDeviceName)
                ? _activeOutDeviceName
                : (_hostOutputMode == "spdif" && _localHasSpdif
                    ? "USB SPDIF Adapter"
                    : (!string.IsNullOrEmpty(_preferredFollowOutName)
                        ? _preferredFollowOutName
                        : (_localHasSpdif ? "USB SPDIF Adapter" : "")));
            string shortOut = !string.IsNullOrEmpty(effOutName)
                ? WindowsAudioState.ShortenDeviceName(effOutName)
                : "Output";
            bool isSpdifOut = !string.IsNullOrEmpty(effOutName)
                ? WindowsAudioState.IsSpdifName(effOutName)
                : (_hostOutputMode == "spdif" && _localHasSpdif);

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
                PacketsLost = (ulong)Interlocked.Read(ref _packetsLost),
                Underruns = _ring.UnderrunCount,
                WireBits = _activeWireBits,
                VirtualCableReady = _virtualCableReady,
                StatusDetail = _statusDetail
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
            packets_lost = s.PacketsLost,
            underruns = s.Underruns,
            wire_bits = s.WireBits,
            virtual_cable_ready = s.VirtualCableReady,
            pixel_direct_udp_active = pxUdpActive,
            pixel_direct_udp_ip = pxUdpIp,
            pixel_direct_udp_packets = pxUdpPkts,
            status_detail = s.StatusDetail
        };
        return JsonSerializer.SerializeToUtf8Bytes(payload);
    }

    private void EmitSnapshot()
    {
        var snap = GetSnapshot();
        StateChanged?.Invoke(snap);
    }

    private void EvaluateRoleAsync()
    {
        _ = Task.Run(EvaluateRoleSerial);
    }

    private void EvaluateRoleSerial()
    {
        lock (_roleLock)
        {
            string m, pRole, oldRole;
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
                oldRole = _activeRole;
                pxActive = IsAnyPixelStreamingLocked(now);
                audioIdleSec = (now - _lastAudioRxTime).TotalSeconds;
            }
            if (!isRunning) return;

            string desired = m switch
            {
                "off" => "idle",
                "host" => "host",
                "client" => pAlive ? "client" : "idle",
                _ => spdif ? "host" : (pAlive && (pSpdif || pRole == "host") ? "client" : "idle")
            };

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
                                if (_wasapiOutFaulted || !string.Equals(target.ID, _activeOutDeviceId, StringComparison.OrdinalIgnoreCase))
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
                            if (_wasapiOut == null || _wasapiOutFaulted || !string.Equals(target.ID, _activeOutDeviceId, StringComparison.OrdinalIgnoreCase))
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
                            _statusDetail = m == "off" ? "Disabled" : (m == "client" ? $"Waiting for {RemotePeerName}…" : "Waiting for peer / USB SPDIF");
                            _currentBufferMs = 0;
                        }
                        deviceChanged = true;
                    }
                }
                else if (desired == "client")
                {
                    // Restart a faulted/missing loopback capture, or re-bind if Windows default output changed without VB-Cable
                    if (_loopback == null || _loopbackFaulted)
                    {
                        StartClientSender();
                        deviceChanged = true;
                    }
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
                        _statusDetail = m == "off" ? "Disabled" : (m == "client" ? $"Waiting for {RemotePeerName}…" : "Waiting for peer / USB SPDIF");
                        _txRms = 0f;
                        _currentBufferMs = 0;
                    }
                }
            }
            EmitSnapshot();
        }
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
    /// - "spdif" (Pin to Beam): prefers USB SPDIF Adapter, falling back to default physical output.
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

            var col = en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            foreach (var d in col)
            {
                string name = d.FriendlyName ?? "";
                if (spdifDev == null && WindowsAudioState.IsSpdifName(name))
                {
                    spdifDev = d;
                    continue;
                }
                if (hpDev == null && WindowsAudioState.IsHeadphoneName(name) && !WindowsAudioState.IsHfpHandsFreeName(name))
                {
                    hpDev = d;
                    continue;
                }
                if (fallbackDev == null && !WindowsAudioState.IsVirtualOrMirrorName(name) && !WindowsAudioState.IsHfpHandsFreeName(name))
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
        _hasRxSeq = false;
        try
        {
            // Align ring buffer pull-quantum with actual WASAPI shared engine period (typically 480f = 10ms)
            int pullQuantum = 480;
            try
            {
                long periodTicks = dev.AudioClient.DefaultDevicePeriod;
                if (periodTicks > 0)
                    pullQuantum = (int)Math.Clamp(Math.Round(periodTicks / 10000.0 * 48.0), 48, 960);
            }
            catch { }
            _ring.SetPullQuantumFrames(pullQuantum);
            _pixelRing.SetPullQuantumFrames(pullQuantum);

            if (!_timerPeriodActive) { try { timeBeginPeriod(1); _timerPeriodActive = true; } catch { } }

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
                    _wasapiOutFaulted = true;
                    EvaluateRoleAsync();
                }
            };
            wout.Init(provider);
            wout.Play();
            _wasapiOutFaulted = false;
            _activeRingProvider = provider;
            _wasapiOut = wout;
            _activeOutDevice = dev;
            _activeOutDeviceId = dev.ID;
            lock (_stateLock) _activeOutDeviceName = devName;
            UpdateHostStatusDetailLocked();
            try { HostAudioWoke?.Invoke(); } catch { }
        }
        catch (Exception ex)
        {
            _wasapiOutFaulted = true;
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
                    _previousOutputBeforeClient = audio.DefaultOutputId;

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
                    _loopbackFaulted = true;
                    EvaluateRoleAsync();
                }
            };
            cap.StartRecording();
            _loopbackFaulted = false;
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

        void ReadStereo(int f, out float l, out float r)
        {
            int idx = f * blockAlign;
            if (isFloat && idx + bytesPerSample <= bytesRecorded)
            {
                l = BitConverter.ToSingle(buffer, idx);
                r = channels >= 2 ? BitConverter.ToSingle(buffer, idx + 4) : l;
            }
            else if (isPcm16 && idx + bytesPerSample <= bytesRecorded)
            {
                l = BitConverter.ToInt16(buffer, idx) / 32768.0f;
                r = channels >= 2 ? BitConverter.ToInt16(buffer, idx + 2) / 32768.0f : l;
            }
            else
            {
                l = 0f;
                r = 0f;
            }
        }

        // Convert/resample captured Windows loopback audio to 48 kHz float stereo into _txFloatBuf
        int outFrames = 0;
        if (wf.SampleRate == SampleRate)
        {
            int needed = inFrames * 2;
            if (_txFloatBuf.Length < needed) _txFloatBuf = new float[needed];
            for (int f = 0; f < inFrames; f++)
            {
                ReadStereo(f, out float l, out float r);
                _txFloatBuf[f * 2] = l;
                _txFloatBuf[f * 2 + 1] = r;
            }
            outFrames = inFrames;
        }
        else
        {
            double ratio = (double)wf.SampleRate / SampleRate;
            int estOut = (int)Math.Ceiling(inFrames / ratio) + 8;
            if (_txFloatBuf.Length < estOut * 2) _txFloatBuf = new float[estOut * 2];
            double pos = _resamplePhase;
            while (pos < inFrames)
            {
                int i0 = (int)Math.Floor(pos);
                float frac = (float)(pos - i0);
                float l0, r0, l1, r1;
                if (i0 < 0)
                {
                    l0 = _prevResampleL; r0 = _prevResampleR;
                }
                else
                {
                    ReadStereo(i0, out l0, out r0);
                }
                int i1 = Math.Min(inFrames - 1, i0 + 1);
                ReadStereo(i1, out l1, out r1);
                if (outFrames * 2 + 2 > _txFloatBuf.Length)
                    Array.Resize(ref _txFloatBuf, _txFloatBuf.Length * 2);
                _txFloatBuf[outFrames * 2] = l0 * (1f - frac) + l1 * frac;
                _txFloatBuf[outFrames * 2 + 1] = r0 * (1f - frac) + r1 * frac;
                outFrames++;
                pos += ratio;
            }
            ReadStereo(inFrames - 1, out _prevResampleL, out _prevResampleR);
            _resamplePhase = pos - inFrames;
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

    private float NextTpdfDither16()
    {
        unchecked
        {
            uint x = _ditherRng;
            x ^= x << 13; x ^= x >> 17; x ^= x << 5;
            uint r1 = x & 0xFFFFu;
            x ^= x << 13; x ^= x >> 17; x ^= x << 5;
            uint r2 = x & 0xFFFFu;
            _ditherRng = x == 0 ? 0x9E3779B9u : x;
            return ((int)r1 - (int)r2) * (1.0f / 65536.0f);
        }
    }

    private void PushTxSample(float l, float r)
    {
        _txAccum[_txAccumFrames * 2] = Math.Clamp(l, -1f, 1f);
        _txAccum[_txAccumFrames * 2 + 1] = Math.Clamp(r, -1f, 1f);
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
        if (sock == null || ep == null) return;

        bool use24 = _peerSupportsPcm24;
        _activeWireBits = use24 ? 24 : 16;
        int totalBytes = 16 + frames * (use24 ? 6 : 4);
        _txPacketBuf[0] = 0x42; _txPacketBuf[1] = 0x4C; _txPacketBuf[2] = 0x4E; _txPacketBuf[3] = 0x4B; // "BLNK"
        _txPacketBuf[4] = 1; // ver
        _txPacketBuf[5] = (byte)(use24 ? 2 : 0); // 2 = int24 LE stereo, 0 = int16 LE stereo
        BinaryPrimitives.WriteUInt16LittleEndian(_txPacketBuf.AsSpan(6, 2), (ushort)frames);
        BinaryPrimitives.WriteUInt32LittleEndian(_txPacketBuf.AsSpan(8, 4), _txSeq++);
        BinaryPrimitives.WriteUInt32LittleEndian(_txPacketBuf.AsSpan(12, 4), SampleRate);

        if (use24)
        {
            int dst = 16;
            for (int i = 0; i < frames * 2; i++)
            {
                int s24 = Math.Clamp((int)MathF.Round(_txAccum[i] * 8388607.0f), -8388608, 8388607);
                _txPacketBuf[dst++] = (byte)(s24 & 0xFF);
                _txPacketBuf[dst++] = (byte)((s24 >> 8) & 0xFF);
                _txPacketBuf[dst++] = (byte)((s24 >> 16) & 0xFF);
            }
        }
        else
        {
            for (int i = 0; i < frames * 2; i++)
            {
                int s16 = Math.Clamp((int)MathF.Round(_txAccum[i] * 32767.0f + NextTpdfDither16()), -32768, 32767);
                BinaryPrimitives.WriteInt16LittleEndian(_txPacketBuf.AsSpan(16 + i * 2, 2), (short)s16);
            }
        }

        try
        {
            sock.SendTo(_txPacketBuf, 0, totalBytes, SocketFlags.None, ep);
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
            _wasapiOutFaulted = false;
            _activeOutDeviceId = "";
            lock (_stateLock) _activeOutDeviceName = "";
        }
        if (_activeRingProvider != null)
        {
            _activeRingProvider.RevertMmcss();
            _activeRingProvider = null;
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
            _loopbackFaulted = false;
            _activeCaptureDeviceId = "";
        }
        if (_activeCaptureDevice != null)
        {
            try { _activeCaptureDevice.Dispose(); } catch { }
            _activeCaptureDevice = null;
        }
        if (_timerPeriodActive) { try { timeEndPeriod(1); } catch { } _timerPeriodActive = false; }
        _ring.Reset();
        _hasRxSeq = false;

        if (restoreOutput && !string.IsNullOrEmpty(_previousOutputBeforeClient))
        {
            var audio = WindowsAudioHelper.Inspect(false);
            // Only restore previous output if Windows is STILL on VB-Cable (never clobber newly plugged-in Headphones!)
            if (audio.IsVirtualCableSelected)
            {
                string target = audio.SpdifConnected && !string.IsNullOrEmpty(audio.SpdifDeviceId)
                    ? audio.SpdifDeviceId
                    : _previousOutputBeforeClient;
                WindowsAudioHelper.SetDefaultOutputDevice(target, unmuteIfSafe: false, pinNonBtMicIfBt: false);
            }
            _previousOutputBeforeClient = null;
        }
    }

    private static Socket MakeUdpSocket(int port)
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        s.ReceiveBufferSize = 524288;
        s.SendBufferSize = 262144;
        s.ReceiveTimeout = 1000;
        // Prevent ICMP Port Unreachable from throwing WSAECONNRESET on UDP sockets on Windows
        try
        {
            const int SIO_UDP_CONNRESET = -1744830452;
            s.IOControl((IOControlCode)SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
        }
        catch { }
        s.Bind(new IPEndPoint(IPAddress.Any, port));
        return s;
    }

    private bool IsAllowedPeerIp(string ip)
    {
        if (ip == "127.0.0.1")
            return true;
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
            if (buf[0] != 0x42 || buf[1] != 0x4C || buf[2] != 0x4E || buf[3] != 0x4B || buf[4] != 1) continue;
            byte flags = buf[5];
            int frames = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(6, 2));
            int bytesPerFrame = flags == 2 ? 6 : 4;
            if (frames <= 0 || 16 + frames * bytesPerFrame > n) continue;

            string srcIp = srcEp.Address.ToString();

            // flags == 1: Direct Pixel UDP stream (BeamPixel Android app -> pixelRing, zero ADB required)
            if (flags == 1)
            {
                if (!IsAllowedPixelIp(srcIp)) continue;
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
                _pixelRing.PushInt16Stereo(buf.AsSpan(16, frames * 4), frames);
                Interlocked.Increment(ref _directPixelUdpPacketsRx);
                if (becameActive)
                {
                    try { DirectPixelUdpChanged?.Invoke(true); } catch { }
                    EmitSnapshot();
                }
                continue;
            }

            // flags == 0 (int16) or flags == 2 (int24): Symmetrical Peer PC BeamLink UDP audio
            if (flags != 0 && flags != 2) continue;
            if (!IsAllowedPeerIp(srcIp)) continue;

            string role;
            bool needStart = false;
            var rxNow = DateTime.UtcNow;
            lock (_stateLock)
            {
                role = _activeRole;
                if (role == "host")
                {
                    _lastAudioRxTime = rxNow;
                    needStart = (_wasapiOut == null);
                }
            }
            if (role == "host")
            {
                uint seq = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(8, 4));
                if (!_hasRxSeq || (rxNow - _lastPeerPktUtc).TotalMilliseconds > 250.0)
                {
                    _hasRxSeq = true;
                    _expectedRxSeq = unchecked(seq + 1);
                }
                else
                {
                    int delta = unchecked((int)(seq - _expectedRxSeq));
                    if (delta == 0)
                    {
                        _expectedRxSeq = unchecked(seq + 1);
                    }
                    else if (delta > 0 && delta < 500)
                    {
                        Interlocked.Add(ref _packetsLost, delta);
                        _expectedRxSeq = unchecked(seq + 1);
                    }
                    else if (delta < 0 && delta > -64)
                    {
                        // Stale/duplicate/reordered packet — drop cleanly
                        continue;
                    }
                    else
                    {
                        _expectedRxSeq = unchecked(seq + 1);
                    }
                }
                _lastPeerPktUtc = rxNow;

                if (needStart) EnsureHostReceiverActiveAsync(allowWhenIdle: false);
                _activeWireBits = flags == 2 ? 24 : 16;
                if (flags == 2)
                    _ring.PushInt24Stereo(buf.AsSpan(16, frames * 6), frames);
                else
                    _ring.PushInt16Stereo(buf.AsSpan(16, frames * 4), frames);
                Interlocked.Increment(ref _packetsRx);
            }
        }
    }

    private void CtrlRecvLoop(CancellationToken ct)
    {
        var buf = new byte[2048];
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

            try
            {
                using var doc = JsonDocument.Parse(buf.AsMemory(0, n));
                var root = doc.RootElement;
                if (!root.TryGetProperty("t", out var tEl)) continue;
                var kind = tEl.GetString();
                var now = DateTime.UtcNow;

                if (kind == "hb")
                {
                    double ts = root.TryGetProperty("ts", out var tsEl) ? tsEl.GetDouble() : 0;
                    bool pSpdif = root.TryGetProperty("has_spdif", out var spEl) && spEl.GetBoolean();
                    string pRole = root.TryGetProperty("role", out var rEl) ? (rEl.GetString() ?? "idle") : "idle";
                    string? pName = root.TryGetProperty("peer", out var pnEl) ? pnEl.GetString()?.Trim() : null;
                    if (root.TryGetProperty("pcm24", out var p24El) && p24El.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        _peerSupportsPcm24 = p24El.GetBoolean();

                    bool localSpdif, roleInputsChanged;
                    string localRole, localMode;
                    lock (_stateLock)
                    {
                        bool wasAlive = (now - _peerLastSeen).TotalSeconds < 6.5;
                        roleInputsChanged = !wasAlive || _peerHasSpdif != pSpdif || _peerRole != pRole;
                        _peerLastSeen = now;
                        _peerHasSpdif = pSpdif;
                        _peerRole = pRole;
                        if (!string.IsNullOrWhiteSpace(pName)) RemotePeerName = pName;
                        if (string.IsNullOrEmpty(_activeRouteIp))
                        {
                            _activeRouteIp = srcIp;
                            _activeRouteLabel = LabelForIp(srcIp);
                            if (IPAddress.TryParse(srcIp, out var parsedIp))
                                _txAudioEndPoint = new IPEndPoint(parsedIp, AudioPort);
                            roleInputsChanged = true;
                        }
                        localSpdif = _localHasSpdif;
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
                        pcm24 = true,
                        echo_ts = ts
                    });
                    SendUdp(sock, pong, srcIp, CtrlPort);
                    if (roleInputsChanged) EvaluateRoleAsync();
                    else if (_uiActive) EmitSnapshot();
                }
                else if (kind == "pong")
                {
                    double echoTs = root.TryGetProperty("echo_ts", out var eEl) ? eEl.GetDouble() : 0;
                    double nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    double rtt = Math.Clamp(nowMs - echoTs, 0.1, 500.0);
                    bool pSpdif = root.TryGetProperty("has_spdif", out var spEl) && spEl.GetBoolean();
                    string pRole = root.TryGetProperty("role", out var rEl) ? (rEl.GetString() ?? "idle") : "idle";
                    string? pName = root.TryGetProperty("peer", out var pnEl) ? pnEl.GetString()?.Trim() : null;
                    if (root.TryGetProperty("pcm24", out var p24El) && p24El.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        _peerSupportsPcm24 = p24El.GetBoolean();

                    bool roleInputsChanged;
                    lock (_stateLock)
                    {
                        bool wasAlive = (now - _peerLastSeen).TotalSeconds < 6.5;
                        string prevRoute = _activeRouteIp;
                        roleInputsChanged = !wasAlive || _peerHasSpdif != pSpdif || _peerRole != pRole;
                        _peerLastSeen = now;
                        _peerHasSpdif = pSpdif;
                        _peerRole = pRole;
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
                        SetMode(val, syncPeer: false);
                    }
                }
            }
            catch { }
        }
    }

    private static string ClassifyRouteLabel(string ip)
    {
        if (ip.StartsWith("10.99.", StringComparison.Ordinal) || ip.StartsWith("169.254.", StringComparison.Ordinal)) return "Direct Ethernet";
        if (ip.StartsWith("10.42.", StringComparison.Ordinal)) return "2.5GbE LAN";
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
        foreach (var ip in targets) SendUdp(sock, data, ip, CtrlPort);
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
                        has_spdif = _localHasSpdif,
                        role = _activeRole,
                        mode = _mode,
                        pcm24 = true,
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
                    bool faultNeedsRestart = _wasapiOutFaulted || _loopbackFaulted;
                    shouldEvaluate = (peerAliveNow != _lastHbPeerAlive) || directUdpExpired || hostIdleNeedTeardown || faultNeedsRestart;
                    _lastHbPeerAlive = peerAliveNow;
                    sleepMs = (_uiActive || peerAliveNow || _wasapiOut != null || _loopback != null || pxAny || faultNeedsRestart) ? 1000 : 3000;
                }
                foreach (var ip in cands) SendUdp(sock, hb, ip, CtrlPort);
                if (directUdpExpired)
                {
                    try { DirectPixelUdpChanged?.Invoke(false); } catch { }
                }
                if (shouldEvaluate) EvaluateRoleAsync();
            }
            ct.WaitHandle.WaitOne(sleepMs);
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
    }
}
