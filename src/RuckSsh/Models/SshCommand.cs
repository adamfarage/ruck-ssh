using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace RuckSsh.Models;

/// <summary>Folder inheritance and the ssh.exe / scp.exe / sftp.exe command lines built from it.</summary>
public static class SshCommand
{
    /// <summary>The nodes whose settings apply, nearest first: the node, then each folder above it, ending at the root or
    /// at the first node with "Inherit settings from parent folder" off.</summary>
    public static IEnumerable<ConnectionNode> Chain(ConnectionNode? node)
    {
        for (var n = node; n is not null; n = n.Settings.Inherit == false ? null : n.Parent) yield return n;
    }

    /// <summary>Walk host → root (or to the first node that doesn't inherit); the first value set wins. <paramref name="edits"/> replaces the settings of <paramref name="editedNode"/> (live preview in the settings dialog).
    /// Auto-type is on only if every node from the host up to the password's owner allows it, so a host can opt out of a folder password.</summary>
    public static ConnectionSettings Resolve(ConnectionNode node, ConnectionNode? editedNode = null, ConnectionSettings? edits = null)
    {
        var r = new ConnectionSettings { AutoTypePassword = false };
        var autoType = true;
        ConnectionSettings? s = null;
        for (var n = node; n is not null; n = s.Inherit == false ? null : n.Parent)
        {
            s = ReferenceEquals(n, editedNode) && edits is not null ? edits : n.Settings;
            autoType &= s.AutoTypePassword;
            r.User ??= s.User;
            r.Port ??= s.Port;
            r.IdentityFile ??= s.IdentityFile;
            r.ProxyJump ??= s.ProxyJump;
            r.ExtraOptions ??= s.ExtraOptions;
            r.StartupCommand ??= s.StartupCommand;
            r.Tunnels ??= s.Tunnels;
            r.LogSession ??= s.LogSession;
            r.Color ??= s.Color;
            if (r.Password is null && s.Password is not null)
            {
                r.Password = s.Password;
                r.AutoTypePassword = autoType;
            }
        }
        return r;
    }

    /// <summary>Nearest ancestor (starting at the parent) that sets a field, for "root · from Home Lab" hints.
    /// Nothing when the node doesn't inherit; <paramref name="inherit"/> replaces the node's own flag (the dialog's checkbox).</summary>
    public static (string? Value, string? From) Inherited(ConnectionNode node, Func<ConnectionSettings, object?> field, bool? inherit = null)
    {
        if (!(inherit ?? node.Settings.Inherit != false)) return (null, null);
        foreach (var n in Chain(node.Parent))
        {
            var v = field(n.Settings);
            if (v is not null) return (v.ToString(), n.Name);
        }
        return (null, null);
    }

    /// <summary>Full path of an inbox tool, so a same-named exe next to ruck.exe or in the current folder is never run
    /// instead. A missing tool throws: there is no fallback to a bare name (that would search the current folder and PATH).</summary>
    public static string Exe(string name)
    {
        var path = Path.Combine(Environment.SystemDirectory, "OpenSSH", name);
        return File.Exists(path) ? path : throw new ToolNotFoundException(name);
    }

    public static string PowerShellExe => Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");

    public static string LocalShell => Q(PowerShellExe) + " -NoLogo";

    /// <summary>Windows Terminal's app execution alias (what "wt" runs from a prompt).</summary>
    public static string WindowsTerminalExe =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WindowsApps\wt.exe");

    /// <summary>wt.exe arguments for one tab in a new window, per the wt command-line docs. The command line goes through
    /// as is. wt splits it and rebuilds it without escaping inner quotes, so an option or startup command containing \"
    /// may not run the same there; ";" separates wt commands, so a literal one is escaped as "\;".</summary>
    public static string WindowsTerminalArguments(string title, string? folder, string commandLine)
    {
        var sb = new StringBuilder("-w new new-tab --title ").Append(Q(title));
        if (!string.IsNullOrEmpty(folder)) sb.Append(" -d ").Append(Q(folder));
        sb.Append(' ').Append(commandLine);
        return sb.ToString().Replace(";", "\\;");
    }

    /// <summary>ssh.exe exactly as typed in Quick connect (flags allowed), plus the default keepalive.</summary>
    public static string AdHoc(string target) => $"{Q(Exe("ssh.exe"))}{KeepAlive(target)} {target}";

    /// <summary>The ssh command line for a host. <paramref name="exe"/> = what to start it with: the full inbox path by
    /// default, plain "ssh" for the settings dialog (readable, and pastes straight into PowerShell).</summary>
    public static string Build(HostNode host, ConnectionNode? editedNode = null, ConnectionSettings? edits = null, string? exe = null)
        => (exe ?? Q(Exe("ssh.exe"))) + Arguments(host, editedNode, edits);

    private static string Arguments(HostNode host, ConnectionNode? editedNode = null, ConnectionSettings? edits = null)
    {
        var s = Resolve(host, editedNode, edits);
        var hostName = ReferenceEquals(host, editedNode) && edits is HostEdits he ? he.HostName : host.HostName;
        var startup = !string.IsNullOrWhiteSpace(s.StartupCommand);

        var sb = new StringBuilder();
        if (s.Port is int port && port != 22) sb.Append($" -p {port}");
        AppendOptions(sb, s);
        if (startup) sb.Append(" -t");
        // "--" ends ssh's options: nothing in the destination or command can be read as an option.
        sb.Append(" -- ").Append(Target(s, hostName));
        if (startup) sb.Append(' ').Append(Q(s.StartupCommand!));
        return sb.ToString();
    }

    /// <summary>scp.exe arguments with the host's resolved settings. -r so folders work too.
    /// BatchMode: scp runs hidden, so a password or host-key prompt fails instead of waiting forever.
    /// RemoteCommand/RequestTTY from the host's options would break scp, so they are switched off first (first -o wins).</summary>
    public static string ScpArguments(HostNode host, IEnumerable<string> sources, string destination)
    {
        var s = Resolve(host);
        var sb = new StringBuilder("-r -o BatchMode=yes -o RemoteCommand=none -o RequestTTY=no");
        if (s.Port is int port && port != 22) sb.Append($" -P {port}");
        AppendOptions(sb, s);
        sb.Append(" --");
        foreach (var source in sources) sb.Append(' ').Append(Q(source));
        sb.Append(' ').Append(Q(destination));
        return sb.ToString();
    }

    /// <summary>sftp.exe arguments for the remote file pane: commands come from stdin (-b -), one batch per call.
    /// Same switches as scp (BatchMode, RemoteCommand/RequestTTY off); sftp also takes the port as -P.</summary>
    public static string SftpArguments(HostNode host)
    {
        var s = Resolve(host);
        var sb = new StringBuilder("-b - -o BatchMode=yes -o RemoteCommand=none -o RequestTTY=no");
        if (s.Port is int port && port != 22) sb.Append($" -P {port}");
        AppendOptions(sb, s);
        sb.Append(" -- ").Append(Target(s, host.HostName));
        return sb.ToString();
    }

    /// <summary>The resolved tunnel lines, one forward each.</summary>
    public static string[] TunnelLines(ConnectionSettings s) =>
        (s.Tunnels ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Snippets add up instead of the first value winning: the node's own lines, then each folder's above it,
    /// duplicates removed.</summary>
    public static List<string> Snippets(ConnectionNode? node)
    {
        var lines = new List<string>();
        foreach (var n in Chain(node))
            lines.AddRange((n.Settings.Snippets ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        return lines.Distinct().ToList();
    }

    /// <summary>Tags add up like snippets: the node's own, then each folder's above it, duplicates removed.</summary>
    public static List<string> Tags(ConnectionNode? node)
    {
        var tags = new List<string>();
        foreach (var n in Chain(node))
            tags.AddRange((n.Settings.Tags ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        return tags.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>ssh.exe arguments for a host's saved tunnels: no shell (-N), one -o per forward line.
    /// ExitOnForwardFailure: a port already in use ends ssh with an error instead of a silent half tunnel.
    /// BatchMode, RemoteCommand/RequestTTY off: same as scp, since this ssh runs hidden.</summary>
    public static string TunnelArguments(HostNode host)
    {
        var s = Resolve(host);
        var sb = new StringBuilder("-N -o ExitOnForwardFailure=yes -o BatchMode=yes -o RemoteCommand=none -o RequestTTY=no");
        if (s.Port is int port && port != 22) sb.Append($" -p {port}");
        AppendOptions(sb, s);
        foreach (var line in TunnelLines(s)) sb.Append(" -o ").Append(Q(line));
        sb.Append(" -- ").Append(Target(s, host.HostName));
        return sb.ToString();
    }

    /// <summary>Use ssh's effective user and hostname for askpass. A proxy in .ssh/config also requires manual login.</summary>
    public static string? DirectPasswordTarget(HostNode host)
    {
        try
        {
            var psi = new ProcessStartInfo(Exe("ssh.exe"), "-G" + Arguments(host)) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using var process = Services.Askpass.Start(psi);
            _ = process.StandardError.ReadToEndAsync();
            var read = process.StandardOutput.ReadToEndAsync();
            // A config "Match exec" can hang ssh -G. If lookup fails, let ssh prompt normally.
            if (!process.WaitForExit(3000))
            {
                try { process.Kill(true); } catch (InvalidOperationException) { }
                return null;
            }
            if (process.ExitCode != 0) return null;
            var lines = read.Result.Split('\n', StringSplitOptions.TrimEntries);
            if (lines.Any(l => l.StartsWith("proxyjump ", StringComparison.Ordinal) || l.StartsWith("proxycommand ", StringComparison.Ordinal))) return null;
            var user = lines.FirstOrDefault(l => l.StartsWith("user ", StringComparison.Ordinal))?["user ".Length..];
            var name = lines.FirstOrDefault(l => l.StartsWith("hostname ", StringComparison.Ordinal))?["hostname ".Length..];
            return user is null || name is null ? null : $"{user}@{name}";
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    /// <summary>"user@host:path" for scp.</summary>
    public static string Remote(HostNode host, string path) => $"{Target(host)}:{path}";

    /// <summary>A key file that is set and exists. A missing one (config.json copied to a PC where the key now lives
    /// only in Bitwarden) is skipped: with -i and IdentitiesOnly, ssh would offer no agent key at all.</summary>
    private static bool HasKeyFile(string? file) => !string.IsNullOrWhiteSpace(file) && File.Exists(file);

    /// <summary>-i + IdentitiesOnly, -J and -o lines: the same for ssh and scp.</summary>
    private static void AppendOptions(StringBuilder sb, ConnectionSettings s)
    {
        if (HasKeyFile(s.IdentityFile)) sb.Append($" -i {Q(s.IdentityFile!)} -o IdentitiesOnly=yes");
        if (!string.IsNullOrWhiteSpace(s.ProxyJump)) sb.Append($" -J {s.ProxyJump}");
        foreach (var line in (s.ExtraOptions ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            sb.Append(" -o ").Append(Q(line));
        sb.Append(KeepAlive(s.ExtraOptions));
    }

    /// <summary>Default keepalive, unless the options set one: a dead link (sleep, Wi-Fi change) makes ssh exit after
    /// about 90 s, so the tab shows Closed and Enter reconnects, instead of a frozen "Connected" tab.</summary>
    public static string KeepAlive(string? options) =>
        (options ?? "").Contains("ServerAliveInterval", StringComparison.OrdinalIgnoreCase) ? "" : " -o ServerAliveInterval=30";

    /// <summary>One Windows command-line argument: quoted, inner quotes escaped, and backslashes before a quote doubled
    /// (so a folder like "C:\" doesn't swallow the closing quote).</summary>
    private static string Q(string value)
    {
        var escaped = Regex.Replace(value, @"(\\*)""", "$1$1\\\"");
        escaped = Regex.Replace(escaped, @"(\\+)$", "$1$1");
        return "\"" + escaped + "\"";
    }

    public static string Target(HostNode host) => Target(Resolve(host), host.HostName);

    private static string Target(ConnectionSettings s, string hostName) =>
        string.IsNullOrWhiteSpace(s.User) ? hostName : $"{s.User}@{hostName}";

    /// <summary>"id_ed25519, inherited from Home Lab" for the status bar; "key: agent" when no key file is set or it
    /// doesn't exist on this PC (ssh then offers the agent's keys, e.g. Bitwarden's).</summary>
    public static string KeyInfo(HostNode host)
    {
        if (!HasKeyFile(Resolve(host).IdentityFile)) return "key: agent";
        if (!string.IsNullOrWhiteSpace(host.Settings.IdentityFile)) return Path.GetFileName(host.Settings.IdentityFile);
        var (value, from) = Inherited(host, s => s.IdentityFile);
        return value is null ? "key: agent" : $"{Path.GetFileName(value)}, inherited from {from}";
    }

    /// <summary>What a node sets itself, for the "Applies to" list.</summary>
    public static string Overrides(ConnectionNode node)
    {
        var s = node.Settings;
        var parts = new List<string>();
        if (s.Inherit == false) parts.Add("no inherit");
        if (s.User is not null) parts.Add($"user: {s.User}");
        if (s.Port is not null) parts.Add($"port: {s.Port}");
        if (s.IdentityFile is not null) parts.Add($"key: {Path.GetFileName(s.IdentityFile)}");
        if (s.ProxyJump is not null) parts.Add($"jump: {s.ProxyJump}");
        if (s.Password is not null) parts.Add("password");
        if (s.ExtraOptions is not null) parts.Add("options");
        if (s.StartupCommand is not null) parts.Add("startup");
        if (s.Tunnels is not null) parts.Add("tunnels");
        if (s.Snippets is not null) parts.Add("snippets");
        if (s.LogSession is { } log) parts.Add(log ? "log" : "no log");
        if (s.Color is not null) parts.Add("color");
        if (s.Tags is not null) parts.Add($"tags: {s.Tags}");
        return parts.Count == 0 ? "inherits all" : string.Join(" · ", parts);
    }
}

/// <summary>A tool Ruck runs (ssh.exe, scp.exe, sftp.exe, ssh-add.exe, winget.exe) is not where it must be. Shown as
/// "&lt;tool&gt; was not found" and no process starts. An IOException, so the pane and transfer error paths show it too.</summary>
public sealed class ToolNotFoundException(string tool) : FileNotFoundException($"{tool} was not found");

/// <summary>Settings being edited for a host, including its host name (used only for the live preview).</summary>
public class HostEdits : ConnectionSettings
{
    public string HostName { get; set; } = "";
}
