using System.Diagnostics;
using System.Text;

namespace TinadecTerminal.Probe;

public sealed record CommandRunResult(
    int ExitCode,
    string StdOut,
    string StdErr,
    bool TimedOut = false,
    bool NotFound = false);

public interface ICommandRunner
{
    Task<CommandRunResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null,
        IReadOnlyDictionary<string, string>? environment = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default);
}

public sealed class ProcessCommandRunner : ICommandRunner
{
    public async Task<CommandRunResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null,
        IReadOnlyDictionary<string, string>? environment = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var effectiveTimeout = timeout ?? TimeSpan.FromSeconds(15);
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        if (!string.IsNullOrWhiteSpace(workingDirectory))
            psi.WorkingDirectory = workingDirectory;

        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);

        // Always sanitize Version / Ice-Version when launching dotnet on Windows.
        if (string.Equals(Path.GetFileNameWithoutExtension(fileName), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            psi.Environment.Remove("Version");
            psi.Environment.Remove("Ice-Version");
        }

        if (environment is not null)
        {
            foreach (var (k, v) in environment)
                psi.Environment[k] = v;
        }

        using var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start())
                return new CommandRunResult(-1, string.Empty, "Failed to start process.", NotFound: true);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return new CommandRunResult(-1, string.Empty, $"Executable '{fileName}' not found.", NotFound: true);
        }

        var stdoutBuilder = new StringBuilder();
        var stderrBuilder = new StringBuilder();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(effectiveTimeout);

        var stdoutTask = ReadAllSafeAsync(process.StandardOutput, stdoutBuilder, timeoutCts.Token);
        var stderrTask = ReadAllSafeAsync(process.StandardError, stderrBuilder, timeoutCts.Token);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            return new CommandRunResult(process.ExitCode, stdoutBuilder.ToString().Trim(), stderrBuilder.ToString().Trim());
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            return new CommandRunResult(-1, stdoutBuilder.ToString().Trim(), "Command timed out.", TimedOut: true);
        }
    }

    private static async Task ReadAllSafeAsync(StreamReader reader, StringBuilder sb, CancellationToken ct)
    {
        try
        {
            var buffer = new char[4096];
            while (!ct.IsCancellationRequested)
            {
                var read = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                if (read <= 0) break;
                if (sb.Length < 262_144)
                    sb.Append(buffer, 0, Math.Min(read, 262_144 - sb.Length));
            }
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation on timeout.
        }
    }
}
