using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RuckSsh.Models;

namespace RuckSsh.ViewModels;

/// <summary>A color preset in the settings dialog. Hex null = inherit; the swatch then shows the inherited color.</summary>
public record ColorChoice(string Name, string? Hex, string? Inherited = null)
{
    public string? Swatch => Hex ?? Inherited;
}

public record OverrideRow(HostNode Host, string Path, string Overrides)
{
    public bool InheritsAll => Overrides == "inherits all";
}

/// <summary>One dialog for folders and hosts. Blank field = inherit.</summary>
public partial class SettingsViewModel : ObservableObject
{
    private bool _clearPassword;

    public SettingsViewModel(ConnectionNode node)
    {
        Node = node;
        var s = node.Settings;
        _name = node.Name;
        _hostName = (node as HostNode)?.HostName ?? "";
        _user = s.User ?? "";
        _port = s.Port?.ToString() ?? "";
        _identityFile = s.IdentityFile ?? "";
        _proxyJump = s.ProxyJump ?? "";
        _extraOptions = s.ExtraOptions ?? "";
        _startupCommand = s.StartupCommand ?? "";
        _tunnels = s.Tunnels ?? "";
        _snippets = s.Snippets ?? "";
        _logSession = s.LogSession;
        _tags = s.Tags ?? "";
        _inherit = s.Inherit != false;
        _colorChoices = Colors(s.Color);
        _selectedColor = _colorChoices.First(c => c.Hex == s.Color);
        _autoTypePassword = s.AutoTypePassword;
        _hasSavedPassword = s.Password is not null;

        if (node is FolderNode folder)
            foreach (var host in Inheriting(folder))
                Children.Add(new OverrideRow(host, RelativePath(host, folder), SshCommand.Overrides(host)));
        _selectedChild = Children.FirstOrDefault();
    }

    public ConnectionNode Node { get; }
    public bool IsHost => Node is HostNode;
    public bool IsFolder => !IsHost;

    /// <summary>A live peer's name and address come from the VPN client on every refresh.</summary>
    public bool CanRename => !Node.IsInLiveFolder;
    public string Title => IsHost ? "Connection settings" : "Folder settings";
    public string Breadcrumb => $"Connections / {Node.PathText}";
    public string NameLabel => IsHost ? "Display name" : "Folder name";
    public string DefaultsHeading => IsHost ? "Settings for this host" : "Defaults for everything inside";
    public string DefaultsHelp => IsHost
        ? "Leave a field blank to inherit it from the folders above."
        : "Sub-folders and hosts inherit these. Set a field lower down to override it there.";

    [ObservableProperty] private string _name;
    [ObservableProperty] private string _hostName;
    [ObservableProperty] private string _user;
    [ObservableProperty] private string _port;
    [ObservableProperty] private string _identityFile;
    [ObservableProperty] private string _proxyJump;
    [ObservableProperty] private string _extraOptions;
    [ObservableProperty] private string _startupCommand;
    [ObservableProperty] private string _tunnels;
    [ObservableProperty] private string _snippets;
    [ObservableProperty] private string _tags;
    [ObservableProperty] private ColorChoice _selectedColor;

    /// <summary>Colors that read well on the dark theme.</summary>
    public static readonly ColorChoice[] Presets =
    [
        new("Red", "#F85149"), new("Orange", "#DB6D28"), new("Yellow", "#E3B341"),
        new("Green", "#3FB950"), new("Blue", "#58A6FF"), new("Purple", "#BC8CFF")
    ];

    /// <summary>The first entry is "inherit": it names the color it inherits, or None.</summary>
    [ObservableProperty] private List<ColorChoice> _colorChoices;

    private List<ColorChoice> Colors(string? current)
    {
        var (inherited, from) = SshCommand.Inherited(Node, c => c.Color, Inherit);
        var list = new List<ColorChoice> { new(inherited is null ? "None" : $"Inherit ({ColorName(inherited)} · from {from})", null, inherited) };
        list.AddRange(Presets);
        if (current is not null && Presets.All(c => c.Hex != current)) list.Add(new ColorChoice(current, current));
        return list;
    }

    /// <summary>"Inherit settings from parent folder". Off: nothing above this node applies, so every hint shows its
    /// plain example and the effective command is built from this node alone.</summary>
    [ObservableProperty] private bool _inherit;

    /// <summary>The checkbox only shows where there is a folder above.</summary>
    public bool HasParent => Node.Parent is not null;

    partial void OnInheritChanged(bool value)
    {
        var hex = SelectedColor?.Hex;
        ColorChoices = Colors(hex);
        SelectedColor = ColorChoices.First(c => c.Hex == hex);
        OnPropertyChanged(string.Empty);   // every hint, the password status and the effective command
    }

    /// <summary>The folders above that apply (none when the checkbox is off).</summary>
    private IEnumerable<ConnectionNode> Above => Inherit ? SshCommand.Chain(Node.Parent) : [];

    private static string ColorName(string hex) => Presets.FirstOrDefault(c => c.Hex == hex)?.Name ?? hex;

    /// <summary>Three-state: on, off, or null = inherit.</summary>
    [ObservableProperty] private bool? _logSession;
    [ObservableProperty] private bool _autoTypePassword;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PasswordStatus))]
    private bool _hasSavedPassword;

    /// <summary>Set from the PasswordBox in code-behind (PasswordBox can't bind).</summary>
    public string? NewPassword { get; set; }

    public string PasswordStatus => HasSavedPassword
        ? "Saved"
        : SshCommand.Inherited(Node, s => s.Password, Inherit).From is { } from ? $"Inherited from {from}" : "Not set";

    // ---------- Inherited hints (TextBox watermarks) ----------

    public string UserHint => Hint(s => s.User, "e.g. root");
    public string PortHint => Hint(s => s.Port, "22");
    public string IdentityHint => Hint(s => s.IdentityFile, "empty = keys from your SSH agent (Bitwarden)");
    public string JumpHint => Hint(s => s.ProxyJump, "None, connect directly");
    public string OptionsHint => Hint(s => s.ExtraOptions?.Replace("\n", " · "), "e.g. Compression yes");
    public string TunnelsHint => Hint(s => s.Tunnels?.Replace("\n", " · "), "e.g. LocalForward 8080 localhost:80");
    public string StartupHint => Hint(s => s.StartupCommand, "e.g. tmux new -A -s main");

    /// <summary>Tags add up, so the hint lists every folder tag above this node.</summary>
    public string TagsHint
    {
        get
        {
            var tags = Inherit ? SshCommand.Tags(Node.Parent) : [];
            if (tags.Count == 0) return "e.g. prod, web";
            var from = Above.Where(n => !string.IsNullOrWhiteSpace(n.Settings.Tags)).Select(n => n.Name);
            return $"{string.Join(", ", tags)}  ·  from {string.Join(", ", from)}";
        }
    }

    /// <summary>Snippets add up, so the hint lists every folder line above this node; these are added after its own.</summary>
    public string SnippetsHint
    {
        get
        {
            var lines = Inherit ? SshCommand.Snippets(Node.Parent) : [];
            if (lines.Count == 0) return "e.g. sudo systemctl restart nginx";
            var from = Above.Where(n => !string.IsNullOrWhiteSpace(n.Settings.Snippets)).Select(n => n.Name);
            return $"{string.Join(" · ", lines)}  ·  from {string.Join(", ", from)}";
        }
    }

    /// <summary>What the dash (inherit) state means here: the nearest folder's value, else off.</summary>
    public string LogHint
    {
        get
        {
            var (value, from) = SshCommand.Inherited(Node, s => s.LogSession, Inherit);
            var inherited = value is null ? "off" : $"{(value == bool.TrueString ? "on" : "off")} · from {from}";
            return $@"Dash = inherit ({inherited}). The log goes to logs\<host>\<date>.log next to ruck.exe, escape codes removed.";
        }
    }

    private string Hint(Func<ConnectionSettings, object?> field, string fallback)
    {
        var (value, from) = SshCommand.Inherited(Node, field, Inherit);
        return value is null ? fallback : $"{value}  ·  from {from}";
    }

    // ---------- Right panel ----------

    public ObservableCollection<OverrideRow> Children { get; } = new();
    public string AppliesToHeading => $"Applies to {Children.Count} connection{(Children.Count == 1 ? "" : "s")}";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EffectiveCommandTitle))]
    private OverrideRow? _selectedChild;

    public string EffectiveCommandTitle =>
        IsHost || SelectedChild is null ? "Effective command" : $"Effective command for {SelectedChild.Host.Name}";

    public string EffectiveCommand => Node switch
    {
        HostNode host => SshCommand.Build(host, Node, CurrentEdits(), "ssh"),
        _ when SelectedChild is not null => SshCommand.Build(SelectedChild.Host, Node, CurrentEdits(), "ssh"),
        _ => "No hosts in this folder yet."
    };

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is not (nameof(EffectiveCommand) or nameof(EffectiveCommandTitle)))
            base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(EffectiveCommand)));
    }

    /// <summary>Blank (inherit) or 1-65535. Anything else would be saved as "inherit" without a word.</summary>
    public bool IsPortValid => string.IsNullOrWhiteSpace(Port) || int.TryParse(Port.Trim(), out var p) && p is >= 1 and <= 65535;

    private HostEdits CurrentEdits() => new()
    {
        HostName = !CanRename ? ((HostNode)Node).HostName : string.IsNullOrWhiteSpace(HostName) ? Name.Trim() : HostName.Trim(),
        User = Blank(User),
        Port = int.TryParse(Port.Trim(), out var p) && p is >= 1 and <= 65535 ? p : null,
        IdentityFile = Blank(IdentityFile),
        ProxyJump = Blank(ProxyJump),
        ExtraOptions = Blank(ExtraOptions),
        StartupCommand = Blank(StartupCommand),
        Tunnels = Blank(Tunnels),
        Snippets = Blank(Snippets),
        LogSession = LogSession,
        Inherit = Inherit ? null : false,
        Color = SelectedColor?.Hex,
        Tags = Blank(string.Join(", ", Tags.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))),
        Password = _clearPassword ? null : Node.Settings.Password,
        AutoTypePassword = AutoTypePassword
    };

    [RelayCommand]
    private void ClearPassword()
    {
        _clearPassword = true;
        HasSavedPassword = false;
    }

    /// <summary>Applies the edits to the node. The caller writes config.json.</summary>
    public void Save()
    {
        var e = CurrentEdits();
        if (CanRename)
        {
            Node.Name = Name.Trim();
            if (Node is HostNode host) host.HostName = e.HostName;
        }

        var s = Node.Settings;
        s.Inherit = e.Inherit;
        s.User = e.User;
        s.Port = e.Port;
        s.IdentityFile = e.IdentityFile;
        s.ProxyJump = e.ProxyJump;
        s.ExtraOptions = e.ExtraOptions;
        s.StartupCommand = e.StartupCommand;
        s.Tunnels = e.Tunnels;
        s.Snippets = e.Snippets;
        s.LogSession = e.LogSession;
        s.Color = e.Color;
        s.Tags = e.Tags;
        s.AutoTypePassword = e.AutoTypePassword;
        s.Password = e.Password;
        if (!string.IsNullOrEmpty(NewPassword))
            s.Password = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(NewPassword), null, DataProtectionScope.CurrentUser));

        (Node as HostNode)?.RefreshCaption();
        (Node as FolderNode)?.RefreshSummary();
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim().Replace("\r\n", "\n");

    /// <summary>The hosts this folder's settings reach: not below a node that has inheriting turned off.</summary>
    private static IEnumerable<HostNode> Inheriting(FolderNode folder) =>
        folder.Children.Where(c => c.Settings.Inherit != false).SelectMany(c => c is FolderNode f ? Inheriting(f) : [(HostNode)c]);

    private static string RelativePath(ConnectionNode node, FolderNode root)
    {
        var parts = new List<string>();
        for (var n = node; n is not null && !ReferenceEquals(n, root); n = n.Parent) parts.Insert(0, n.Name);
        return string.Join(" / ", parts);
    }
}
