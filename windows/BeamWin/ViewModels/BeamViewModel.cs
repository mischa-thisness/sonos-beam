using System.ComponentModel;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using BeamWin.Services;
using Microsoft.Win32;
using MediaBrush = System.Windows.Media.Brush;
using MediaColor = System.Windows.Media.Color;

namespace BeamWin.ViewModels;

public enum BeamTab
{
    Dsp,
    Link,
    Push,
    Hardware
}

public sealed class BeamViewModel : INotifyPropertyChanged, IDisposable
{
    private static readonly SolidColorBrush BrushGreen = Freeze(0x4C, 0xDF, 0x7A);
    private static readonly SolidColorBrush BrushGreenSoft = Freeze(0x33, 0x4C, 0xDF, 0x7A);
    private static readonly SolidColorBrush BrushCyan = Freeze(0x38, 0xD9, 0xF5);
    private static readonly SolidColorBrush BrushCyanSoft = Freeze(0x33, 0x38, 0xD9, 0xF5);
    private static readonly SolidColorBrush BrushAccentLight = Freeze(0x60, 0xCD, 0xFF);
    private static readonly SolidColorBrush BrushAccentSoft = Freeze(0x30, 0x60, 0xCD, 0xFF);
    private static readonly SolidColorBrush BrushOrange = Freeze(0xFF, 0xB3, 0x47);
    private static readonly SolidColorBrush BrushRed = Freeze(0xFF, 0x6B, 0x6B);
    private static readonly SolidColorBrush BrushRedSoft = Freeze(0x33, 0xFF, 0x6B, 0x6B);
    private static readonly SolidColorBrush BrushGray = Freeze(0xA6, 0xB0, 0xBE);
    private static readonly SolidColorBrush BrushGraySoft = Freeze(0x22, 0xFF, 0xFF, 0xFF);
    private static readonly SolidColorBrush BrushWhite = Freeze(0xFF, 0xFF, 0xFF);

    private static SolidColorBrush Freeze(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(MediaColor.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    private static SolidColorBrush Freeze(byte a, byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(MediaColor.FromArgb(a, r, g, b));
        br.Freeze();
        return br;
    }

    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _pollTimer;
    private readonly DispatcherTimer _meterTimer;
    private DispatcherTimer? _pushReturnWatcher;
    private CancellationTokenSource? _volDebounce;
    private CancellationTokenSource? _localVolDebounce;
    private CancellationTokenSource? _bassDebounce;
    private CancellationTokenSource? _trebleDebounce;
    private CancellationTokenSource? _heightDebounce;
    private DateTime _lastAutoDiscover = DateTime.MinValue;
    /// <summary>
    /// Discovery attempts since the speaker was last online, the network last changed, or the user
    /// last asked for a Rescan. Drives <see cref="AutoDiscoverDelay"/>. UI thread only.
    /// </summary>
    private int _autoDiscoverAttempts;
    private DateTime _lastUserAdjustUtc = DateTime.MinValue;
    private bool _isDiscovering;
    private int _isRefreshing;
    private int _pendingFullRefresh;
    private bool _mutedBySleep;

    public SonosUpnpClient Client { get; }
    public LocalLosslessStreamServer StreamServer { get; } = new(18420);
    public OpticalKeepAlive KeepAlive { get; } = new();
    public BeamLinkEngine LinkEngine { get; } = new();
    public BeamPixelAudioEngine PixelAudioEngine { get; }
    private volatile bool _isFlyoutVisible;
    private string _lastLinkSnapshotKey = "";
    private string _lastPixelSnapshotKey = "";
    public bool IsFlyoutVisible => _isFlyoutVisible;

    public void SetFlyoutVisible(bool visible)
    {
        if (_isFlyoutVisible == visible) return;
        _isFlyoutVisible = visible;
        LinkEngine.SetUiActive(visible);
        _pollTimer.Interval = visible ? TimeSpan.FromSeconds(3.5) : TimeSpan.FromSeconds(20);
        SyncMeterTimer();
        if (visible)
        {
            ApplyLinkSnapshot(LinkEngine.GetSnapshot(), force: true);
            ApplyPixelSnapshot(PixelAudioEngine.GetSnapshot(), force: true);
        }
    }

    private void SyncMeterTimer()
    {
        bool needMeter = _isFlyoutVisible && _selectedTab == BeamTab.Link;
        if (needMeter && !_meterTimer.IsEnabled) _meterTimer.Start();
        else if (!needMeter && _meterTimer.IsEnabled) _meterTimer.Stop();
    }

    public IReadOnlyList<EqPreset> Presets { get; } = new[]
    {
        new EqPreset("flat",   "Flat",   "\uE9E9", 0,  0, 0, false, false, false),
        new EqPreset("music",  "Music",  "\uE8D6", 2,  2, 0, true,  false, false),
        new EqPreset("cinema", "Cinema", "\uE8B2", 3,  2, 4, true,  false, true),
        new EqPreset("night",  "Night",  "\uE708", -2, 0, 0, false, true,  true),
        new EqPreset("voice",  "Voice",  "\uE720", -2, 3, 0, false, false, true),
    };

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action? TrayNeedsUpdate;
    public event Action? LayoutNeedsUpdate;
    public event Action? BeginFileDialog;
    public event Action? EndFileDialog;

    private BeamTab _selectedTab = BeamTab.Dsp;
    public BeamTab SelectedTab
    {
        get => _selectedTab;
        set
        {
            if (SetField(ref _selectedTab, value))
            {
                OnPropertyChanged(nameof(IsDspTab));
                OnPropertyChanged(nameof(IsLinkTab));
                OnPropertyChanged(nameof(IsPushTab));
                OnPropertyChanged(nameof(IsHardwareTab));
                SyncMeterTimer();
                if (value == BeamTab.Link)
                {
                    ApplyLinkSnapshot(LinkEngine.GetSnapshot(), force: true);
                    ApplyPixelSnapshot(PixelAudioEngine.GetSnapshot(), force: true);
                }
                LayoutNeedsUpdate?.Invoke();
            }
        }
    }
    public bool IsDspTab => SelectedTab == BeamTab.Dsp;
    public bool IsLinkTab => SelectedTab == BeamTab.Link;
    public bool IsPushTab => SelectedTab == BeamTab.Push;
    public bool IsHardwareTab => SelectedTab == BeamTab.Hardware;

    // BeamLink state
    private BeamLinkSnapshot _link = new();
    public BeamLinkSnapshot Link => _link;

    public string LinkPeerHeader => $"Peer: {_link.PeerName}";
    public string LinkRouteText => _link.PeerOnline
        ? $"{_link.RttMs:0.0} ms · {_link.ActiveRouteLabel}"
        : _link.ActiveRouteLabel;
    public MediaBrush LinkPeerDotBrush => _link.PeerOnline ? BrushGreen : BrushOrange;
    public bool ShowLinkTabDot => _link.Mode != "off" || _pixelAudio.IsStreaming || _pixelAudio.IsConnecting;
    public MediaBrush LinkTabDotBrush => (_link.PeerOnline || _pixelAudio.IsStreaming)
        ? BrushGreen
        : (_pixelAudio.IsConnecting ? BrushCyan : (_link.ActiveRole == "host" ? BrushOrange : BrushGray));

    public string LinkRoleBadgeText => _link.ActiveRole switch
    {
        "host" => $"PRIMARY · → {_link.ActiveOutDeviceShortName}",
        "client" => $"SECONDARY · → {_link.PeerName}",
        _ => _pixelAudio.IsStreaming ? $"LOCAL MIX · → {_link.ActiveOutDeviceShortName}" : "STANDBY"
    };
    public MediaBrush LinkRoleBadgeBg => _link.ActiveRole switch
    {
        "host" => _link.IsOutputtingToSpdif ? BrushGreenSoft : BrushAccentSoft,
        "client" => BrushCyanSoft,
        _ => _pixelAudio.IsStreaming ? BrushAccentSoft : BrushGraySoft
    };
    public MediaBrush LinkRoleBadgeFg => _link.ActiveRole switch
    {
        "host" => _link.IsOutputtingToSpdif ? BrushGreen : BrushAccentLight,
        "client" => BrushCyan,
        _ => _pixelAudio.IsStreaming ? BrushAccentLight : BrushGray
    };

    public bool IsHostOutputFollow => _link.HostOutputMode != "spdif";
    public bool IsHostOutputSpdif => _link.HostOutputMode == "spdif";
    public MediaBrush HostOutputFollowFg => IsHostOutputFollow ? BrushWhite : BrushGray;
    public MediaBrush HostOutputSpdifFg => IsHostOutputSpdif ? BrushWhite : BrushGray;

    private bool _autoPullHeadphones;
    public bool AutoPullHeadphones
    {
        get => _autoPullHeadphones;
        set
        {
            if (SetField(ref _autoPullHeadphones, value))
            {
                OnPropertyChanged(nameof(AutoPullHpBg));
                OnPropertyChanged(nameof(AutoPullHpFg));
                BeamConfig.Update(c => c.LinkAutoPullHeadphones = value);
                if (value)
                {
                    _suppressAutoPullUntilHeadphoneChange = false;
                    _autoPullConsumedForCurrentPlug = false;
                    EvaluateHeadphoneAutomation(isTransition: false);
                }
                else
                {
                    _autoPulledHeadphones = false;
                }
                BroadcastSseStatus(force: true);
            }
        }
    }
    public MediaBrush AutoPullHpBg => _autoPullHeadphones ? BrushAccentSoft : BrushGraySoft;
    public MediaBrush AutoPullHpFg => _autoPullHeadphones ? BrushAccentLight : BrushGray;

    private bool _autoPixelOnHeadphones;
    public bool AutoPixelOnHeadphones
    {
        get => _autoPixelOnHeadphones;
        set
        {
            if (SetField(ref _autoPixelOnHeadphones, value))
            {
                OnPropertyChanged(nameof(AutoPixelHpBg));
                OnPropertyChanged(nameof(AutoPixelHpFg));
                BeamConfig.Update(c => c.PixelAutoOnHeadphones = value);
                if (value)
                {
                    _suppressAutoPixelUntilHeadphoneChange = false;
                    _autoPixelAttemptedThisSession = false;
                    EvaluateHeadphoneAutomation(isTransition: false);
                }
                else
                {
                    _autoStartedPixelForHeadphones = false;
                }
                BroadcastSseStatus(force: true);
            }
        }
    }
    public MediaBrush AutoPixelHpBg => _autoPixelOnHeadphones ? BrushCyanSoft : BrushGraySoft;
    public MediaBrush AutoPixelHpFg => _autoPixelOnHeadphones ? BrushCyan : BrushGray;

    private bool _wasHeadphonesSelected;
    private bool _autoPulledHeadphones;
    private string _modeBeforeAutoPull = "auto";
    private string _hostOutputBeforeAutoPull = "follow";
    private bool _autoPullConsumedForCurrentPlug;
    private bool _suppressAutoPullUntilHeadphoneChange;
    private bool _autoStartedPixelForHeadphones;
    private bool _autoPixelAttemptedThisSession;
    private bool _suppressAutoPixelUntilHeadphoneChange;

    public bool ShowPullPeerToHeadphones =>
        _link.ActiveRole == "client" && _link.PeerOnline && IsHeadphonesSelectedOnPc;

    public string PullPeerButtonText => $"Pull {_link.PeerName} + Phone into Headphones";
    public string PullPeerTooltip => $"Make this PC Primary so {_link.PeerName} + Android audio play into your Headphones";

    public bool IsLinkModeAuto => _link.Mode == "auto";
    public bool IsLinkModeHost => _link.Mode == "host";
    public bool IsLinkModeClient => _link.Mode == "client";
    public bool IsLinkModeOff => _link.Mode == "off";
    public MediaBrush LinkModeAutoFg => IsLinkModeAuto ? BrushWhite : BrushGray;
    public MediaBrush LinkModeHostFg => IsLinkModeHost ? BrushWhite : BrushGray;
    public MediaBrush LinkModeClientFg => IsLinkModeClient ? BrushWhite : BrushGray;
    public MediaBrush LinkModeOffFg => IsLinkModeOff ? BrushWhite : BrushGray;

    public string LinkMeterLabel => _link.ActiveRole == "client" ? "TX" : "RX";
    public double LinkMeterValue => Math.Clamp((_link.ActiveRole == "client" ? _link.TxRms : _link.RxRms) * 4.2, 0.0, 1.0);
    public MediaBrush LinkMeterBrush => _link.ActiveRole == "client" ? BrushCyan : BrushGreen;
    public string LinkStatusDetail => _link.StatusDetail;
    public string LinkModeHintText
    {
        get
        {
            if (_link.ActiveRole == "host")
            {
                return IsHostOutputFollow
                    ? $"Mixing {_link.PeerName} + Pixel into selected output ({_link.ActiveOutDeviceShortName})"
                    : "Pinned to USB SPDIF (Sonos Beam) regardless of Windows output";
            }
            if (_link.ActiveRole == "client")
            {
                return _link.VirtualCableReady
                    ? $"Streaming via VB-Cable → {_link.PeerName}"
                    : $"Streaming PC audio → {_link.PeerName} · Install VB-Cable for silent send";
            }
            return "Auto follows USB SPDIF · Follow Output routes Peer + Pixel to Headphones";
        }
    }

    public double LinkRemoteGain
    {
        get => _link.RemoteGain;
        set
        {
            var clamped = Math.Clamp(Math.Round(value, 2), 0.0, 1.5);
            if (Math.Abs(clamped - _link.RemoteGain) >= 0.005)
            {
                LinkEngine.SetRemoteGain(clamped);
                ApplyLinkSnapshot(LinkEngine.GetSnapshot());
            }
        }
    }
    public string LinkRemoteGainText => $"{(int)Math.Round(_link.RemoteGain * 100)}%";
    public bool LinkRemoteMuted => _link.RemoteMuted;
    public string LinkRemoteMuteGlyph => _link.RemoteMuted ? "\uE74F" : "\uE995";
    public int LinkTargetBufferMs => _link.TargetBufferMs;
    public string LinkTelemetryText => $"Fill {_link.CurrentBufferMs:0.0}ms · {_link.Underruns} drop";

    // Native Android / Pixel raw-PCM mixer state (1:1 parity with Beam.app)
    private PixelAudioSnapshot _pixelAudio = new();
    public PixelAudioSnapshot PixelAudio => _pixelAudio;

    public MediaBrush PixelDotBrush => _pixelAudio.State switch
    {
        PixelAudioState.Streaming => BrushGreen,
        PixelAudioState.Connecting => BrushCyan,
        PixelAudioState.Error => BrushOrange,
        _ => BrushGray
    };
    public string PixelRouteText => _pixelAudio.IsStreaming
        ? $"{_pixelAudio.TransportLabel} {_pixelAudio.OutputRouteLabel}"
        : _pixelAudio.OutputRouteLabel;
    public string PixelStreamButtonText => _pixelAudio.IsStreaming
        ? "Stop"
        : (_pixelAudio.IsConnecting ? "…" : "Stream");
    public string PixelStreamButtonGlyph => _pixelAudio.IsStreaming
        ? "\uE71A"
        : (_pixelAudio.IsConnecting ? "\uE895" : "\uE768");
    public MediaBrush PixelStreamButtonBg => _pixelAudio.IsStreaming
        ? BrushRedSoft
        : (_pixelAudio.IsConnecting ? BrushCyanSoft : BrushGreenSoft);
    public MediaBrush PixelStreamButtonFg => _pixelAudio.IsStreaming
        ? BrushRed
        : (_pixelAudio.IsConnecting ? BrushCyan : BrushGreen);
    public double PixelMeterValue => Math.Clamp(_pixelAudio.RxRms * 4.2, 0.0, 1.0);
    public string PixelStatusDetail => _pixelAudio.StatusDetail;
    public MediaBrush PixelStatusFg => _pixelAudio.State == PixelAudioState.Error ? BrushOrange : BrushGray;

    public double PixelGain
    {
        get => _pixelAudio.Gain;
        set
        {
            var clamped = Math.Clamp(Math.Round(value, 2), 0.0, 1.5);
            if (Math.Abs(clamped - _pixelAudio.Gain) >= 0.005)
            {
                PixelAudioEngine.SetGain(clamped);
                ApplyPixelSnapshot(PixelAudioEngine.GetSnapshot(), force: true);
            }
        }
    }
    public string PixelGainText => $"{(int)Math.Round(_pixelAudio.Gain * 100)}%";
    public bool PixelMuted => _pixelAudio.Muted;
    public string PixelMuteGlyph => _pixelAudio.Muted ? "\uE74F" : "\uE8EA";
    public int PixelTargetBufferMs => _pixelAudio.TargetBufferMs;
    public bool PixelDup => _pixelAudio.DuplicateOnPixel;
    public string PixelDupGlyph => _pixelAudio.DuplicateOnPixel ? "\uE995" : "\uE74F";
    public MediaBrush PixelDupBg => _pixelAudio.DuplicateOnPixel ? BrushAccentSoft : BrushGraySoft;
    public MediaBrush PixelDupFg => _pixelAudio.DuplicateOnPixel ? BrushAccentLight : BrushGray;
    public string PixelTelemetryText => _pixelAudio.IsStreaming
        ? $"{_pixelAudio.CurrentBufferMs:0}ms · {_pixelAudio.Underruns} drop"
        : "48kHz Raw";

    private bool _online;
    public bool Online { get => _online; private set { if (SetField(ref _online, value)) RaiseComputed(); } }

    private string _roomName = "Beam";
    public string RoomName { get => _roomName; set => SetField(ref _roomName, value); }

    private string _ip = "";
    public string Ip { get => _ip; set { if (SetField(ref _ip, value)) RaiseComputed(); } }

    private string _firmware = "";
    public string Firmware { get => _firmware; private set { if (SetField(ref _firmware, value)) OnPropertyChanged(nameof(FooterTelemetry)); } }

    private string _transportState = "STOPPED";
    public string TransportState { get => _transportState; private set { if (SetField(ref _transportState, value)) RaiseComputed(); } }

    private string _audioInLabel = "Offline";
    public string AudioInLabel { get => _audioInLabel; private set { if (SetField(ref _audioInLabel, value)) RaiseComputed(); } }

    private bool _isTvSource = true;
    public bool IsTvSource { get => _isTvSource; private set { if (SetField(ref _isTvSource, value)) RaiseComputed(); } }

    private string _currentUri = "";
    public string CurrentUri { get => _currentUri; private set { if (SetField(ref _currentUri, value)) RaiseComputed(); } }

    private double _volume = 14;
    public double Volume
    {
        get => _volume;
        set
        {
            var clamped = Math.Clamp(Math.Round(value), 0, 100);
            if (SetField(ref _volume, clamped))
            {
                OnPropertyChanged(nameof(VolumeText));
                OnPropertyChanged(nameof(VolumeGlyph));
                OnPropertyChanged(nameof(ActiveVolume));
                OnPropertyChanged(nameof(ActiveVolumeText));
                OnPropertyChanged(nameof(ActiveVolumeGlyph));
                OnPropertyChanged(nameof(BeamQuickLabel));
                if (!_suppressOutbound)
                {
                    _lastUserAdjustUtc = DateTime.UtcNow;
                    DebounceVolume((int)clamped);
                }
            }
        }
    }

    private bool _muted;
    public bool Muted
    {
        get => _muted;
        private set
        {
            if (SetField(ref _muted, value))
            {
                OnPropertyChanged(nameof(VolumeText));
                OnPropertyChanged(nameof(VolumeGlyph));
                OnPropertyChanged(nameof(ActiveMuted));
                OnPropertyChanged(nameof(ActiveVolumeText));
                OnPropertyChanged(nameof(ActiveVolumeGlyph));
                OnPropertyChanged(nameof(BeamQuickLabel));
                TrayNeedsUpdate?.Invoke();
            }
        }
    }

    // Active Windows local output volume (Headphones / PC Speakers) synced via CoreAudio IAudioEndpointVolume
    private double _localVolume = 50;
    public double LocalVolume
    {
        get => _localVolume;
        set
        {
            var clamped = Math.Clamp(Math.Round(value), 0, 100);
            if (SetField(ref _localVolume, clamped))
            {
                OnPropertyChanged(nameof(ActiveVolume));
                OnPropertyChanged(nameof(ActiveVolumeText));
                OnPropertyChanged(nameof(ActiveVolumeGlyph));
                TrayNeedsUpdate?.Invoke();
                if (!_suppressOutbound)
                {
                    _lastUserAdjustUtc = DateTime.UtcNow;
                    DebounceLocalVolume((int)clamped);
                }
            }
        }
    }

    private void DebounceLocalVolume(int target)
    {
        _localVolDebounce?.Cancel();
        var cts = new CancellationTokenSource();
        _localVolDebounce = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(20, cts.Token).ConfigureAwait(false);
                WindowsAudioHelper.SetDefaultOutputVolume(target);
            }
            catch { }
        });
    }

    private bool _localMuted;
    public bool LocalMuted
    {
        get => _localMuted;
        private set
        {
            if (SetField(ref _localMuted, value))
            {
                OnPropertyChanged(nameof(ActiveMuted));
                OnPropertyChanged(nameof(ActiveVolumeText));
                OnPropertyChanged(nameof(ActiveVolumeGlyph));
                TrayNeedsUpdate?.Invoke();
            }
        }
    }

    // When VB-Cable is active and user selects Headphones/PC Speakers, audio plays locally (not sent to Beam).
    // Only treat Client mode as Sonos-volume-active when output is VB-Cable OR loopback-capturing default output (no VB-Cable).
    public bool IsLocalOutputVolumeActive =>
        !PcAudio.IsBeamSelected && !PcAudio.IsVirtualCableSelected && !(_link.ActiveRole == "client" && !_link.VirtualCableReady);

    public bool IsSonosVolumeActive => !IsLocalOutputVolumeActive;

    public double ActiveVolume
    {
        get => IsLocalOutputVolumeActive ? LocalVolume : Volume;
        set
        {
            if (IsLocalOutputVolumeActive) LocalVolume = value;
            else Volume = value;
        }
    }

    public bool ActiveMuted => IsLocalOutputVolumeActive ? LocalMuted : Muted;
    public string ActiveVolumeText => ActiveMuted ? "Mute" : $"{(int)Math.Round(ActiveVolume)}%";
    public string ActiveVolumeGlyph => ActiveMuted
        ? "\uE74F"
        : (IsHeadphonesSelectedOnPc && IsLocalOutputVolumeActive ? "\uE7F6" : (ActiveVolume == 0 ? "\uE992" : "\uE995"));

    public string VolumeHintText => IsLocalOutputVolumeActive
        ? $"{PcAudio.DefaultShortName} · Volume keys control {PcAudio.DefaultShortName} natively"
        : "Volume keys & knob: 1% step (Alt+Shift 5%) · Sonos Beam";

    public string BeamQuickLabel => Online
        ? (Muted ? "Beam Mute" : $"Beam {(int)Math.Round(Volume)}%")
        : "Beam Offline";

    public string ActivePresetId
    {
        get
        {
            int b = (int)Math.Round(Bass);
            int t = (int)Math.Round(Treble);
            int h = (int)Math.Round(HeightLevel);
            foreach (var p in Presets)
            {
                if (p.Bass == b && p.Treble == t && p.Height == h &&
                    p.Loudness == Loudness && p.Night == NightMode && p.Speech == SpeechEnhancement)
                    return p.Id;
            }
            return "";
        }
    }

    private double _bass;
    public double Bass
    {
        get => _bass;
        set
        {
            var c = Math.Clamp(Math.Round(value), -10, 10);
            if (SetField(ref _bass, c))
            {
                OnPropertyChanged(nameof(BassText));
                OnPropertyChanged(nameof(ActivePresetId));
                if (!_suppressOutbound)
                {
                    _lastUserAdjustUtc = DateTime.UtcNow;
                    DebounceEq(ref _bassDebounce, "SetBass", $"<InstanceID>0</InstanceID><DesiredBass>{(int)c}</DesiredBass>");
                }
            }
        }
    }

    private double _treble;
    public double Treble
    {
        get => _treble;
        set
        {
            var c = Math.Clamp(Math.Round(value), -10, 10);
            if (SetField(ref _treble, c))
            {
                OnPropertyChanged(nameof(TrebleText));
                OnPropertyChanged(nameof(ActivePresetId));
                if (!_suppressOutbound)
                {
                    _lastUserAdjustUtc = DateTime.UtcNow;
                    DebounceEq(ref _trebleDebounce, "SetTreble", $"<InstanceID>0</InstanceID><DesiredTreble>{(int)c}</DesiredTreble>");
                }
            }
        }
    }

    private double _heightLevel;
    public double HeightLevel
    {
        get => _heightLevel;
        set
        {
            var c = Math.Clamp(Math.Round(value), -10, 10);
            if (SetField(ref _heightLevel, c))
            {
                OnPropertyChanged(nameof(HeightText));
                OnPropertyChanged(nameof(ActivePresetId));
                if (!_suppressOutbound)
                {
                    _lastUserAdjustUtc = DateTime.UtcNow;
                    DebounceEq(ref _heightDebounce, "SetEQ", $"<InstanceID>0</InstanceID><EQType>HeightChannelLevel</EQType><DesiredValue>{(int)c}</DesiredValue>");
                }
            }
        }
    }

    private int _dialogSync;
    public int DialogSync { get => _dialogSync; private set => SetField(ref _dialogSync, value); }

    private bool _loudness;
    public bool Loudness { get => _loudness; private set { if (SetField(ref _loudness, value)) OnPropertyChanged(nameof(ActivePresetId)); } }

    private bool _nightMode;
    public bool NightMode { get => _nightMode; private set { if (SetField(ref _nightMode, value)) OnPropertyChanged(nameof(ActivePresetId)); } }

    private bool _speechEnhancement;
    public bool SpeechEnhancement { get => _speechEnhancement; private set { if (SetField(ref _speechEnhancement, value)) OnPropertyChanged(nameof(ActivePresetId)); } }

    private bool _ledOn;
    public bool LedOn { get => _ledOn; set { if (SetField(ref _ledOn, value) && !_suppressOutbound) SendLed(value); } }

    private bool _buttonsLocked;
    public bool ButtonsLocked { get => _buttonsLocked; set { if (SetField(ref _buttonsLocked, value) && !_suppressOutbound) SendButtonLock(value); } }

    private bool _irRepeaterOn;
    public bool IrRepeaterOn { get => _irRepeaterOn; set { if (SetField(ref _irRepeaterOn, value) && !_suppressOutbound) SendIrRepeater(value); } }

    private bool _irLedFeedbackOn;
    public bool IrLedFeedbackOn { get => _irLedFeedbackOn; set { if (SetField(ref _irLedFeedbackOn, value) && !_suppressOutbound) SendIrLedFeedback(value); } }

    private bool _tvAutoplay;
    public bool TvAutoplay { get => _tvAutoplay; set { if (SetField(ref _tvAutoplay, value) && !_suppressOutbound) SendTvAutoplay(value); } }

    private string _sleepTimer = "";
    public string SleepTimer
    {
        get => _sleepTimer;
        private set
        {
            if (SetField(ref _sleepTimer, value))
            {
                OnPropertyChanged(nameof(SleepTimerLabel));
                OnPropertyChanged(nameof(SleepTimerLabelBrush));
            }
        }
    }
    public MediaBrush SleepTimerLabelBrush => string.IsNullOrWhiteSpace(SleepTimer) ? BrushGray : BrushOrange;

    private bool _autoMuteOnSleep;
    public bool AutoMuteOnSleep
    {
        get => _autoMuteOnSleep;
        set
        {
            if (SetField(ref _autoMuteOnSleep, value))
                BeamConfig.Update(c => c.AutoMuteOnSleep = value);
        }
    }

    private bool _captureVolumeKeys = true;
    public bool CaptureVolumeKeys
    {
        get => _captureVolumeKeys;
        set
        {
            if (SetField(ref _captureVolumeKeys, value))
                BeamConfig.Update(c => c.CaptureVolumeKeys = value);
        }
    }

    private bool _startWithWindows;
    public bool StartWithWindows
    {
        get => _startWithWindows;
        set
        {
            if (!SetField(ref _startWithWindows, value)) return;
            // HKCU Run registry write only: no child process, safe on the UI thread.
            BeamConfig.SetStartWithWindows(value);
            // An elevated logon task left by an older build would keep starting BeamWin as
            // administrator whatever this switch says, so retry its removal in the background.
            _ = Task.Run(() =>
            {
                var result = BeamConfig.RemoveLegacyElevatedTask();
                _dispatcher.BeginInvoke(() => ApplyLegacyAutostartResult(result, reloadToggle: false));
            });
        }
    }

    private string? _startWithWindowsHint;
    /// <summary>Tooltip for the Start with Windows row; set when a legacy elevated task could not be removed.</summary>
    public string? StartWithWindowsHint
    {
        get => _startWithWindowsHint;
        private set => SetField(ref _startWithWindowsHint, value);
    }

    /// <summary>
    /// Applies the outcome of the legacy BeamWin-Tray task clean-up (UI thread).
    /// <paramref name="reloadToggle"/> re-reads the HKCU Run state after the start-up migration.
    /// </summary>
    public void ApplyLegacyAutostartResult(BeamConfig.LegacyTaskResult result, bool reloadToggle)
    {
        StartWithWindowsHint = result == BeamConfig.LegacyTaskResult.NeedsElevation
            ? "An elevated startup task from an older BeamWin version is still registered. "
              + "Remove it once from an administrator prompt: " + BeamConfig.LegacyTaskRemovalCommand
            : null;
        if (!reloadToggle) return;
        bool enabled = BeamConfig.GetStartWithWindows();
        if (_startWithWindows != enabled)
        {
            _startWithWindows = enabled;
            OnPropertyChanged(nameof(StartWithWindows));
        }
    }

    private string? _configProblem;
    /// <summary>
    /// Set while config.json cannot be parsed or read: settings are then not saved, so the
    /// flyout says so instead of silently dropping changes. Null when the file is fine.
    /// </summary>
    public string? ConfigProblem
    {
        get => _configProblem;
        private set
        {
            if (SetField(ref _configProblem, value)) OnPropertyChanged(nameof(HasConfigProblem));
        }
    }
    public bool HasConfigProblem => !string.IsNullOrEmpty(_configProblem);

    private void OnConfigProblemChanged(string? problem) =>
        _dispatcher.BeginInvoke(() => ConfigProblem = problem);

    private string? _speakerError;
    private DispatcherTimer? _speakerErrorTimer;
    /// <summary>
    /// Short inline note after the speaker refused or missed a command from the window or tray
    /// ("Beam didn't accept Status LED: timeout"); the control is put back and the note clears after 8 s.
    /// </summary>
    public string? SpeakerError
    {
        get => _speakerError;
        private set
        {
            if (SetField(ref _speakerError, value)) OnPropertyChanged(nameof(HasSpeakerError));
        }
    }
    public bool HasSpeakerError => !string.IsNullOrEmpty(_speakerError);

    /// <summary>
    /// Records a failed speaker command (see <see cref="SpeakerErrorLog"/>) and, on the UI thread,
    /// runs <paramref name="rollback"/> and shows the inline note.
    /// </summary>
    private void ReportSpeakerFailure(string what, Exception ex, Action? rollback = null)
    {
        var reason = SpeakerErrorLog.Record(what, ex);
        _dispatcher.BeginInvoke(() =>
        {
            rollback?.Invoke();
            SpeakerError = $"Beam didn't accept {what}: {reason}";
            _speakerErrorTimer?.Stop();
            _speakerErrorTimer = new DispatcherTimer(TimeSpan.FromSeconds(8), DispatcherPriority.Background, (sender, _) =>
            {
                (sender as DispatcherTimer)?.Stop();
                SpeakerError = null;
            }, _dispatcher);
            TrayNeedsUpdate?.Invoke();
        });
    }

    /// <summary>Sets a property without sending it to the speaker again (used to undo an optimistic change).</summary>
    private void Revert(Action set)
    {
        bool prev = _suppressOutbound;
        _suppressOutbound = true;
        try { set(); }
        finally { _suppressOutbound = prev; }
    }

    private string? _listenerProblem;
    /// <summary>
    /// Set while the :18420 listener cannot bind its port (another program holds it): MCP, REST, phone
    /// control and media push are then unavailable, so the flyout and tray say so. Null while listening.
    /// </summary>
    public string? ListenerProblem
    {
        get => _listenerProblem;
        private set
        {
            if (SetField(ref _listenerProblem, value))
            {
                OnPropertyChanged(nameof(HasListenerProblem));
                TrayNeedsUpdate?.Invoke();
            }
        }
    }
    public bool HasListenerProblem => !string.IsNullOrEmpty(_listenerProblem);

    // AI Agent / MCP Server settings (Hardware tab)
    private bool _agentMcpEnabled = true;
    public bool AgentMcpEnabled
    {
        get => _agentMcpEnabled;
        set
        {
            if (SetField(ref _agentMcpEnabled, value))
            {
                OnPropertyChanged(nameof(AgentMcpDotBrush));
                BeamConfig.Update(c => c.AgentMcpEnabled = value);
                BroadcastSseStatus(force: true);
            }
        }
    }
    public MediaBrush AgentMcpDotBrush => _agentMcpEnabled ? BrushGreen : BrushGray;

    private double _agentMaxVolume = 50;
    public double AgentMaxVolume
    {
        get => _agentMaxVolume;
        set
        {
            var clamped = Math.Clamp(Math.Round(value), 10, 100);
            if (SetField(ref _agentMaxVolume, clamped))
            {
                OnPropertyChanged(nameof(AgentMaxVolumeText));
                int v = (int)clamped;
                BeamConfig.Update(c => c.AgentMaxVolume = v);
            }
        }
    }
    public string AgentMaxVolumeText => $"{(int)Math.Round(_agentMaxVolume)}%";

    private string _copyMcpButtonText = "Copy MCP Config";
    public string CopyMcpButtonText { get => _copyMcpButtonText; private set => SetField(ref _copyMcpButtonText, value); }

    public BeamAgentServer AgentServer { get; private set; } = null!;
    private string _lastSseBroadcastKey = "";

    public void CopyMcpConfig()
    {
        try
        {
            System.Windows.Clipboard.SetText(BeamAgentServer.FormatMcpClientConfig("http"));
            CopyMcpButtonText = "Copied!";
            _ = Task.Run(async () =>
            {
                await Task.Delay(1800).ConfigureAwait(false);
                _ = _dispatcher.BeginInvoke(() => CopyMcpButtonText = "Copy MCP Config");
            });
        }
        catch { }
    }

    public void BroadcastSseStatus(bool force = false)
    {
        if (AgentServer == null) return;
        string key = $"{Online}|{Ip}|{RoomName}|{(int)Math.Round(Volume)}|{Muted}|{AudioInLabel}|{IsTvSource}|{PcAudio.DefaultOutputName}|{_link.ActiveRole}|{_link.PeerOnline}|{_pixelAudio.IsStreaming}|{_agentMcpEnabled}|{(int)_agentMaxVolume}";
        if (!force && key == _lastSseBroadcastKey) return;
        _lastSseBroadcastKey = key;
        try { StreamServer.BroadcastSseEvent("status", AgentServer.BuildSseStatusJson()); } catch { }
    }

    // Stream Push state
    private string _pushedTitle = "";
    public string PushedTitle { get => _pushedTitle; set { if (SetField(ref _pushedTitle, value)) OnPropertyChanged(nameof(ShowPushControls)); } }

    private string _pushedFormat = "";
    public string PushedFormat { get => _pushedFormat; set { if (SetField(ref _pushedFormat, value)) OnPropertyChanged(nameof(PushSubtitle)); } }

    private bool _isPushActive;
    public bool IsPushActive
    {
        get => _isPushActive;
        private set
        {
            if (SetField(ref _isPushActive, value))
            {
                OnPropertyChanged(nameof(ShowPushControls));
                TrayNeedsUpdate?.Invoke();
            }
        }
    }

    private bool _autoReturnToOptical = true;
    public bool AutoReturnToOptical
    {
        get => _autoReturnToOptical;
        set
        {
            if (SetField(ref _autoReturnToOptical, value))
                BeamConfig.Update(c => c.AutoReturnOptical = value);
        }
    }

    private string _ttsText = "";
    public string TtsText
    {
        get => _ttsText;
        set
        {
            if (SetField(ref _ttsText, value))
                OnPropertyChanged(nameof(CanSpeak));
        }
    }
    public bool CanSpeak => !string.IsNullOrWhiteSpace(_ttsText);

    private bool _isDropTargeted;
    public bool IsDropTargeted { get => _isDropTargeted; set => SetField(ref _isDropTargeted, value); }

    private string _pushStatusNote = "";
    public string PushStatusNote
    {
        get => _pushStatusNote;
        set
        {
            if (SetField(ref _pushStatusNote, value))
                OnPropertyChanged(nameof(ShowPushStatusNote));
        }
    }
    public bool ShowPushStatusNote => !string.IsNullOrWhiteSpace(_pushStatusNote);

    // Inline edit modes
    private bool _isRenaming;
    public bool IsRenaming { get => _isRenaming; set => SetField(ref _isRenaming, value); }

    private string _renameDraft = "";
    public string RenameDraft { get => _renameDraft; set => SetField(ref _renameDraft, value); }

    private bool _isEditingIp;
    public bool IsEditingIp { get => _isEditingIp; set => SetField(ref _isEditingIp, value); }

    private string _ipDraft = "";
    public string IpDraft { get => _ipDraft; set => SetField(ref _ipDraft, value); }

    // Windows audio state
    private WindowsAudioState _pcAudio = new();
    public WindowsAudioState PcAudio
    {
        get => _pcAudio;
        private set
        {
            if (SetField(ref _pcAudio, value))
            {
                bool allowVolSync = (DateTime.UtcNow - _lastUserAdjustUtc).TotalSeconds > 1.2;
                if (allowVolSync)
                {
                    _suppressOutbound = true;
                    LocalVolume = value.DefaultVolumePercent;
                    LocalMuted = value.DefaultMuted;
                    _suppressOutbound = false;
                }
                OnPropertyChanged(nameof(IsBeamSelectedOnPc));
                OnPropertyChanged(nameof(IsSpeakersSelectedOnPc));
                OnPropertyChanged(nameof(IsHeadphonesSelectedOnPc));
                OnPropertyChanged(nameof(IsVirtualCableSelectedOnPc));
                OnPropertyChanged(nameof(HasHeadphones));
                OnPropertyChanged(nameof(HeadphonesTooltip));
                OnPropertyChanged(nameof(SpeakersTooltip));
                OnPropertyChanged(nameof(BeamTooltip));
                OnPropertyChanged(nameof(IsLocalOutputVolumeActive));
                OnPropertyChanged(nameof(IsSonosVolumeActive));
                OnPropertyChanged(nameof(ActiveVolume));
                OnPropertyChanged(nameof(ActiveMuted));
                OnPropertyChanged(nameof(ActiveVolumeText));
                OnPropertyChanged(nameof(ActiveVolumeGlyph));
                OnPropertyChanged(nameof(VolumeHintText));
                OnPropertyChanged(nameof(ShowPullPeerToHeadphones));
                OnPropertyChanged(nameof(KeepAliveRunning));
                OnPropertyChanged(nameof(FooterTelemetry));
                TrayNeedsUpdate?.Invoke();
            }
        }
    }

    // Highlight the Beam output pill when either USB SPDIF is selected OR BeamLink Client is actively routing via VB-Cable (1:1 parity with macOS)
    public bool IsBeamSelectedOnPc => PcAudio.IsBeamSelected || (_link.ActiveRole == "client" && PcAudio.IsVirtualCableSelected);
    public bool IsSpeakersSelectedOnPc => PcAudio.IsSpeakersSelected;
    public bool IsHeadphonesSelectedOnPc => PcAudio.IsHeadphonesSelected;
    public bool IsVirtualCableSelectedOnPc => PcAudio.IsVirtualCableSelected;
    public bool HasHeadphones => PcAudio.HasHeadphones;
    public string BeamTooltip => PcAudio.SpdifConnected
        ? $"Switch Windows + BeamLink output to {PcAudio.SpdifDeviceName}"
        : (_link.PeerHasSpdif ? $"Route Windows audio to Sonos Beam via {_link.PeerName}" : "Switch Windows output to USB SPDIF / Beam");
    public string SpeakersTooltip => !string.IsNullOrEmpty(PcAudio.SpeakersDeviceName)
        ? $"Switch Windows output to {PcAudio.SpeakersDeviceName}"
        : "Switch Windows output to PC Speakers";
    public string HeadphonesTooltip => !string.IsNullOrEmpty(PcAudio.HeadphonesDeviceName)
        ? $"Switch Windows + {_link.PeerName} + Pixel audio to {PcAudio.HeadphonesDeviceName}"
        : "Switch Windows output to Headphones";
    public bool KeepAliveRunning => KeepAlive.IsRunning;

    public string LocalStreamIp => LocalLosslessStreamServer.GetLocalIpForPeer(Ip);
    public string VolumeText => Muted ? "Mute" : $"{(int)Math.Round(Volume)}%";
    public string VolumeGlyph => Muted ? "\uE74F" : (Volume == 0 ? "\uE992" : "\uE995");
    public string HeaderGlyph => Muted ? "\uE74F" : "\uE7F5";
    public string RefreshGlyph => Online ? "\uE72C" : "\uE701";
    public string RefreshTooltip => Online ? "Refresh state" : "Scan Ethernet & Wi-Fi for Beam";
    public string BassText => $"{(int)Math.Round(Bass):+0;-0;0}";
    public string TrebleText => $"{(int)Math.Round(Treble):+0;-0;0}";
    public string HeightText => $"{(int)Math.Round(HeightLevel):+0;-0;0}";
    public string SleepTimerLabel => string.IsNullOrWhiteSpace(SleepTimer) ? "Sleep Timer" : $"Sleep {SleepTimer}";
    public bool ShowPushControls => IsPushActive || !string.IsNullOrWhiteSpace(PushedTitle);
    public string PushSubtitle => $"{(string.IsNullOrEmpty(PushedFormat) ? "PCM" : PushedFormat)} · {Capitalize(TransportState)}";
    public string PlayPauseGlyph => TransportState == "PLAYING" ? "\uE769" : "\uE768";

    private readonly string _directLinkCidr = "";

    public string ConnectionModeLabel
    {
        get
        {
            if (!Online) return "Offline";
            return NetRoutes.IsDirectLink(Ip, _directLinkCidr) ? NetRoutes.DirectEthernet : "Wi-Fi / LAN";
        }
    }

    public string LiveBadgeText
    {
        get
        {
            if (!Online) return "Offline · Check Ethernet / Wi-Fi";
            if (!IsTvSource && CurrentUri.Contains($":{StreamServer.Port}/", StringComparison.Ordinal))
                return $"Stream Push · {Capitalize(TransportState)}";
            return AudioInLabel;
        }
    }

    public string HeaderSubtitle => string.IsNullOrWhiteSpace(Ip)
        ? "Discovering Sonos Beam…"
        : $"{LiveBadgeText} · {Ip}";

    public MediaBrush LiveBadgeBrush
    {
        get
        {
            if (!Online) return BrushRed;
            if (!IsTvSource && CurrentUri.Contains($":{StreamServer.Port}/", StringComparison.Ordinal))
                return BrushCyan;
            if (AudioInLabel.Contains("PCM", StringComparison.OrdinalIgnoreCase) || AudioInLabel.Contains("Dolby", StringComparison.OrdinalIgnoreCase))
                return BrushGreen;
            return BrushOrange;
        }
    }

    public string FooterTelemetry
    {
        get
        {
            var fwShort = Firmware.Split('-')[0];
            return $"{PcAudio.SpdifSampleRate / 1000}kHz/{PcAudio.SpdifBits}b · FW {fwShort} · {ConnectionModeLabel}";
        }
    }

    private bool _suppressOutbound;

    public BeamViewModel(Dispatcher dispatcher, bool startLinkEngine = true)
    {
        _dispatcher = dispatcher;
        var cfg = BeamConfig.Load();
        _configProblem = BeamConfig.Problem;
        BeamConfig.ProblemChanged += OnConfigProblemChanged;
        _ip = cfg.BeamIp?.Trim() ?? "";
        _roomName = LanText.Sanitize(cfg.BeamRoom, "Beam");
        _autoMuteOnSleep = cfg.AutoMuteOnSleep;
        _autoReturnToOptical = cfg.AutoReturnOptical;
        _captureVolumeKeys = cfg.CaptureVolumeKeys;
        _autoPullHeadphones = cfg.LinkAutoPullHeadphones;
        _autoPixelOnHeadphones = cfg.PixelAutoOnHeadphones;
        _startWithWindows = BeamConfig.GetStartWithWindows();
        _agentMcpEnabled = cfg.AgentMcpEnabled;
        _agentMaxVolume = Math.Clamp(cfg.AgentMaxVolume, 10, 100);
        _directLinkCidr = (cfg.DirectLinkCidr ?? "").Trim();

        Client = new SonosUpnpClient(_ip, cfg.BeamRincon?.Trim() ?? "");
        PixelAudioEngine = new BeamPixelAudioEngine(LinkEngine);
        AgentServer = new BeamAgentServer(this);
        StreamServer.StatusProvider = () => LinkEngine.GetStatusJsonBytes();
        StreamServer.BeamLinkHandler = HandleBeamLinkHttp;
        StreamServer.PixelAudioHandler = HandlePixelAudioHttp;
        StreamServer.KeepAliveHandler = HandleKeepAliveHttp;
        StreamServer.PixelControlAuthorizer = AuthorizePixelRemoteControl;
        StreamServer.AgentControlAuthorizer = BeamAgentServer.AuthorizeAgentRequest;
        StreamServer.AgentHttpHandler = AgentServer.HandleHttpAsync;
        StreamServer.SseInitialStatusProvider = () => AgentServer.BuildSseStatusJson();
        StreamServer.BindErrorChanged += err => _dispatcher.BeginInvoke(() => ListenerProblem = err);
        StreamServer.Start();
        _listenerProblem = StreamServer.BindError;

        LinkEngine.StateChanged += snap => _dispatcher.BeginInvoke(() =>
        {
            ApplyLinkSnapshot(snap);
            if (_isFlyoutVisible) ApplyPixelSnapshot(PixelAudioEngine.GetSnapshot());
            if (_wasHeadphonesSelected && _autoPullHeadphones && !_autoPullConsumedForCurrentPlug && snap.PeerOnline)
            {
                EvaluateHeadphoneAutomation(isTransition: false);
            }
            TrayNeedsUpdate?.Invoke();
            BroadcastSseStatus();
        });
        // The keep-alive ends by itself when its device stops taking buffers (unplug, sleep);
        // the refresh shows that and Reconcile starts it again once the adapter is back.
        KeepAlive.Stopped += () => _ = RefreshAsync();
        LinkEngine.AudioDevicesChanged += () =>
        {
            var fresh = WindowsAudioHelper.Inspect(KeepAlive.IsRunning);
            ReconcileKeepAlive(fresh);
            _dispatcher.BeginInvoke(() =>
            {
                PcAudio = fresh;
                HandleHeadphoneStateChange(fresh.IsHeadphonesSelected);
                ApplyLinkSnapshot(LinkEngine.GetSnapshot(), force: _isFlyoutVisible);
                ApplyPixelSnapshot(PixelAudioEngine.GetSnapshot(), force: _isFlyoutVisible);
                BroadcastSseStatus();
            });
        };
        PixelAudioEngine.StateChanged += snap => _dispatcher.BeginInvoke(() =>
        {
            ApplyPixelSnapshot(snap, force: true);
            TrayNeedsUpdate?.Invoke();
            if (_isFlyoutVisible) LayoutNeedsUpdate?.Invoke();
            BroadcastSseStatus();
        });
        PixelAudioEngine.StreamStarted += () => _dispatcher.BeginInvoke(() =>
        {
            // Only switch Sonos Beam to Optical TV if the mixer is actually routing to USB SPDIF (never hijack Beam when listening on Headphones!)
            if (LinkEngine.IsRoutingToSpdif && Online && !IsTvSource && !(IsPushActive && TransportState == "PLAYING"))
            {
                ReturnToOpticalTv();
            }
        });
        // A run that was killed or crashed while Secondary may have left Windows on VB-Cable.
        if (startLinkEngine)
        {
            try { BeamLinkEngine.RestoreOutputLeftByPreviousRun(); } catch { }
        }
        var initAudio = WindowsAudioHelper.Inspect(KeepAlive.IsRunning);
        _pcAudio = initAudio;
        _wasHeadphonesSelected = initAudio.IsHeadphonesSelected;
        _localVolume = initAudio.DefaultVolumePercent;
        _localMuted = initAudio.DefaultMuted;
        LinkEngine.NotifyLocalHardware(initAudio.SpdifConnected, initAudio.HasVirtualCable, initAudio.DefaultOutputName);
        if (startLinkEngine)
        {
            try { LinkEngine.Start(); } catch { }
        }
        _link = LinkEngine.GetSnapshot();
        _pixelAudio = PixelAudioEngine.GetSnapshot();
        if (initAudio.IsHeadphonesSelected && (_autoPullHeadphones || _autoPixelOnHeadphones))
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(1200).ConfigureAwait(false);
                _ = _dispatcher.BeginInvoke(() => EvaluateHeadphoneAutomation(isTransition: false));
            });
        }

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;

        _pollTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromSeconds(20)
        };
        _pollTimer.Tick += (_, _) => _ = RefreshAsync();
        _pollTimer.Start();

        _meterTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(200)
        };
        _meterTimer.Tick += (_, _) =>
        {
            if (_isFlyoutVisible && _selectedTab == BeamTab.Link)
            {
                ApplyLinkSnapshot(LinkEngine.GetSnapshot(), force: true);
                ApplyPixelSnapshot(PixelAudioEngine.GetSnapshot(), force: true);
            }
        };
        // _meterTimer stays stopped while hidden; started only when flyout is open on Link tab.

        _ = RefreshAsync(fullOverride: true);
    }

    private bool AuthorizePixelRemoteControl(System.Net.IPAddress remoteIp, string? providedToken)
    {
        var cfg = BeamConfig.Load();
        string expectedToken = (cfg.PixelControlToken ?? "").Trim();
        bool tokenMatch = false;
        if (!string.IsNullOrEmpty(expectedToken) && !string.IsNullOrEmpty(providedToken))
        {
            var a = System.Text.Encoding.UTF8.GetBytes(expectedToken);
            var b = System.Text.Encoding.UTF8.GetBytes(providedToken.Trim());
            tokenMatch = a.Length == b.Length &&
                System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(a, b);
        }

        string ipStr = remoteIp.ToString();
        bool ipAllowed = LinkEngine.IsAllowedPixelIp(ipStr);
        if (!string.IsNullOrEmpty(expectedToken))
        {
            // When a shared token is configured, require a valid token (also allows Pixel if DHCP IP changes).
            return tokenMatch;
        }
        // Loopback callers must use the per-install local secret instead, so the pixel IP allowlist never
        // authorizes them (even if a user lists 127.0.0.1 in pixel_allowed_ips).
        return ipAllowed && !System.Net.IPAddress.IsLoopback(remoteIp);
    }

    private void ApplyLinkSnapshot(BeamLinkSnapshot snap, bool force = false)
    {
        string key = $"{snap.PeerName}|{snap.Mode}|{snap.HostOutputMode}|{snap.ActiveRole}|{snap.ActiveOutDeviceShortName}|{snap.IsOutputtingToSpdif}|{snap.PeerOnline}|{snap.PeerHasSpdif}|{snap.PeerRole}|{snap.ActiveRouteIp}|{snap.ActiveRouteLabel}|{snap.TargetBufferMs}|{snap.RemoteGain:0.00}|{snap.RemoteMuted}|{snap.VirtualCableReady}|{snap.StatusDetail}";
        _link = snap;
        if (!force && !_isFlyoutVisible && key == _lastLinkSnapshotKey)
        {
            return;
        }
        _lastLinkSnapshotKey = key;
        OnPropertyChanged(nameof(Link));
        OnPropertyChanged(nameof(LinkPeerHeader));
        OnPropertyChanged(nameof(LinkRouteText));
        OnPropertyChanged(nameof(LinkPeerDotBrush));
        OnPropertyChanged(nameof(ShowLinkTabDot));
        OnPropertyChanged(nameof(LinkTabDotBrush));
        OnPropertyChanged(nameof(LinkRoleBadgeText));
        OnPropertyChanged(nameof(LinkRoleBadgeBg));
        OnPropertyChanged(nameof(LinkRoleBadgeFg));
        OnPropertyChanged(nameof(IsHostOutputFollow));
        OnPropertyChanged(nameof(IsHostOutputSpdif));
        OnPropertyChanged(nameof(HostOutputFollowFg));
        OnPropertyChanged(nameof(HostOutputSpdifFg));
        OnPropertyChanged(nameof(ShowPullPeerToHeadphones));
        OnPropertyChanged(nameof(PullPeerButtonText));
        OnPropertyChanged(nameof(PullPeerTooltip));
        OnPropertyChanged(nameof(IsLinkModeAuto));
        OnPropertyChanged(nameof(IsLinkModeHost));
        OnPropertyChanged(nameof(IsLinkModeClient));
        OnPropertyChanged(nameof(IsLinkModeOff));
        OnPropertyChanged(nameof(LinkModeAutoFg));
        OnPropertyChanged(nameof(LinkModeHostFg));
        OnPropertyChanged(nameof(LinkModeClientFg));
        OnPropertyChanged(nameof(LinkModeOffFg));
        OnPropertyChanged(nameof(LinkMeterLabel));
        OnPropertyChanged(nameof(LinkMeterValue));
        OnPropertyChanged(nameof(LinkMeterBrush));
        OnPropertyChanged(nameof(LinkStatusDetail));
        OnPropertyChanged(nameof(LinkModeHintText));
        OnPropertyChanged(nameof(LinkRemoteGain));
        OnPropertyChanged(nameof(LinkRemoteGainText));
        OnPropertyChanged(nameof(LinkRemoteMuted));
        OnPropertyChanged(nameof(LinkRemoteMuteGlyph));
        OnPropertyChanged(nameof(LinkTargetBufferMs));
        OnPropertyChanged(nameof(LinkTelemetryText));
        OnPropertyChanged(nameof(IsBeamSelectedOnPc));
        OnPropertyChanged(nameof(IsLocalOutputVolumeActive));
        OnPropertyChanged(nameof(IsSonosVolumeActive));
        OnPropertyChanged(nameof(ActiveVolume));
        OnPropertyChanged(nameof(ActiveMuted));
        OnPropertyChanged(nameof(ActiveVolumeText));
        OnPropertyChanged(nameof(ActiveVolumeGlyph));
        OnPropertyChanged(nameof(VolumeHintText));
        OnPropertyChanged(nameof(BeamTooltip));
    }

    // BeamLink actions
    public void SetLinkMode(string mode)
    {
        if (_wasHeadphonesSelected)
        {
            _suppressAutoPullUntilHeadphoneChange = true;
            _autoPulledHeadphones = false;
        }
        LinkEngine.SetMode(mode, syncPeer: true);
        ApplyLinkSnapshot(LinkEngine.GetSnapshot(), force: true);
    }

    public void SetHostOutputMode(string mode)
    {
        if (_wasHeadphonesSelected && mode is "spdif" or "beam")
        {
            _suppressAutoPullUntilHeadphoneChange = true;
            _autoPulledHeadphones = false;
        }
        LinkEngine.SetHostOutputMode(mode);
        ApplyLinkSnapshot(LinkEngine.GetSnapshot(), force: true);
        ApplyPixelSnapshot(PixelAudioEngine.GetSnapshot(), force: true);
    }

    public void PullPeerToHeadphones()
    {
        _suppressAutoPullUntilHeadphoneChange = false;
        LinkEngine.SetHostOutputMode("follow");
        LinkEngine.SetMode("host", syncPeer: true);
        ApplyLinkSnapshot(LinkEngine.GetSnapshot(), force: true);
    }

    public void SwapLinkRoles()
    {
        if (_wasHeadphonesSelected)
        {
            _suppressAutoPullUntilHeadphoneChange = true;
            _autoPulledHeadphones = false;
        }
        LinkEngine.SwapRoles();
        ApplyLinkSnapshot(LinkEngine.GetSnapshot(), force: true);
    }

    public void ToggleAutoPullHeadphones() => AutoPullHeadphones = !AutoPullHeadphones;
    public void ToggleAutoPixelOnHeadphones() => AutoPixelOnHeadphones = !AutoPixelOnHeadphones;

    public void SetAutoPullHeadphones(bool enabled)
    {
        if (_dispatcher.CheckAccess()) AutoPullHeadphones = enabled;
        else _dispatcher.BeginInvoke(() => AutoPullHeadphones = enabled);
    }

    public void SetAutoPixelOnHeadphones(bool enabled)
    {
        if (_dispatcher.CheckAccess()) AutoPixelOnHeadphones = enabled;
        else _dispatcher.BeginInvoke(() => AutoPixelOnHeadphones = enabled);
    }

    private void HandleHeadphoneStateChange(bool nowSelected)
    {
        if (nowSelected == _wasHeadphonesSelected) return;
        _wasHeadphonesSelected = nowSelected;
        _suppressAutoPullUntilHeadphoneChange = false;
        _suppressAutoPixelUntilHeadphoneChange = false;
        _autoPullConsumedForCurrentPlug = false;
        _autoPixelAttemptedThisSession = false;

        if (nowSelected)
        {
            EvaluateHeadphoneAutomation(isTransition: true);
        }
        else
        {
            if (_autoStartedPixelForHeadphones)
            {
                _autoStartedPixelForHeadphones = false;
                var px = PixelAudioEngine.GetSnapshot();
                if (px.IsStreaming || px.IsConnecting)
                {
                    PixelAudioEngine.Stop();
                    ApplyPixelSnapshot(PixelAudioEngine.GetSnapshot(), force: true);
                }
            }
            if (_autoPulledHeadphones)
            {
                _autoPulledHeadphones = false;
                var curLink = LinkEngine.GetSnapshot();
                if (_hostOutputBeforeAutoPull == "spdif" && curLink.HostOutputMode == "follow")
                {
                    LinkEngine.SetHostOutputMode("spdif");
                }
                if (curLink.Mode == "host" && _modeBeforeAutoPull != "host")
                {
                    LinkEngine.SetMode(_modeBeforeAutoPull, syncPeer: true);
                }
                ApplyLinkSnapshot(LinkEngine.GetSnapshot(), force: true);
            }
        }
    }

    private void EvaluateHeadphoneAutomation(bool isTransition)
    {
        if (!_wasHeadphonesSelected) return;

        if (_autoPullHeadphones && !_suppressAutoPullUntilHeadphoneChange && !_autoPullConsumedForCurrentPlug)
        {
            var cur = LinkEngine.GetSnapshot();
            if (cur.Mode != "off")
            {
                if (cur.ActiveRole == "client" && cur.PeerOnline)
                {
                    _modeBeforeAutoPull = cur.Mode;
                    _hostOutputBeforeAutoPull = cur.HostOutputMode;
                    _autoPulledHeadphones = true;
                    _autoPullConsumedForCurrentPlug = true;
                    if (cur.HostOutputMode != "follow") LinkEngine.SetHostOutputMode("follow");
                    LinkEngine.SetMode("host", syncPeer: true);
                    ApplyLinkSnapshot(LinkEngine.GetSnapshot(), force: true);
                }
                else if (cur.ActiveRole == "host")
                {
                    if (cur.HostOutputMode == "spdif")
                    {
                        _modeBeforeAutoPull = cur.Mode;
                        _hostOutputBeforeAutoPull = "spdif";
                        _autoPulledHeadphones = true;
                        LinkEngine.SetHostOutputMode("follow");
                        ApplyLinkSnapshot(LinkEngine.GetSnapshot(), force: true);
                    }
                    if (cur.PeerOnline || isTransition)
                    {
                        _autoPullConsumedForCurrentPlug = true;
                    }
                }
            }
        }

        if (_autoPixelOnHeadphones && !_suppressAutoPixelUntilHeadphoneChange && !_autoPixelAttemptedThisSession)
        {
            _autoPixelAttemptedThisSession = true;
            var px = PixelAudioEngine.GetSnapshot();
            if (!px.IsStreaming && !px.IsConnecting)
            {
                _autoStartedPixelForHeadphones = true;
                PixelAudioEngine.Start();
                ApplyPixelSnapshot(PixelAudioEngine.GetSnapshot(), force: true);
            }
        }
    }

    private (int StatusCode, byte[] Body) HandleBeamLinkHttp(string method, string key)
    {
        // Every /beamlink/* route changes state: POST only, so a cross-site <img> or link cannot trigger it.
        if (method != "POST") return (405, "{\"ok\":false,\"error\":\"method_not_allowed\"}"u8.ToArray());

        if (key == "beamlink/swap")
        {
            LinkEngine.SwapRoles();
            return (200, LinkEngine.GetStatusJsonBytes());
        }
        if (key.StartsWith("beamlink/mode/", StringComparison.Ordinal))
        {
            string val = key["beamlink/mode/".Length..];
            if (val is "auto" or "host" or "client" or "off")
            {
                LinkEngine.SetMode(val, syncPeer: true);
                return (200, LinkEngine.GetStatusJsonBytes());
            }
            return (400, "{\"ok\":false,\"error\":\"invalid_mode\"}"u8.ToArray());
        }
        if (key.StartsWith("beamlink/output/", StringComparison.Ordinal))
        {
            string val = key["beamlink/output/".Length..];
            if (val is "follow" or "spdif" or "beam")
            {
                LinkEngine.SetHostOutputMode(val == "beam" ? "spdif" : val);
                return (200, LinkEngine.GetStatusJsonBytes());
            }
            return (400, "{\"ok\":false,\"error\":\"invalid_output_mode\"}"u8.ToArray());
        }
        return (400, "{\"ok\":false,\"error\":\"unknown_route\"}"u8.ToArray());
    }

    /// <summary>
    /// Loopback /keepalive (GET: state) and /keepalive/{on|off|toggle} (POST) for the CLI and Raycast
    /// (BeamWin.exe --keepalive). Same rules as the tray toggle: "on" without a connected S/PDIF adapter
    /// switches nothing on and answers 409 with the reason.
    /// </summary>
    private (int StatusCode, byte[] Body) HandleKeepAliveHttp(string method, string key)
    {
        if (key == "keepalive")
        {
            if (method is not ("GET" or "HEAD")) return (405, "{\"ok\":false,\"error\":\"method_not_allowed\"}"u8.ToArray());
            return (200, KeepAliveStatusJson(null));
        }
        if (method != "POST") return (405, "{\"ok\":false,\"error\":\"method_not_allowed\"}"u8.ToArray());

        string action = key.StartsWith("keepalive/", StringComparison.Ordinal) ? key["keepalive/".Length..] : "";
        if (action == "toggle") action = KeepAlive.IsWanted || KeepAlive.IsRunning ? "off" : "on";
        string? problem = null;
        switch (action)
        {
            case "on":
                var audio = WindowsAudioHelper.Inspect(KeepAlive.IsRunning);
                problem = KeepAlive.Enable(audio.SpdifConnected ? audio.SpdifDeviceId : "", audio.SpdifDeviceName);
                break;
            case "off":
                KeepAlive.Disable();
                break;
            default:
                return (400, "{\"ok\":false,\"error\":\"invalid_action\"}"u8.ToArray());
        }
        _ = RefreshAsync(fullOverride: true);
        return (problem == null ? 200 : 409, KeepAliveStatusJson(problem));
    }

    private byte[] KeepAliveStatusJson(string? problem) => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
    {
        ok = problem == null,
        running = KeepAlive.IsRunning,
        wanted = KeepAlive.IsWanted,
        error = problem == null ? null : "keepalive_unavailable",
        hint = problem == null ? null : "Optical keep-alive did not start: " + problem
    });

    public void SetLinkBufferMs(int ms)
    {
        LinkEngine.SetTargetBufferMs(ms);
        ApplyLinkSnapshot(LinkEngine.GetSnapshot());
    }

    public void ToggleLinkRemoteMute()
    {
        LinkEngine.SetRemoteMuted(!_link.RemoteMuted);
        ApplyLinkSnapshot(LinkEngine.GetSnapshot());
    }

    // Native Android / Pixel Audio Pass-Through controls & loopback HTTP handler
    private void ApplyPixelSnapshot(PixelAudioSnapshot snap, bool force = false)
    {
        string key = $"{snap.StateKey}|{snap.Serial}|{snap.TransportLabel}|{snap.OutputRouteLabel}|{snap.Gain:0.00}|{snap.Muted}|{snap.DuplicateOnPixel}|{snap.TargetBufferMs}|{snap.StatusDetail}";
        _pixelAudio = snap;
        if (!force && !_isFlyoutVisible && key == _lastPixelSnapshotKey) return;
        _lastPixelSnapshotKey = key;

        OnPropertyChanged(nameof(PixelAudio));
        OnPropertyChanged(nameof(PixelDotBrush));
        OnPropertyChanged(nameof(PixelRouteText));
        OnPropertyChanged(nameof(PixelStreamButtonText));
        OnPropertyChanged(nameof(PixelStreamButtonGlyph));
        OnPropertyChanged(nameof(PixelStreamButtonBg));
        OnPropertyChanged(nameof(PixelStreamButtonFg));
        OnPropertyChanged(nameof(PixelMeterValue));
        OnPropertyChanged(nameof(PixelStatusDetail));
        OnPropertyChanged(nameof(PixelStatusFg));
        OnPropertyChanged(nameof(PixelGain));
        OnPropertyChanged(nameof(PixelGainText));
        OnPropertyChanged(nameof(PixelMuted));
        OnPropertyChanged(nameof(PixelMuteGlyph));
        OnPropertyChanged(nameof(PixelTargetBufferMs));
        OnPropertyChanged(nameof(PixelDup));
        OnPropertyChanged(nameof(PixelDupGlyph));
        OnPropertyChanged(nameof(PixelDupBg));
        OnPropertyChanged(nameof(PixelDupFg));
        OnPropertyChanged(nameof(PixelTelemetryText));
        OnPropertyChanged(nameof(ShowLinkTabDot));
        OnPropertyChanged(nameof(LinkTabDotBrush));
    }

    private (int StatusCode, byte[] Body) HandlePixelAudioHttp(string method, string key)
    {
        // Status is a read (GET/HEAD); every other /pixel-audio/* route changes state and is POST only.
        bool allowMutate = method == "POST";
        if (key == "pixel-audio")
        {
            if (method is not ("GET" or "HEAD")) return (405, "{\"ok\":false,\"error\":\"method_not_allowed\"}"u8.ToArray());
            return (200, PixelAudioEngine.GetStatusJsonBytes());
        }

        if (key == "pixel-audio/start" || key == "pixel-audio/beam")
        {
            if (!allowMutate) return (405, "{\"ok\":false,\"error\":\"method_not_allowed\"}"u8.ToArray());
            if (key == "pixel-audio/beam")
            {
                var liveAudio = WindowsAudioHelper.Inspect(KeepAlive.IsRunning);
                var linkSnap = LinkEngine.GetSnapshot();
                // Guard: never yank audio off active Headphones onto Sonos Beam when HostOutputMode is Follow Selected
                bool keepHeadphones = linkSnap.HostOutputMode == "follow" && liveAudio.IsHeadphonesSelected;
                if (!keepHeadphones && liveAudio.SpdifConnected)
                {
                    LinkEngine.SetHostOutputMode("spdif");
                    if (Online && !IsTvSource) _dispatcher.BeginInvoke(ReturnToOpticalTv);
                }
            }
            _dispatcher.BeginInvoke(() => _suppressAutoPixelUntilHeadphoneChange = false);
            PixelAudioEngine.Start();
            return (200, PixelAudioEngine.GetStatusJsonBytes());
        }
        if (key == "pixel-audio/stop")
        {
            if (!allowMutate) return (405, "{\"ok\":false,\"error\":\"method_not_allowed\"}"u8.ToArray());
            _dispatcher.BeginInvoke(() =>
            {
                _autoStartedPixelForHeadphones = false;
                if (_wasHeadphonesSelected) _suppressAutoPixelUntilHeadphoneChange = true;
            });
            PixelAudioEngine.Stop();
            return (200, PixelAudioEngine.GetStatusJsonBytes());
        }
        if (key == "pixel-audio/toggle")
        {
            if (!allowMutate) return (405, "{\"ok\":false,\"error\":\"method_not_allowed\"}"u8.ToArray());
            bool stopping = PixelAudioEngine.GetSnapshot().IsStreaming || PixelAudioEngine.GetSnapshot().IsConnecting;
            _dispatcher.BeginInvoke(() =>
            {
                if (stopping)
                {
                    _autoStartedPixelForHeadphones = false;
                    if (_wasHeadphonesSelected) _suppressAutoPixelUntilHeadphoneChange = true;
                }
                else
                {
                    _suppressAutoPixelUntilHeadphoneChange = false;
                }
            });
            PixelAudioEngine.Toggle();
            return (200, PixelAudioEngine.GetStatusJsonBytes());
        }
        if (key.StartsWith("pixel-audio/gain/", StringComparison.Ordinal))
        {
            if (!allowMutate) return (405, "{\"ok\":false,\"error\":\"method_not_allowed\"}"u8.ToArray());
            string raw = key["pixel-audio/gain/".Length..];
            if (double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v))
            {
                double gain = v > 1.5 ? v / 100.0 : v;
                PixelAudioEngine.SetGain(gain);
                return (200, PixelAudioEngine.GetStatusJsonBytes());
            }
            return (400, "{\"ok\":false,\"error\":\"invalid_gain\"}"u8.ToArray());
        }
        if (key.StartsWith("pixel-audio/mute/", StringComparison.Ordinal))
        {
            if (!allowMutate) return (405, "{\"ok\":false,\"error\":\"method_not_allowed\"}"u8.ToArray());
            string mode = key["pixel-audio/mute/".Length..];
            bool target;
            if (mode is "on" or "1" or "true") target = true;
            else if (mode is "off" or "0" or "false") target = false;
            else if (mode == "toggle") target = !PixelAudioEngine.GetSnapshot().Muted;
            else return (400, "{\"ok\":false,\"error\":\"invalid_mute\"}"u8.ToArray());
            PixelAudioEngine.SetMuted(target);
            return (200, PixelAudioEngine.GetStatusJsonBytes());
        }
        if (key.StartsWith("pixel-audio/buffer/", StringComparison.Ordinal))
        {
            if (!allowMutate) return (405, "{\"ok\":false,\"error\":\"method_not_allowed\"}"u8.ToArray());
            string raw = key["pixel-audio/buffer/".Length..];
            if (int.TryParse(raw, out int ms) && ms is 35 or 50 or 80)
            {
                PixelAudioEngine.SetTargetBufferMs(ms);
                return (200, PixelAudioEngine.GetStatusJsonBytes());
            }
            return (400, "{\"ok\":false,\"error\":\"invalid_buffer_ms\"}"u8.ToArray());
        }
        if (key.StartsWith("pixel-audio/dup/", StringComparison.Ordinal))
        {
            if (!allowMutate) return (405, "{\"ok\":false,\"error\":\"method_not_allowed\"}"u8.ToArray());
            string mode = key["pixel-audio/dup/".Length..];
            bool target;
            if (mode is "on" or "1" or "true") target = true;
            else if (mode is "off" or "0" or "false") target = false;
            else if (mode == "toggle") target = !PixelAudioEngine.GetSnapshot().DuplicateOnPixel;
            else return (400, "{\"ok\":false,\"error\":\"invalid_dup\"}"u8.ToArray());
            PixelAudioEngine.SetDuplicateOnPixel(target);
            return (200, PixelAudioEngine.GetStatusJsonBytes());
        }

        return (400, "{\"ok\":false,\"error\":\"unknown_route\"}"u8.ToArray());
    }

    public void TogglePixelAudio()
    {
        bool stopping = _pixelAudio.IsStreaming || _pixelAudio.IsConnecting;
        if (stopping)
        {
            _autoStartedPixelForHeadphones = false;
            if (_wasHeadphonesSelected) _suppressAutoPixelUntilHeadphoneChange = true;
        }
        else
        {
            _suppressAutoPixelUntilHeadphoneChange = false;
        }
        PixelAudioEngine.Toggle();
        ApplyPixelSnapshot(PixelAudioEngine.GetSnapshot(), force: true);
    }

    public void TogglePixelMute()
    {
        PixelAudioEngine.SetMuted(!_pixelAudio.Muted);
        ApplyPixelSnapshot(PixelAudioEngine.GetSnapshot(), force: true);
    }

    public void SetPixelBufferMs(int ms)
    {
        PixelAudioEngine.SetTargetBufferMs(ms);
        ApplyPixelSnapshot(PixelAudioEngine.GetSnapshot(), force: true);
    }

    public void TogglePixelDup()
    {
        PixelAudioEngine.SetDuplicateOnPixel(!_pixelAudio.DuplicateOnPixel);
        ApplyPixelSnapshot(PixelAudioEngine.GetSnapshot(), force: true);
    }

    // A new network (other Wi-Fi, cable plugged in, VPN up) is the one event that makes an
    // immediate rediscovery worthwhile, so it resets the offline backoff.
    private void OnNetworkChanged(object? sender, EventArgs e) =>
        _dispatcher.BeginInvoke(() => _autoDiscoverAttempts = 0);

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e) =>
        OnNetworkChanged(sender, e);

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionLock)
        {
            _dispatcher.BeginInvoke(() => _pollTimer.Stop());
        }
        else if (e.Reason == SessionSwitchReason.SessionUnlock)
        {
            _dispatcher.BeginInvoke(() =>
            {
                if (!_pollTimer.IsEnabled) _pollTimer.Start();
                _ = RefreshAsync();
            });
        }
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend && AutoMuteOnSleep && Online && !Muted && !IsLocalOutputVolumeActive)
        {
            _mutedBySleep = true;
            // Wait (bounded) for the mute: returning at once lets Windows suspend before the
            // request leaves the machine. The SOAP call times out at 800 ms and the wait is capped
            // at 1.5 s, well inside the time Windows grants a suspend notification.
            try
            {
                Task.Run(() => Client.SoapAsync(
                    "/MediaRenderer/RenderingControl/Control",
                    "RenderingControl",
                    "SetMute",
                    "<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredMute>1</DesiredMute>",
                    800)).Wait(1500);
            }
            catch { }
        }
        else if (e.Mode == PowerModes.Resume)
        {
            try { LinkEngine.NotifyPowerResumed(); } catch { }
            if (_mutedBySleep)
            {
                _mutedBySleep = false;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Client.SoapAsync(
                            "/MediaRenderer/RenderingControl/Control",
                            "RenderingControl",
                            "SetMute",
                            "<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredMute>0</DesiredMute>",
                            1200).ConfigureAwait(false);
                    }
                    catch { }
                    await RefreshAsync(fullOverride: true).ConfigureAwait(false);
                });
            }
            else
            {
                _ = RefreshAsync();
            }
        }
    }

    public async Task RefreshAsync(bool? fullOverride = null)
    {
        bool wantFull = fullOverride ?? _isFlyoutVisible;
        if (Interlocked.CompareExchange(ref _isRefreshing, 1, 0) != 0)
        {
            if (wantFull) Interlocked.Exchange(ref _pendingFullRefresh, 1);
            return;
        }
        try
        {
            bool full = wantFull;
            var audioTask = Task.Run(() => WindowsAudioHelper.Inspect(KeepAlive.IsRunning));
            var snapTask = Client.PollSnapshotAsync(full);
            await Task.WhenAll(audioTask, snapTask).ConfigureAwait(false);

            var audio = audioTask.Result;
            var snap = snapTask.Result;
            ReconcileKeepAlive(audio);
            LinkEngine.NotifyLocalHardware(audio.SpdifConnected, audio.HasVirtualCable, audio.DefaultOutputName);

            await _dispatcher.InvokeAsync(() =>
            {
                _suppressOutbound = true;
                try
                {
                    PcAudio = audio;
                    HandleHeadphoneStateChange(audio.IsHeadphonesSelected);
                    ApplyLinkSnapshot(LinkEngine.GetSnapshot());
                    Online = snap.Online;
                    if (snap.Online)
                    {
                        _autoDiscoverAttempts = 0;
                        if (!string.IsNullOrWhiteSpace(snap.Rincon) && snap.Rincon != Client.Rincon)
                        {
                            Client.Rincon = snap.Rincon;
                            string syncedRincon = snap.Rincon;
                            _ = Task.Run(() => BeamConfig.Update(c => c.BeamRincon = syncedRincon));
                        }
                        if (!IsRenaming && !string.IsNullOrWhiteSpace(snap.RoomName) && snap.RoomName != RoomName)
                        {
                            RoomName = snap.RoomName;
                            string syncedRoom = snap.RoomName;
                            _ = Task.Run(() => BeamConfig.Update(c => c.BeamRoom = syncedRoom));
                        }
                        Firmware = snap.Firmware;
                        AudioInLabel = snap.AudioInLabel;
                        bool allowUserSync = (DateTime.UtcNow - _lastUserAdjustUtc).TotalSeconds > 1.5;
                        if (allowUserSync)
                        {
                            Volume = snap.Volume;
                            Muted = snap.Muted;
                        }
                        if (snap.IsFullPoll)
                        {
                            TransportState = snap.TransportState;
                            IsTvSource = snap.IsTvSource;
                            CurrentUri = snap.CurrentUri;
                            IsPushActive = !snap.IsTvSource && snap.CurrentUri.Contains($":{StreamServer.Port}/", StringComparison.Ordinal);
                            if (allowUserSync)
                            {
                                Bass = snap.Bass;
                                Treble = snap.Treble;
                                HeightLevel = snap.HeightLevel;
                                DialogSync = snap.DialogSync;
                                Loudness = snap.Loudness;
                                NightMode = snap.NightMode;
                                SpeechEnhancement = snap.SpeechEnhancement;
                                LedOn = snap.LedOn;
                                ButtonsLocked = snap.ButtonsLocked;
                                IrRepeaterOn = snap.IrRepeaterOn;
                                IrLedFeedbackOn = snap.IrLedFeedbackOn;
                                TvAutoplay = snap.TvAutoplay;
                                SleepTimer = snap.SleepTimer;
                            }
                        }
                    }
                    else
                    {
                        AudioInLabel = "Offline";
                        _ = DiscoverSpeakerAsync(force: false);
                    }
                }
                finally
                {
                    _suppressOutbound = false;
                }
                TrayNeedsUpdate?.Invoke();
                BroadcastSseStatus();
            });
        }
        finally
        {
            Interlocked.Exchange(ref _isRefreshing, 0);
            if (Interlocked.Exchange(ref _pendingFullRefresh, 0) != 0)
            {
                _ = RefreshAsync(fullOverride: true);
            }
        }
    }

    /// <summary>
    /// Wait before the next automatic discovery after <paramref name="attempts"/> attempts without
    /// finding the speaker: none for the first, then 20 s, 1 min, 5 min, and 15 min from then on.
    /// </summary>
    public static TimeSpan AutoDiscoverDelay(int attempts) => attempts switch
    {
        <= 0 => TimeSpan.Zero,
        1 => TimeSpan.FromSeconds(20),
        2 => TimeSpan.FromMinutes(1),
        3 => TimeSpan.FromMinutes(5),
        _ => TimeSpan.FromMinutes(15),
    };

    /// <summary>
    /// <paramref name="force"/> is the explicit Rescan (tray menu, header button): it runs at once,
    /// resets the backoff and may fall back to the TCP :1400 subnet sweep. Automatic calls (speaker
    /// offline during a poll) back off exponentially and use SSDP only, so an unplugged Beam or a
    /// laptop away from home no longer sweeps up to a /22 every 20 s. The one automatic sweep left
    /// is the first attempt while no speaker IP is configured at all (zero-config first launch).
    /// Must be called on the UI thread.
    /// </summary>
    public async Task DiscoverSpeakerAsync(bool force)
    {
        if (_isDiscovering) return;
        if (!force && DateTime.UtcNow - _lastAutoDiscover < AutoDiscoverDelay(_autoDiscoverAttempts)) return;

        bool sweepAllowed = force || (string.IsNullOrWhiteSpace(Ip) && _autoDiscoverAttempts == 0);
        _autoDiscoverAttempts = force ? 1 : Math.Min(_autoDiscoverAttempts + 1, 64);
        _isDiscovering = true;
        _lastAutoDiscover = DateTime.UtcNow;
        try
        {
            var found = await SonosDiscovery.DiscoverAsync(Ip, subnetSweep: sweepAllowed).ConfigureAwait(false);
            // Follow the configured speaker (by RINCON) to a new IP; never adopt another room
            // just because it answered while the Beam is unplugged. Only first run (no RINCON yet)
            // pins the best match. Switching speakers is an explicit action (IP field, agent pin).
            var cfg = BeamConfig.Load();
            var configuredRincon = string.IsNullOrWhiteSpace(cfg.BeamRincon) ? Client.Rincon : cfg.BeamRincon;
            var beam = SonosDiscovery.SelectSpeaker(found, configuredRincon, cfg.BeamIp);
            if (beam != null)
            {
                BeamConfig.Update(c =>
                {
                    c.BeamIp = beam.Ip;
                    c.BeamRincon = beam.Rincon;
                    c.BeamRoom = beam.Room;
                    c.BeamModel = beam.Model;
                });

                await _dispatcher.InvokeAsync(() =>
                {
                    Ip = beam.Ip;
                    Client.Ip = beam.Ip;
                    if (!string.IsNullOrWhiteSpace(beam.Rincon)) Client.Rincon = beam.Rincon;
                    RoomName = beam.Room;
                });
                await RefreshAsync(fullOverride: true).ConfigureAwait(false);
            }
        }
        finally
        {
            _isDiscovering = false;
        }
    }

    public void CommitManualIp()
    {
        var candidate = IpDraft.Trim();
        IsEditingIp = false;
        if (string.IsNullOrWhiteSpace(candidate) || candidate == Ip) return;
        Ip = candidate;
        Client.Ip = candidate;
        BeamConfig.Update(c => c.BeamIp = candidate);
        _ = RefreshAsync(fullOverride: true);
    }

    // Volume & EQ
    public void StepVolume(int delta)
    {
        _dispatcher.InvokeAsync(() =>
        {
            if (Muted && delta > 0) ToggleMute();
            Volume = Math.Clamp(Volume + delta, 0, 100);
        });
    }

    private void DebounceVolume(int target)
    {
        _volDebounce?.Cancel();
        var cts = new CancellationTokenSource();
        _volDebounce = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(30, cts.Token).ConfigureAwait(false);
                await Client.SoapAsync(
                    "/MediaRenderer/RenderingControl/Control",
                    "RenderingControl",
                    "SetVolume",
                    $"<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredVolume>{target}</DesiredVolume>",
                    ct: cts.Token).ConfigureAwait(false);
                await _dispatcher.InvokeAsync(() => TrayNeedsUpdate?.Invoke());
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { } // superseded by a newer value
            catch (Exception ex)
            {
                // The slider shows a value the speaker did not take: say so and re-read the real one.
                ReportSpeakerFailure($"Volume {target}", ex);
                _ = RefreshAsync(fullOverride: false);
            }
        });
    }

    private void DebounceEq(ref CancellationTokenSource? slot, string action, string body)
    {
        slot?.Cancel();
        var cts = new CancellationTokenSource();
        slot = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(50, cts.Token).ConfigureAwait(false);
                await Client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", action, body, ct: cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { } // superseded by a newer value
            catch (Exception ex)
            {
                ReportSpeakerFailure(action == "SetEQ" ? "Height" : action[3..], ex);
                _ = RefreshAsync(fullOverride: true);
            }
        });
    }

    public void ToggleActiveMute()
    {
        if (IsLocalOutputVolumeActive)
        {
            _lastUserAdjustUtc = DateTime.UtcNow;
            LocalMuted = !LocalMuted;
            bool m = LocalMuted;
            _ = Task.Run(() => WindowsAudioHelper.SetDefaultOutputMute(m));
        }
        else
        {
            ToggleMute();
        }
    }

    public void ToggleMute()
    {
        _lastUserAdjustUtc = DateTime.UtcNow;
        Muted = !Muted;
        bool next = Muted;
        int m = next ? 1 : 0;
        _ = SendSoapSafe("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetMute",
            $"<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredMute>{m}</DesiredMute>",
            next ? "Mute" : "Unmute", () => { if (Muted == next) Muted = !next; });
    }

    public void RampVolume()
    {
        int target = Math.Max(12, (int)Math.Round(Volume));
        _lastUserAdjustUtc = DateTime.UtcNow;
        _suppressOutbound = true;
        Volume = target;
        Muted = false;
        _suppressOutbound = false;

        _ = Task.Run(async () =>
        {
            try
            {
                // The ramp starts from zero, so unmuting after it (not before) is quiet.
                await Client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "RampToVolume",
                    $"<InstanceID>0</InstanceID><Channel>Master</Channel><RampType>AUTOPLAY_RAMP_TYPE</RampType><DesiredVolume>{target}</DesiredVolume><ResetVolumeAfter>0</ResetVolumeAfter><ProgramURI></ProgramURI>").ConfigureAwait(false);
                await Client.SoapAsync("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetMute",
                    "<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredMute>0</DesiredMute>").ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ReportSpeakerFailure("Volume ramp", ex);
                _ = RefreshAsync(fullOverride: false);
            }
            await _dispatcher.InvokeAsync(() => TrayNeedsUpdate?.Invoke());
        });
    }

    public void SetDialogSync(int level)
    {
        _lastUserAdjustUtc = DateTime.UtcNow;
        int prev = DialogSync;
        DialogSync = level;
        _ = SendSoapSafe("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetEQ",
            $"<InstanceID>0</InstanceID><EQType>AudioDelay</EQType><DesiredValue>{level}</DesiredValue>",
            "Dialog Sync", () => { if (DialogSync == level) DialogSync = prev; });
    }

    public void ToggleLoudness()
    {
        _lastUserAdjustUtc = DateTime.UtcNow;
        Loudness = !Loudness;
        bool next = Loudness;
        _ = SendSoapSafe("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetLoudness",
            $"<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredLoudness>{(Loudness ? 1 : 0)}</DesiredLoudness>",
            "Loudness", () => { if (Loudness == next) Loudness = !next; });
    }

    public void ToggleNightMode()
    {
        _lastUserAdjustUtc = DateTime.UtcNow;
        NightMode = !NightMode;
        bool next = NightMode;
        _ = SendSoapSafe("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetEQ",
            $"<InstanceID>0</InstanceID><EQType>NightMode</EQType><DesiredValue>{(NightMode ? 1 : 0)}</DesiredValue>",
            "Night Mode", () => { if (NightMode == next) NightMode = !next; });
    }

    public void ToggleSpeech()
    {
        _lastUserAdjustUtc = DateTime.UtcNow;
        SpeechEnhancement = !SpeechEnhancement;
        bool next = SpeechEnhancement;
        _ = SendSoapSafe("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetEQ",
            $"<InstanceID>0</InstanceID><EQType>DialogLevel</EQType><DesiredValue>{(SpeechEnhancement ? 1 : 0)}</DesiredValue>",
            "Speech Enhancement", () => { if (SpeechEnhancement == next) SpeechEnhancement = !next; });
    }

    public void ApplyPreset(EqPreset p)
    {
        _lastUserAdjustUtc = DateTime.UtcNow;
        var before = (Bass, Treble, HeightLevel, Loudness, NightMode, SpeechEnhancement);
        _suppressOutbound = true;
        Bass = p.Bass;
        Treble = p.Treble;
        HeightLevel = p.Height;
        Loudness = p.Loudness;
        NightMode = p.Night;
        SpeechEnhancement = p.Speech;
        _suppressOutbound = false;

        _ = Task.Run(async () =>
        {
            // Failures are reported once for the whole preset; a partial preset is put back to the
            // previous values and then re-read from the speaker.
            var results = await Task.WhenAll(
                SendSoapSafe("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetBass", $"<InstanceID>0</InstanceID><DesiredBass>{p.Bass}</DesiredBass>", report: false),
                SendSoapSafe("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetTreble", $"<InstanceID>0</InstanceID><DesiredTreble>{p.Treble}</DesiredTreble>", report: false),
                SendSoapSafe("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetLoudness", $"<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredLoudness>{(p.Loudness ? 1 : 0)}</DesiredLoudness>", report: false),
                SendSoapSafe("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetEQ", $"<InstanceID>0</InstanceID><EQType>HeightChannelLevel</EQType><DesiredValue>{p.Height}</DesiredValue>", report: false),
                SendSoapSafe("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetEQ", $"<InstanceID>0</InstanceID><EQType>NightMode</EQType><DesiredValue>{(p.Night ? 1 : 0)}</DesiredValue>", report: false),
                SendSoapSafe("/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetEQ", $"<InstanceID>0</InstanceID><EQType>DialogLevel</EQType><DesiredValue>{(p.Speech ? 1 : 0)}</DesiredValue>", report: false)
            ).ConfigureAwait(false);
            int failed = results.Count(ok => !ok);
            if (failed == 0) return;
            ReportSpeakerFailure($"the {p.Name} preset", new InvalidOperationException($"{failed} of {results.Length} settings refused"), () =>
            {
                if (ActivePresetId != p.Id) return; // the user has moved on
                Revert(() =>
                {
                    Bass = before.Bass;
                    Treble = before.Treble;
                    HeightLevel = before.HeightLevel;
                    Loudness = before.Loudness;
                    NightMode = before.NightMode;
                    SpeechEnhancement = before.SpeechEnhancement;
                });
            });
            await RefreshAsync(fullOverride: true).ConfigureAwait(false);
        });
    }

    // Stream Push, Chime, TTS
    public void ChooseAndPushFile()
    {
        BeginFileDialog?.Invoke();
        try
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Choose Lossless Audio File to Push to Beam",
                Filter = "Audio Files (*.flac;*.wav;*.aif;*.aiff;*.m4a;*.alac;*.mp3;*.ogg)|*.flac;*.wav;*.aif;*.aiff;*.m4a;*.alac;*.mp3;*.ogg|All Files (*.*)|*.*"
            };
            if (dlg.ShowDialog() == true && File.Exists(dlg.FileName))
            {
                PushLocalFile(dlg.FileName);
            }
        }
        finally
        {
            EndFileDialog?.Invoke();
        }
    }

    public void PushLocalFile(string filePath)
    {
        if (!File.Exists(filePath)) return;
        var streamUrl = StreamServer.RegisterFile(filePath, Ip);
        if (streamUrl == null)
        {
            PushStatusNote = "Unsupported file type (FLAC/WAV/AIFF/M4A/MP3/OGG only)";
            return;
        }
        var title = Path.GetFileNameWithoutExtension(filePath);
        var ext = Path.GetExtension(filePath).TrimStart('.').ToUpperInvariant();
        PushedTitle = title;
        PushedFormat = string.IsNullOrEmpty(ext) ? "PCM" : ext;
        PushStatusNote = $"Streaming {PushedFormat}…";
        IsPushActive = true;
        PushStreamUri(streamUrl, title, AutoReturnToOptical);
    }

    public void PushChime()
    {
        var wav = LocalLosslessStreamServer.SynthesizeChimeWav();
        var streamUrl = StreamServer.RegisterData(wav, Ip, "wav", "audio/wav");
        PushedTitle = "Harmonic Chime";
        PushedFormat = "48k WAV";
        IsPushActive = true;
        PushStatusNote = "Playing chime…";
        PushStreamUri(streamUrl, "Chime", autoReturn: true);
    }

    public void PushTts(string rawText)
    {
        var clean = (rawText ?? "").Trim();
        if (string.IsNullOrEmpty(clean)) return;
        PushStatusNote = "Synthesizing speech…";
        PushedTitle = $"“{(clean.Length > 28 ? clean[..28] + "…" : clean)}”";
        PushedFormat = "48k WAV";

        var peerIp = Ip;
        _ = Task.Run(async () =>
        {
            try
            {
                var wav = LocalLosslessStreamServer.SynthesizeTtsWav(clean);
                var streamUrl = StreamServer.RegisterData(wav, peerIp, "wav", "audio/wav");
                await _dispatcher.InvokeAsync(() =>
                {
                    IsPushActive = true;
                    PushStatusNote = $"Speaking on {RoomName}…";
                    PushStreamUri(streamUrl, "Announcement", autoReturn: true);
                });
            }
            catch (Exception ex)
            {
                await _dispatcher.InvokeAsync(() => PushStatusNote = $"TTS error: {ex.Message}");
            }
        });
    }

    private void PushStreamUri(string uri, string title, bool autoReturn)
    {
        StopPushWatcher();
        var escapedUri = SonosUpnpClient.XmlEscape(uri);
        var safeTitle = SonosUpnpClient.XmlEscape(title);
        var didl = SonosUpnpClient.XmlEscape(
            $"<DIDL-Lite xmlns:dc=\"http://purl.org/dc/elements/1.1/\" xmlns:upnp=\"urn:schemas-upnp-org:metadata-1-0/upnp/\" xmlns=\"urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/\">" +
            $"<item id=\"1\" parentID=\"0\" restricted=\"1\"><dc:title>{safeTitle}</dc:title><upnp:class>object.item.audioItem.musicTrack</upnp:class></item></DIDL-Lite>");

        _ = Task.Run(async () =>
        {
            await SendSoapSafe("/MediaRenderer/AVTransport/Control", "AVTransport", "SetAVTransportURI",
                $"<InstanceID>0</InstanceID><CurrentURI>{escapedUri}</CurrentURI><CurrentURIMetaData>{didl}</CurrentURIMetaData>").ConfigureAwait(false);
            await SendSoapSafe("/MediaRenderer/AVTransport/Control", "AVTransport", "Play",
                "<InstanceID>0</InstanceID><Speed>1</Speed>").ConfigureAwait(false);
            await RefreshAsync().ConfigureAwait(false);
            if (autoReturn)
            {
                await _dispatcher.InvokeAsync(() => StartPushCompletionWatcher(uri));
            }
        });
    }

    private void StartPushCompletionWatcher(string expectedUri)
    {
        StopPushWatcher();
        bool sawPlaying = false;
        int ticks = 0;

        _pushReturnWatcher = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1.0)
        };
        _pushReturnWatcher.Tick += async (_, _) =>
        {
            ticks++;
            try
            {
                var ti = await Client.SoapAsync("/MediaRenderer/AVTransport/Control", "AVTransport", "GetTransportInfo", "<InstanceID>0</InstanceID>", 1500);
                var mi = await Client.SoapAsync("/MediaRenderer/AVTransport/Control", "AVTransport", "GetMediaInfo", "<InstanceID>0</InstanceID>", 1500);
                var st = SonosUpnpClient.XmlTag("CurrentTransportState", ti) ?? "";
                var cur = SonosUpnpClient.XmlTag("CurrentURI", mi) ?? "";
                if (!string.Equals(cur, expectedUri, StringComparison.Ordinal))
                {
                    StopPushWatcher();
                    return;
                }
                if (st is "PLAYING" or "TRANSITIONING")
                {
                    sawPlaying = true;
                }
                else if ((sawPlaying && st == "STOPPED") || (ticks > 6 && st == "STOPPED"))
                {
                    StopPushWatcher();
                    ReturnToOpticalTv();
                }
            }
            catch { }
        };
        _pushReturnWatcher.Start();
    }

    private void StopPushWatcher()
    {
        if (_pushReturnWatcher != null)
        {
            _pushReturnWatcher.Stop();
            _pushReturnWatcher = null;
        }
    }

    public void TogglePushPlayPause()
    {
        bool playing = TransportState == "PLAYING";
        string act = playing ? "Pause" : "Play";
        string body = playing ? "<InstanceID>0</InstanceID>" : "<InstanceID>0</InstanceID><Speed>1</Speed>";
        _ = Task.Run(async () =>
        {
            await SendSoapSafe("/MediaRenderer/AVTransport/Control", "AVTransport", act, body).ConfigureAwait(false);
            await RefreshAsync().ConfigureAwait(false);
        });
    }

    public void ReturnToOpticalTv()
    {
        StopPushWatcher();
        StreamServer.RevokeAllMedia();
        IsPushActive = false;
        PushStatusNote = "Returned to Optical TV";
        var uri = SonosUpnpClient.OpticalUri(Client.Rincon);
        _ = Task.Run(async () =>
        {
            await SendSoapSafe("/MediaRenderer/AVTransport/Control", "AVTransport", "SetAVTransportURI",
                $"<InstanceID>0</InstanceID><CurrentURI>{uri}</CurrentURI><CurrentURIMetaData></CurrentURIMetaData>").ConfigureAwait(false);
            await SendSoapSafe("/MediaRenderer/AVTransport/Control", "AVTransport", "Play",
                "<InstanceID>0</InstanceID><Speed>1</Speed>").ConfigureAwait(false);
            await Task.Delay(250).ConfigureAwait(false);
            await RefreshAsync().ConfigureAwait(false);
        });
    }

    // Hardware Stealth
    private void SendLed(bool on)
    {
        _lastUserAdjustUtc = DateTime.UtcNow;
        _ = SendSoapSafe("/DeviceProperties/Control", "DeviceProperties", "SetLEDState", $"<DesiredLEDState>{(on ? "On" : "Off")}</DesiredLEDState>",
            "Status LED", () => { if (LedOn == on) Revert(() => LedOn = !on); });
    }

    private void SendButtonLock(bool locked)
    {
        _lastUserAdjustUtc = DateTime.UtcNow;
        _ = SendSoapSafe("/DeviceProperties/Control", "DeviceProperties", "SetButtonLockState", $"<DesiredButtonLockState>{(locked ? "On" : "Off")}</DesiredButtonLockState>",
            "Button Lock", () => { if (ButtonsLocked == locked) Revert(() => ButtonsLocked = !locked); });
    }

    private void SendIrRepeater(bool on)
    {
        _lastUserAdjustUtc = DateTime.UtcNow;
        _ = SendSoapSafe("/HTControl/Control", "HTControl", "SetIRRepeaterState", $"<DesiredIRRepeaterState>{(on ? "On" : "Off")}</DesiredIRRepeaterState>",
            "IR Repeater", () => { if (IrRepeaterOn == on) Revert(() => IrRepeaterOn = !on); });
    }

    private void SendIrLedFeedback(bool on)
    {
        _lastUserAdjustUtc = DateTime.UtcNow;
        _ = SendSoapSafe("/HTControl/Control", "HTControl", "SetLEDFeedbackState", $"<LEDFeedbackState>{(on ? "On" : "Off")}</LEDFeedbackState>",
            "IR LED Feedback", () => { if (IrLedFeedbackOn == on) Revert(() => IrLedFeedbackOn = !on); });
    }

    private void SendTvAutoplay(bool on)
    {
        _lastUserAdjustUtc = DateTime.UtcNow;
        _ = SendSoapSafe("/DeviceProperties/Control", "DeviceProperties", "SetAutoplayRoomUUID", $"<RoomUUID>{SonosUpnpClient.XmlEscape(on ? Client.Rincon : "")}</RoomUUID><Source>TV</Source>",
            "TV Autoplay", () => { if (TvAutoplay == on) Revert(() => TvAutoplay = !on); });
    }

    public void SetSleepTimer(string duration)
    {
        _lastUserAdjustUtc = DateTime.UtcNow;
        var prev = SleepTimer;
        SleepTimer = duration;
        _ = SendSoapSafe("/MediaRenderer/AVTransport/Control", "AVTransport", "ConfigureSleepTimer",
            $"<InstanceID>0</InstanceID><NewSleepTimerDuration>{SonosUpnpClient.XmlEscape(duration)}</NewSleepTimerDuration>",
            "Sleep Timer", () => { if (SleepTimer == duration) SleepTimer = prev; });
    }

    public void CommitRename()
    {
        var trimmed = RenameDraft.Trim();
        IsRenaming = false;
        if (string.IsNullOrEmpty(trimmed) || trimmed == RoomName) return;
        var prevName = RoomName;
        RoomName = trimmed;
        var escaped = SonosUpnpClient.XmlEscape(trimmed);
        _ = Task.Run(async () =>
        {
            bool ok = await SendSoapSafe("/DeviceProperties/Control", "DeviceProperties", "SetZoneAttributes",
                $"<DesiredZoneName>{escaped}</DesiredZoneName><DesiredIcon>x-rincon-roomicon:living</DesiredIcon><DesiredConfiguration>1</DesiredConfiguration>",
                "the new room name", () => { if (RoomName == trimmed) RoomName = prevName; }).ConfigureAwait(false);
            if (ok) BeamConfig.Update(c => c.BeamRoom = trimmed);
            await RefreshAsync().ConfigureAwait(false);
        });
    }

    // Windows Audio Output Switching & Keep-Alive
    public void SwitchOutput(string mode)
    {
        _ = Task.Run(async () =>
        {
            var audio = WindowsAudioHelper.Inspect(KeepAlive.IsRunning);
            if (mode == "tv" && !audio.SpdifConnected && _link.PeerHasSpdif)
            {
                // USB SPDIF is plugged into the paired peer: switch BeamLink to Auto/Secondary so audio streams to Beam via peer
                LinkEngine.SetMode("auto", syncPeer: true);
            }

            string? targetId = mode switch
            {
                "tv" => audio.SpdifDeviceId,
                "speakers" => audio.SpeakersDeviceId,
                "headphones" => audio.HeadphonesDeviceId,
                _ => null
            };
            if (!string.IsNullOrEmpty(targetId))
            {
                // Safe auto-unmute when explicitly selecting Headphones (if volume <= 75%) + AudioGuard Bluetooth mic pin
                WindowsAudioHelper.SetDefaultOutputDevice(targetId, unmuteIfSafe: mode == "headphones", pinNonBtMicIfBt: true);
                LinkEngine.NotifyDefaultOutputChanged();
            }
            if (mode == "tv" && Online)
            {
                var uri = SonosUpnpClient.OpticalUri(Client.Rincon);
                await SendSoapSafe("/MediaRenderer/AVTransport/Control", "AVTransport", "SetAVTransportURI",
                    $"<InstanceID>0</InstanceID><CurrentURI>{uri}</CurrentURI><CurrentURIMetaData></CurrentURIMetaData>").ConfigureAwait(false);
                await SendSoapSafe("/MediaRenderer/AVTransport/Control", "AVTransport", "Play",
                    "<InstanceID>0</InstanceID><Speed>1</Speed>").ConfigureAwait(false);
            }
            await Task.Delay(140).ConfigureAwait(false);
            await RefreshAsync().ConfigureAwait(false);
        });
    }

    public void SwitchOutputById(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return;
        _ = Task.Run(async () =>
        {
            var audio = WindowsAudioHelper.Inspect(KeepAlive.IsRunning);
            var dev = audio.RenderDevices.FirstOrDefault(d => string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase));
            bool isSpdif = dev?.IsSpdif == true;
            bool isPhones = dev?.IsHeadphones == true;
            WindowsAudioHelper.SetDefaultOutputDevice(deviceId, unmuteIfSafe: isPhones, pinNonBtMicIfBt: true);
            LinkEngine.NotifyDefaultOutputChanged();
            if (isSpdif && Online)
            {
                var uri = SonosUpnpClient.OpticalUri(Client.Rincon);
                await SendSoapSafe("/MediaRenderer/AVTransport/Control", "AVTransport", "SetAVTransportURI",
                    $"<InstanceID>0</InstanceID><CurrentURI>{uri}</CurrentURI><CurrentURIMetaData></CurrentURIMetaData>").ConfigureAwait(false);
                await SendSoapSafe("/MediaRenderer/AVTransport/Control", "AVTransport", "Play",
                    "<InstanceID>0</InstanceID><Speed>1</Speed>").ConfigureAwait(false);
            }
            await Task.Delay(140).ConfigureAwait(false);
            await RefreshAsync().ConfigureAwait(false);
        });
    }

    /// <summary>
    /// Pins an output to a role (device_role_spdif / device_role_speakers / device_role_headphones)
    /// so it is used whatever its name. A device has one role: pinning it removes it from the others.
    /// Headphones toggle (several pairs can be pinned). Takes effect at the next refresh, no restart.
    /// </summary>
    public void PinDeviceRole(string role, string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return;
        string id = deviceId.Trim();
        _ = Task.Run(async () =>
        {
            // While config.json is unreadable nothing is saved; the config banner already says why.
            BeamConfig.Update(c =>
            {
                c.DeviceRoleHeadphones ??= new();
                bool wasHeadphones = c.DeviceRoleHeadphones.Any(h => string.Equals(h, id, StringComparison.OrdinalIgnoreCase));
                if (string.Equals(c.DeviceRoleSpdif, id, StringComparison.OrdinalIgnoreCase)) c.DeviceRoleSpdif = "";
                if (string.Equals(c.DeviceRoleSpeakers, id, StringComparison.OrdinalIgnoreCase)) c.DeviceRoleSpeakers = "";
                c.DeviceRoleHeadphones.RemoveAll(h => string.Equals(h, id, StringComparison.OrdinalIgnoreCase));
                switch (role)
                {
                    case DeviceRolePolicy.Spdif: c.DeviceRoleSpdif = id; break;
                    case DeviceRolePolicy.Speakers: c.DeviceRoleSpeakers = id; break;
                    case DeviceRolePolicy.Headphones: if (!wasHeadphones) c.DeviceRoleHeadphones.Add(id); break;
                }
            });
            DeviceRoles.Invalidate();
            await RefreshAsync(fullOverride: true).ConfigureAwait(false);
        });
    }

    /// <summary>Clears every pinned device role, so all roles are detected by name again.</summary>
    public void ClearDeviceRoles()
    {
        _ = Task.Run(async () =>
        {
            BeamConfig.Update(c =>
            {
                c.DeviceRoleSpdif = "";
                c.DeviceRoleSpeakers = "";
                c.DeviceRoleHeadphones = new();
            });
            DeviceRoles.Invalidate();
            await RefreshAsync(fullOverride: true).ConfigureAwait(false);
        });
    }

    public void ToggleKeepAlive()
    {
        if (KeepAlive.IsWanted || KeepAlive.IsRunning)
        {
            KeepAlive.Disable();
        }
        else
        {
            var audio = PcAudio;
            var problem = KeepAlive.Enable(audio.SpdifConnected ? audio.SpdifDeviceId : "", audio.SpdifDeviceName);
            if (problem != null) PushStatusNote = "Optical keep-alive did not start: " + problem;
        }
        OnPropertyChanged(nameof(KeepAliveRunning));
        _ = RefreshAsync();
    }

    /// <summary>
    /// Keeps the optical keep-alive on the adapter this audio state found: stops it when the
    /// adapter is gone or replaced, starts it again when it is wanted and the adapter is back.
    /// Sets <see cref="WindowsAudioState.KeepAliveRunning"/> to the result.
    /// </summary>
    private void ReconcileKeepAlive(WindowsAudioState audio)
    {
        try
        {
            KeepAlive.Reconcile(audio.SpdifConnected ? audio.SpdifDeviceId : "", audio.SpdifDeviceName);
            audio.KeepAliveRunning = KeepAlive.IsRunning;
        }
        catch { }
    }

    /// <summary>
    /// Sends one SOAP command; never throws. On failure (UPnP fault, timeout, speaker offline) the
    /// failure is logged, <paramref name="rollback"/> undoes the optimistic UI change and a short note
    /// names <paramref name="what"/> (default: the action). Returns whether the speaker accepted it.
    /// </summary>
    private async Task<bool> SendSoapSafe(string path, string service, string action, string body,
        string? what = null, Action? rollback = null, bool report = true)
    {
        try
        {
            await Client.SoapAsync(path, service, action, body).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            if (report) ReportSpeakerFailure(what ?? action, ex, rollback);
            else SpeakerErrorLog.Record(what ?? action, ex);
            return false;
        }
    }

    private void RaiseComputed()
    {
        OnPropertyChanged(nameof(ConnectionModeLabel));
        OnPropertyChanged(nameof(LiveBadgeText));
        OnPropertyChanged(nameof(HeaderSubtitle));
        OnPropertyChanged(nameof(LiveBadgeBrush));
        OnPropertyChanged(nameof(FooterTelemetry));
        OnPropertyChanged(nameof(RefreshGlyph));
        OnPropertyChanged(nameof(RefreshTooltip));
        OnPropertyChanged(nameof(HeaderGlyph));
        OnPropertyChanged(nameof(LocalStreamIp));
        OnPropertyChanged(nameof(PushSubtitle));
        OnPropertyChanged(nameof(PlayPauseGlyph));
        OnPropertyChanged(nameof(BeamQuickLabel));
        TrayNeedsUpdate?.Invoke();
    }

    private static string Capitalize(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        return char.ToUpperInvariant(s[0]) + s[1..].ToLowerInvariant();
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? prop = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
        return true;
    }

    private void OnPropertyChanged(string prop) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));

    public void Dispose()
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        _pollTimer.Stop();
        _meterTimer.Stop();
        StopPushWatcher();
        PixelAudioEngine.Dispose();
        LinkEngine.Dispose();
        KeepAlive.Dispose();
        StreamServer.Dispose();
    }
}
