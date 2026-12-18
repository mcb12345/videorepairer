using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace VideoRepairer.Core.Ffmpeg;

public sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError)
{
    public bool Succeeded => ExitCode == 0;

    /// <summary>The last few stderr lines: where ffmpeg says what went wrong.</summary>
    public string ErrorTail(int lines = 6)
    {
        var all = StandardError.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join(Environment.NewLine, all.TakeLast(lines));
    }
}

public static class FfmpegRunner
{
    private const int MaxCapturedChars = 256 * 1024;

    /// <summary>Runs ffmpeg with progress reporting. <paramref name="onProgress"/> receives the output position.</summary>
    public static Task<ProcessResult> RunFfmpegAsync(
        string ffmpeg,
        IEnumerable<string> arguments,
        Action<TimeSpan>? onProgress = null,
        Func<Stream, CancellationToken, Task>? writeStdin = null,
        CancellationToken cancellationToken = default)
    {
        var args = new List<string> { "-hide_banner", "-y" };
        if (writeStdin is null) args.Add("-nostdin");
        if (onProgress is not null) args.AddRange(["-progress", "pipe:1", "-nostats"]);
        args.AddRange(arguments);

        Action<string>? onLine = onProgress is null ? null : line =>
        {
            // "out_time_us" is microseconds; older builds only have "out_time_ms", which is also microseconds.
            if ((line.StartsWith("out_time_us=", StringComparison.Ordinal) || line.StartsWith("out_time_ms=", StringComparison.Ordinal)) &&
                long.TryParse(line.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out long micros) && micros >= 0)
            {
                onProgress(TimeSpan.FromMicroseconds(micros));
            }
        };
        return RunAsync(ffmpeg, args, onLine, captureStdout: onProgress is null, writeStdin, cancellationToken);
    }

    public static async Task<ProcessResult> RunAsync(
        string executable,
        IEnumerable<string> arguments,
        Action<string>? onStdoutLine = null,
        bool captureStdout = true,
        Func<Stream, CancellationToken, Task>? writeStdin = null,
        CancellationToken cancellationToken = default)
    {
        var psi = new ProcessStartInfo(executable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = writeStdin is not null,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in arguments) psi.ArgumentList.Add(a);

        using var process = new Process { StartInfo = psi };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            onStdoutLine?.Invoke(e.Data);
            if (captureStdout) lock (stdout) stdout.AppendLine(e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (stderr)
            {
                stderr.AppendLine(e.Data);
                // Keep the tail: that is where the reason for a failure is.
                if (stderr.Length > MaxCapturedChars) stderr.Remove(0, stderr.Length - MaxCapturedChars / 2);
            }
        };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        // Feed stdin on its own task; if the process exits early the pipe breaks, which is its failure to report, not ours.
        Task stdinTask = writeStdin is null ? Task.CompletedTask : Task.Run(async () =>
        {
            try
            {
                await writeStdin(process.StandardInput.BaseStream, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
            }
            finally
            {
                try { process.StandardInput.Close(); } catch (IOException) { }
            }
        }, CancellationToken.None);

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }

        await stdinTask.ConfigureAwait(false);
        return new ProcessResult(process.ExitCode, stdout.ToString(), stderr.ToString());
    }
}
