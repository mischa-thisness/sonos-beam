using System.Runtime.InteropServices;

namespace BeamWin.Services;

/// <summary>
/// Streams pure zero-amplitude 48kHz/16-bit stereo PCM to the USB SPDIF / Optical device
/// (or default device) so the optical link stays clock-locked with zero wake pops or latency.
/// </summary>
public sealed class OpticalKeepAlive : IDisposable
{
    private const uint WHDR_DONE = 0x00000001;

    private readonly object _lock = new();
    private CancellationTokenSource? _cts;
    private Thread? _worker;

    public bool IsRunning
    {
        get
        {
            lock (_lock) return _worker is { IsAlive: true };
        }
    }
    public static bool HasSpdifDevice => FindSpdifWaveOutDevice().HasValue;

    public void Toggle()
    {
        if (IsRunning) Stop();
        else Start();
    }

    public void Reconcile(bool desired, bool spdifConnected)
    {
        if (desired && spdifConnected)
        {
            if (!IsRunning) Start();
        }
        else
        {
            if (IsRunning) Stop();
        }
    }

    public void Start()
    {
        lock (_lock)
        {
            if (_worker is { IsAlive: true }) return;
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _worker = new Thread(() => RunLoop(token))
            {
                IsBackground = true,
                Name = "OpticalKeepAlive"
            };
            _worker.Start();
        }
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        Thread? worker;
        lock (_lock)
        {
            cts = _cts;
            worker = _worker;
            _cts = null;
            _worker = null;
        }
        try { cts?.Cancel(); } catch { }
        try { worker?.Join(800); } catch { }
        try { cts?.Dispose(); } catch { }
    }

    private static uint? FindSpdifWaveOutDevice()
    {
        try
        {
            uint count = waveOutGetNumDevs();
            for (uint i = 0; i < count; i++)
            {
                if (waveOutGetDevCapsW(i, out var caps, (uint)Marshal.SizeOf<WAVEOUTCAPSW>()) == 0)
                {
                    var name = (caps.szPname ?? "").ToLowerInvariant();
                    if (name.Contains("spdif") || name.Contains("s/pdif") || name.Contains("optical") || name.Contains("toslink") || name.Contains("digital"))
                        return i;
                }
            }
        }
        catch { }
        return null;
    }

    private static void RunLoop(CancellationToken ct)
    {
        var fmt = new WAVEFORMATEX
        {
            wFormatTag = 1, // PCM
            nChannels = 2,
            nSamplesPerSec = 48000,
            wBitsPerSample = 16,
            nBlockAlign = 4,
            nAvgBytesPerSec = 48000 * 4,
            cbSize = 0
        };

        // Target ONLY an actual USB SPDIF / Optical device (1:1 parity with macOS spdif_keepalive.c);
        // never fall back to WAVE_MAPPER which would hold Headphones or Speakers awake.
        uint? devId = FindSpdifWaveOutDevice();
        if (!devId.HasValue)
            return;

        if (waveOutOpen(out var hWaveOut, devId.Value, ref fmt, IntPtr.Zero, IntPtr.Zero, 0) != 0)
            return;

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

        try
        {
            Marshal.StructureToPtr(h0, pH0, false);
            Marshal.StructureToPtr(h1, pH1, false);
            if (waveOutPrepareHeader(hWaveOut, pH0, hdrSize) != 0) return;
            if (waveOutPrepareHeader(hWaveOut, pH1, hdrSize) != 0) return;
            if (waveOutWrite(hWaveOut, pH0, hdrSize) != 0) return;
            if (waveOutWrite(hWaveOut, pH1, hdrSize) != 0) return;

            var lastProgressUtc = DateTime.UtcNow;
            while (!ct.IsCancellationRequested)
            {
                Thread.Sleep(150);
                bool progressed = false;

                var cur0 = Marshal.PtrToStructure<WAVEHDR>(pH0);
                if ((cur0.dwFlags & WHDR_DONE) != 0 && !ct.IsCancellationRequested)
                {
                    if (waveOutWrite(hWaveOut, pH0, hdrSize) != 0) break;
                    progressed = true;
                }

                var cur1 = Marshal.PtrToStructure<WAVEHDR>(pH1);
                if ((cur1.dwFlags & WHDR_DONE) != 0 && !ct.IsCancellationRequested)
                {
                    if (waveOutWrite(hWaveOut, pH1, hdrSize) != 0) break;
                    progressed = true;
                }

                if (progressed)
                {
                    lastProgressUtc = DateTime.UtcNow;
                }
                else if ((DateTime.UtcNow - lastProgressUtc).TotalSeconds > 3.0)
                {
                    // Device stalled (e.g. USB unplug/sleep reset); exit so Reconcile can restart cleanly.
                    break;
                }
            }
        }
        finally
        {
            try { waveOutReset(hWaveOut); } catch { }
            try { waveOutUnprepareHeader(hWaveOut, pH0, hdrSize); } catch { }
            try { waveOutUnprepareHeader(hWaveOut, pH1, hdrSize); } catch { }
            try { waveOutClose(hWaveOut); } catch { }
            Marshal.FreeHGlobal(pH0);
            Marshal.FreeHGlobal(pH1);
            pin0.Free();
            pin1.Free();
        }
    }

    public void Dispose() => Stop();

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
}
