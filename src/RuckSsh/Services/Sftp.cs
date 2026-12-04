using System.IO;
using System.Diagnostics;
using System.Text;
using RuckSsh.Models;

namespace RuckSsh.Services;

/// <summary>Hidden sftp.exe in batch mode: the commands go to stdin, then stdin is closed and sftp exits.</summary>
public static class Sftp
{
    private static readonly Encoding Utf8 = new UTF8Encoding(false);

    public static ProcessStartInfo StartInfo(HostNode host) =>
        new(SshCommand.Exe("sftp.exe"), SshCommand.SftpArguments(host))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8
        };

    /// <summary>Run one batch. Returns the exit code, stdout and the last stderr line (null if none).</summary>
    public static async Task<(int ExitCode, string Output, string? Error)> RunAsync(HostNode host, string batch)
    {
        using var process = Askpass.Start(StartInfo(host));
        var output = ReadCappedAsync(process, process.StandardOutput, 16 * 1024 * 1024);
        var error = ReadCappedAsync(process, process.StandardError, 64 * 1024);
        await WriteBatchAsync(process, batch);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            // A ProxyJump hop does not get BatchMode, so a prompt there would wait forever in the hidden console.
            try { process.Kill(true); } catch (InvalidOperationException) { }
            return (-1, "", "sftp timed out");
        }
        var (text, over) = await output;
        var (errorText, errorOver) = await error;
        if (over || errorOver) return (-1, "", "Listing too large");
        return (process.ExitCode, text, LastLine(errorText));
    }

    /// <summary>Reads a stream up to <paramref name="max"/> characters. Past that, sftp is killed and the cap reported.</summary>
    private static async Task<(string Text, bool Over)> ReadCappedAsync(Process process, StreamReader reader, int max)
    {
        var text = new StringBuilder();
        var buffer = new char[81920];
        int read;
        while ((read = await reader.ReadAsync(buffer)) > 0)
        {
            text.Append(buffer, 0, read);
            if (text.Length <= max) continue;
            try { process.Kill(true); } catch (InvalidOperationException) { }
            return ("", true);
        }
        return (text.ToString(), false);
    }

    /// <summary>The last <paramref name="max"/> characters of a stream (a transfer's stderr): the rest is dropped as it is read.</summary>
    public static async Task<string> TailAsync(StreamReader reader, int max)
    {
        var text = new StringBuilder();
        var buffer = new char[8192];
        int read;
        while ((read = await reader.ReadAsync(buffer)) > 0)
        {
            text.Append(buffer, 0, read);
            if (text.Length > 2 * max) text.Remove(0, text.Length - max);
        }
        return text.Length > max ? text.ToString(text.Length - max, max) : text.ToString();
    }

    public static async Task WriteBatchAsync(Process process, string batch)
    {
        await process.StandardInput.WriteAsync(batch);
        process.StandardInput.Close();
    }

    /// <summary>One sftp batch argument: double quotes, with backslash and double quote escaped.</summary>
    public static string Quote(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    /// <summary>A local path for put/get. Forward slashes: sftp treats a backslash as an escape.</summary>
    public static string Local(string path) => Quote(path.Replace('\\', '/'));

    /// <summary>The last error line. sftp ends a failed connection with "Connection closed"; the line before it says why.</summary>
    public static string? LastLine(string text) =>
        text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).LastOrDefault(l => l != "Connection closed");
}
