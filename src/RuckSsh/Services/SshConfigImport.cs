using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using RuckSsh.Models;

namespace RuckSsh.Services;

/// <summary>
/// Reads Host blocks from %USERPROFILE%\.ssh\config and the files it Includes (first value wins, like OpenSSH; wildcard
/// hosts, Match blocks and <see cref="ExportFileName"/> skipped). The import resolves each alias through `ssh -G` into
/// editable fields; the export uses the alias names to leave out hosts the config already defines.
/// </summary>
public static class SshConfigImport
{
    private const int MaxIncludeDepth = 16;   // OpenSSH's READCONF_MAX_DEPTH
    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public const string ExportFileName = "sshapp.conf";
    public static string ConfigPath => Path.Combine(Home, ".ssh", "config");
    public static string KnownHostsPath => Path.Combine(Home, ".ssh", "known_hosts");

    /// <summary>OpenSSH's default key names: ssh -G lists them for every host, so they only count when the block names one.</summary>
    private static readonly string[] DefaultKeys = ["id_rsa", "id_ecdsa", "id_ecdsa_sk", "id_ed25519", "id_ed25519_sk", "id_xmss", "id_dsa"];

    /// <summary>Import from .ssh: each config alias resolved through `ssh -G` into editable fields (so it connects with
    /// them, not by alias), then the unhashed known_hosts entries as host only. Keys stay in .ssh, referenced by path.</summary>
    public static async Task<List<HostNode>> ImportAsync()
    {
        var blocks = File.Exists(ConfigPath) ? Read() : [];
        var resolved = await Task.WhenAll(blocks.Select(b => Task.Run(() => Resolve(b))));
        var hosts = resolved.ToList();
        if (File.Exists(KnownHostsPath)) hosts.AddRange(KnownHosts());
        return hosts;
    }

    /// <summary>`ssh -G alias` (local only, no network). The host keeps connecting by its alias, so ssh applies the whole
    /// Host block (HostKeyAlias, UserKnownHostsFile, StrictHostKeyChecking...); the resolved HostName is only shown as its
    /// caption. User (when not the Windows user), Port (when not 22), the first IdentityFile that exists on disk and
    /// ProxyJump fill the editable fields (overrides on the command line). A hung or failed ssh -G keeps the block's values.</summary>
    private static HostNode Resolve(HostNode block)
    {
        var host = new HostNode { Name = block.Name, HostName = block.Name };
        string output;
        try
        {
            var psi = new ProcessStartInfo(SshCommand.Exe("ssh.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in new[] { "-G", "--", block.Name }) psi.ArgumentList.Add(arg);
            using var process = Askpass.Start(psi);
            _ = process.StandardError.ReadToEndAsync();
            var read = process.StandardOutput.ReadToEndAsync();
            if (!read.Wait(5000))
            {
                try { process.Kill(true); } catch (InvalidOperationException) { }
                return block;
            }
            output = read.Result;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return block;
        }

        var keys = new List<string>();
        foreach (var line in output.Split('\n', StringSplitOptions.TrimEntries))
        {
            var split = line.IndexOf(' ');
            if (split < 0) continue;
            var (key, value) = (line[..split], line[(split + 1)..].Trim());
            switch (key)
            {
                case "hostname" when !value.Equals(block.Name, StringComparison.OrdinalIgnoreCase): host.Address = value; break;
                case "user" when !value.Equals(Environment.UserName, StringComparison.OrdinalIgnoreCase): host.Settings.User = value; break;
                case "port" when int.TryParse(value, out var port) && port != 22: host.Settings.Port = port; break;
                case "proxyjump" when value != "none": host.Settings.ProxyJump = value; break;
                case "identityfile": keys.Add((value.StartsWith('~') ? Home + value[1..] : value).Replace('/', '\\')); break;
            }
        }
        host.Settings.IdentityFile = keys.FirstOrDefault(k => File.Exists(k)
            && (!DefaultKeys.Contains(Path.GetFileName(k), StringComparer.OrdinalIgnoreCase)
                || string.Equals(k, block.Settings.IdentityFile, StringComparison.OrdinalIgnoreCase)));
        return host;
    }

    /// <summary>known_hosts entries that aren't hashed (|1|) or markers (@cert-authority): the first name of each line,
    /// "[host]:port" read as host and port. Host only, no other settings.</summary>
    private static IEnumerable<HostNode> KnownHosts()
    {
        foreach (var raw in File.ReadLines(KnownHostsPath))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is '#' or '|' or '@') continue;
            var name = line.Split([' ', '\t'], 2)[0].Split(',')[0];
            int? port = null;
            if (name.StartsWith('[') && name.IndexOf("]:", StringComparison.Ordinal) is > 0 and var close)
            {
                port = int.TryParse(name[(close + 2)..], out var p) && p != 22 ? p : null;
                name = name[1..close];
            }
            if (name.Length == 0 || name.IndexOfAny(['*', '?', '!', '[']) >= 0 || Tailscale.Safe(name) == "") continue;
            var host = new HostNode { Name = port is null ? name : $"{name}:{port}", HostName = name };
            host.Settings.Port = port;
            yield return host;
        }
    }

    public static List<HostNode> Read()
    {
        var hosts = new List<HostNode>();
        Read(ConfigPath, hosts, 0);
        return hosts;
    }

    private static void Read(string path, List<HostNode> hosts, int depth)
    {
        if (depth > MaxIncludeDepth || Path.GetFileName(path).Equals(ExportFileName, StringComparison.OrdinalIgnoreCase)) return;
        List<HostNode> current = [];

        foreach (var raw in File.ReadLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            var split = line.IndexOfAny([' ', '\t', '=']);
            if (split < 0) continue;
            var key = line[..split].ToLowerInvariant();
            var value = line[(split + 1)..].Trim().TrimStart('=').Trim().Trim('"');

            switch (key)
            {
                case "host":
                    current = value.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries)
                        .Where(alias => alias.IndexOfAny(['*', '?', '!']) < 0)
                        .Select(alias => hosts.FirstOrDefault(h => h.Name == alias) ?? Add(hosts, alias))
                        .ToList();
                    break;
                case "match":
                    current = [];
                    break;
                case "user":
                    current.ForEach(h => h.Settings.User ??= value);
                    break;
                case "port" when int.TryParse(value, out var port):
                    current.ForEach(h => h.Settings.Port ??= port);
                    break;
                case "identityfile":
                    var keyPath = (value.StartsWith('~') ? Home + value[1..] : value).Replace('/', '\\');
                    current.ForEach(h => h.Settings.IdentityFile ??= keyPath);
                    break;
                case "proxyjump":
                    current.ForEach(h => h.Settings.ProxyJump ??= value);
                    break;
                case "include":
                    foreach (var pattern in value.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
                    {
                        var full = pattern.StartsWith('~') ? Home + pattern[1..] : pattern;
                        if (!Path.IsPathRooted(full)) full = Path.Combine(Home, ".ssh", full);
                        full = full.Replace('/', '\\');
                        var dir = Path.GetDirectoryName(full);
                        if (dir is null || !Directory.Exists(dir)) continue;
                        foreach (var file in Directory.GetFiles(dir, Path.GetFileName(full)).Order()) Read(file, hosts, depth + 1);
                    }
                    break;
            }
        }
    }

    private static HostNode Add(List<HostNode> hosts, string alias)
    {
        var host = new HostNode { Name = alias, HostName = alias };
        hosts.Add(host);
        return host;
    }
}
