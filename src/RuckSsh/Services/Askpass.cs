using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using RuckSsh.Models;

namespace RuckSsh.Services;

/// <summary>
/// Saved passwords go to ssh through OpenSSH's own prompt path, never through the terminal: a session whose host has a
/// saved auto-type password uses askpass only for direct connections. The per-session DPAPI token names the effective
/// user and host. Prompts without the expected SSH prefix are shown in the session's terminal.
/// </summary>
public static class Askpass
{
    public const string TokenVariable = "RUCK_ASKPASS";

    /// <summary>Held while a session's CreateProcess runs with the askpass variables in the process environment.</summary>
    public static readonly object EnvironmentLock = new();

    /// <summary>Process.Start for every child the app starts, under <see cref="EnvironmentLock"/>:
    /// one started while a session's CreateProcess holds the askpass variables would inherit them, and
    /// SSH_ASKPASS_REQUIRE=force overrides ssh's BatchMode.</summary>
    public static System.Diagnostics.Process Start(System.Diagnostics.ProcessStartInfo psi)
    {
        lock (EnvironmentLock) return System.Diagnostics.Process.Start(psi)!;
    }

    /// <summary>The environment for one ssh session, or none when the host has no saved auto-type password.</summary>
    public static Dictionary<string, string> Environment(HostNode? host)
    {
        if (host is null || SshCommand.Resolve(host) is not { Password: { } password, AutoTypePassword: true } settings) return [];
        if (!string.IsNullOrWhiteSpace(settings.ProxyJump) || (settings.ExtraOptions ?? "").Split('\n', StringSplitOptions.TrimEntries)
            .Any(line => line.StartsWith("ProxyJump", StringComparison.OrdinalIgnoreCase) || line.StartsWith("ProxyCommand", StringComparison.OrdinalIgnoreCase))) return [];
        if (SshCommand.DirectPasswordTarget(host) is not { } target) return [];
        var token = ProtectedData.Protect(Encoding.UTF8.GetBytes($"{target}\n{password}"), null, DataProtectionScope.CurrentUser);
        return new()
        {
            ["SSH_ASKPASS"] = System.Environment.ProcessPath!,
            ["SSH_ASKPASS_REQUIRE"] = "force",
            [TokenVariable] = Convert.ToBase64String(token),
        };
    }

    /// <summary>ruck.exe started by ssh as its askpass. Returns the exit code (0 = answer printed).</summary>
    public static int Run(string token, string prompt)
    {
        string? note = null;
        try
        {
            var parts = Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(token), null, DataProtectionScope.CurrentUser)).Split('\n', 2);
            var (target, password) = (parts[0], parts[1]);
            if (prompt.StartsWith($"{target}'s password:", StringComparison.Ordinal)
                || prompt.StartsWith($"({target}) Password:", StringComparison.OrdinalIgnoreCase))
                return Print(Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(password), null, DataProtectionScope.CurrentUser)));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or IndexOutOfRangeException)
        {
            note = "\x1b[90m[saved password can't be decrypted here: it only works for the Windows user and PC that saved it]\x1b[0m\r\n";
        }
        return AskInTerminal(prompt, note);
    }

    private static int Print(string answer)
    {
        using var stdout = Console.OpenStandardOutput();
        stdout.Write(Encoding.UTF8.GetBytes(answer + "\n"));
        return 0;
    }

    /// <summary>Any other prompt: attach to ssh's console (the session's terminal), show the prompt and read the line typed,
    /// echoed only for yes/no questions. SSH_ASKPASS_PROMPT=confirm only wants the exit code.</summary>
    private static int AskInTerminal(string prompt, string? note)
    {
        if (!AttachConsole(-1)) return 1;
        using var input = CreateFileW("CONIN$", 0xC0000000, 3, 0, 3, 0, 0);
        using var output = CreateFileW("CONOUT$", 0xC0000000, 3, 0, 3, 0, 0);
        if (input.IsInvalid || output.IsInvalid || !GetConsoleMode(input, out var mode)) return 1;

        var echo = prompt.Contains("(yes/no", StringComparison.OrdinalIgnoreCase);
        Write(output, (note ?? "") + prompt);
        SetConsoleMode(input, echo ? mode | 0x7 : (mode | 0x3) & ~0x4u);   // line input + processed input, echo only for yes/no
        var buffer = new char[1024];
        var ok = ReadConsoleW(input, buffer, buffer.Length, out var read, 0);
        SetConsoleMode(input, mode);
        if (!echo) Write(output, "\r\n");
        if (!ok) return 1;

        var answer = new string(buffer, 0, read).TrimEnd('\r', '\n');
        if (System.Environment.GetEnvironmentVariable("SSH_ASKPASS_PROMPT") == "confirm")
            return answer.StartsWith("y", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
        return Print(answer);
    }

    private static void Write(SafeFileHandle output, string text) => WriteConsoleW(output, text, text.Length, out _, 0);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint creation, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetConsoleMode(SafeFileHandle handle, out uint mode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleMode(SafeFileHandle handle, uint mode);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ReadConsoleW(SafeFileHandle handle, [Out] char[] buffer, int toRead, out int read, nint control);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WriteConsoleW(SafeFileHandle handle, string text, int length, out int written, nint reserved);
}
