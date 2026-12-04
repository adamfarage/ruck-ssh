using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using RuckSsh.Models;

namespace RuckSsh.Services;

/// <summary>
/// More > "Use Bitwarden for SSH keys...": the steps of tools/Enable-BitwardenSshAgent.ps1, run as processes so the
/// single exe stays single. Installs Bitwarden desktop with winget if it's missing, then turns off the Windows OpenSSH
/// agent with one admin prompt (Bitwarden's docs require that: both use the same agent pipe). Logging in and turning on
/// the agent can only be done in the Bitwarden app, so the result text lists those steps.
/// </summary>
public static class BitwardenAgent
{
    private const string Fix = "Stop-Service ssh-agent -ErrorAction SilentlyContinue; Set-Service ssh-agent -StartupType Disabled";

    private static string Winget
    {
        get
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WindowsApps\winget.exe");
            return File.Exists(path) ? path : throw new ToolNotFoundException("winget.exe");
        }
    }

    /// <summary>Public keys imported from the agent, next to the exe. The settings dialog's key picker opens here.</summary>
    public static string KeysFolder => Path.Combine(AppContext.BaseDirectory, "keys");

    /// <summary>
    /// Import from Bitwarden: Bitwarden's SSH key items hold keys, not hosts, so this imports keys. `ssh-add -L` against the
    /// running agent; each public key goes to keys\&lt;comment&gt;.pub (file-safe; re-running overwrites). A host or folder
    /// that picks one gets -i &lt;file.pub&gt; -o IdentitiesOnly=yes, so ssh offers only that key from the agent. Nothing private
    /// is written. Blocking: call off the UI thread. Throws InvalidOperationException with one line when there are no keys.
    /// </summary>
    public static List<string> ImportKeys()
    {
        var psi = new ProcessStartInfo(SshCommand.Exe("ssh-add.exe"), "-L")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        string output;
        int exit;
        try
        {
            using var process = Askpass.Start(psi);
            _ = process.StandardError.ReadToEndAsync();
            var read = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(15000))
            {
                try { process.Kill(true); } catch (InvalidOperationException) { }
                throw new InvalidOperationException("The SSH agent didn't answer: unlock Bitwarden and try again.");
            }
            output = read.Result;
            exit = process.ExitCode;
        }
        catch (Win32Exception)
        {
            throw new InvalidOperationException("ssh-add.exe was not found (Windows OpenSSH client).");
        }

        // ssh-add -L: 1 = the agent has no identities, 2 = no agent to talk to.
        if (exit == 2) throw new InvalidOperationException("No SSH agent is running: open Bitwarden and turn on Settings > Enable SSH agent.");
        if (exit != 0) throw new InvalidOperationException("The agent has no keys: Bitwarden is locked or holds no SSH keys.");
        return SaveKeys(output);
    }

    /// <summary>`ssh-add -L` output → keys\&lt;comment&gt;.pub files. Returns the names written.</summary>
    public static List<string> SaveKeys(string output)
    {
        var keys = output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split(' ', 3)).Where(p => p.Length >= 2 && (p[0].StartsWith("ssh-") || p[0].StartsWith("ecdsa-") || p[0].StartsWith("sk-"))).ToList();
        if (keys.Count == 0) throw new InvalidOperationException("The agent has no keys: Bitwarden is locked or holds no SSH keys.");

        Directory.CreateDirectory(KeysFolder);
        var names = new List<string>();
        foreach (var parts in keys)
        {
            var comment = parts.Length > 2 ? parts[2].Trim() : "";
            var name = string.Join("_", (comment.Length > 0 ? comment : parts[0]).Split(Path.GetInvalidFileNameChars())).Trim().TrimEnd('.');
            if (name.Length == 0) name = parts[0];
            var unique = name;
            for (var n = 2; names.Contains(unique, StringComparer.OrdinalIgnoreCase); n++) unique = $"{name}-{n}";
            names.Add(unique);
            File.WriteAllText(Path.Combine(KeysFolder, unique + ".pub"), string.Join(' ', parts) + "\n");
        }
        return names;
    }

    /// <summary>Blocking (winget can take a minute): call off the UI thread. Throws InvalidOperationException with a readable message.</summary>
    public static string Setup()
    {
        var installed = "Bitwarden desktop is already installed.";
        if (Run(Winget, "list", "--id", "Bitwarden.Bitwarden", "--exact", "--accept-source-agreements").ExitCode != 0)
        {
            if (Run(Winget, "install", "--id", "Bitwarden.Bitwarden", "--exact", "--silent", "--accept-package-agreements", "--accept-source-agreements").ExitCode != 0)
                throw new InvalidOperationException("winget could not install Bitwarden desktop.");
            installed = "Bitwarden desktop is installed.";
        }

        if (WindowsAgentOn())
        {
            try
            {
                using var admin = Askpass.Start(new ProcessStartInfo(SshCommand.PowerShellExe, $"-NoProfile -Command \"{Fix}\"")
                {
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden
                });
                admin.WaitForExit();
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                throw new InvalidOperationException($"{installed}\n\nThe admin prompt was cancelled, so the Windows OpenSSH agent is still on. Run this again and choose Yes.");
            }
            if (WindowsAgentOn()) throw new InvalidOperationException($"{installed}\n\nThe Windows OpenSSH agent is still enabled.");
        }

        return $"{installed} The Windows OpenSSH agent is off.\n\n" +
               "Last step, in the Bitwarden app:\n" +
               "  1. Log in (self-hosted Vaultwarden: choose your server on the login screen).\n" +
               "  2. Settings > turn on \"Enable SSH agent\".\n" +
               "  3. Add your keys as SSH key items (New > SSH key, or import an existing key).\n" +
               "  4. If Bitwarden was already open, quit it fully (tray icon > Quit) and reopen it so it takes over the agent pipe.\n\n" +
               "In Ruck, leave a host's key empty and ssh uses the keys in Bitwarden.\n\n" +
               "Self-hosted Vaultwarden also needs EXPERIMENTAL_CLIENT_FEATURE_FLAGS=ssh-key-vault-item,ssh-agent on the server.";
    }

    /// <summary>True unless the ssh-agent service is missing, or both stopped and disabled.</summary>
    private static bool WindowsAgentOn()
    {
        var (_, output) = Run(SshCommand.PowerShellExe, "-NoProfile", "-Command",
            "Get-Service ssh-agent -ErrorAction SilentlyContinue | ForEach-Object { \"$($_.Status) $($_.StartType)\" }");
        var state = output.Trim();
        return state.Length > 0 && state != "Stopped Disabled";
    }

    private static (int ExitCode, string Output) Run(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        try
        {
            using var process = Askpass.Start(psi);
            _ = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return (process.ExitCode, output);
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException($"Could not run {Path.GetFileName(exe)}: {ex.Message}");
        }
    }
}
