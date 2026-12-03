using System.Runtime.InteropServices;

namespace BeamWin.Services;

/// <summary>
/// Streams 48 kHz / 16-bit stereo digital silence to the S/PDIF (optical) adapter so the optical
/// link stays clock-locked and the Beam does not cut the start of sounds after a pause. It plays
/// only to the adapter that WindowsAudioHelper.Inspect found (by endpoint ID), never to speakers,
/// headphones or WAVE_MAPPER. Same lifecycle as macos/BeamApp/OpticalKeepAlive.swift:
/// <see cref="Enable"/> remembers that the user wants it, <see cref="Reconcile"/> (called with each
/// audio-state refresh) stops it when the adapter is gone or replaced and starts it again when it
/// is back, and a device that stops taking buffers (unplug, sleep) ends the worker instead of
/// leaving it spinning.
/// </summary>
public sealed class OpticalKeepAlive : IDisposable
{
    public const string NoAdapterProblem = "no USB S/PDIF (optical) adapter is connected to this PC.";

    private const uint WHDR_DONE = 0x00000001;
    private const uint MMSYSERR_NOERROR = 0;
    private const uint DRV_QUERYFUNCTIONINSTANCEIDSIZE = 0x0811;
    private const uint DRV_QUERYFUNCTIONINSTANCEID = 0x0812;
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromSeconds(10);
    /// <summary>Buffers are 0.5 s; none finishing for this long means the device is gone.</summary>
    private static readonly TimeSpan StalledAfter = TimeSpan.FromSeconds(3);

    private readonly object _lock = new();
    private CancellationTokenSource? _cts;
    private Thread? _worker;
    private string _deviceId = "";
    private bool _wanted;
    private DateTime? _lastFailureUtc;

    /// <summary>True while silence is being played to the adapter.</summary>
    public bool IsRunning
    {
        get { lock (_lock) return _worker is { IsAlive: true }; }
    }

    /// <summary>True while the user wants it on (it may be waiting for the adapter).</summary>
    public bool IsWanted
    {
        get { lock (_lock) return _wanted; }
    }

    /// <summary>Raised (on the worker thread) when playback ends by itself, e.g. after an unplug.</summary>
    public event Action? Stopped;

    /// <summary>
    /// Switches the keep-alive on for the adapter <paramref name="spdifDeviceId"/> (empty: none
    /// connected). Returns null when it is playing, otherwise the reason it is not; with no adapter
    /// nothing is remembered.
    /// </summary>
    public string? Enable(string? spdifDeviceId, string? spdifDeviceName = null)
    {
        if (string.IsNullOrWhiteSpace(spdifDeviceId)) return NoAdapterProblem;
        lock (_lock)
        {
            _wanted = true;
            _lastFailureUtc = null;
        }
        return Start(spdifDeviceId, spdifDeviceName ?? "");
    }

    /// <summary>Switches the keep-alive off.</summary>
    public void Disable()
    {
        lock (_lock) _wanted = false;
        Stop();
    }

    /// <summary>
    /// Called with the adapter found by each audio-state refresh (empty: none). Stops playback when
    /// the adapter is gone or replaced, and starts it again when it is wanted and an adapter is back
    /// (at most once every 10 s after a failure).
    /// </summary>
    public void Reconcile(string? spdifDeviceId, string? spdifDeviceName = null)
    {
        string? playingId;
        bool shouldPlay, coolingDown;
        lock (_lock)
        {
            playingId = _worker is { IsAlive: true } ? _deviceId : null;
            shouldPlay = _wanted;
            coolingDown = _lastFailureUtc is { } f && DateTime.UtcNow - f < RetryAfterFailure;
        }
        if (playingId != null)
        {
            if (string.Equals(playingId, spdifDeviceId ?? "", StringComparison.OrdinalIgnoreCase)) return;
            Stop();
        }
        if (shouldPlay && !string.IsNullOrWhiteSpace(spdifDeviceId) && !coolingDown)
            Start(spdifDeviceId, spdifDeviceName ?? "");
    }

    private string? Start(string deviceId, string deviceName)
    {
        lock (_lock)
        {
            // A refresh racing with Disable() must not start it again.
            if (!_wanted || _worker is { IsAlive: true }) return null;

            uint? index = FindWaveOutDevice(deviceId, deviceName);
            if (!index.HasValue)
            {
                _lastFailureUtc = DateTime.UtcNow;
                return "the S/PDIF adapter has no waveOut device.";
            }
            var fmt = SilenceFormat();
            uint rc = waveOutOpen(out var hWaveOut, index.Value, ref fmt, IntPtr.Zero, IntPtr.Zero, 0);
            if (rc != MMSYSERR_NOERROR)
            {
                _lastFailureUtc = DateTime.UtcNow;
                return $"the S/PDIF adapter could not be opened (MMRESULT {rc}).";
            }

            var cts = new CancellationTokenSource();
            var token = cts.Token;
            Thread? self = null;
            self = new Thread(() =>
            {
                bool failed = RunLoop(hWaveOut, token);
                lock (_lock)
                {
                    if (failed) _lastFailureUtc = DateTime.UtcNow;
                    if (ReferenceEquals(_worker, self))
                    {
                        _worker = null;
                        _deviceId = "";
                        _cts?.Dispose();
                        _cts = null;
                    }
                }
                if (failed) { try { Stopped?.Invoke(); } catch { } }
            })
            {
                IsBackground = true,
                Name = "OpticalKeepAlive"
            };
            _cts = cts;
            _worker = self;
            _deviceId = deviceId;
            self.Start();
            return null;
        }
    }

    private void Stop()
    {
        Thread? worker;
        CancellationTokenSource? cts;
        lock (_lock)
        {
            worker = _worker;
            cts = _cts;
            _worker = null;
            _cts = null;
            _deviceId = "";
        }
        try { cts?.Cancel(); } catch { }
        try { worker?.Join(1500); } catch { }
        try { cts?.Dispose(); } catch { }
    }

    private static WAVEFORMATEX SilenceFormat() => new()
    {
        wFormatTag = 1, // PCM
        nChannels = 2,
        nSamplesPerSec = 48000,
        wBitsPerSample = 16,
        nBlockAlign = 4,
        nAvgBytesPerSec = 48000 * 4,
        cbSize = 0
    };

    /// <summary>
    /// The waveOut index of the endpoint <paramref name="endpointId"/>: matched by the function
    /// instance ID the driver reports (the MMDevice endpoint ID), else by the (31-character) waveOut
    /// name being the start of the endpoint's name. Never a loose word such as "digital", which
    /// also names HDMI and Realtek outputs.
    /// </summary>
    private static uint? FindWaveOutDevice(string endpointId, string endpointName)
    {
        try
        {
            uint count = waveOutGetNumDevs();
            uint? byName = null;
            for (uint i = 0; i < count; i++)
            {
                var id = WaveOutEndpointId(i);
                if (id.Length > 0 && string.Equals(id, endpointId, StringComparison.OrdinalIgnoreCase))
                    return i;
                if (byName == null && id.Length == 0 && endpointName.Length > 0 &&
                    waveOutGetDevCapsW(i, out var caps, (uint)Marshal.SizeOf<WAVEOUTCAPSW>()) == MMSYSERR_NOERROR)
                {
                    var pname = (caps.szPname ?? "").Trim();
                    if (pname.Length > 0 && endpointName.StartsWith(pname, StringComparison.OrdinalIgnoreCase))
                        byName = i;
                }
            }
            return byName;
        }
        catch { }
        return null;
    }

    private static string WaveOutEndpointId(uint index)
    {
        try
        {
            var sizePtr = Marshal.AllocHGlobal(sizeof(uint));
            try
            {
                Marshal.WriteInt32(sizePtr, 0);
                if (waveOutMessage((IntPtr)index, DRV_QUERYFUNCTIONINSTANCEIDSIZE, sizePtr, IntPtr.Zero) != MMSYSERR_NOERROR)
                    return "";
                int size = Marshal.ReadInt32(sizePtr);
                if (size <= 2 || size > 4096) return "";
                var buf = Marshal.AllocHGlobal(size);
                try
                {
                    if (waveOutMessage((IntPtr)index, DRV_QUERYFUNCTIONINSTANCEID, buf, (IntPtr)size) != MMSYSERR_NOERROR)
                        return "";
                    return Marshal.PtrToStringUni(buf) ?? "";
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            finally { Marshal.FreeHGlobal(sizePtr); }
        }
        catch { return ""; }
    }

    /// <summary>
    /// Keeps two silent 0.5 s buffers queued on <paramref name="hWaveOut"/> until cancelled.
    /// Returns true when it stopped because the device failed (an MMRESULT error, or no buffer
    /// finishing for <see cref="StalledAfter"/>), false when cancelled. Closes the handle.
    /// </summary>
    private static bool RunLoop(IntPtr hWaveOut, CancellationToken ct)
    {
        // 2 silent 500ms buffers (48000 * 4 * 0.5 = 96,000 bytes each)
        const int bufLen = 48000 * 2;
        var b0 = new byte[bufLen];
        var b1 = new byte[bufLen];
        var pin0 = GCHandle.Alloc(b0, GCHandleType.Pinned);
        var pin1 = GCHandle.Alloc(b1, GCHandleType.Pinned);
        var h0 = new WAVEHDR { lpData = pin0.AddrOfPinnedObject(), dwBufferLength = bufLen };
        var h1 = new WAVEHDR { lpData = pin1.AddrOfPinnedObject(), dwBufferLength = bufLen };
        var hdrSize = (uint)Marshal.SizeOf<WAVEHDR>();
        var pH0 = Marshal.AllocHGlobal((int)hdrSize);
        var pH1 = Marshal.AllocHGlobal((int)hdrSize);
        bool prepared0 = false, prepared1 = false;

        try
        {
            Marshal.StructureToPtr(h0, pH0, false);
            Marshal.StructureToPtr(h1, pH1, false);
            prepared0 = waveOutPrepareHeader(hWaveOut, pH0, hdrSize) == MMSYSERR_NOERROR;
            prepared1 = prepared0 && waveOutPrepareHeader(hWaveOut, pH1, hdrSize) == MMSYSERR_NOERROR;
            if (!prepared1 ||
                waveOutWrite(hWaveOut, pH0, hdrSize) != MMSYSERR_NOERROR ||
                waveOutWrite(hWaveOut, pH1, hdrSize) != MMSYSERR_NOERROR)
            {
                return true;
            }

            var lastProgress = DateTime.UtcNow;
            while (!ct.IsCancellationRequested)
            {
                Thread.Sleep(150);
                if (ct.IsCancellationRequested) break;
                foreach (var pH in new[] { pH0, pH1 })
                {
                    var cur = Marshal.PtrToStructure<WAVEHDR>(pH);
                    if ((cur.dwFlags & WHDR_DONE) == 0) continue;
                    lastProgress = DateTime.UtcNow;
                    if (waveOutWrite(hWaveOut, pH, hdrSize) != MMSYSERR_NOERROR)
                        return true;
                }
                if (DateTime.UtcNow - lastProgress > StalledAfter)
                    return true;
            }
            return false;
        }
        finally
        {
            try { waveOutReset(hWaveOut); } catch { }
            if (prepared0) { try { waveOutUnprepareHeader(hWaveOut, pH0, hdrSize); } catch { } }
            if (prepared1) { try { waveOutUnprepareHeader(hWaveOut, pH1, hdrSize); } catch { } }
            uint closeRc = 1;
            try { closeRc = waveOutClose(hWaveOut); } catch { }
            // waveOutClose fails while the driver still holds queued buffers; leaking them then is
            // safer than freeing memory it could still write to.
            if (closeRc == MMSYSERR_NOERROR)
            {
                Marshal.FreeHGlobal(pH0);
                Marshal.FreeHGlobal(pH1);
                pin0.Free();
                pin1.Free();
            }
        }
    }

    public void Dispose() => Disable();

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEHDR
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WAVEOUTCAPSW
    {
        public ushort wMid;
        public ushort wPid;
        public uint vDriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szPname;
        public uint dwFormats;
        public ushort wChannels;
        public ushort wReserved1;
        public uint dwSupport;
    }

    [DllImport("winmm.dll")] private static extern uint waveOutGetNumDevs();
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)] private static extern uint waveOutGetDevCapsW(uint uDeviceID, out WAVEOUTCAPSW pwoc, uint cbwoc);
    [DllImport("winmm.dll")] private static extern uint waveOutOpen(out IntPtr phwo, uint uDeviceID, ref WAVEFORMATEX pwfx, IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);
    [DllImport("winmm.dll")] private static extern uint waveOutPrepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);
    [DllImport("winmm.dll")] private static extern uint waveOutWrite(IntPtr hwo, IntPtr pwh, uint cbwh);
    [DllImport("winmm.dll")] private static extern uint waveOutUnprepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);
    [DllImport("winmm.dll")] private static extern uint waveOutReset(IntPtr hwo);
    [DllImport("winmm.dll")] private static extern uint waveOutClose(IntPtr hwo);
    [DllImport("winmm.dll")] private static extern uint waveOutMessage(IntPtr hwo, uint uMsg, IntPtr dw1, IntPtr dw2);
}
