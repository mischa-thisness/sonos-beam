using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace BeamWin.Services;

public sealed record AudioRenderDeviceInfo(
    string Id,
    string Name,
    string ShortName,
    bool IsDefault,
    bool IsSpdif,
    bool IsHeadphones,
    bool IsSpeakers,
    bool IsBluetooth,
    bool IsHfpHandsFree,
    bool IsVirtual);

public sealed class WindowsAudioState
{
    public string DefaultOutputId { get; set; } = "";
    public string DefaultOutputName { get; set; } = "Unknown";
    public int DefaultVolumePercent { get; set; } = 50;
    public bool DefaultMuted { get; set; }
    public bool DefaultIsBluetooth { get; set; }
    public bool SpdifConnected { get; set; }
    public string SpdifDeviceId { get; set; } = "";
    public string SpdifDeviceName { get; set; } = "";
    public int SpdifSampleRate { get; set; } = 48000;
    public int SpdifBits { get; set; } = 24;
    public string SpeakersDeviceId { get; set; } = "";
    public string SpeakersDeviceName { get; set; } = "";
    public bool HasHeadphones { get; set; }
    public string HeadphonesDeviceId { get; set; } = "";
    public string HeadphonesDeviceName { get; set; } = "";
    public bool HasVirtualCable { get; set; }
    public string VirtualCableDeviceId { get; set; } = "";
    public string VirtualCableDeviceName { get; set; } = "";
    public bool KeepAliveRunning { get; set; }
    public List<AudioRenderDeviceInfo> RenderDevices { get; set; } = new();

    public bool IsBeamSelected =>
        !string.IsNullOrEmpty(SpdifDeviceId)
            ? string.Equals(DefaultOutputId, SpdifDeviceId, StringComparison.OrdinalIgnoreCase)
            : IsSpdifName(DefaultOutputName);

    public bool IsSpeakersSelected =>
        !string.IsNullOrEmpty(SpeakersDeviceId) &&
        string.Equals(DefaultOutputId, SpeakersDeviceId, StringComparison.OrdinalIgnoreCase);

    public bool IsHeadphonesSelected =>
        (!string.IsNullOrEmpty(HeadphonesDeviceId) &&
         string.Equals(DefaultOutputId, HeadphonesDeviceId, StringComparison.OrdinalIgnoreCase)) ||
        (!IsBeamSelected && !IsSpeakersSelected && !IsVirtualCableSelected && IsHeadphoneName(DefaultOutputName));

    public bool IsVirtualCableSelected =>
        !string.IsNullOrEmpty(VirtualCableDeviceId) &&
        string.Equals(DefaultOutputId, VirtualCableDeviceId, StringComparison.OrdinalIgnoreCase);

    public string DefaultShortName => ShortenDeviceName(DefaultOutputName);

    internal static bool IsSpdifName(string name)
    {
        var n = name.ToLowerInvariant();
        return n.Contains("spdif") || n.Contains("s/pdif") || n.Contains("optical") || n.Contains("toslink") || n.Contains("digital audio") || n.Contains("sonos") || n.Contains("beam");
    }

    internal static bool IsVirtualCableName(string name)
    {
        var n = name.ToLowerInvariant();
        return n.Contains("cable input") || n.Contains("vb-audio virtual cable") || n.Contains("vb-audio hi-fi cable") || n.Contains("blackhole");
    }

    internal static bool IsVirtualOrMirrorName(string name)
    {
        var n = name.ToLowerInvariant();
        return IsVirtualCableName(name) ||
               n.Contains("steam streaming") ||
               n.Contains("virtual") ||
               n.Contains("mirroring") ||
               n.Contains("voicemeeter");
    }

    internal static bool IsHfpHandsFreeName(string name)
    {
        var n = name.ToLowerInvariant();
        return n.Contains("hands-free") || n.Contains("ag audio") || n.Contains(" hfp");
    }

    internal static bool IsBluetoothHeadphoneName(string name)
    {
        var n = name.ToLowerInvariant();
        return n.Contains("wh-1000") || n.Contains("wf-1000") || n.Contains("airpods") ||
               n.Contains("bluetooth") || n.Contains("bose") || n.Contains("beats") ||
               n.Contains("jabra") || n.Contains("shokz") || n.Contains("qudelix");
    }

    internal static bool IsHeadphoneName(string name)
    {
        var n = name.ToLowerInvariant();
        return n.Contains("headphone") || n.Contains("headset") || n.Contains("airpods") ||
               n.Contains("wh-1000") || n.Contains("wf-1000") || n.Contains("earbud") ||
               n.Contains("buds") || n.Contains("earphone") || n.Contains("bose") ||
               n.Contains("sennheiser") || n.Contains("beats") || n.Contains("jabra") ||
               n.Contains("shokz") || n.Contains("fiio") || n.Contains("qudelix") ||
               n.Contains("schiit") || n.Contains("audeze") || n.Contains("sundara") ||
               n.Contains("iem");
    }

    internal static bool IsSpeakerName(string name)
    {
        var n = name.ToLowerInvariant();
        if (IsVirtualOrMirrorName(name) || IsHeadphoneName(name) || IsSpdifName(name)) return false;
        return n.Contains("speaker") || n.Contains("realtek");
    }

    public static string ShortenDeviceName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Output";
        if (IsSpdifName(name)) return "Beam";
        if (IsVirtualCableName(name)) return "VB-Cable";
        var n = name.Trim();
        if (n.StartsWith("Headphones (", StringComparison.OrdinalIgnoreCase)) return "Headphones";
        if (n.StartsWith("Speakers (", StringComparison.OrdinalIgnoreCase) && n.Contains("Realtek", StringComparison.OrdinalIgnoreCase)) return "PC Speakers";
        int paren = n.IndexOf(" (", StringComparison.Ordinal);
        if (paren > 2)
        {
            string prefix = n[..paren].Trim();
            if (prefix.Length >= 3) return prefix;
        }
        return n.Length > 22 ? n[..22] + "…" : n;
    }
}

/// <summary>
/// Event-driven Win32 CoreAudio device watcher (IMMNotificationClient).
/// Zero polling overhead: fires instantaneously whenever Windows default output changes
/// or audio hardware (Headphones, Bluetooth, USB SPDIF) is plugged/unplugged.
/// </summary>
public sealed class AudioDeviceWatcher : IMMNotificationClient, IDisposable
{
    private readonly MMDeviceEnumerator? _enumerator;
    private bool _disposed;

    public event Action<string>? DefaultRenderDeviceChanged;
    public event Action? DevicesChanged;

    public AudioDeviceWatcher()
    {
        try
        {
            _enumerator = new MMDeviceEnumerator();
            _enumerator.RegisterEndpointNotificationCallback(this);
        }
        catch { }
    }

    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (flow == DataFlow.Render && (role == Role.Multimedia || role == Role.Console))
        {
            try { DefaultRenderDeviceChanged?.Invoke(defaultDeviceId ?? ""); } catch { }
        }
    }

    public void OnDeviceStateChanged(string deviceId, DeviceState newState)
    {
        try { DevicesChanged?.Invoke(); } catch { }
    }

    public void OnDeviceAdded(string pwstrDeviceId)
    {
        try { DevicesChanged?.Invoke(); } catch { }
    }

    public void OnDeviceRemoved(string deviceId)
    {
        try { DevicesChanged?.Invoke(); } catch { }
    }

    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _enumerator?.UnregisterEndpointNotificationCallback(this); } catch { }
        try { _enumerator?.Dispose(); } catch { }
    }
}

public static class WindowsAudioHelper
{
    private const int eRender = 0;
    private const int eCapture = 1;
    private const int eConsole = 0;
    private const int eMultimedia = 1;
    private const int eCommunications = 2;
    private const uint DEVICE_STATE_ACTIVE = 0x00000001;
    private const uint STGM_READ = 0x00000000;
    private const uint CLSCTX_ALL = 23;

    private static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid CLSID_PolicyConfigClient = new("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9");
    private static readonly Guid IID_IAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");

    private static NativePropertyKey PKEY_Device_FriendlyName = new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14);
    private static NativePropertyKey PKEY_AudioEngine_DeviceFormat = new(new Guid("F19F064D-082C-4E27-BC73-6882A1BB8E4C"), 0);

    public static WindowsAudioState Inspect(bool keepAliveRunning)
    {
        var st = new WindowsAudioState { KeepAliveRunning = keepAliveRunning };
        try
        {
            var enumType = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator);
            if (enumType == null) return st;
            var enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumType)!;

            try
            {
                if (enumerator.GetDefaultAudioEndpoint(eRender, eMultimedia, out var defDev) == 0 && defDev != null)
                {
                    try
                    {
                        defDev.GetId(out var defId);
                        st.DefaultOutputId = defId ?? "";
                        st.DefaultOutputName = GetFriendlyName(defDev) ?? "Unknown";
                        st.DefaultIsBluetooth = WindowsAudioState.IsBluetoothHeadphoneName(st.DefaultOutputName);
                        var (volPct, isMuted) = ReadEndpointVolume(defDev);
                        st.DefaultVolumePercent = volPct;
                        st.DefaultMuted = isMuted;
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(defDev);
                    }
                }
            }
            catch { }

            if (enumerator.EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE, out var col) == 0 && col != null)
            {
                try
                {
                    col.GetCount(out var count);
                    string? fallbackSpeakerId = null;
                    string? fallbackSpeakerName = null;
                    var headphoneCandidates = new List<AudioRenderDeviceInfo>();

                    for (uint i = 0; i < count; i++)
                    {
                        if (col.Item(i, out var dev) != 0 || dev == null) continue;
                        try
                        {
                            dev.GetId(out var id);
                            var name = GetFriendlyName(dev) ?? "";
                            if (string.IsNullOrEmpty(id)) continue;

                            bool isDefault = string.Equals(id, st.DefaultOutputId, StringComparison.OrdinalIgnoreCase);
                            bool isSpdif = WindowsAudioState.IsSpdifName(name);
                            bool isVcab = WindowsAudioState.IsVirtualCableName(name);
                            bool isVirt = WindowsAudioState.IsVirtualOrMirrorName(name);
                            bool isHfp = WindowsAudioState.IsHfpHandsFreeName(name);
                            bool isBt = WindowsAudioState.IsBluetoothHeadphoneName(name) || isHfp;
                            bool isHp = !isSpdif && !isVirt && WindowsAudioState.IsHeadphoneName(name);
                            bool isSpk = WindowsAudioState.IsSpeakerName(name);

                            var info = new AudioRenderDeviceInfo(
                                Id: id,
                                Name: name,
                                ShortName: WindowsAudioState.ShortenDeviceName(name),
                                IsDefault: isDefault,
                                IsSpdif: isSpdif,
                                IsHeadphones: isHp,
                                IsSpeakers: isSpk,
                                IsBluetooth: isBt,
                                IsHfpHandsFree: isHfp,
                                IsVirtual: isVirt);
                            st.RenderDevices.Add(info);

                            if (isSpdif && !st.SpdifConnected)
                            {
                                st.SpdifConnected = true;
                                st.SpdifDeviceId = id;
                                st.SpdifDeviceName = name;
                                var (sr, bits) = GetDeviceFormat(dev);
                                if (sr > 0) st.SpdifSampleRate = sr;
                                if (bits > 0) st.SpdifBits = bits;
                            }
                            else if (isVcab && !st.HasVirtualCable)
                            {
                                st.HasVirtualCable = true;
                                st.VirtualCableDeviceId = id;
                                st.VirtualCableDeviceName = name;
                            }
                            else if (isHp)
                            {
                                headphoneCandidates.Add(info);
                            }
                            else if (isSpk && string.IsNullOrEmpty(st.SpeakersDeviceId))
                            {
                                st.SpeakersDeviceId = id;
                                st.SpeakersDeviceName = name;
                            }
                            else if (fallbackSpeakerId == null && !isVirt && !isSpdif && !isHfp)
                            {
                                fallbackSpeakerId = id;
                                fallbackSpeakerName = name;
                            }
                        }
                        finally
                        {
                            Marshal.ReleaseComObject(dev);
                        }
                    }

                    // Smart headphone ranking:
                    // 1. Currently selected non-HFP headphones
                    // 2. Non-HFP Stereo Bluetooth or Wired headphones (preferring Stereo A2DP over HFP Hands-Free!)
                    // 3. Fallback to any headphone candidate
                    var bestHp = headphoneCandidates
                        .OrderByDescending(h => !h.IsHfpHandsFree)
                        .ThenByDescending(h => h.IsDefault)
                        .ThenByDescending(h => h.IsBluetooth)
                        .FirstOrDefault();
                    if (bestHp != null)
                    {
                        st.HasHeadphones = true;
                        st.HeadphonesDeviceId = bestHp.Id;
                        st.HeadphonesDeviceName = bestHp.Name;
                    }

                    if (string.IsNullOrEmpty(st.SpeakersDeviceId) && fallbackSpeakerId != null)
                    {
                        st.SpeakersDeviceId = fallbackSpeakerId;
                        st.SpeakersDeviceName = fallbackSpeakerName ?? "PC Audio";
                    }

                    // Order RenderDevices nicely for UI menus: Beam -> Headphones -> PC Speakers -> Others -> Virtual
                    st.RenderDevices = st.RenderDevices
                        .Where(d => !d.IsHfpHandsFree)
                        .OrderBy(d => d.IsSpdif ? 0 : d.IsHeadphones ? 1 : d.IsSpeakers ? 2 : d.IsVirtual ? 4 : 3)
                        .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                }
                finally
                {
                    Marshal.ReleaseComObject(col);
                }
            }

            Marshal.ReleaseComObject(enumerator);
        }
        catch
        {
            // Non-fatal fallback
        }
        return st;
    }

    public static bool SetDefaultOutputDevice(string deviceId, bool unmuteIfSafe = false, bool pinNonBtMicIfBt = true)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return false;
        try
        {
            var policyType = Type.GetTypeFromCLSID(CLSID_PolicyConfigClient);
            if (policyType == null) return false;
            var policy = (IPolicyConfig)Activator.CreateInstance(policyType)!;
            try
            {
                policy.SetDefaultEndpoint(deviceId, eConsole);
                policy.SetDefaultEndpoint(deviceId, eMultimedia);
                policy.SetDefaultEndpoint(deviceId, eCommunications);
            }
            finally
            {
                Marshal.ReleaseComObject(policy);
            }

            if (unmuteIfSafe || pinNonBtMicIfBt)
            {
                var enumType = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator);
                if (enumType != null)
                {
                    var enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumType)!;
                    try
                    {
                        if (enumerator.GetDefaultAudioEndpoint(eRender, eMultimedia, out var defDev) == 0 && defDev != null)
                        {
                            try
                            {
                                var name = GetFriendlyName(defDev) ?? "";
                                if (unmuteIfSafe)
                                {
                                    var (vol, muted) = ReadEndpointVolume(defDev);
                                    if (muted && vol <= 75)
                                    {
                                        WriteEndpointMute(defDev, false);
                                    }
                                }
                                if (pinNonBtMicIfBt && WindowsAudioState.IsBluetoothHeadphoneName(name))
                                {
                                    PinNonBluetoothCaptureMic(enumerator);
                                }
                            }
                            finally
                            {
                                Marshal.ReleaseComObject(defDev);
                            }
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(enumerator);
                    }
                }
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// AudioGuard protection: when switching playback to Bluetooth headphones (WH-1000XM4, AirPods),
    /// ensure default capture stays pinned to a non-Bluetooth Realtek mic so A2DP stereo never drops to 16 kHz HFP.
    /// </summary>
    private static void PinNonBluetoothCaptureMic(IMMDeviceEnumerator enumerator)
    {
        try
        {
            if (enumerator.GetDefaultAudioEndpoint(eCapture, eCommunications, out var curMic) == 0 && curMic != null)
            {
                string curName = GetFriendlyName(curMic) ?? "";
                Marshal.ReleaseComObject(curMic);
                if (!WindowsAudioState.IsBluetoothHeadphoneName(curName) && !WindowsAudioState.IsHfpHandsFreeName(curName))
                    return; // already non-BT
            }

            if (enumerator.EnumAudioEndpoints(eCapture, DEVICE_STATE_ACTIVE, out var col) != 0 || col == null) return;
            try
            {
                col.GetCount(out var count);
                string? bestMicId = null;
                for (uint i = 0; i < count; i++)
                {
                    if (col.Item(i, out var mic) != 0 || mic == null) continue;
                    try
                    {
                        mic.GetId(out var id);
                        string name = GetFriendlyName(mic) ?? "";
                        if (string.IsNullOrEmpty(id)) continue;
                        if (WindowsAudioState.IsBluetoothHeadphoneName(name) || WindowsAudioState.IsHfpHandsFreeName(name))
                            continue;
                        if (name.Contains("realtek", StringComparison.OrdinalIgnoreCase))
                        {
                            bestMicId = id;
                            break;
                        }
                        bestMicId ??= id;
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(mic);
                    }
                }

                if (!string.IsNullOrEmpty(bestMicId))
                {
                    var policyType = Type.GetTypeFromCLSID(CLSID_PolicyConfigClient);
                    if (policyType != null)
                    {
                        var policy = (IPolicyConfig)Activator.CreateInstance(policyType)!;
                        try
                        {
                            policy.SetDefaultEndpoint(bestMicId, eConsole);
                            policy.SetDefaultEndpoint(bestMicId, eMultimedia);
                            policy.SetDefaultEndpoint(bestMicId, eCommunications);
                        }
                        finally
                        {
                            Marshal.ReleaseComObject(policy);
                        }
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(col);
            }
        }
        catch { }
    }

    public static (int VolumePercent, bool Muted) GetDefaultOutputVolume()
    {
        try
        {
            var enumType = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator);
            if (enumType == null) return (50, false);
            var enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumType)!;
            try
            {
                if (enumerator.GetDefaultAudioEndpoint(eRender, eMultimedia, out var defDev) == 0 && defDev != null)
                {
                    try { return ReadEndpointVolume(defDev); }
                    finally { Marshal.ReleaseComObject(defDev); }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(enumerator);
            }
        }
        catch { }
        return (50, false);
    }

    public static bool SetDefaultOutputVolume(int percent)
    {
        float scalar = Math.Clamp(percent, 0, 100) / 100.0f;
        try
        {
            var enumType = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator);
            if (enumType == null) return false;
            var enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumType)!;
            try
            {
                if (enumerator.GetDefaultAudioEndpoint(eRender, eMultimedia, out var defDev) == 0 && defDev != null)
                {
                    try
                    {
                        var iid = IID_IAudioEndpointVolume;
                        if (defDev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out var obj) == 0 && obj is IAudioEndpointVolume epv)
                        {
                            try
                            {
                                var ctx = Guid.Empty;
                                epv.SetMasterVolumeLevelScalar(scalar, ref ctx);
                                return true;
                            }
                            finally
                            {
                                Marshal.ReleaseComObject(epv);
                            }
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(defDev);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(enumerator);
            }
        }
        catch { }
        return false;
    }

    public static bool SetDefaultOutputMute(bool muted)
    {
        try
        {
            var enumType = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator);
            if (enumType == null) return false;
            var enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumType)!;
            try
            {
                if (enumerator.GetDefaultAudioEndpoint(eRender, eMultimedia, out var defDev) == 0 && defDev != null)
                {
                    try { return WriteEndpointMute(defDev, muted); }
                    finally { Marshal.ReleaseComObject(defDev); }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(enumerator);
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// Forces a specific render endpoint (e.g., VB-Cable CABLE Input) to unity 0 dB (100%, unmuted)
    /// without altering the system default output — 1:1 parity with macOS BlackHole 2ch unity enforcement.
    /// </summary>
    public static bool SetDeviceUnityVolume(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return false;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var dev = enumerator.GetDevice(deviceId);
            if (dev?.AudioEndpointVolume == null) return false;
            dev.AudioEndpointVolume.Mute = false;
            dev.AudioEndpointVolume.MasterVolumeLevelScalar = 1.0f;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Reads the live hardware/CoreAudio peak meter (0.0..1.0) on a specific render endpoint.
    /// Used by Auto-Optical Recovery to detect active playback headed for USB SPDIF while Sonos is STOPPED.
    /// </summary>
    public static float GetDevicePeakLevel(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return 0f;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var dev = enumerator.GetDevice(deviceId);
            return dev?.AudioMeterInformation?.MasterPeakValue ?? 0f;
        }
        catch
        {
            return 0f;
        }
    }

    private static (int VolumePercent, bool Muted) ReadEndpointVolume(IMMDevice dev)
    {
        try
        {
            var iid = IID_IAudioEndpointVolume;
            if (dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out var obj) == 0 && obj is IAudioEndpointVolume epv)
            {
                try
                {
                    epv.GetMasterVolumeLevelScalar(out float scalar);
                    epv.GetMute(out bool muted);
                    return ((int)Math.Round(Math.Clamp(scalar, 0f, 1f) * 100.0f), muted);
                }
                finally
                {
                    Marshal.ReleaseComObject(epv);
                }
            }
        }
        catch { }
        return (50, false);
    }

    private static bool WriteEndpointMute(IMMDevice dev, bool muted)
    {
        try
        {
            var iid = IID_IAudioEndpointVolume;
            if (dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out var obj) == 0 && obj is IAudioEndpointVolume epv)
            {
                try
                {
                    var ctx = Guid.Empty;
                    epv.SetMute(muted, ref ctx);
                    return true;
                }
                finally
                {
                    Marshal.ReleaseComObject(epv);
                }
            }
        }
        catch { }
        return false;
    }

    private static string? GetFriendlyName(IMMDevice dev)
    {
        try
        {
            if (dev.OpenPropertyStore(STGM_READ, out var store) != 0 || store == null) return null;
            try
            {
                var key = PKEY_Device_FriendlyName;
                if (store.GetValue(ref key, out var pv) == 0)
                {
                    try
                    {
                        if (pv.vt == 31 && pv.p != IntPtr.Zero) // VT_LPWSTR
                            return Marshal.PtrToStringUni(pv.p);
                    }
                    finally
                    {
                        PropVariantClear(ref pv);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(store);
            }
        }
        catch { }
        return null;
    }

    private static (int SampleRate, int Bits) GetDeviceFormat(IMMDevice dev)
    {
        try
        {
            if (dev.OpenPropertyStore(STGM_READ, out var store) != 0 || store == null) return (48000, 24);
            try
            {
                var key = PKEY_AudioEngine_DeviceFormat;
                if (store.GetValue(ref key, out var pv) == 0)
                {
                    try
                    {
                        if (pv.vt == 65 && pv.blobSize >= 18 && pv.blobData != IntPtr.Zero)
                        {
                            ushort formatTag = (ushort)Marshal.ReadInt16(pv.blobData, 0);
                            int sr = Marshal.ReadInt32(pv.blobData, 4);
                            short bits = Marshal.ReadInt16(pv.blobData, 14);
                            if (formatTag == 0xFFFE && pv.blobSize >= 22)
                            {
                                short validBits = Marshal.ReadInt16(pv.blobData, 18);
                                if (validBits > 0) bits = validBits;
                            }
                            return (sr, bits);
                        }
                    }
                    finally
                    {
                        PropVariantClear(ref pv);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(store);
            }
        }
        catch { }
        return (48000, 24);
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant pvar);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePropertyKey
    {
        public Guid fmtid;
        public uint pid;
        public NativePropertyKey(Guid g, uint p) { fmtid = g; pid = p; }
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public IntPtr p;
        [FieldOffset(8)] public int blobSize;
        [FieldOffset(16)] public IntPtr blobData;
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint dwStateMask, out IMMDeviceCollection ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint pcDevices);
        [PreserveSig] int Item(uint nDevice, out IMMDevice ppDevice);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        [PreserveSig] int OpenPropertyStore(uint stgmAccess, out IPropertyStore ppProperties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
        [PreserveSig] int GetState(out uint pdwState);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint cProps);
        [PreserveSig] int GetAt(uint iProp, out NativePropertyKey pkey);
        [PreserveSig] int GetValue(ref NativePropertyKey key, out PropVariant pv);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr pNotify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr pNotify);
        [PreserveSig] int GetChannelCount(out uint pnChannelCount);
        [PreserveSig] int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);
        [PreserveSig] int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);
        [PreserveSig] int GetMasterVolumeLevel(out float pfLevelDB);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float pfLevel);
        [PreserveSig] int SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext);
        [PreserveSig] int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid pguidEventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }

    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat(string pszDeviceName, IntPtr ppFormat);
        [PreserveSig] int GetDeviceFormat(string pszDeviceName, int bDefault, IntPtr ppFormat);
        [PreserveSig] int ResetDeviceFormat(string pszDeviceName);
        [PreserveSig] int SetDeviceFormat(string pszDeviceName, IntPtr pEndpointFormat, IntPtr mixFormat);
        [PreserveSig] int GetProcessingPeriod(string pszDeviceName, int bDefault, IntPtr pmftDefaultPeriod, IntPtr pmftMinimumPeriod);
        [PreserveSig] int SetProcessingPeriod(string pszDeviceName, IntPtr pmftPeriod);
        [PreserveSig] int GetShareMode(string pszDeviceName, IntPtr pMode);
        [PreserveSig] int SetShareMode(string pszDeviceName, IntPtr mode);
        [PreserveSig] int GetPropertyValue(string pszDeviceName, int bFxStore, IntPtr key, IntPtr pv);
        [PreserveSig] int SetPropertyValue(string pszDeviceName, int bFxStore, IntPtr key, IntPtr pv);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int role);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bVisible);
    }
}
