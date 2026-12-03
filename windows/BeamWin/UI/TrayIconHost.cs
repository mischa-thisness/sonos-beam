using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Interop;
using WinForms = System.Windows.Forms;

namespace BeamWin.UI;

public sealed record TrayDiagSnapshot(
    string WinSta,
    string Desktop,
    string ShellTrayHwnd,
    bool NimAddOk,
    int NimAddWin32Error,
    bool RectOk,
    string TrayRect,
    bool HotkeyRegistered);

/// <summary>
/// Direct Win32 Shell_NotifyIconW host running on the WPF Dispatcher thread via HwndSource.
/// Avoids WinForms.NotifyIcon silent failures, supports TaskbarCreated recovery, exposes exact
/// Shell_NotifyIconGetRect anchor geometry, registers Ctrl+Alt+B global flyout toggle,
/// and owns native HICON lifecycles safely.
/// </summary>
public sealed class TrayIconHost : IDisposable
{
    private const uint WM_APP = 0x8000;
    private const uint WM_TRAYICON = WM_APP + 42;
    private const uint WM_HOTKEY = 0x0312;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_CONTEXTMENU = 0x007B;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;

    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint NIF_INFO = 0x00000010;
    private const uint NIIF_INFO = 0x00000001;

    private const uint ICON_UID = 1;
    private const int HOTKEY_ID = 0xB3A1;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_NOREPEAT = 0x4000;
    private const uint VK_B = 0x42;

    private readonly HwndSource _hwndSource;
    private readonly uint _taskbarCreatedMsg;
    private WinForms.ContextMenuStrip? _contextMenu;
    private IntPtr _currentHicon;
    private string _tooltip = "BeamWin — Sonos Beam";
    private bool _added;
    private bool _hotkeyRegistered;
    private bool _disposed;

    public bool LastAddOk { get; private set; }
    public int LastAddError { get; private set; }

    public event Action<Point>? LeftClicked;
    public event Action<Point?>? HotkeyPressed;

    public TrayIconHost(IntPtr initialHicon, string tooltip, WinForms.ContextMenuStrip contextMenu)
    {
        _currentHicon = initialHicon;
        _tooltip = TruncateTip(tooltip);
        _contextMenu = contextMenu;
        _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");

        var parameters = new HwndSourceParameters("BeamWinTrayHost")
        {
            Width = 0,
            Height = 0,
            PositionX = 0,
            PositionY = 0,
            WindowStyle = unchecked((int)0x80000000) // WS_POPUP (hidden top-level so TaskbarCreated broadcasts arrive)
        };
        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);

        RegisterIcon();
        _hotkeyRegistered = RegisterHotKey(_hwndSource.Handle, HOTKEY_ID, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, VK_B);
    }

    public void UpdateIconAndTooltip(IntPtr newHicon, string tooltip)
    {
        if (_disposed)
        {
            if (newHicon != IntPtr.Zero) DestroyIcon(newHicon);
            return;
        }

        string safeTip = TruncateTip(tooltip);
        var oldHicon = _currentHicon;
        _currentHicon = newHicon;
        _tooltip = safeTip;

        if (!_added)
        {
            RegisterIcon();
        }
        else
        {
            var data = BuildData(NIF_ICON | NIF_TIP);
            if (!Shell_NotifyIconW(NIM_MODIFY, ref data))
            {
                RegisterIcon();
            }
        }

        if (oldHicon != IntPtr.Zero && oldHicon != _currentHicon)
        {
            DestroyIcon(oldHicon);
        }
    }

    public void UpdateTooltipOnly(string tooltip)
    {
        if (_disposed) return;
        string safeTip = TruncateTip(tooltip);
        if (string.Equals(_tooltip, safeTip, StringComparison.Ordinal)) return;
        _tooltip = safeTip;

        if (!_added)
        {
            RegisterIcon();
        }
        else
        {
            var data = BuildData(NIF_TIP);
            if (!Shell_NotifyIconW(NIM_MODIFY, ref data))
            {
                RegisterIcon();
            }
        }
    }

    /// <summary>Shows a Windows notification (tray balloon / toast) from the tray icon.</summary>
    public void ShowNotification(string title, string text)
    {
        if (_disposed || !_added) return;
        var data = BuildData(NIF_INFO);
        data.szInfoTitle = title.Length > 63 ? title[..63] : title;
        data.szInfo = text.Length > 255 ? text[..255] : text;
        data.dwInfoFlags = NIIF_INFO;
        Shell_NotifyIconW(NIM_MODIFY, ref data);
    }

    public Point? TryGetAnchorPoint()
    {
        if (!_added || _disposed) return null;
        var id = new NOTIFYICONIDENTIFIER
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONIDENTIFIER>(),
            hWnd = _hwndSource.Handle,
            uID = ICON_UID,
            guidItem = Guid.Empty
        };
        if (Shell_NotifyIconGetRect(ref id, out RECT r) == 0 && (r.Right > r.Left || r.Bottom > r.Top))
        {
            return new Point((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2);
        }
        return null;
    }

    public TrayDiagSnapshot GetDiagnostics()
    {
        var ws = GetProcessWindowStation();
        var dt = GetThreadDesktop(GetCurrentThreadId());
        var sbWs = new StringBuilder(256);
        var sbDt = new StringBuilder(256);
        GetUserObjectInformationW(ws, 2, sbWs, 512, out _);
        GetUserObjectInformationW(dt, 2, sbDt, 512, out _);

        IntPtr tray = FindWindowW("Shell_TrayWnd", null);

        bool rectOk = false;
        string rectStr = "none";
        if (_added)
        {
            var id = new NOTIFYICONIDENTIFIER
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONIDENTIFIER>(),
                hWnd = _hwndSource.Handle,
                uID = ICON_UID,
                guidItem = Guid.Empty
            };
            if (Shell_NotifyIconGetRect(ref id, out RECT r) == 0)
            {
                rectOk = true;
                rectStr = $"({r.Left},{r.Top},{r.Right},{r.Bottom})";
            }
        }

        return new TrayDiagSnapshot(
            WinSta: sbWs.ToString(),
            Desktop: sbDt.ToString(),
            ShellTrayHwnd: $"0x{tray.ToInt64():X}",
            NimAddOk: LastAddOk,
            NimAddWin32Error: LastAddError,
            RectOk: rectOk,
            TrayRect: rectStr,
            HotkeyRegistered: _hotkeyRegistered);
    }

    private void RegisterIcon()
    {
        var data = BuildData(NIF_MESSAGE | NIF_ICON | NIF_TIP);
        bool ok = Shell_NotifyIconW(NIM_ADD, ref data);
        LastAddOk = ok;
        LastAddError = ok ? 0 : Marshal.GetLastWin32Error();
        _added = ok;
    }

    private NOTIFYICONDATAW BuildData(uint flags) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _hwndSource.Handle,
        uID = ICON_UID,
        uFlags = flags,
        uCallbackMessage = WM_TRAYICON,
        hIcon = _currentHicon,
        szTip = _tooltip,
        szInfo = string.Empty,
        szInfoTitle = string.Empty,
        guidItem = Guid.Empty,
        hBalloonIcon = IntPtr.Zero
    };

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_taskbarCreatedMsg != 0 && (uint)msg == _taskbarCreatedMsg)
        {
            _added = false;
            RegisterIcon();
            handled = true;
            return IntPtr.Zero;
        }

        if ((uint)msg == WM_HOTKEY && wParam.ToInt32() == HOTKEY_ID)
        {
            HotkeyPressed?.Invoke(TryGetAnchorPoint());
            handled = true;
            return IntPtr.Zero;
        }

        if ((uint)msg == WM_TRAYICON)
        {
            uint mouseMsg = (uint)(lParam.ToInt64() & 0xFFFF);
            if (mouseMsg == WM_LBUTTONUP)
            {
                var anchor = TryGetAnchorPoint() ?? WinForms.Cursor.Position;
                LeftClicked?.Invoke(anchor);
                handled = true;
            }
            else if (mouseMsg == WM_RBUTTONUP || mouseMsg == WM_CONTEXTMENU)
            {
                ShowContextMenu();
                handled = true;
            }
        }

        return IntPtr.Zero;
    }

    private void ShowContextMenu()
    {
        if (_contextMenu == null) return;
        SetForegroundWindow(_hwndSource.Handle);
        _contextMenu.Show(WinForms.Cursor.Position);
    }

    private static string TruncateTip(string tip) => tip.Length > 127 ? tip[..127] : tip;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_hotkeyRegistered)
        {
            UnregisterHotKey(_hwndSource.Handle, HOTKEY_ID);
            _hotkeyRegistered = false;
        }

        if (_added)
        {
            var data = BuildData(0);
            Shell_NotifyIconW(NIM_DELETE, ref data);
            _added = false;
        }

        _contextMenu?.Dispose();
        _contextMenu = null;

        _hwndSource.RemoveHook(WndProc);
        _hwndSource.Dispose();

        if (_currentHicon != IntPtr.Zero)
        {
            DestroyIcon(_currentHicon);
            _currentHicon = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NOTIFYICONIDENTIFIER
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public Guid guidItem;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("shell32.dll")]
    private static extern int Shell_NotifyIconGetRect(ref NOTIFYICONIDENTIFIER identifier, out RECT iconLocation);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll")]
    private static extern IntPtr GetProcessWindowStation();

    [DllImport("user32.dll")]
    private static extern IntPtr GetThreadDesktop(uint dwThreadId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformationW(IntPtr hObj, int nIndex, StringBuilder pvInfo, int nLength, out int lpnLengthNeeded);
}
