using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace RuckSsh.Models;

/// <summary>
/// SSH settings on a folder or host. Every field is optional: null means "inherit from the parent folder".
/// </summary>
public partial class ConnectionSettings : ObservableObject
{
    /// <summary>false = nothing from the folders above applies to this node: every inheritance walk stops here
    /// (<see cref="SshCommand.Chain"/>). Null = inherit, the default, and then it is not saved.</summary>
    [ObservableProperty][property: JsonPropertyName("inherit")] private bool? _inherit;

    [ObservableProperty] private string? _user;
    [ObservableProperty] private int? _port;
    [ObservableProperty] private string? _identityFile;
    [ObservableProperty] private string? _proxyJump;

    /// <summary>DPAPI (CurrentUser) protected password, base64. Null = inherit / none.</summary>
    [ObservableProperty] private string? _password;

    /// <summary>Travels with <see cref="Password"/>: type it when the host prompts.</summary>
    [ObservableProperty] private bool _autoTypePassword = true;

    /// <summary>Extra ssh -o options, one per line ("ServerAliveInterval 30").</summary>
    [ObservableProperty] private string? _extraOptions;

    [ObservableProperty] private string? _startupCommand;

    /// <summary>Saved tunnels, one ssh_config forward per line ("LocalForward 8080 localhost:80", "DynamicForward 1080").
    /// Started from the host's menu as a separate hidden ssh -N.</summary>
    [ObservableProperty] private string? _tunnels;

    /// <summary>Saved commands, one per line. Unlike the other fields they add up: the host's lines, then each folder's
    /// above it (<see cref="SshCommand.Snippets"/>). Typing ">" in Quick connect lists them for the active tab.</summary>
    [ObservableProperty] private string? _snippets;

    /// <summary>Append the tab's output to logs\&lt;host&gt;\&lt;yyyy-MM-dd&gt;.log next to the exe. Null = inherit.</summary>
    [ObservableProperty] private bool? _logSession;

    /// <summary>"#RRGGBB": a marker on the tree row and a stripe on the tab (prod = red). Null = inherit.</summary>
    [ObservableProperty] private string? _color;

    /// <summary>Comma-separated. Like snippets they add up: the host's tags, then each folder's (<see cref="SshCommand.Tags"/>).
    /// Quick connect searches them.</summary>
    [ObservableProperty] private string? _tags;
}

/// <summary>Saved in config.json as "connections" with a "type" of folder or host. Parent is rebuilt after load.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(FolderNode), "folder")]
[JsonDerivedType(typeof(HostNode), "host")]
public abstract partial class ConnectionNode : ObservableObject
{
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private bool _isExpanded = true;
    [ObservableProperty][property: JsonIgnore] private bool _isSelected;

    public ConnectionSettings Settings { get; set; } = new();

    [JsonIgnore] public FolderNode? Parent { get; set; }

    /// <summary>A peer in the Tailnet or NetBird folder: not saved in the tree, can't be renamed, moved or deleted, can be
    /// saved to a folder. Its settings are a per-peer override kept in the live folder's <see cref="LiveFolder.Peers"/>.</summary>
    [JsonIgnore] public bool IsInLiveFolder => Parent is LiveFolder;
    [JsonIgnore] public bool IsLiveRelated => this is LiveFolder || IsInLiveFolder;
    [JsonIgnore] public bool IsEditable => true;
    [JsonIgnore] public virtual bool IsDeletable => !IsInLiveFolder;
    /// <summary>The node menu's Refresh: live folders and their peers, and folders made by the Import menu.</summary>
    [JsonIgnore] public bool CanRefresh => IsLiveRelated || this is FolderNode { ImportSource: not null };
    [JsonIgnore] public bool CanSaveToFolder => this is HostNode && IsInLiveFolder;
    [JsonIgnore] public bool IsHost => this is HostNode;

    /// <summary>A host whose resolved settings have tunnel lines ("Start tunnels" in its menu).</summary>
    [JsonIgnore] public bool HasTunnels => this is HostNode && SshCommand.TunnelLines(SshCommand.Resolve(this)).Length > 0;

    /// <summary>The color set here or on the nearest folder above (tree marker).</summary>
    [JsonIgnore] public string? ResolvedColor => SshCommand.Resolve(this).Color;

    /// <summary>Settings changed somewhere above: re-read <see cref="HasTunnels"/> and <see cref="ResolvedColor"/>.</summary>
    public void RefreshInherited()
    {
        OnPropertyChanged(nameof(HasTunnels));
        OnPropertyChanged(nameof(ResolvedColor));
    }

    /// <summary>"Home Lab / VMs / haos"</summary>
    [JsonIgnore] public string PathText => Parent is null ? Name : $"{Parent.PathText} / {Name}";
}

public partial class FolderNode : ConnectionNode
{
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public ObservableCollection<ConnectionNode> Children { get; } = new();

    [JsonIgnore] public virtual bool IsLive => false;

    /// <summary>Set on a folder made by the Import menu: "tailnet", "netbird", "ssh" or "bitwarden". Its Refresh
    /// re-runs that import into it.</summary>
    [JsonPropertyName("importSource")] public string? ImportSource { get; set; }

    /// <summary>Right-hand caption in the tree.</summary>
    [JsonIgnore] public virtual string? Summary => Settings.User;

    public T Add<T>(T node) where T : ConnectionNode
    {
        node.Parent = this;
        Children.Add(node);
        return node;
    }

    public void RefreshSummary() => OnPropertyChanged(nameof(Summary));
}

/// <summary>A folder filled from a VPN client's status (Tailnet, NetBird). Not saved; its own Settings are defaults for every peer.</summary>
public abstract partial class LiveFolder : FolderNode
{
    protected LiveFolder() => Children.CollectionChanged += (_, _) => RefreshSummary();

    /// <summary>Per-peer settings by DNS name (fqdn for NetBird), saved as "peers" in the folder's config section.
    /// A live peer's Settings is its entry here; peers that left keep theirs, so it applies again when they return.</summary>
    [JsonIgnore] public Dictionary<string, ConnectionSettings> Peers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public override bool IsLive => true;
    public override bool IsDeletable => false;
    public override string? Summary => $"{Children.Count} nodes";
}

/// <summary>Live folder filled from `tailscale status --json`: Tailscale SSH nodes only (Self included when it is one).
/// Saved hosts still get online dots from every peer.</summary>
public partial class TailnetFolder : LiveFolder
{
    public TailnetFolder() => Name = "Tailnet";
    public override string? Summary => $"{Children.Count} SSH nodes";
}

/// <summary>Live folder filled from `netbird status --json`. Only in the tree when NetBird is installed.</summary>
public partial class NetBirdFolder : LiveFolder
{
    public NetBirdFolder() => Name = "NetBird";
}

public partial class HostNode : ConnectionNode
{
    [ObservableProperty] private string _hostName = "";

    /// <summary>true = online, false = offline, null = unknown.</summary>
    [ObservableProperty][property: JsonIgnore] private bool? _isOnline;

    /// <summary>Set for live peers ("linux · tag:gateway", a NetBird IP). Saved hosts derive their caption from overrides.</summary>
    [ObservableProperty][property: JsonIgnore] private string? _detail;

    /// <summary>An imported .ssh alias's resolved address (ssh -G hostname), shown as its caption. The host still connects
    /// by its alias (HostName), so ssh applies the alias's whole Host block.</summary>
    [ObservableProperty] private string? _address;

    /// <summary>Path of an earlier saved host with the same HostName, User and Port (caption "duplicate of ...").</summary>
    [ObservableProperty][property: JsonIgnore] private string? _duplicateOf;

    partial void OnDuplicateOfChanged(string? value) => RefreshCaption();

    /// <summary>Its tunnel ssh -N is running (dot in the tree, "Stop tunnels" in the menu).</summary>
    [ObservableProperty][property: JsonIgnore] private bool _tunnelsRunning;

    [JsonIgnore]
    public string Caption =>
        Detail
        ?? (DuplicateOf is { } original ? $"duplicate of {original}"
        : Address is not null ? Address
        : Settings.Password is not null ? "password saved"
        : Settings.User is not null ? $"user: {Settings.User}"
        : Settings.Port is not null ? $"port {Settings.Port}"
        : Settings.ProxyJump is not null ? $"via {Settings.ProxyJump}"
        : "");

    public void RefreshCaption() => OnPropertyChanged(nameof(Caption));
}
