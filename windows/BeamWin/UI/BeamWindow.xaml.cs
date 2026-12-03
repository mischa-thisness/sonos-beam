using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using BeamWin.Services;
using BeamWin.ViewModels;
using WinForms = System.Windows.Forms;

namespace BeamWin.UI;

public partial class BeamWindow : Window
{
    private readonly BeamViewModel _vm;
    private bool _suppressDismiss;
    private DateTime _lastHiddenAt = DateTime.MinValue;
    private DateTime _lastShownAt = DateTime.MinValue;
    private System.Drawing.Point? _lastAnchorPhysical;

    public BeamWindow(BeamViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = _vm;

        _vm.LayoutNeedsUpdate += () => Dispatcher.BeginInvoke(() => PositionNearTray(_lastAnchorPhysical));
        _vm.BeginFileDialog += () => _suppressDismiss = true;
        _vm.EndFileDialog += () =>
        {
            _suppressDismiss = false;
            Activate();
        };

        SizeChanged += (_, _) => { if (IsVisible) PositionNearTray(_lastAnchorPhysical); };
        Deactivated += (_, _) =>
        {
            if (!_suppressDismiss && IsVisible && (DateTime.UtcNow - _lastShownAt).TotalMilliseconds > 450)
            {
                HideFlyout();
            }
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is System.Windows.Interop.HwndSource source &&
            source.CompositionTarget != null)
        {
            source.CompositionTarget.RenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        }
    }

    public bool WasJustHidden => (DateTime.UtcNow - _lastHiddenAt).TotalMilliseconds < 250;

    public void ToggleFlyout(System.Drawing.Point? anchorPhysical = null)
    {
        if (IsVisible)
        {
            HideFlyout();
        }
        else
        {
            ShowFlyout(anchorPhysical);
        }
    }

    public void ShowFlyout(System.Drawing.Point? anchorPhysical = null)
    {
        _lastAnchorPhysical = anchorPhysical;
        _lastShownAt = DateTime.UtcNow;
        _vm.SetFlyoutVisible(true);
        _ = _vm.RefreshAsync(fullOverride: true);
        Show();
        UpdateLayout();
        InvalidateVisual();
        PositionNearTray(anchorPhysical);
        Activate();
        Focus();
    }

    public void HideFlyout()
    {
        _lastHiddenAt = DateTime.UtcNow;
        _vm.SetFlyoutVisible(false);
        _vm.IsRenaming = false;
        _vm.IsEditingIp = false;
        Hide();
    }

    public void PositionNearTray(System.Drawing.Point? anchorPhysical = null)
    {
        var screen = anchorPhysical.HasValue
            ? WinForms.Screen.FromPoint(anchorPhysical.Value)
            : (WinForms.Screen.PrimaryScreen ?? WinForms.Screen.FromPoint(WinForms.Cursor.Position));
        var pt = anchorPhysical ?? WinForms.Cursor.Position;
        var dpi = VisualTreeHelper.GetDpi(this);
        double sx = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        double sy = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

        double waLeft = screen.WorkingArea.Left / sx;
        double waTop = screen.WorkingArea.Top / sy;
        double waRight = screen.WorkingArea.Right / sx;
        double waBottom = screen.WorkingArea.Bottom / sy;
        double scTop = screen.Bounds.Top / sy;
        double scBottom = screen.Bounds.Bottom / sy;

        double w = ActualWidth > 0 ? ActualWidth : Width;
        double h = ActualHeight > 0 ? ActualHeight : 440;

        bool hasTopBar = (waTop - scTop) > 10;
        bool hasBottomBar = (scBottom - waBottom) > 10;
        double cursorDipX = pt.X / sx;
        double cursorDipY = pt.Y / sy;

        bool anchorTop = anchorPhysical.HasValue
            ? (cursorDipY < (waTop + waBottom) / 2.0)
            : (hasTopBar || !hasBottomBar);

        double left = anchorPhysical.HasValue
            ? cursorDipX - (w / 2.0)
            : waRight - w - 4;

        double top = anchorTop
            ? waTop + 2
            : waBottom - h - 2;

        left = Math.Max(waLeft - 4, Math.Min(left, waRight - w + 4));
        top = Math.Max(waTop - 4, Math.Min(top, waBottom - h + 4));

        Left = Math.Round(left);
        Top = Math.Round(top);
    }

    // Event handlers
    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (_vm.IsRenaming) { _vm.IsRenaming = false; e.Handled = true; return; }
            if (_vm.IsEditingIp) { _vm.IsEditingIp = false; e.Handled = true; return; }
            HideFlyout();
            e.Handled = true;
        }
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.Online) _ = _vm.RefreshAsync();
        else _ = _vm.DiscoverSpeakerAsync(force: true);
    }

    private void RenameStart_Click(object sender, RoutedEventArgs e)
    {
        _vm.RenameDraft = _vm.RoomName;
        _vm.IsRenaming = true;
        Dispatcher.BeginInvoke(() => { RenameBox.Focus(); RenameBox.SelectAll(); });
    }

    private void RenameCommit_Click(object sender, RoutedEventArgs e) => _vm.CommitRename();
    private void RenameBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { _vm.CommitRename(); e.Handled = true; }
    }

    private void IpEditStart_Click(object sender, MouseButtonEventArgs e)
    {
        _vm.IpDraft = _vm.Ip;
        _vm.IsEditingIp = true;
        Dispatcher.BeginInvoke(() => { IpBox.Focus(); IpBox.SelectAll(); });
    }

    private void IpCommit_Click(object sender, RoutedEventArgs e) => _vm.CommitManualIp();
    private void IpBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { _vm.CommitManualIp(); e.Handled = true; }
    }

    private void OutputBeam_Click(object sender, RoutedEventArgs e) => _vm.SwitchOutput("tv");
    private void OutputPc_Click(object sender, RoutedEventArgs e) => _vm.SwitchOutput("speakers");
    private void OutputPhones_Click(object sender, RoutedEventArgs e) => _vm.SwitchOutput("headphones");
    private void OutputPicker_Click(object sender, RoutedEventArgs e)
    {
        var audio = WindowsAudioHelper.Inspect(_vm.KeepAliveRunning);
        var devices = audio.RenderDevices.Where(d => !d.IsVirtual).ToList();
        if (devices.Count == 0) return;

        var menu = new System.Windows.Controls.ContextMenu
        {
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1E, 0x22, 0x2C)),
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF3, 0xF5, 0xF8)),
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1)
        };
        foreach (var dev in devices)
        {
            var captured = dev;
            var item = new System.Windows.Controls.MenuItem
            {
                Header = captured.IsDefault ? $"✓  {captured.Name}" : $"    {captured.Name}",
                FontWeight = captured.IsDefault ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF3, 0xF5, 0xF8))
            };
            item.Click += (_, _) => _vm.SwitchOutputById(captured.Id);
            menu.Items.Add(item);
        }
        menu.Items.Add(new System.Windows.Controls.Separator());
        menu.Items.Add(BuildDeviceRolesMenu(devices));
        _suppressDismiss = true;
        menu.Closed += (_, _) =>
        {
            _suppressDismiss = false;
            if (IsVisible) Activate();
        };
        if (sender is FrameworkElement target)
        {
            menu.PlacementTarget = target;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        }
        menu.IsOpen = true;
    }

    /// <summary>
    /// "Device roles" submenu: pin an output as the Beam (S/PDIF), Speakers or Headphones by its
    /// endpoint ID (device_role_* in config.json), or go back to detection by name.
    /// </summary>
    private System.Windows.Controls.MenuItem BuildDeviceRolesMenu(List<AudioRenderDeviceInfo> devices)
    {
        var fg = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF3, 0xF5, 0xF8));
        var roles = DeviceRoles.Policy;
        var root = new System.Windows.Controls.MenuItem { Header = "    Device roles", Foreground = fg };

        System.Windows.Controls.MenuItem RoleMenu(string header, string role, Func<AudioRenderDeviceInfo, bool> detected)
        {
            var sub = new System.Windows.Controls.MenuItem { Header = header, Foreground = fg };
            foreach (var dev in devices)
            {
                var captured = dev;
                bool pinned = roles.PinnedRole(captured.Id) == role;
                // ✓ pinned by ID, • detected by name
                string mark = pinned ? "✓  " : detected(captured) ? "•  " : "    ";
                var item = new System.Windows.Controls.MenuItem
                {
                    Header = mark + captured.Name + (pinned ? "  (pinned)" : ""),
                    FontWeight = pinned ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = fg,
                    ToolTip = captured.Id
                };
                item.Click += (_, _) => _vm.PinDeviceRole(role, captured.Id);
                sub.Items.Add(item);
            }
            return sub;
        }

        root.Items.Add(RoleMenu("Use as Beam (S/PDIF)", DeviceRolePolicy.Spdif, d => d.IsSpdif));
        root.Items.Add(RoleMenu("Use as Speakers", DeviceRolePolicy.Speakers, d => d.IsSpeakers));
        root.Items.Add(RoleMenu("Use as Headphones (toggle)", DeviceRolePolicy.Headphones, d => d.IsHeadphones));
        root.Items.Add(new System.Windows.Controls.Separator());
        var reset = new System.Windows.Controls.MenuItem
        {
            Header = "Detect all roles by name",
            Foreground = fg,
            IsEnabled = roles.HasPins
        };
        reset.Click += (_, _) => _vm.ClearDeviceRoles();
        root.Items.Add(reset);
        return root;
    }

    private void OpticalTv_Click(object sender, RoutedEventArgs e) => _vm.ReturnToOpticalTv();
    private void KeepAlive_Click(object sender, RoutedEventArgs e) => _vm.ToggleKeepAlive();

    private void Mute_Click(object sender, RoutedEventArgs e) => _vm.ToggleActiveMute();
    private void BeamQuickMute_Click(object sender, RoutedEventArgs e) => _vm.ToggleMute();
    private void Ramp_Click(object sender, RoutedEventArgs e) => _vm.RampVolume();

    private void TabDsp_Click(object sender, RoutedEventArgs e) => _vm.SelectedTab = BeamTab.Dsp;
    private void TabLink_Click(object sender, RoutedEventArgs e) => _vm.SelectedTab = BeamTab.Link;
    private void TabPush_Click(object sender, RoutedEventArgs e) => _vm.SelectedTab = BeamTab.Push;
    private void TabHardware_Click(object sender, RoutedEventArgs e) => _vm.SelectedTab = BeamTab.Hardware;

    // BeamLink handlers
    private void LinkSwapRoles_Click(object sender, RoutedEventArgs e) => _vm.SwapLinkRoles();
    private void LinkPullToPhones_Click(object sender, RoutedEventArgs e) => _vm.PullPeerToHeadphones();
    private void LinkMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.CommandParameter is string mode)
            _vm.SetLinkMode(mode);
    }
    private void LinkHostOutput_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.CommandParameter is string mode)
            _vm.SetHostOutputMode(mode);
    }
    private void LinkAutoPullHp_Click(object sender, RoutedEventArgs e) => _vm.ToggleAutoPullHeadphones();
    private void PixelAutoHp_Click(object sender, RoutedEventArgs e) => _vm.ToggleAutoPixelOnHeadphones();
    private void LinkRemoteMute_Click(object sender, RoutedEventArgs e) => _vm.ToggleLinkRemoteMute();
    private void LinkBuffer_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && int.TryParse(btn.CommandParameter?.ToString(), out var ms))
            _vm.SetLinkBufferMs(ms);
    }

    // Android / Pixel native audio mixer handlers
    private void PixelToggle_Click(object sender, RoutedEventArgs e) => _vm.TogglePixelAudio();
    private void PixelMute_Click(object sender, RoutedEventArgs e) => _vm.TogglePixelMute();
    private void PixelDup_Click(object sender, RoutedEventArgs e) => _vm.TogglePixelDup();
    private void PixelBuffer_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && int.TryParse(btn.CommandParameter?.ToString(), out var ms))
            _vm.SetPixelBufferMs(ms);
    }

    private void Preset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: EqPreset preset })
            _vm.ApplyPreset(preset);
    }

    private void DialogSync_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && int.TryParse(btn.CommandParameter?.ToString(), out var step))
            _vm.SetDialogSync(step);
    }

    private void Loudness_Click(object sender, RoutedEventArgs e) => _vm.ToggleLoudness();
    private void Night_Click(object sender, RoutedEventArgs e) => _vm.ToggleNightMode();
    private void Speech_Click(object sender, RoutedEventArgs e) => _vm.ToggleSpeech();

    private void ChooseFile_Click(object sender, RoutedEventArgs e) => _vm.ChooseAndPushFile();
    private void PushPlayPause_Click(object sender, RoutedEventArgs e) => _vm.TogglePushPlayPause();
    private void Chime_Click(object sender, RoutedEventArgs e) => _vm.PushChime();
    private void Speak_Click(object sender, RoutedEventArgs e) => _vm.PushTts(_vm.TtsText);
    private void TtsBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { _vm.PushTts(_vm.TtsText); e.Handled = true; }
    }

    private void DropCard_DragEnter(object sender, System.Windows.DragEventArgs e)
    {
        if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
        {
            e.Effects = System.Windows.DragDropEffects.Copy;
            _vm.IsDropTargeted = true;
        }
        else
        {
            e.Effects = System.Windows.DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void DropCard_DragLeave(object sender, System.Windows.DragEventArgs e) => _vm.IsDropTargeted = false;

    private void DropCard_Drop(object sender, System.Windows.DragEventArgs e)
    {
        _vm.IsDropTargeted = false;
        if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop) &&
            e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] files &&
            files.Length > 0)
        {
            _vm.PushLocalFile(files[0]);
        }
    }

    private void SleepTimer_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn)
            _vm.SetSleepTimer(btn.CommandParameter?.ToString() ?? "");
    }

    private void CopyMcpConfig_Click(object sender, RoutedEventArgs e) => _vm.CopyMcpConfig();

    private void Quit_Click(object sender, RoutedEventArgs e) => System.Windows.Application.Current.Shutdown();
}
