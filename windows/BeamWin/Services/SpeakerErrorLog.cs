namespace BeamWin.Services;

/// <summary>
/// The last <see cref="MaxEntries"/> speaker commands that failed, from the window, the tray or an
/// agent, kept in memory only. beam_status and beam://status include them, so a diagnosis can see
/// what the speaker refused instead of guessing from the current state.
/// </summary>
public static class SpeakerErrorLog
{
    public const int MaxEntries = 20;

    public sealed record Entry(DateTime Utc, string What, string Reason);

    private static readonly Queue<Entry> Entries = new();

    /// <summary>Records a failure and returns its short reason ("UPnP error 402", "timeout", ...).</summary>
    public static string Record(string what, Exception ex)
    {
        var reason = Describe(ex);
        lock (Entries)
        {
            Entries.Enqueue(new Entry(DateTime.UtcNow, what, reason));
            while (Entries.Count > MaxEntries) Entries.Dequeue();
        }
        return reason;
    }

    public static IReadOnlyList<Entry> Snapshot()
    {
        lock (Entries) return Entries.ToArray();
    }

    /// <summary>Snapshot shaped for JSON (newest last).</summary>
    public static object[] ForJson() =>
        Snapshot().Select(e => (object)new { utc = e.Utc.ToString("O"), what = e.What, reason = e.Reason }).ToArray();

    /// <summary>A short, user-facing reason for a failed speaker command.</summary>
    public static string Describe(Exception ex) => ex switch
    {
        SonosSoapException se when se.UpnpErrorCode is int code =>
            string.IsNullOrEmpty(se.UpnpErrorDescription) ? $"UPnP error {code}" : $"UPnP error {code} ({se.UpnpErrorDescription})",
        SonosSoapException se => $"HTTP {se.HttpStatus}",
        TimeoutException or OperationCanceledException => "timeout",
        System.Net.Sockets.SocketException se => se.SocketErrorCode switch
        {
            System.Net.Sockets.SocketError.ConnectionRefused => "connection refused",
            System.Net.Sockets.SocketError.HostUnreachable or System.Net.Sockets.SocketError.NetworkUnreachable => "speaker unreachable",
            _ => "network error"
        },
        InvalidOperationException when ex.Message.Contains("not configured", StringComparison.OrdinalIgnoreCase) => "no speaker configured",
        _ => ex.Message
    };
}
