using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RuckSsh.Models;
using RuckSsh.Services;

namespace RuckSsh.ViewModels;

public partial class MainViewModel : ObservableObject
{
    public MainViewModel()
    {
        var config = ConfigStore.Load();
        foreach (var node in config.Connections) Roots.Add(node);
        // Folders the Import menu made before it marked them: Refresh works on those too.
        foreach (var folder in Roots.OfType<FolderNode>().Where(f => f.ImportSource is null))
            folder.ImportSource = folder.Name switch { "Tailnet hosts" => "tailnet", "NetBird hosts" => "netbird", "Local SSH" => "ssh", _ => null };
        Recent = config.Recent;
        RefreshDuplicates();

        Tailnet = new TailnetFolder { Settings = config.Tailnet, Peers = config.TailnetPeers };
        Roots.Add(Tailnet);
        NetBirdFolder = new NetBirdFolder { Settings = config.NetBird, Peers = config.NetBirdPeers };
        if (File.Exists(NetBird.ExePath)) Roots.Add(NetBirdFolder);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        timer.Tick += (_, _) => _ = RefreshLiveAsync();
        timer.Start();
        _ = RefreshLiveAsync();

        // Update check: first a few seconds after start, then hourly; CheckForUpdateAsync itself keeps it to once per 24 h.
        var update = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        update.Tick += (_, _) =>
        {
            update.Interval = TimeSpan.FromHours(1);
            _ = CheckForUpdateAsync();
        };
        update.Start();

        Tabs.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasNoTabs));
            OnPropertyChanged(nameof(BroadcastText));
        };
        SessionTabViewModel.Broadcast = (pane, data, paste) =>
        {
            var source = pane.Owner ?? pane;
            foreach (var tab in BroadcastTargets(source)) tab.Mirror(data, paste);
            if (Broadcast == BroadcastScope.All || Broadcast == BroadcastScope.Folder && source.Host is not null)
                (pane == source ? source.Second : source)?.MirrorPane(data, paste);
        };
        OpenLocalShell(null);

        // Reopen the saved-host tabs that were open at exit (live peers aren't known yet at this point).
        var saved = SavedHosts().ToList();
        try
        {
            foreach (var path in config.Session)
                if (saved.FirstOrDefault(h => h.PathText == path) is { } host)
                    AddTab(new SessionTabViewModel(host.Name, SshCommand.Build(host), null, host), false);
        }
        catch (ToolNotFoundException)
        {
            // No ssh.exe: start with the local tab only; connecting later says what is missing.
        }
        SelectedTab = Tabs[0];
    }

    public ObservableCollection<ConnectionNode> Roots { get; } = new();
    public TailnetFolder Tailnet { get; }

    /// <summary>Always made, so its settings are kept in config.json; only in <see cref="Roots"/> when NetBird is installed.</summary>
    public NetBirdFolder NetBirdFolder { get; }

    /// <summary>PathText of recently connected hosts, newest first (Quick connect shows them first).</summary>
    public List<string> Recent { get; }
    public ObservableCollection<SessionTabViewModel> Tabs { get; } = new();
    public LocalBrowserViewModel Local { get; } = new();
    public RemoteBrowserViewModel Remote { get; } = new();
    public bool HasNoTabs => Tabs.Count == 0;

    [ObservableProperty] private SessionTabViewModel? _selectedTab;
    [ObservableProperty] private TransferViewModel? _activeTransfer;

    /// <summary>The file pane's Local | Remote switch. Remote follows the selected tab's host.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowLocal))]
    private bool _showRemote;

    public bool ShowLocal
    {
        get => !ShowRemote;
        set => ShowRemote = !value;
    }

    partial void OnSelectedTabChanged(SessionTabViewModel? oldValue, SessionTabViewModel? newValue)
    {
        if (oldValue is not null) oldValue.IsSelected = false;
        if (newValue is not null) newValue.IsSelected = true;
        SyncRemote();
        OnPropertyChanged(nameof(BroadcastText));
    }

    partial void OnShowRemoteChanged(bool value) => SyncRemote();

    /// <summary>Only while the remote pane is shown, so switching tabs in Local mode starts no sftp.</summary>
    private void SyncRemote()
    {
        if (ShowRemote) Remote.Host = SelectedTab?.Host;
    }

    /// <summary>Write the saved tree and the live folders' settings (with their per-peer overrides) to config.json. Called after every change.</summary>
    public void Save()
    {
        RefreshDuplicates();
        ConfigStore.Save(
        SavedRoots,
        Tailnet,
        NetBirdFolder,
        Recent,
        Tabs.Where(t => t.Host is { IsInLiveFolder: false }).Select(t => t.Host!.PathText));
    }

    /// <summary>"duplicate of &lt;path&gt;" on each saved host whose HostName, User and Port match an earlier saved host.</summary>
    private void RefreshDuplicates()
    {
        var first = new Dictionary<string, HostNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var host in SavedHosts())
        {
            var s = SshCommand.Resolve(host);
            var key = $"{s.User}@{host.HostName}:{s.Port ?? 22}";
            host.DuplicateOf = first.TryGetValue(key, out var original) ? original.PathText : null;
            first.TryAdd(key, host);
        }
    }

    // ---------- Tree queries ----------

    private IEnumerable<ConnectionNode> SavedRoots => Roots.Where(r => r is not LiveFolder);

    public IEnumerable<HostNode> SavedHosts() => SavedRoots.SelectMany(Flatten).OfType<HostNode>();

    public IEnumerable<FolderNode> SavedFolders() => SavedRoots.SelectMany(Flatten).OfType<FolderNode>();

    private static IEnumerable<ConnectionNode> Flatten(ConnectionNode node) =>
        node is FolderNode f ? f.Children.SelectMany(Flatten).Prepend(node) : [node];

    // ---------- Live folders (Tailnet, NetBird) ----------

    private bool _refreshing;

    /// <summary>`tailscale status --json` and `netbird status --json` → each live folder's children (updated in place,
    /// so selection survives), plus IsOnline on saved hosts from both.</summary>
    public async Task RefreshLiveAsync()
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            var tailnet = Tailscale.StatusAsync();
            var netbird = Roots.Contains(NetBirdFolder) ? NetBird.StatusAsync() : Task.FromResult<List<LivePeer>?>(null);
            var lists = await Task.WhenAll(tailnet, netbird);
            if (lists[0] is { } t) Update(Tailnet, t.Where(p => p.Ssh).ToList());
            if (lists[1] is { } n) Update(NetBirdFolder, n);
            if (lists.All(l => l is null)) return;

            var peers = lists.SelectMany(l => l ?? []).ToList();
            var allAnswered = lists.All(l => l is not null) || !Roots.Contains(NetBirdFolder);
            foreach (var host in SavedHosts())
            {
                var match = peers.FirstOrDefault(p => p.Names.Contains(host.HostName, StringComparer.OrdinalIgnoreCase));
                if (match is not null || allAnswered) host.IsOnline = match?.Online;
            }
        }
        finally
        {
            _refreshing = false;
        }
    }

    private void Update(LiveFolder folder, List<LivePeer> peers)
    {
        var existing = new Dictionary<string, HostNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in folder.Children.OfType<HostNode>()) existing[node.HostName] = node;
        foreach (var gone in existing.Values.Where(n => !peers.Any(p => p.Address.Equals(n.HostName, StringComparison.OrdinalIgnoreCase))).ToList())
        {
            StopTunnels(gone);
            folder.Children.Remove(gone);
        }
        foreach (var peer in peers)
        {
            if (!existing.TryGetValue(peer.Address, out var node))
            {
                // The peer's saved override (or a new empty one): edits land in folder.Peers and survive every refresh.
                if (!folder.Peers.TryGetValue(peer.Address, out var settings)) folder.Peers[peer.Address] = settings = new();
                node = folder.Add(new HostNode { HostName = peer.Address, Settings = settings });
            }
            node.Name = peer.Name;
            node.Detail = peer.Detail;
            node.IsOnline = peer.Online;
        }
    }

    /// <summary>Copy a live (Tailnet or NetBird) peer into a saved folder (null = top level), with the peer's own settings.</summary>
    public HostNode SaveToFolder(HostNode peer, FolderNode? folder)
    {
        var settings = JsonSerializer.Deserialize<ConnectionSettings>(JsonSerializer.Serialize(peer.Settings))!;
        var host = new HostNode { Name = peer.Name, HostName = peer.HostName, IsOnline = peer.IsOnline, Settings = settings };
        Place(host, folder);
        Save();
        return host;
    }

    // ---------- Tabs ----------

    public void Connect(HostNode host, bool replaceCurrent = false)
    {
        AddTab(new SessionTabViewModel(host.Name, SshCommand.Build(host), null, host), replaceCurrent);
        Remember(host.PathText);
    }

    public void ConnectAdHoc(string target, bool replaceCurrent = false)
    {
        AddTab(new SessionTabViewModel(target, SshCommand.AdHoc(target), adHocTarget: target), replaceCurrent);
        Remember(QuickConnectViewModel.AdHocPrefix + target);
    }

    /// <summary>Most recent first, 20 at most. Hosts by PathText, ad hoc targets as "ssh:&lt;text&gt;".</summary>
    private void Remember(string key)
    {
        Recent.Remove(key);
        Recent.Insert(0, key);
        if (Recent.Count > 20) Recent.RemoveRange(20, Recent.Count - 20);
        Save();
    }

    [RelayCommand]
    public void OpenLocalShell(string? folder) =>
        AddTab(new SessionTabViewModel("PowerShell", SshCommand.LocalShell, folder), false);

    /// <summary>Same title and target. A host's command is built again so current settings apply.</summary>
    [RelayCommand]
    private void Duplicate(SessionTabViewModel tab) =>
        AddTab(new SessionTabViewModel(
            tab.Title,
            tab.Host is not null ? SshCommand.Build(tab.Host) : tab.CommandLine,
            tab.WorkingDirectory,
            tab.Host,
            tab.IsLocal || tab.Host is not null ? null : tab.Target), false);

    private void AddTab(SessionTabViewModel tab, bool replaceCurrent)
    {
        var index = Tabs.Count;
        if (replaceCurrent && SelectedTab is { } current)
        {
            index = Tabs.IndexOf(current);
            Tabs.RemoveAt(index);
            current.Kill();
        }
        // The banner's count reads both panes' states (Live), so a split tab's second pane is watched too.
        tab.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SessionTabViewModel.State)) OnPropertyChanged(nameof(BroadcastText));
            if (e.PropertyName == nameof(SessionTabViewModel.Second) && tab.Second is { } second)
                second.PropertyChanged += (_, e2) =>
                {
                    if (e2.PropertyName == nameof(SessionTabViewModel.State)) OnPropertyChanged(nameof(BroadcastText));
                };
        };
        Tabs.Insert(index, tab);
        SelectedTab = tab;
    }

    [RelayCommand]
    private void CloseTab(SessionTabViewModel? tab)
    {
        tab ??= SelectedTab;
        if (tab is null) return;
        var index = Tabs.IndexOf(tab);
        var wasSelected = ReferenceEquals(tab, SelectedTab);
        Tabs.Remove(tab);
        tab.Kill();
        if (wasSelected) SelectedTab = Tabs.Count == 0 ? null : Tabs[Math.Min(index, Tabs.Count - 1)];
    }

    public void CycleTab(int delta)
    {
        if (Tabs.Count == 0) return;
        var i = SelectedTab is null ? 0 : Tabs.IndexOf(SelectedTab);
        SelectedTab = Tabs[(i + delta + Tabs.Count) % Tabs.Count];
    }

    public void SelectTab(int index)
    {
        if (index >= 0 && index < Tabs.Count) SelectedTab = Tabs[index];
    }

    // ---------- Broadcast input ----------

    /// <summary>Off, or mirror what is typed in a tab to the other live tabs in its folder, or to all of them.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BroadcastText))]
    private BroadcastScope _broadcast;

    /// <summary>The other live tabs that get input typed in source. Folder = host tabs with the same parent folder.</summary>
    public IEnumerable<SessionTabViewModel> BroadcastTargets(SessionTabViewModel source) => Broadcast switch
    {
        BroadcastScope.All => Tabs.Where(t => t != source && Live(t)),
        BroadcastScope.Folder when source.Host is { } host =>
            Tabs.Where(t => t != source && Live(t) && t.Host is { } other && other.Parent == host.Parent),
        _ => [],
    };

    /// <summary>A tab is live while either of its panes is.</summary>
    private static bool Live(SessionTabViewModel t) => t.State != SessionState.Closed || t.Second is { State: not SessionState.Closed };

    /// <summary>The banner above the terminals while broadcast is on, counted for the selected tab.</summary>
    public string? BroadcastText
    {
        get
        {
            if (Broadcast == BroadcastScope.Off) return null;
            var count = SelectedTab is null ? 0 : BroadcastTargets(SelectedTab).Count();
            var tabs = count == 1 ? "1 tab" : $"{count} tabs";
            if (Broadcast == BroadcastScope.All) return $"Broadcasting to {tabs}: what you type goes to every open tab";
            return SelectedTab?.Host is { } host
                ? $"Broadcasting to {tabs} in {host.Parent?.Name ?? "the top level"}: what you type goes to every tab in this folder"
                : $"Broadcasting to {tabs}: this tab is not a saved host, so it has no folder";
        }
    }

    [RelayCommand]
    private void TurnOffBroadcast() => Broadcast = BroadcastScope.Off;

    // ---------- Transfers (scp, sftp) ----------

    /// <summary>Where downloads land: the local pane's folder, or Downloads when it shows This PC.</summary>
    public string DownloadFolder => Local.CurrentPath.Length > 0
        ? Local.CurrentPath
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    /// <summary>Files and folders dropped on a host or its tab, in one scp to the host's ~/.</summary>
    public async Task StartUpload(string[] paths, HostNode target)
    {
        if (await RefuseLinksAsync(paths)) return;
        RunTransfer(
            new TransferViewModel(ItemsName(paths), $"to {SshCommand.Target(target)}:~/ · scp") { Status = "Uploading…" },
            new ProcessStartInfo(SshCommand.Exe("scp.exe"), SshCommand.ScpArguments(target, paths, SshCommand.Remote(target, "~/"))) { RedirectStandardError = true },
            null,
            null);
    }

    /// <summary>A remote file or folder into a local folder; the local pane refreshes when it lands.</summary>
    public void StartDownload(HostNode source, string remotePath, string localFolder) =>
        RunTransfer(
            new TransferViewModel(remotePath, $"from {SshCommand.Target(source)} to {localFolder} · scp") { Status = "Downloading…" },
            new ProcessStartInfo(SshCommand.Exe("scp.exe"), SshCommand.ScpArguments(source, [SshCommand.Remote(source, remotePath)], localFolder)) { RedirectStandardError = true },
            null,
            Local.RefreshCommand.Execute);

    /// <summary>Local files and folders dropped on the remote pane: one sftp "put -r" each, into its current folder.</summary>
    public async Task StartRemoteUpload(string[] paths, HostNode target, string remoteFolder)
    {
        if (await RefuseLinksAsync(paths)) return;
        RunTransfer(
            new TransferViewModel(ItemsName(paths), $"to {SshCommand.Target(target)}:{remoteFolder} · sftp") { Status = "Uploading…" },
            Sftp.StartInfo(target),
            string.Concat(paths.Select(p => $"put -r {Sftp.Local(p)} {Sftp.Quote(remoteFolder)}\n")),
            Remote.RefreshCommand.Execute);
    }

    /// <summary>scp -r and sftp put -r follow links, so a symlink or junction in a dropped folder could send files from
    /// outside it. A reparse point anywhere in what was dropped (or a dropped link itself): nothing is uploaded.</summary>
    private static bool RefuseLinks(string[] paths)
    {
        var walk = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 };
        return paths.Any(p => File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint)
            || Directory.Exists(p) && new DirectoryInfo(p).EnumerateFileSystemInfos("*", walk).Any(i => i.Attributes.HasFlag(FileAttributes.ReparsePoint)));
    }

    private async Task<bool> RefuseLinksAsync(string[] paths)
    {
        if (!await Task.Run(() => RefuseLinks(paths))) return false;
        var refused = new TransferViewModel(ItemsName(paths), "not uploaded") { Status = "This folder contains links or junctions, so it wasn't uploaded.", IsIndeterminate = false };
        ActiveTransfer = refused;
        ClearLater(refused);
        return true;
    }

    /// <summary>A remote file or folder from the remote pane into a local folder with sftp "get -r"; the local pane
    /// refreshes when it lands.</summary>
    public void StartRemoteDownload(HostNode source, string remotePath, string localFolder) =>
        RunTransfer(
            new TransferViewModel(remotePath, $"from {SshCommand.Target(source)} to {localFolder} · sftp") { Status = "Downloading…" },
            Sftp.StartInfo(source),
            $"get -r {Sftp.Quote(remotePath)} {Sftp.Local(localFolder)}\n",
            Local.RefreshCommand.Execute);

    private readonly List<Process> _transfers = new();

    /// <summary>On exit: scp and sftp transfers still running are killed, not left hidden.</summary>
    public void KillTransfers()
    {
        foreach (var process in _transfers.ToList())
            try { process.Kill(true); } catch (InvalidOperationException) { }
        _transfers.Clear();
    }

    private static string ItemsName(string[] paths) => paths.Length == 1 ? Path.GetFileName(paths[0].TrimEnd('\\')) : $"{paths.Length} items";

    /// <summary>Hidden scp.exe or sftp.exe (with its batch on stdin). The card shows the latest transfer and clears a
    /// few seconds after it ends.</summary>
    private async void RunTransfer(TransferViewModel transfer, ProcessStartInfo psi, string? batch, Action<object?>? onDone)
    {
        ActiveTransfer = transfer;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        var tool = Path.GetFileNameWithoutExtension(psi.FileName);
        try
        {
            using var process = Askpass.Start(psi);
            transfer.Process = process;
            _transfers.Add(process);
            var error = Sftp.TailAsync(process.StandardError, 64 * 1024);
            var output = psi.RedirectStandardOutput ? Sftp.TailAsync(process.StandardOutput, 0) : Task.FromResult("");
            if (batch is not null) await Sftp.WriteBatchAsync(process, batch);
            await process.WaitForExitAsync();
            await output;
            var lastError = Sftp.LastLine(await error);
            transfer.Status = transfer.IsCancelled ? "Cancelled"
                : process.ExitCode == 0 ? "Done"
                : $"Failed: {lastError ?? $"{tool} exited with {process.ExitCode}"}";
            transfer.Progress = process.ExitCode == 0 ? 100 : 0;
            if (process.ExitCode == 0) onDone?.Invoke(null);
            _transfers.Remove(process);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException)
        {
            transfer.Status = $"Failed: {ex.Message}";
        }
        transfer.IsIndeterminate = false;

        ClearLater(transfer);
    }

    /// <summary>The card clears a few seconds after a transfer ends (longer when it shows an error).</summary>
    private async void ClearLater(TransferViewModel transfer)
    {
        await Task.Delay(TimeSpan.FromSeconds(transfer.Status == "Done" ? 4 : 10));
        if (ReferenceEquals(ActiveTransfer, transfer)) ActiveTransfer = null;
    }

    [RelayCommand]
    private void CancelTransfer()
    {
        ActiveTransfer?.Cancel();
        ActiveTransfer = null;
    }

    // ---------- Tunnels ----------

    /// <summary>Running tunnel ssh per host, with its number of forward lines (for the status bar).</summary>
    private readonly Dictionary<HostNode, (Process Process, int Lines)> _tunnels = new();

    /// <summary>"Ruck 1.2.0 is available" when GitHub has a newer release; the status-bar link opens <see cref="UpdateUrl"/>.</summary>
    [ObservableProperty] private string? _updateText;
    [ObservableProperty] private string? _updateUrl;

    private async Task CheckForUpdateAsync()
    {
        if (UpdateCheck.Repository.Length == 0 || DateTime.UtcNow - ConfigStore.LastUpdateCheck() < TimeSpan.FromHours(24)) return;
        ConfigStore.SetLastUpdateCheck(DateTime.UtcNow);
        if (await UpdateCheck.NewerReleaseAsync(UpdateCheck.Repository) is not { } release) return;
        UpdateUrl = release.Url;
        UpdateText = $"Ruck {release.Version} is available";
    }

    /// <summary>Opens the release page in the default browser (NewerReleaseAsync only returns https://github.com/ pages).</summary>
    [RelayCommand]
    private void OpenUpdate()
    {
        if (UpdateUrl != null) Askpass.Start(new ProcessStartInfo(UpdateUrl) { UseShellExecute = true });
    }

    /// <summary>"3 tunnels running" in the status bar, or why a host's tunnels stopped on their own. Null = nothing to show.</summary>
    [ObservableProperty] private string? _tunnelStatus;

    /// <summary>One hidden ssh -N with every resolved forward line of the host.</summary>
    public async void StartTunnels(HostNode host)
    {
        var lines = SshCommand.TunnelLines(SshCommand.Resolve(host)).Length;
        if (lines == 0 || _tunnels.ContainsKey(host)) return;
        var psi = new ProcessStartInfo(SshCommand.Exe("ssh.exe"), SshCommand.TunnelArguments(host))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };
        Process process;
        try
        {
            process = Askpass.Start(psi);
        }
        catch (Win32Exception ex)
        {
            TunnelStatus = $"Tunnels to {host.Name} failed: {ex.Message}";
            return;
        }
        _tunnels[host] = (process, lines);
        host.TunnelsRunning = true;
        UpdateTunnelStatus();

        var error = Sftp.TailAsync(process.StandardError, 64 * 1024);
        await process.WaitForExitAsync();
        var lastError = Sftp.LastLine(await error);
        // Stopped from the menu, on delete or on exit: StopTunnels already removed it.
        if (!_tunnels.TryGetValue(host, out var running) || !ReferenceEquals(running.Process, process)) return;
        _tunnels.Remove(host);
        host.TunnelsRunning = false;
        UpdateTunnelStatus();
        TunnelStatus = $"Tunnels to {host.Name} stopped: {lastError ?? $"ssh exited with {process.ExitCode}"}";
        process.Dispose();
    }

    public void StopTunnels(HostNode host)
    {
        if (!_tunnels.Remove(host, out var running)) return;
        host.TunnelsRunning = false;
        try
        {
            running.Process.Kill(true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // Already gone.
        }
        UpdateTunnelStatus();
    }

    /// <summary>App exit: no tunnel outlives the window.</summary>
    public void StopAllTunnels()
    {
        foreach (var host in _tunnels.Keys.ToList()) StopTunnels(host);
    }

    private void UpdateTunnelStatus()
    {
        var count = _tunnels.Values.Sum(t => t.Lines);
        TunnelStatus = count == 0 ? null : $"{count} tunnel{(count == 1 ? "" : "s")} running";
    }

    /// <summary>After a settings edit or a move: inherited tunnel lines and colors may have changed for any node or tab.</summary>
    public void RefreshInherited()
    {
        foreach (var node in Roots.SelectMany(Flatten)) node.RefreshInherited();
        foreach (var tab in Tabs) tab.RefreshColor();
    }

    // ---------- Tree edits ----------

    public HostNode NewHost(ConnectionNode? near) => Insert(new HostNode { Name = "new-host" }, near);

    public FolderNode NewFolder(ConnectionNode? near) => Insert(new FolderNode { Name = "New folder" }, near);

    private T Insert<T>(T node, ConnectionNode? near) where T : ConnectionNode
    {
        var parent = near switch
        {
            LiveFolder => null,
            FolderNode f when !f.IsInLiveFolder => f,
            { Parent: { } p } when p is not LiveFolder => p,
            _ => null
        };
        Place(node, parent);
        return node;
    }

    /// <summary>Into a folder (expanded), or at the top level just above the live folders (Tailnet first); then selected.</summary>
    private void Place(ConnectionNode node, FolderNode? folder)
    {
        if (folder is null)
        {
            node.Parent = null;
            Roots.Insert(Roots.IndexOf(Tailnet), node);
        }
        else
        {
            folder.IsExpanded = true;
            folder.Add(node);
        }
        node.IsSelected = true;
    }

    private void Detach(ConnectionNode node)
    {
        if (node.Parent is { } parent) parent.Children.Remove(node);
        else Roots.Remove(node);
    }

    // ---------- Import (Tailnet, NetBird, .ssh, Bitwarden keys) ----------

    /// <summary>The folder that import fills: the saved folder marked with that source (wherever it was renamed or moved
    /// to), else the saved top-level folder of that name, else a new one above Tailnet. It is marked with the source.</summary>
    private FolderNode ImportFolder(string name, string source)
    {
        var folder = SavedFolders().FirstOrDefault(f => f.ImportSource == source)
                     ?? Roots.OfType<FolderNode>().FirstOrDefault(f => f is not LiveFolder && f.Name == name);
        if (folder is null)
        {
            folder = new FolderNode { Name = name };
            Roots.Insert(Roots.IndexOf(Tailnet), folder);
        }
        folder.ImportSource = source;
        return folder;
    }

    /// <summary>Adds the hosts that folder (and its sub-folders) doesn't hold yet: a new name, and no host there with the
    /// same HostName and User and Port (a host-only entry matches any user and port). Re-runnable.
    /// The imported hosts are ordinary saved hosts: edit, move or delete them like any other.</summary>
    private ImportResult AddImported(FolderNode folder, IEnumerable<HostNode> hosts)
    {
        var have = Flatten(folder).OfType<HostNode>().ToList();
        var added = 0;
        foreach (var host in hosts)
        {
            var (user, port) = (host.Settings.User, host.Settings.Port);
            if (have.Any(h => h.Name.Equals(host.Name, StringComparison.OrdinalIgnoreCase)
                || h.HostName.Equals(host.HostName, StringComparison.OrdinalIgnoreCase)
                   && (user is null && port is null || h.Settings.User == user && h.Settings.Port == port))) continue;
            have.Add(host);
            folder.Add(host);
            added++;
        }
        folder.IsExpanded = true;
        Save();
        return new ImportResult(added, folder.Name);
    }

    /// <summary>Refresh on a folder made by the Import menu: the same import again, into that folder.</summary>
    public Task<ImportResult?> ReimportAsync(FolderNode folder) => folder.ImportSource switch
    {
        "tailnet" => ImportTailnetAsync(folder),
        "netbird" => ImportNetBirdAsync(folder),
        "ssh" => ImportSshAsync(folder),
        _ => Task.FromResult<ImportResult?>(null)
    };

    /// <summary>Every Tailscale SSH node into "Tailnet hosts": MagicDNS short name, full DNS name. Null = tailscale didn't answer.</summary>
    public async Task<ImportResult?> ImportTailnetAsync(FolderNode? into = null)
    {
        var peers = await Tailscale.StatusAsync();
        return peers is null ? null
            : AddImported(into ?? ImportFolder("Tailnet hosts", "tailnet"), peers.Where(p => p.Ssh).Select(p => new HostNode { Name = p.Name, HostName = p.Address }));
    }

    /// <summary>Every connected NetBird peer into "NetBird hosts": short name, fqdn. Null = NetBird missing or didn't answer.</summary>
    public async Task<ImportResult?> ImportNetBirdAsync(FolderNode? into = null)
    {
        var peers = await NetBird.StatusAsync();
        return peers is null ? null
            : AddImported(into ?? ImportFolder("NetBird hosts", "netbird"), peers.Where(p => p.Online).Select(p => new HostNode { Name = p.Name, HostName = p.Address }));
    }

    /// <summary>.ssh\config hosts (resolved by ssh -G into editable fields) and unhashed known_hosts entries into
    /// "Local SSH". An existing "Imported" folder from the older import is renamed to "Local SSH". Null = neither file exists.</summary>
    public async Task<ImportResult?> ImportSshAsync(FolderNode? into = null)
    {
        if (!File.Exists(SshConfigImport.ConfigPath) && !File.Exists(SshConfigImport.KnownHostsPath)) return null;
        var hosts = await SshConfigImport.ImportAsync();
        if (into is null && !SavedFolders().Any(f => f.ImportSource == "ssh")
            && !Roots.Any(r => r is FolderNode and not LiveFolder && r.Name == "Local SSH")
            && Roots.FirstOrDefault(r => r is FolderNode and not LiveFolder && r.Name == "Imported") is { } old)
            old.Name = "Local SSH";
        return AddImported(into ?? ImportFolder("Local SSH", "ssh"), hosts);
    }

    /// <summary>Move a saved host or folder into another folder (null = top level), keeping its settings and password.
    /// RECENT and the open-tab list follow the new path.</summary>
    public void Move(ConnectionNode node, FolderNode? to)
    {
        var old = Flatten(node).OfType<HostNode>().Select(h => (Host: h, Path: h.PathText)).ToList();
        Detach(node);
        Place(node, to);
        foreach (var (host, path) in old)
            if (Recent.IndexOf(path) is >= 0 and var i) Recent[i] = host.PathText;
        RefreshInherited();
        Save();
    }

    /// <summary>Folders a node can move into: every saved folder except itself and its own sub-folders.</summary>
    public IEnumerable<FolderNode> MoveTargets(ConnectionNode node)
    {
        var inside = Flatten(node).ToHashSet();
        return SavedFolders().Where(f => !inside.Contains(f));
    }

    /// <summary>Saved hosts to .ssh\sshapp.conf. Hosts whose name .ssh\config already defines (imported ones, wherever
    /// they were moved) are left out: included first, the export would override the user's own block.</summary>
    public (int Count, List<string> Skipped) ExportSshConfig()
    {
        var defined = File.Exists(SshConfigImport.ConfigPath)
            ? SshConfigImport.Read().Select(h => h.Name).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : [];
        return SshConfigExport.Write(SavedHosts(), defined, SshConfigExport.FilePath);
    }

    public void Delete(ConnectionNode node)
    {
        foreach (var host in Flatten(node).OfType<HostNode>()) StopTunnels(host);
        Detach(node);
        Save();
    }
}

/// <summary>How many hosts an import added, and the folder they went into.</summary>
public record ImportResult(int Added, string Folder);

/// <summary>Broadcast input: where typed input is mirrored.</summary>
public enum BroadcastScope { Off, Folder, All }
