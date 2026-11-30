using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BeamWin.Services;

/// <summary>
/// Low-level keyboard hook intercepting rotary volume knobs and media volume keys (1% step, Alt+Shift 5% step)
/// ONLY when Beam is active and interception is enabled.
/// Runs on a dedicated STA background thread with its own Win32 message loop so WPF UI stalls
/// can never trigger Windows LowLevelHooksTimeout silent unhooking.
/// </summary>
public sealed class VolumeKeyHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const uint WM_QUIT = 0x0012;
    private const int VK_VOLUME_MUTE = 0xAD;
    private const int VK_VOLUME_DOWN = 0xAE;
    private const int VK_VOLUME_UP = 0xAF;
    private const int VK_SHIFT = 0x10;
    private const int VK_MENU = 0x12;

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    private readonly object _lock = new();
    private readonly LowLevelKeyboardProc _proc;
    private Thread? _hookThread;
    private uint _hookThreadId;
    private IntPtr _hookId = IntPtr.Zero;
    private bool _running;

    public Func<bool>? ShouldIntercept { get; set; }
    public Action<int>? OnVolumeStep { get; set; }
    public Action? OnToggleMute { get; set; }

    public VolumeKeyHook()
    {
        _proc = HookCallback;
    }

    public void Install()
    {
        lock (_lock)
        {
            if (_running) return;
            _running = true;
        }

        _hookThread = new Thread(HookThreadMain)
        {
            Name = "BeamWin-VolumeHook",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _hookThread.SetApartmentState(ApartmentState.STA);
        _hookThread.Start();
    }

    public void Uninstall()
    {
        uint tid;
        Thread? t;
        lock (_lock)
        {
            if (!_running) return;
            tid = _hookThreadId;
            t = _hookThread;
        }
        if (tid != 0)
        {
            PostThreadMessageW(tid, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        }
        try { t?.Join(500); } catch { }
        lock (_lock)
        {
            _running = false;
            _hookThreadId = 0;
            _hookThread = null;
        }
    }

    private void HookThreadMain()
    {
        uint tid = GetCurrentThreadId();
        lock (_lock) _hookThreadId = tid;

        IntPtr hMod = IntPtr.Zero;
        try
        {
            using var curProc = Process.GetCurrentProcess();
            using var curMod = curProc.MainModule;
            hMod = curMod != null ? GetModuleHandle(curMod.ModuleName) : IntPtr.Zero;
        }
        catch { }

        _hookId = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, hMod, 0);

        while (GetMessageW(out MSG msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }

        if (_hookId != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hookId);
            _hookId = IntPtr.Zero;
        }

        lock (_lock)
        {
            _running = false;
            _hookThreadId = 0;
        }
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && (wParam == (IntPtr)WM_KEYDOWN || wParam == (IntPtr)WM_SYSKEYDOWN))
        {
            int vk = Marshal.ReadInt32(lParam);
            if (vk is VK_VOLUME_UP or VK_VOLUME_DOWN or VK_VOLUME_MUTE)
            {
                if (ShouldIntercept?.Invoke() == true)
                {
                    if (vk == VK_VOLUME_MUTE)
                    {
                        OnToggleMute?.Invoke();
                    }
                    else
                    {
                        bool alt = (GetAsyncKeyState(VK_MENU) & 0x8000) != 0;
                        bool shift = (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;
                        int step = (alt && shift) ? 5 : 1;
                        OnVolumeStep?.Invoke(vk == VK_VOLUME_UP ? step : -step);
                    }
                    return (IntPtr)1;
                }
            }
        }
        return CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    public void Dispose() => Uninstall();

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessageW(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);
}
