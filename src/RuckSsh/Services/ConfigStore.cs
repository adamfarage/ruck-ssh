using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Windows;
using RuckSsh.Models;

namespace RuckSsh.Services;

/// <summary>
/// config.json next to the exe, or where "--config" or ruck.location points (bring-your-own sync: OneDrive, Nextcloud, a Git folder).
/// Owns "connections" (the saved tree), "tailnet" and "netbird" (the live folders' own settings, plus "peers":
/// per-peer overrides by DNS name),
/// "recent" (host paths, newest first, for Quick connect), "session" (host paths of the tabs open at exit)
/// and "update" (when the update check last ran).
/// Every other section, like "terminal", is left as it is.
/// </summary>
public static class ConfigStore
{
    /// <summary>One line next to the exe: the config file or folder to use. %VARS% expand, a relative path is from the exe's folder.</summary>
    public static readonly string LocationPath = Path.Combine(AppContext.BaseDirectory, "ruck.location");

    /// <summary>"ruck.exe --config &lt;path&gt;" (relative to the current folder). Wins over ruck.location.</summary>
    public static readonly string? CommandLinePath = CommandLine();

    public static string ConfigPath { get; private set; } = InitialPath();

    /// <summary>Set when --config or ruck.location held a path that can't be used; Load tells the user once.</summary>
    private static string? _pathError;

    /// <summary>A bad --config value or an unreadable ruck.location would otherwise throw in the static initializer,
    /// and the app would never open a window (the B2 hidden-process hang): fall back to config.json next to the exe.</summary>
    private static string InitialPath()
    {
        try
        {
            return CommandLinePath is { } arg ? Resolve(arg, Environment.CurrentDirectory)
                : File.Exists(LocationPath) && File.ReadAllText(LocationPath).Trim() is { Length: > 0 } location ? Resolve(location, AppContext.BaseDirectory)
                : Resolve(AppContext.BaseDirectory, AppContext.BaseDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _pathError = ex.Message;
            return Resolve(AppContext.BaseDirectory, AppContext.BaseDirectory);
        }
    }

    private static string? CommandLine()
    {
        var args = Environment.GetCommandLineArgs();
        var i = Array.FindIndex(args, a => a.Equals("--config", StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    /// <summary>A .json path is the file itself; anything else is a folder that holds config.json.</summary>
    private static string Resolve(string path, string from)
    {
        var full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim().Trim('"')), from);
        return full.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && !Directory.Exists(full) ? full : Path.Combine(full, "config.json");
    }

    /// <summary>
    /// Writes ruck.location (blank or the default deletes it: back to config.json next to the exe). If the target doesn't exist
    /// yet, the current file is copied there and later saves go there too (unless --config is in use). The next start loads it.
    /// Returns the file the next start will use without --config.
    /// </summary>
    public static string SetLocation(string location)
    {
        var fallback = Resolve(AppContext.BaseDirectory, AppContext.BaseDirectory);
        var target = location.Length > 0 ? Resolve(location, AppContext.BaseDirectory) : fallback;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (!File.Exists(target))
        {
            if (File.Exists(ConfigPath)) File.Copy(ConfigPath, target);
            if (CommandLinePath == null) ConfigPath = target;
        }
        if (target.Equals(fallback, StringComparison.OrdinalIgnoreCase)) File.Delete(LocationPath);
        else File.WriteAllText(LocationPath, location + Environment.NewLine);
        return target;
    }

    /// <summary>Set when config.json couldn't be read or backed up: then it must not be overwritten.</summary>
    private static bool _saveBlocked;

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        AllowOutOfOrderMetadataProperties = true
    };

    // AllowDuplicateProperties = false: a duplicate key (e.g. a second "terminal" block added by hand) is then a
    // JsonException at parse time, handled below, instead of an ArgumentException on first access.
    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        AllowDuplicateProperties = false
    };

    /// <summary>An unreadable file (typo from a hand edit, half-written save) is copied to config.json.bad and the app starts empty.</summary>
    public static Config Load()
    {
        if (_pathError is { } pathError)
            MessageBox.Show(
                $"The config location from --config or ruck.location can't be used, so Ruck SSH uses config.json next to the exe.\n\n{pathError}",
                "Ruck SSH", MessageBoxButton.OK, MessageBoxImage.Warning);
        try
        {
            var root = File.Exists(ConfigPath)
                ? JsonNode.Parse(File.ReadAllText(ConfigPath), documentOptions: DocumentOptions) as JsonObject ?? new JsonObject()
                : new JsonObject();
            var nodes = root["connections"]?.Deserialize<List<ConnectionNode>>(Options) ?? [];
            foreach (var node in nodes) SetParents(node, null);
            return new Config(
                nodes,
                root["tailnet"]?.Deserialize<ConnectionSettings>(Options) ?? new(),
                root["netbird"]?.Deserialize<ConnectionSettings>(Options) ?? new(),
                root["recent"]?.Deserialize<List<string>>(Options) ?? [],
                root["session"]?.Deserialize<List<string>>(Options) ?? [],
                Peers(root["tailnet"]),
                Peers(root["netbird"]));
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or ArgumentException
                                       or IOException or UnauthorizedAccessException)
        {
            var copied = false;
            try
            {
                File.Copy(ConfigPath, ConfigPath + ".bad", true);
                copied = true;
            }
            catch (Exception copyError) when (copyError is IOException or UnauthorizedAccessException)
            {
                // Locked or read-only: without a backup, saving would overwrite the only copy, so don't save this run.
                _saveBlocked = true;
            }
            MessageBox.Show(
                $"{ConfigPath} could not be read, so Ruck SSH starts with an empty list. " +
                (copied ? "The file was copied to .bad next to it." :"It could not be backed up either, so nothing is saved until the app is restarted.") +
                $"\n\n{ex.Message}",
                "Ruck SSH", MessageBoxButton.OK, MessageBoxImage.Warning);
            return new Config([], new(), new(), [], [], Peers(null), Peers(null));
        }
    }

    /// <summary>"peers" inside a live folder's section: DNS name → that peer's settings.</summary>
    private static Dictionary<string, ConnectionSettings> Peers(JsonNode? section) =>
        new((section as JsonObject)?["peers"]?.Deserialize<Dictionary<string, ConnectionSettings>>(Options) ?? [], StringComparer.OrdinalIgnoreCase);

    private static readonly string NoSettings = JsonSerializer.Serialize(new ConnectionSettings(), Options);

    /// <summary>A live folder's section: its own settings, plus "peers" for every peer that overrides something.</summary>
    private static JsonNode Live(LiveFolder folder)
    {
        var section = JsonSerializer.SerializeToNode(folder.Settings, Options)!.AsObject();
        var peers = folder.Peers.Where(p => JsonSerializer.Serialize(p.Value, Options) != NoSettings).ToDictionary(p => p.Key, p => p.Value);
        if (peers.Count > 0) section["peers"] = JsonSerializer.SerializeToNode(peers, Options);
        return section;
    }

    /// <summary>Written to config.json.tmp and moved over config.json, so a crash mid-write never leaves a broken file.</summary>
    public static void Save(IEnumerable<ConnectionNode> nodes, LiveFolder tailnet, LiveFolder netbird, IEnumerable<string> recent, IEnumerable<string> session)
    {
        if (_saveBlocked || ReadRoot() is not { } root) return;
        root["connections"] = JsonSerializer.SerializeToNode(nodes.ToList(), Options);
        root["tailnet"] = Live(tailnet);
        root["netbird"] = Live(netbird);
        root["recent"] = JsonSerializer.SerializeToNode(recent.ToList(), Options);
        root["session"] = JsonSerializer.SerializeToNode(session.ToList(), Options);
        Write(root);
    }

    /// <summary>"update": { "lastCheck": "..." }, when the update check last ran (UTC). MinValue when it never did.</summary>
    public static DateTime LastUpdateCheck() =>
        (ReadRoot()?["update"] as JsonObject)?["lastCheck"] is JsonValue value && value.TryGetValue(out DateTime time) ? time : DateTime.MinValue;

    public static void SetLastUpdateCheck(DateTime time)
    {
        if (_saveBlocked || ReadRoot() is not { } root) return;
        root["update"] = new JsonObject { ["lastCheck"] = time };
        Write(root);
    }

    /// <summary>A locked file (a sync client busy with it) skips this save; the next save writes the full state again.</summary>
    private static void Write(JsonObject root)
    {
        try
        {
            var tmp = ConfigPath + ".tmp";
            Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
            File.WriteAllText(tmp, root.ToJsonString(Options));
            File.Move(tmp, ConfigPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>The current file, to keep sections this class doesn't own. Unreadable JSON (a hand edit while Ruck runs)
    /// is copied to .bad first, then the save rescues the in-memory state; the broken edit stays recoverable.
    /// Null while the file is locked, so the save is skipped instead of dropping those sections.</summary>
    private static JsonObject? ReadRoot()
    {
        try
        {
            return File.Exists(ConfigPath)
                ? JsonNode.Parse(File.ReadAllText(ConfigPath), documentOptions: DocumentOptions) as JsonObject ?? new JsonObject()
                : new JsonObject();
        }
        catch (JsonException)
        {
            try { File.Copy(ConfigPath, ConfigPath + ".bad", true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return new JsonObject();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void SetParents(ConnectionNode node, FolderNode? parent)
    {
        node.Parent = parent;
        if (node is FolderNode folder)
            foreach (var child in folder.Children) SetParents(child, folder);
    }
}

public record Config(List<ConnectionNode> Connections, ConnectionSettings Tailnet, ConnectionSettings NetBird, List<string> Recent, List<string> Session,
    Dictionary<string, ConnectionSettings> TailnetPeers, Dictionary<string, ConnectionSettings> NetBirdPeers);
