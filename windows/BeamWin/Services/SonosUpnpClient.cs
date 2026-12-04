using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Serialization;

namespace BeamWin.Services;

public sealed record EqPreset(
    string Id,
    string Name,
    string Glyph,
    int Bass,
    int Treble,
    int Height,
    bool Loudness,
    bool Night,
    bool Speech);

public sealed class BeamStateSnapshot
{
    public bool Online { get; set; }
    public string RoomName { get; set; } = "Beam";
    public string Firmware { get; set; } = "";
    public string DspVersion { get; set; } = "";
    public string Rincon { get; set; } = "";
    public string TransportState { get; set; } = "STOPPED";
    public string AudioInLabel { get; set; } = "Offline";
    public int? HtAudioInCode { get; set; }
    public bool IsTvSource { get; set; }
    public string CurrentUri { get; set; } = "";
    public int Volume { get; set; }
    public bool Muted { get; set; }
    public int Bass { get; set; }
    public int Treble { get; set; }
    public int HeightLevel { get; set; }
    public int DialogSync { get; set; }
    public bool Loudness { get; set; }
    public bool NightMode { get; set; }
    public bool SpeechEnhancement { get; set; }
    public bool LedOn { get; set; }
    public bool ButtonsLocked { get; set; }
    public bool IrRepeaterOn { get; set; }
    public bool IrLedFeedbackOn { get; set; }
    public bool TvAutoplay { get; set; }
    public string SleepTimer { get; set; } = "";
    public bool IsFullPoll { get; set; } = true;

    // Explicit presence flags so a timed-out/failed SOAP call never overwrites live state with 0/false
    [JsonIgnore] public bool HasVolume { get; set; }
    [JsonIgnore] public bool HasMuted { get; set; }
    [JsonIgnore] public bool HasTransport { get; set; }
    [JsonIgnore] public bool HasMedia { get; set; }
    [JsonIgnore] public bool HasSleepTimer { get; set; }
    [JsonIgnore] public bool HasBass { get; set; }
    [JsonIgnore] public bool HasTreble { get; set; }
    [JsonIgnore] public bool HasLoudness { get; set; }
    [JsonIgnore] public bool HasDialogSync { get; set; }
    [JsonIgnore] public bool HasNightMode { get; set; }
    [JsonIgnore] public bool HasSpeechEnhancement { get; set; }
    [JsonIgnore] public bool HasHeightLevel { get; set; }
    [JsonIgnore] public bool HasLedOn { get; set; }
    [JsonIgnore] public bool HasButtonsLocked { get; set; }
    [JsonIgnore] public bool HasTvAutoplay { get; set; }
    [JsonIgnore] public bool HasIrRepeaterOn { get; set; }
    [JsonIgnore] public bool HasIrLedFeedbackOn { get; set; }
}

public sealed class SonosUpnpClient
{
    public string Ip { get; set; }
    public string Rincon { get; set; }

    public SonosUpnpClient(string ip = "", string rincon = "")
    {
        Ip = ip;
        Rincon = rincon;
    }

    private async Task<string> SendHttpAsync(
        string method,
        string path,
        (string Key, string Value)[] headers,
        byte[]? body,
        int timeoutMs = 2000,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(Ip))
            throw new InvalidOperationException("Sonos speaker IP is not configured.");

        using var tcp = new TcpClient();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);

        await tcp.ConnectAsync(Ip, 1400, cts.Token).ConfigureAwait(false);
        tcp.NoDelay = true;

        using var stream = tcp.GetStream();
        var sb = new StringBuilder();
        sb.Append(method).Append(' ').Append(path).Append(" HTTP/1.1\r\n");
        sb.Append("Host: ").Append(Ip).Append(":1400\r\n");
        sb.Append("Connection: close\r\n");
        foreach (var (k, v) in headers)
        {
            sb.Append(k).Append(": ").Append(v).Append("\r\n");
        }
        if (body != null)
        {
            sb.Append("Content-Length: ").Append(body.Length).Append("\r\n");
        }
        sb.Append("\r\n");

        var headerBytes = Encoding.UTF8.GetBytes(sb.ToString());
        await stream.WriteAsync(headerBytes, cts.Token).ConfigureAwait(false);
        if (body is { Length: > 0 })
        {
            await stream.WriteAsync(body, cts.Token).ConfigureAwait(false);
        }
        await stream.FlushAsync(cts.Token).ConfigureAwait(false);

        using var ms = new MemoryStream();
        var buf = new byte[4096];
        while (true)
        {
            int n;
            try
            {
                n = await stream.ReadAsync(buf, cts.Token).ConfigureAwait(false);
            }
            catch
            {
                break;
            }
            if (n <= 0) break;
            ms.Write(buf, 0, n);
        }

        var raw = ms.ToArray();
        int sepIdx = FindHeaderEnd(raw);
        if (sepIdx < 0) return Encoding.UTF8.GetString(raw);

        var headerText = Encoding.ASCII.GetString(raw, 0, sepIdx);
        var bodyOffset = sepIdx + 4;
        var bodyLen = raw.Length - bodyOffset;
        if (headerText.Contains("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase) &&
            headerText.Contains("chunked", StringComparison.OrdinalIgnoreCase))
        {
            var decoded = DecodeChunkedBytes(raw.AsSpan(bodyOffset, bodyLen));
            return Encoding.UTF8.GetString(decoded);
        }
        return Encoding.UTF8.GetString(raw, bodyOffset, bodyLen);
    }

    private static int FindHeaderEnd(byte[] raw)
    {
        for (int i = 0; i + 3 < raw.Length; i++)
        {
            if (raw[i] == '\r' && raw[i + 1] == '\n' && raw[i + 2] == '\r' && raw[i + 3] == '\n')
                return i;
        }
        return -1;
    }

    private static byte[] DecodeChunkedBytes(ReadOnlySpan<byte> data)
    {
        using var outMs = new MemoryStream(data.Length);
        int pos = 0;
        while (pos < data.Length)
        {
            int lineEnd = -1;
            for (int i = pos; i + 1 < data.Length; i++)
            {
                if (data[i] == '\r' && data[i + 1] == '\n') { lineEnd = i; break; }
            }
            if (lineEnd < 0) break;

            var sizeLine = Encoding.ASCII.GetString(data.Slice(pos, lineEnd - pos)).Trim();
            int semi = sizeLine.IndexOf(';');
            if (semi >= 0) sizeLine = sizeLine[..semi].Trim();
            if (!int.TryParse(sizeLine, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out int chunkLen))
                return data.ToArray();
            if (chunkLen == 0) break;

            int chunkStart = lineEnd + 2;
            int avail = Math.Min(chunkLen, Math.Max(0, data.Length - chunkStart));
            if (avail > 0) outMs.Write(data.Slice(chunkStart, avail));
            pos = chunkStart + avail;
            if (pos + 2 <= data.Length && data[pos] == '\r' && data[pos + 1] == '\n') pos += 2;
        }
        return outMs.Length > 0 ? outMs.ToArray() : data.ToArray();
    }

    public Task<string> GetAsync(string path, int timeoutMs = 1800, CancellationToken ct = default) =>
        SendHttpAsync("GET", path, Array.Empty<(string, string)>(), null, timeoutMs, ct);

    public Task<string> SoapAsync(
        string path,
        string service,
        string action,
        string body = "",
        int timeoutMs = 2000,
        CancellationToken ct = default)
    {
        var xml =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
            "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
            "<s:Body>" +
            $"<u:{action} xmlns:u=\"urn:schemas-upnp-org:service:{service}:1\">{body}</u:{action}>" +
            "</s:Body>" +
            "</s:Envelope>";

        return SendHttpAsync(
            "POST",
            path,
            new[]
            {
                ("Content-Type", "text/xml; charset=\"utf-8\""),
                ("SOAPACTION", $"\"urn:schemas-upnp-org:service:{service}:1#{action}\"")
            },
            Encoding.UTF8.GetBytes(xml),
            timeoutMs,
            ct);
    }

    public async Task<BeamStateSnapshot> PollSnapshotAsync(bool full = true, bool includeTransport = false, CancellationToken ct = default)
    {
        var snap = new BeamStateSnapshot { Rincon = Rincon, IsFullPoll = full };
        string zp;
        try
        {
            zp = await GetAsync("/status/zp", 1800, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(zp) || !zp.Contains("<ZPSupportInfo", StringComparison.OrdinalIgnoreCase))
            {
                return snap;
            }
        }
        catch
        {
            return snap;
        }

        snap.Online = true;
        snap.RoomName = XmlTag("ZoneName", zp) ?? snap.RoomName;
        snap.Firmware = XmlTag("SoftwareVersion", zp) ?? snap.Firmware;
        snap.DspVersion = XmlTag("DspVersion", zp) ?? snap.DspVersion;
        var uid = XmlTag("LocalUID", zp);
        if (!string.IsNullOrWhiteSpace(uid))
        {
            Rincon = uid;
            snap.Rincon = uid;
        }
        if (int.TryParse(XmlTag("HTAudioInCode", zp), out var htCode))
        {
            snap.HtAudioInCode = htCode;
            snap.AudioInLabel = DecodeHtAudioIn(htCode);
        }

        // Bound concurrency to 6 in-flight sockets so Sonos's embedded HTTP server never drops requests under burst
        using var gate = new SemaphoreSlim(6, 6);
        async Task<string?> TrySoap(string path, string svc, string act, string body = "")
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try { return await SoapAsync(path, svc, act, body, 2200, ct).ConfigureAwait(false); }
            catch { return null; }
            finally { gate.Release(); }
        }

        var tVol = TrySoap("/MediaRenderer/RenderingControl/Control", "RenderingControl", "GetVolume", "<InstanceID>0</InstanceID><Channel>Master</Channel>");
        var tMut = TrySoap("/MediaRenderer/RenderingControl/Control", "RenderingControl", "GetMute", "<InstanceID>0</InstanceID><Channel>Master</Channel>");

        // Even on lightweight background polls, inspect AVTransport whenever Sonos reports Other Source (21)
        // or No Signal (0) or was previously off Optical so closed-flyout apps stay accurate and auto-recover.
        bool needTransport = full || includeTransport || snap.HtAudioInCode is 0 or 21;

        if (!full)
        {
            if (needTransport)
            {
                var tTiLite = TrySoap("/MediaRenderer/AVTransport/Control", "AVTransport", "GetTransportInfo", "<InstanceID>0</InstanceID>");
                var tMiLite = TrySoap("/MediaRenderer/AVTransport/Control", "AVTransport", "GetMediaInfo", "<InstanceID>0</InstanceID>");
                await Task.WhenAll(tVol, tMut, tTiLite, tMiLite).ConfigureAwait(false);
                if (tTiLite.Result != null && XmlTag("CurrentTransportState", tTiLite.Result) is string stLite)
                {
                    snap.TransportState = stLite;
                    snap.HasTransport = true;
                }
                if (tMiLite.Result != null && XmlTag("CurrentURI", tMiLite.Result) is string uriLite)
                {
                    snap.CurrentUri = uriLite;
                    snap.IsTvSource = uriLite.StartsWith("x-sonos-htastream:", StringComparison.OrdinalIgnoreCase);
                    snap.HasMedia = true;
                }
            }
            else
            {
                await Task.WhenAll(tVol, tMut).ConfigureAwait(false);
            }

            if (tVol.Result != null && int.TryParse(XmlTag("CurrentVolume", tVol.Result), out var lv))
            {
                snap.Volume = lv;
                snap.HasVolume = true;
            }
            if (tMut.Result != null && XmlTag("CurrentMute", tMut.Result) is string lm)
            {
                snap.Muted = lm == "1";
                snap.HasMuted = true;
            }
            return snap;
        }

        // Run secondary SOAP reads with bounded concurrency (6-way) for snappy, drop-free full refresh
        var tTi = TrySoap("/MediaRenderer/AVTransport/Control", "AVTransport", "GetTransportInfo", "<InstanceID>0</InstanceID>");
        var tMi = TrySoap("/MediaRenderer/AVTransport/Control", "AVTransport", "GetMediaInfo", "<InstanceID>0</InstanceID>");
        var tSl = TrySoap("/MediaRenderer/AVTransport/Control", "AVTransport", "GetRemainingSleepTimerDuration", "<InstanceID>0</InstanceID>");
        var tBas = TrySoap("/MediaRenderer/RenderingControl/Control", "RenderingControl", "GetBass", "<InstanceID>0</InstanceID>");
        var tTrb = TrySoap("/MediaRenderer/RenderingControl/Control", "RenderingControl", "GetTreble", "<InstanceID>0</InstanceID>");
        var tLou = TrySoap("/MediaRenderer/RenderingControl/Control", "RenderingControl", "GetLoudness", "<InstanceID>0</InstanceID><Channel>Master</Channel>");
        var tDel = TrySoap("/MediaRenderer/RenderingControl/Control", "RenderingControl", "GetEQ", "<InstanceID>0</InstanceID><EQType>AudioDelay</EQType>");
        var tNgt = TrySoap("/MediaRenderer/RenderingControl/Control", "RenderingControl", "GetEQ", "<InstanceID>0</InstanceID><EQType>NightMode</EQType>");
        var tSpc = TrySoap("/MediaRenderer/RenderingControl/Control", "RenderingControl", "GetEQ", "<InstanceID>0</InstanceID><EQType>DialogLevel</EQType>");
        var tHgt = TrySoap("/MediaRenderer/RenderingControl/Control", "RenderingControl", "GetEQ", "<InstanceID>0</InstanceID><EQType>HeightChannelLevel</EQType>");
        var tLed = TrySoap("/DeviceProperties/Control", "DeviceProperties", "GetLEDState");
        var tBtn = TrySoap("/DeviceProperties/Control", "DeviceProperties", "GetButtonLockState");
        var tAut = TrySoap("/DeviceProperties/Control", "DeviceProperties", "GetAutoplayRoomUUID", "<Source>TV</Source>");
        var tIrr = TrySoap("/HTControl/Control", "HTControl", "GetIRRepeaterState");
        var tIrl = TrySoap("/HTControl/Control", "HTControl", "GetLEDFeedbackState");

        await Task.WhenAll(tTi, tMi, tSl, tVol, tMut, tBas, tTrb, tLou, tDel, tNgt, tSpc, tHgt, tLed, tBtn, tAut, tIrr, tIrl)
            .ConfigureAwait(false);

        if (tTi.Result != null && XmlTag("CurrentTransportState", tTi.Result) is string ts) { snap.TransportState = ts; snap.HasTransport = true; }
        if (tMi.Result != null && XmlTag("CurrentURI", tMi.Result) is string curUri)
        {
            snap.CurrentUri = curUri;
            snap.IsTvSource = curUri.StartsWith("x-sonos-htastream:", StringComparison.OrdinalIgnoreCase);
            snap.HasMedia = true;
        }
        if (tSl.Result != null && XmlTag("RemainingSleepTimerDuration", tSl.Result) is string sl) { snap.SleepTimer = sl; snap.HasSleepTimer = true; }
        if (tVol.Result != null && int.TryParse(XmlTag("CurrentVolume", tVol.Result), out var v)) { snap.Volume = v; snap.HasVolume = true; }
        if (tMut.Result != null && XmlTag("CurrentMute", tMut.Result) is string mVal) { snap.Muted = mVal == "1"; snap.HasMuted = true; }
        if (tBas.Result != null && int.TryParse(XmlTag("CurrentBass", tBas.Result), out var b)) { snap.Bass = b; snap.HasBass = true; }
        if (tTrb.Result != null && int.TryParse(XmlTag("CurrentTreble", tTrb.Result), out var tr)) { snap.Treble = tr; snap.HasTreble = true; }
        if (tLou.Result != null && XmlTag("CurrentLoudness", tLou.Result) is string lou) { snap.Loudness = lou == "1"; snap.HasLoudness = true; }
        if (tDel.Result != null && int.TryParse(XmlTag("CurrentValue", tDel.Result), out var dl)) { snap.DialogSync = dl; snap.HasDialogSync = true; }
        if (tNgt.Result != null && XmlTag("CurrentValue", tNgt.Result) is string ngt) { snap.NightMode = ngt == "1"; snap.HasNightMode = true; }
        if (tSpc.Result != null && XmlTag("CurrentValue", tSpc.Result) is string spc) { snap.SpeechEnhancement = spc == "1"; snap.HasSpeechEnhancement = true; }
        if (tHgt.Result != null && int.TryParse(XmlTag("CurrentValue", tHgt.Result), out var h)) { snap.HeightLevel = h; snap.HasHeightLevel = true; }
        if (tLed.Result != null && XmlTag("CurrentLEDState", tLed.Result) is string led) { snap.LedOn = led == "On"; snap.HasLedOn = true; }
        if (tBtn.Result != null && XmlTag("CurrentButtonLockState", tBtn.Result) is string btn) { snap.ButtonsLocked = btn == "On"; snap.HasButtonsLocked = true; }
        if (tAut.Result != null && XmlTag("RoomUUID", tAut.Result) is string aut) { snap.TvAutoplay = !string.IsNullOrWhiteSpace(aut); snap.HasTvAutoplay = true; }
        if (tIrr.Result != null && XmlTag("CurrentIRRepeaterState", tIrr.Result) is string irr) { snap.IrRepeaterOn = irr == "On"; snap.HasIrRepeaterOn = true; }
        if (tIrl.Result != null && XmlTag("LEDFeedbackState", tIrl.Result) is string irl) { snap.IrLedFeedbackOn = irl == "On"; snap.HasIrLedFeedbackOn = true; }

        return snap;
    }

    public static string XmlEscape(string s) =>
        s.Replace("&", "&amp;")
         .Replace("<", "&lt;")
         .Replace(">", "&gt;")
         .Replace("\"", "&quot;");

    public static string? XmlTag(string tag, string xml)
    {
        var open = $"<{tag}>";
        var close = $"</{tag}>";
        var s = xml.IndexOf(open, StringComparison.Ordinal);
        if (s < 0)
        {
            if (xml.Contains($"<{tag}/>", StringComparison.Ordinal) || xml.Contains($"<{tag} />", StringComparison.Ordinal))
                return "";
            return null;
        }
        s += open.Length;
        var e = xml.IndexOf(close, s, StringComparison.Ordinal);
        if (e < 0) return null;
        return xml[s..e].Trim();
    }

    public static string DecodeHtAudioIn(int code) => code switch
    {
        0 => "No Signal",
        2 or 33554434 => "Stereo PCM 2.0",
        7 => "Dolby 2.0",
        18 or 33554450 => "Dolby 5.1",
        21 => "Other Source",
        22 or 33554454 => "Silence",
        50331650 => "LPCM 5.1",
        50331654 => "LPCM 7.1",
        83886098 or 117440530 or 150994962 => "Dolby Atmos",
        _ => $"Code {code}"
    };
}
