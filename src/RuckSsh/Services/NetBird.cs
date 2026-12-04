using System.IO;
using System.Text.Json;

namespace RuckSsh.Services;

public static class NetBird
{
    /// <summary>Where NetBird's Windows installer puts the CLI. Only this exe is run, never one found by name,
    /// and the NetBird folder is only shown when it exists.</summary>
    public static readonly string ExePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NetBird", "netbird.exe");

    /// <summary>`netbird status --json` → peers.details[]: connect to "fqdn", online when "status" is "Connected",
    /// Detail = "netbirdIp". Null when NetBird isn't installed, the daemon isn't running or it didn't answer within 10 s.</summary>
    public static async Task<List<LivePeer>?> StatusAsync()
    {
        using var doc = await Tailscale.StatusJsonAsync(ExePath);
        if (doc is null) return null;
        if (!doc.RootElement.TryGetProperty("peers", out var peers) || peers.ValueKind != JsonValueKind.Object
            || !peers.TryGetProperty("details", out var details)
            || details.ValueKind != JsonValueKind.Array)
            return [];
        return details.EnumerateArray()
            .Select(Peer)
            .Where(p => p.Address.Length > 0)
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static LivePeer Peer(JsonElement e)
    {
        var fqdn = Tailscale.Safe(Tailscale.Str(e, "fqdn").TrimEnd('.'));
        var ip = Tailscale.Safe(Tailscale.Str(e, "netbirdIp").Split('/')[0]);
        var shortName = fqdn.Split('.')[0];
        return new LivePeer(
            shortName.Length > 0 ? shortName : ip,
            fqdn.Length > 0 ? fqdn : ip,
            ip,
            Tailscale.Str(e, "status") == "Connected")
        {
            Names = new[] { shortName, fqdn, ip }.Where(n => n.Length > 0).ToArray()
        };
    }
}
