using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace BeamCli;

/// <summary>
/// Console front end for BeamWin.exe's CLI (`BeamCli.exe --status`, `BeamCli.exe --vol +5`, ...).
/// BeamWin.exe is a GUI-subsystem program: shells start it without waiting, so its output lands after
/// the next prompt and %ERRORLEVEL% / $LASTEXITCODE never see its exit code. This console program
/// starts BeamWin.exe with the same arguments and redirected output, relays stdin/stdout/stderr,
/// waits for it and exits with its exit code. Ctrl+C, Ctrl+Break and closing the console end
/// BeamWin.exe too, so a `--push` stream never outlives the shell that started it.
/// </summary>
internal static class Program
{
    /// <summary>STATUS_CONTROL_C_EXIT, what Windows reports for a console program ended by Ctrl+C.</summary>
    private const int ControlCExit = unchecked((int)0xC000013A);

    private static int Main(string[] args)
    {
        string? exe = FindBeamWin();
        if (exe == null)
        {
            Console.Error.WriteLine("BeamCli: BeamWin.exe not found next to BeamCli.exe; set BEAMWIN_EXE to its full path.");
            return 1;
        }

        // With no arguments BeamWin.exe would open its window; BeamCli is for the CLI only.
        if (args.Length == 0) args = new[] { "--help" };

        bool inputRedirected = Console.IsInputRedirected;
        bool outputRedirected = Console.IsOutputRedirected;
        bool errorRedirected = Console.IsErrorRedirected;

        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            // Output is always redirected: BeamWin.exe then writes UTF-8 to the pipes instead of
            // attaching to this console after the shell has moved on.
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = inputRedirected,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Environment.CurrentDirectory,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        Process child;
        try
        {
            child = Process.Start(psi) ?? throw new InvalidOperationException("Process.Start returned null");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"BeamCli: could not start {exe}: {ex.Message}");
            return 1;
        }

        bool interrupted = false;
        void EndChild()
        {
            interrupted = true;
            try { if (!child.HasExited) child.Kill(entireProcessTree: true); } catch { }
        }
        using var sigInt = PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx => { ctx.Cancel = true; EndChild(); });
        using var sigQuit = PosixSignalRegistration.Create(PosixSignal.SIGQUIT, ctx => { ctx.Cancel = true; EndChild(); });
        using var sigHup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, _ => EndChild());
        using var sigTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, _ => EndChild());

        // Redirected output gets BeamWin's UTF-8 bytes unchanged (what piping BeamWin.exe itself gives);
        // a console gets text through Console.Out / Console.Error.
        Task stdout = outputRedirected
            ? CopyBytesAsync(child.StandardOutput.BaseStream, Console.OpenStandardOutput())
            : CopyTextAsync(child.StandardOutput, Console.Out);
        Task stderr = errorRedirected
            ? CopyBytesAsync(child.StandardError.BaseStream, Console.OpenStandardError())
            : CopyTextAsync(child.StandardError, Console.Error);
        if (inputRedirected)
        {
            // Not awaited: stdin may stay open after BeamWin.exe is done with it (e.g. a pipe from a
            // long-running MCP client); EOF closes BeamWin's stdin.
            _ = Task.Run(async () =>
            {
                try
                {
                    await Console.OpenStandardInput().CopyToAsync(child.StandardInput.BaseStream).ConfigureAwait(false);
                }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
                finally
                {
                    try { child.StandardInput.Close(); } catch { }
                }
            });
        }

        child.WaitForExit();
        try { Task.WaitAll(new[] { stdout, stderr }, TimeSpan.FromSeconds(5)); } catch (AggregateException) { }
        return interrupted ? ControlCExit : child.ExitCode;
    }

    /// <summary>BeamWin.exe next to this program, else $env:BEAMWIN_EXE.</summary>
    private static string? FindBeamWin()
    {
        string beside = Path.Combine(AppContext.BaseDirectory, "BeamWin.exe");
        if (File.Exists(beside)) return beside;
        string? fromEnv = Environment.GetEnvironmentVariable("BEAMWIN_EXE")?.Trim().Trim('"');
        return !string.IsNullOrEmpty(fromEnv) && File.Exists(fromEnv) ? Path.GetFullPath(fromEnv) : null;
    }

    private static async Task CopyBytesAsync(Stream from, Stream to)
    {
        var buffer = new byte[8192];
        int n;
        while ((n = await from.ReadAsync(buffer).ConfigureAwait(false)) > 0)
        {
            await to.WriteAsync(buffer.AsMemory(0, n)).ConfigureAwait(false);
            await to.FlushAsync().ConfigureAwait(false);
        }
    }

    private static async Task CopyTextAsync(StreamReader from, TextWriter to)
    {
        var buffer = new char[4096];
        int n;
        while ((n = await from.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) > 0)
        {
            to.Write(buffer, 0, n);
            to.Flush();
        }
    }
}
