using System.Diagnostics;
using System.Text;
using BlogHelper9000.Core.Models;

namespace BlogHelper9000.Core.Services;

/// <summary>
/// Real <see cref="IProcessRunner"/> backed by <see cref="System.Diagnostics.Process"/>.
/// Redirects stdout/stderr and kills the process tree if it exceeds the timeout.
/// </summary>
public sealed class SystemProcessRunner : IProcessRunner
{
    public ProcessResult Run(string fileName, IReadOnlyList<string> arguments, string workingDirectory, int timeoutMs = 5000)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.UTF8,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        // ArgumentList passes each element straight through as one argv entry — no shell
        // quoting/parsing, so embedded quotes, spaces, or flag-like text in a commit message
        // or filename can never be reinterpreted as extra arguments.
        foreach (var argument in arguments)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        process.Start();

        // Drain both pipes concurrently. Line-based readers would rewrite embedded
        // CR/LF characters and append a newline after git's final NUL.
        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();

        var timedOut = !process.WaitForExit(timeoutMs);
        if (timedOut)
            TryKill(process);

        // Wait for both reads to finish, including any output buffered before a timeout.
        return new ProcessResult(
            timedOut ? -1 : process.ExitCode,
            standardOutput.GetAwaiter().GetResult(),
            standardError.GetAwaiter().GetResult(),
            timedOut);
    }

    private static void TryKill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Best effort — the process may have already exited between the timeout and the kill.
        }
    }
}
