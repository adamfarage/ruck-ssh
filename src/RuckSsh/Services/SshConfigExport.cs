using System.IO;
using System.Text;
using RuckSsh.Models;

namespace RuckSsh.Services;

/// <summary>
/// Writes saved hosts to %USERPROFILE%\.ssh\sshapp.conf, so plain `ssh name`, scp, git and VS Code Remote-SSH can use
/// them after `Include sshapp.conf` is added as the first line of .ssh\config. Overwritten on every export.
/// Import skips this file. Passwords and startup commands are not written.
/// </summary>
public static class SshConfigExport
{
    public static string FilePath => Path.Combine(Path.GetDirectoryName(SshConfigImport.ConfigPath)!, SshConfigImport.ExportFileName);

    /// <summary>The Host line: the display name with spaces turned into dashes.</summary>
    public static string Alias(HostNode host) => string.Join('-', host.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries));

    public static (int Count, List<string> Skipped) Write(IEnumerable<HostNode> hosts, IReadOnlySet<string> defined, string path)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Written by Ruck SSH from its saved connections. Overwritten on every export, so edit the hosts in the app.");
        sb.AppendLine("# Use it with this as the first line of .ssh\\config:  Include sshapp.conf");
        var count = 0;
        var skipped = new List<string>();
        foreach (var host in hosts)
        {
            var alias = Alias(host);
            if (alias.Length == 0 || alias.Any(c => !char.IsLetterOrDigit(c) && c is not ('.' or '_' or '-')))
            {
                skipped.Add(host.Name);
                continue;
            }
            if (defined.Contains(alias)) continue;
            var s = SshCommand.Resolve(host);
            // A HostName or User with whitespace or a quote can't be one ssh_config token; written, it would make
            // OpenSSH refuse the whole config ("garbage at end of line") once this file is Included. Skip the host.
            if (BadValue(host.HostName) || BadValue(s.User))
            {
                skipped.Add(host.Name);
                continue;
            }
            sb.AppendLine();
            sb.AppendLine($"Host {alias}");
            // A HostName equal to the alias adds nothing, and written first it would beat a real HostName elsewhere.
            if (!host.HostName.Equals(alias, StringComparison.OrdinalIgnoreCase)) sb.AppendLine($"  HostName {host.HostName}");
            if (!string.IsNullOrWhiteSpace(s.User)) sb.AppendLine($"  User {s.User}");
            if (s.Port is int port) sb.AppendLine($"  Port {port}");
            if (!string.IsNullOrWhiteSpace(s.IdentityFile))
            {
                sb.AppendLine($"  IdentityFile \"{s.IdentityFile}\"");
                sb.AppendLine("  IdentitiesOnly yes");
            }
            if (!string.IsNullOrWhiteSpace(s.ProxyJump)) sb.AppendLine($"  ProxyJump {s.ProxyJump}");
            foreach (var line in (s.ExtraOptions ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                sb.AppendLine($"  {line}");
            count++;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, sb.ToString());
        return (count, skipped);
    }

    private static bool BadValue(string? value) => value is not null && (value.Any(char.IsWhiteSpace) || value.Contains('"'));
}
