using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace RuckSsh.Services;

/// <summary>One node from `tailscale status --json` (Self or Peer, works the same against Headscale) or `netbird status --json`.</summary>
public record LivePeer(string Name, string Address, string Detail, bool Online)
{
    /// <summary>Saved hosts match on the OS host name, the MagicDNS short name or the full DNS name.</summary>
    public string[] Names { get; init; } = [];

    /// <summary>Tailscale SSH node: it reports SSH host keys (ipnstate PeerStatus.SSH_HostKeys, JSON "sshHostKeys").</summary>
    public bool Ssh { get; init; }
}

public static class Tailscale
{
    /// <summary>Null when tailscale isn't installed or didn't answer within 10 s.
    /// Only the installed tailscale.exe is run, never one found by name.</summary>
    public static async Task<List<LivePeer>?> StatusAsync()
    {
        using var doc = await StatusJsonAsync(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe"));
        if (doc is null) return null;
        var root = doc.RootElement;
        var peers = new List<LivePeer>();
        if (root.TryGetProperty("Self", out var self) && self.ValueKind == JsonValueKind.Object)
            peers.Add(Peer(self, isSelf: true));
        if (root.TryGetProperty("Peer", out var list) && list.ValueKind == JsonValueKind.Object)
            peers.AddRange(list.EnumerateObject().Select(p => Peer(p.Value, isSelf: false)));
        return peers.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>`&lt;installed exe&gt; status --json`, parsed. Null when the exe is missing, fails, prints no JSON or doesn't
    /// answer within 10 s (a hung call is killed, so the next refresh still runs). Also used for NetBird.</summary>
    public static async Task<JsonDocument?> StatusJsonAsync(string installed)
    {
        if (!File.Exists(installed)) return null;
        var psi = new ProcessStartInfo(installed, "status --json")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true
        };

        try
        {
            using var process = Askpass.Start(psi);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            string json;
            try
            {
                json = await process.StandardOutput.ReadToEndAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(true); } catch (InvalidOperationException) { }
                return null;
            }

            return JsonDocument.Parse(json);
        }
        catch (Exception ex) when (ex is Win32Exception or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static LivePeer Peer(JsonElement e, bool isSelf)
    {
        // The OS host name is chosen by the peer itself and ends up on the ssh command line when there is no DNS name:
        // keep it only if it can't be read as extra arguments.
        var hostName = Safe(Str(e, "HostName"));
        var dnsName = Str(e, "DNSName").TrimEnd('.');
        var shortName = dnsName.Split('.')[0];
        var os = Str(e, "OS");
        var tags = e.TryGetProperty("Tags", out var t) && t.ValueKind == JsonValueKind.Array
            ? t.EnumerateArray().Select(x => x.GetString() ?? "").ToList()
            : [];

        var detail = isSelf ? "this device" : string.Join(" · ", new[] { os }.Concat(tags).Where(s => s.Length > 0));
        var online = e.TryGetProperty("Online", out var o) && o.ValueKind == JsonValueKind.True;
        var ssh = e.TryGetProperty("sshHostKeys", out var k) && k.ValueKind == JsonValueKind.Array && k.GetArrayLength() > 0;
        return new LivePeer(
            shortName.Length > 0 ? shortName : hostName,
            dnsName.Length > 0 ? dnsName : hostName,
            detail,
            online)
        {
            Names = new[] { hostName, shortName, dnsName }.Where(n => n.Length > 0).ToArray(),
            Ssh = ssh
        };
    }

    /// <summary>"" for a name that could be read as extra ssh arguments.</summary>
    public static string Safe(string name) => name.StartsWith('-') || name.Any(char.IsWhiteSpace) || name.Contains('"') ? "" : name;

    public static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
}
