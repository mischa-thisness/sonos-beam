using System.IO;
using System.Net.Sockets;
using System.Text;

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
}

/// <summary>
/// The speaker answered with an HTTP error, usually a UPnP SOAP fault (HTTP 500 with an
/// <c>&lt;errorCode&gt;</c>, for example 402 invalid args or 701 transition not available).
/// </summary>
public sealed class SonosSoapException : Exception
{
    public string Action { get; }
    public int HttpStatus { get; }
    public int? UpnpErrorCode { get; }
    public string? UpnpErrorDescription { get; }

    public SonosSoapException(string action, int httpStatus, int? upnpErrorCode, string? upnpErrorDescription = null)
        : base($"Sonos rejected {action}: HTTP {httpStatus}" +
               (upnpErrorCode is int c ? $", UPnP error {c}" : "") +
               (string.IsNullOrEmpty(upnpErrorDescription) ? "" : $" ({upnpErrorDescription})"))
    {
        Action = action;
        HttpStatus = httpStatus;
        UpnpErrorCode = upnpErrorCode;
        UpnpErrorDescription = upnpErrorDescription;
    }
}

public sealed class SonosUpnpClient
{
    public string Ip { get; set; }
    public string Rincon { get; set; }

    /// <summary>
    /// Largest speaker response accepted (headers and body). Real Sonos replies are a few KB to a
    /// few hundred KB; anything on the LAN can answer on :1400, so the read is capped instead of
    /// buffering whatever is sent until the timeout. The whole exchange is bounded by the timeout.
    /// </summary>
    public const int MaxResponseBytes = 1024 * 1024;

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
        CancellationToken ct = default,
        string? soapAction = null)
    {
        if (string.IsNullOrWhiteSpace(Ip))
            throw new InvalidOperationException("Sonos speaker IP is not configured.");

        string what = soapAction ?? $"{method} {path}";
        using var tcp = new TcpClient();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);

        try
        {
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

            // Read until the speaker closes the connection or the declared body is complete. A read
            // timeout is an error: a cut-off body must never be mistaken for a full reply.
            using var ms = new MemoryStream();
            var buf = new byte[4096];
            while (true)
            {
                int n = await stream.ReadAsync(buf, cts.Token).ConfigureAwait(false);
                if (n <= 0) break;
                if (ms.Length + n > MaxResponseBytes)
                    throw new InvalidDataException($"Sonos response from {Ip} exceeds {MaxResponseBytes / 1024} KB.");
                ms.Write(buf, 0, n);
                if (ResponseComplete(ms.GetBuffer(), (int)ms.Length)) break;
            }

            var raw = ms.ToArray();
            var (status, text) = ParseResponse(raw, Ip);
            if (status is < 200 or > 299)
            {
                var (code, desc) = ParseUpnpError(text);
                throw new SonosSoapException(what, status, code, desc);
            }
            return text;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Sonos speaker {Ip} did not answer {what} within {timeoutMs} ms.");
        }
    }

    /// <summary>
    /// Splits a raw HTTP/1.x response into its status code and decoded body. Throws
    /// <see cref="InvalidDataException"/> when there is no complete status line and header block.
    /// </summary>
    internal static (int Status, string Body) ParseResponse(byte[] raw, string from = "speaker")
    {
        int sepIdx = FindHeaderEnd(raw);
        if (sepIdx < 0)
            throw new InvalidDataException($"Incomplete HTTP response from {from} ({raw.Length} bytes).");

        var headerText = Encoding.ASCII.GetString(raw, 0, sepIdx);
        int lineEnd = headerText.IndexOf("\r\n", StringComparison.Ordinal);
        var statusLine = lineEnd >= 0 ? headerText[..lineEnd] : headerText;
        var parts = statusLine.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || !parts[0].StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase) ||
            !int.TryParse(parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int status))
            throw new InvalidDataException($"Malformed HTTP status line from {from}.");

        var bodyOffset = sepIdx + 4;
        var bodyLen = raw.Length - bodyOffset;
        if (headerText.Contains("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase) &&
            headerText.Contains("chunked", StringComparison.OrdinalIgnoreCase))
        {
            var decoded = DecodeChunkedBytes(raw.AsSpan(bodyOffset, bodyLen));
            return (status, Encoding.UTF8.GetString(decoded));
        }
        return (status, Encoding.UTF8.GetString(raw, bodyOffset, bodyLen));
    }

    /// <summary>
    /// The UPnP error of a SOAP fault body (<c>&lt;errorCode&gt;</c> and <c>&lt;errorDescription&gt;</c>), or nulls.
    /// </summary>
    internal static (int? Code, string? Description) ParseUpnpError(string body)
    {
        int? code = int.TryParse(XmlTag("errorCode", body), out var c) ? c : null;
        var desc = XmlTag("errorDescription", body);
        return (code, string.IsNullOrWhiteSpace(desc) ? null : LanText.Sanitize(desc, "", 200));
    }

    /// <summary>
    /// True once <paramref name="len"/> bytes hold the whole response: headers plus Content-Length
    /// bytes, or the terminating chunk of a chunked body. Speakers that ignore Connection: close
    /// then do not run into the read timeout.
    /// </summary>
    private static bool ResponseComplete(byte[] data, int len)
    {
        int sep = -1;
        for (int i = 0; i + 3 < len; i++)
        {
            if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n') { sep = i; break; }
        }
        if (sep < 0) return false;
        var headerText = Encoding.ASCII.GetString(data, 0, sep);
        int bodyLen = len - (sep + 4);
        foreach (var line in headerText.Split("\r\n"))
        {
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(line["Content-Length:".Length..].Trim(), out int cl) && cl >= 0)
                return bodyLen >= cl;
            if (line.StartsWith("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase) &&
                line.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                return bodyLen >= 5 && data[len - 5] == '0' && data[len - 4] == '\r' && data[len - 3] == '\n' &&
                       data[len - 2] == '\r' && data[len - 1] == '\n' && (bodyLen == 5 || data[len - 6] == '\n');
        }
        return false;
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
            ct,
            action);
    }

    public async Task<BeamStateSnapshot> PollSnapshotAsync(bool full = true, CancellationToken ct = default)
    {
        var snap = new BeamStateSnapshot { Rincon = Rincon, IsFullPoll = full };
        string zp;
        try
        {
            zp = await GetAsync("/status/zp", 1500, ct).ConfigureAwait(false);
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
        snap.RoomName = LanText.Sanitize(XmlTag("ZoneName", zp), snap.RoomName);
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
            snap.AudioInLabel = DecodeHtAudioIn(htCode);
        }

        async Task<string?> TrySoap(string path, string svc, string act, string body = "")
        {
            try { return await SoapAsync(path, svc, act, body, 1800, ct).ConfigureAwait(false); }
            catch { return null; }
        }

        var tVol = TrySoap("/MediaRenderer/RenderingControl/Control", "RenderingControl", "GetVolume", "<InstanceID>0</InstanceID><Channel>Master</Channel>");
        var tMut = TrySoap("/MediaRenderer/RenderingControl/Control", "RenderingControl", "GetMute", "<InstanceID>0</InstanceID><Channel>Master</Channel>");

        if (!full)
        {
            await Task.WhenAll(tVol, tMut).ConfigureAwait(false);
            if (tVol.Result != null && int.TryParse(XmlTag("CurrentVolume", tVol.Result), out var lv)) snap.Volume = lv;
            if (tMut.Result != null) snap.Muted = XmlTag("CurrentMute", tMut.Result) == "1";
            return snap;
        }

        // Run all secondary SOAP reads in parallel for snappy <40ms full refresh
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

        if (tTi.Result != null) snap.TransportState = XmlTag("CurrentTransportState", tTi.Result) ?? snap.TransportState;
        if (tMi.Result != null)
        {
            snap.CurrentUri = XmlTag("CurrentURI", tMi.Result) ?? "";
            snap.IsTvSource = snap.CurrentUri.StartsWith("x-sonos-htastream:", StringComparison.OrdinalIgnoreCase);
        }
        if (tSl.Result != null) snap.SleepTimer = XmlTag("RemainingSleepTimerDuration", tSl.Result) ?? "";
        if (tVol.Result != null && int.TryParse(XmlTag("CurrentVolume", tVol.Result), out var v)) snap.Volume = v;
        if (tMut.Result != null) snap.Muted = XmlTag("CurrentMute", tMut.Result) == "1";
        if (tBas.Result != null && int.TryParse(XmlTag("CurrentBass", tBas.Result), out var b)) snap.Bass = b;
        if (tTrb.Result != null && int.TryParse(XmlTag("CurrentTreble", tTrb.Result), out var tr)) snap.Treble = tr;
        if (tLou.Result != null) snap.Loudness = XmlTag("CurrentLoudness", tLou.Result) == "1";
        if (tDel.Result != null && int.TryParse(XmlTag("CurrentValue", tDel.Result), out var dl)) snap.DialogSync = dl;
        if (tNgt.Result != null) snap.NightMode = XmlTag("CurrentValue", tNgt.Result) == "1";
        if (tSpc.Result != null) snap.SpeechEnhancement = XmlTag("CurrentValue", tSpc.Result) == "1";
        if (tHgt.Result != null && int.TryParse(XmlTag("CurrentValue", tHgt.Result), out var h)) snap.HeightLevel = h;
        if (tLed.Result != null) snap.LedOn = XmlTag("CurrentLEDState", tLed.Result) == "On";
        if (tBtn.Result != null) snap.ButtonsLocked = XmlTag("CurrentButtonLockState", tBtn.Result) == "On";
        if (tAut.Result != null) snap.TvAutoplay = !string.IsNullOrWhiteSpace(XmlTag("RoomUUID", tAut.Result));
        if (tIrr.Result != null) snap.IrRepeaterOn = XmlTag("CurrentIRRepeaterState", tIrr.Result) == "On";
        if (tIrl.Result != null) snap.IrLedFeedbackOn = XmlTag("LEDFeedbackState", tIrl.Result) == "On";

        return snap;
    }

    /// <summary>
    /// Escapes a value for a SOAP or DIDL body. Every value interpolated into a SOAP body goes
    /// through this, including the speaker's RINCON, which comes from the LAN or config.json.
    /// </summary>
    public static string XmlEscape(string? s) =>
        (s ?? "").Replace("&", "&amp;")
         .Replace("<", "&lt;")
         .Replace(">", "&gt;")
         .Replace("\"", "&quot;")
         .Replace("'", "&apos;");

    /// <summary>The optical (TV) input URI of the speaker <paramref name="rincon"/>, already XML-escaped for a SOAP body.</summary>
    public static string OpticalUri(string? rincon) => XmlEscape($"x-sonos-htastream:{rincon}:spdif");

    /// <summary>True for a Sonos sleep-timer duration (H:MM:SS or HH:MM:SS).</summary>
    public static bool IsSleepDuration(string? s) =>
        s != null && System.Text.RegularExpressions.Regex.IsMatch(s, "^[0-9]{1,2}:[0-5][0-9]:[0-5][0-9]$");

    public static string? XmlTag(string tag, string xml)
    {
        var open = $"<{tag}>";
        var close = $"</{tag}>";
        var s = xml.IndexOf(open, StringComparison.Ordinal);
        if (s < 0) return null;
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
