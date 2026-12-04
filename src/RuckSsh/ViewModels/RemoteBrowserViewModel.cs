using System.ComponentModel;
using System.IO;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RuckSsh.Models;
using RuckSsh.Services;

namespace RuckSsh.ViewModels;

/// <summary>Bottom-left remote file pane for the active tab's host, through hidden sftp.exe batches.</summary>
public partial class RemoteBrowserViewModel : ObservableObject
{
    /// <summary>One "ls -l" line: type, links, owner, group, size, month, day, time or year, then the name.</summary>
    private static readonly Regex LongLine = new(@"^([-dlbcps])\S*\s+\d+\s+\S+\s+\S+\s+(\d+)\s+\S+\s+\S+\s+\S+\s(.+)$");

    private const string PwdPrefix = "Remote working directory: ";

    /// <summary>Last folder per host, so switching tabs comes back to where you were.</summary>
    private readonly Dictionary<HostNode, string> _lastPath = new();

    /// <summary>Bumped by every load. A listing that finishes after a newer one started is dropped.</summary>
    private int _version;

    /// <summary>The selected tab's host; null = no host tab (the pane shows a hint).</summary>
    [ObservableProperty] private HostNode? _host;

    /// <summary>Absolute remote folder, "" until the first listing arrives.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAuthHint))]
    private string _currentPath = "";

    /// <summary>The path box's text: the current folder until the user types. Enter = <see cref="Navigate"/>, Esc = <see cref="CancelInput"/>.</summary>
    [ObservableProperty] private string _pathInput = "";

    partial void OnCurrentPathChanged(string value) => PathInput = value;

    [ObservableProperty] private IReadOnlyList<RemoteEntry> _entries = [];

    /// <summary>Last sftp error line, shown in the pane.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PathHint))]
    private string? _error;

    /// <summary>The path line's placeholder until the first listing arrives.</summary>
    public string PathHint => Error is null ? "Listing…" : "";

    /// <summary>The auth hint under an error only makes sense before any listing has worked.</summary>
    public bool ShowAuthHint => CurrentPath.Length == 0;

    partial void OnHostChanged(HostNode? oldValue, HostNode? newValue)
    {
        if (oldValue is not null && CurrentPath.Length > 0) _lastPath[oldValue] = CurrentPath;
        CurrentPath = "";
        PathInput = "";
        Entries = [];
        Error = null;
        _version++;
        if (newValue is not null) Load(_lastPath.GetValueOrDefault(newValue));
    }

    [RelayCommand]
    private void Refresh() => Load(CurrentPath.Length > 0 ? CurrentPath : null);

    [RelayCommand]
    private void Up()
    {
        if (CurrentPath.Length <= 1) return;
        var i = CurrentPath.TrimEnd('/').LastIndexOf('/');
        Load(i <= 0 ? "/" : CurrentPath[..i]);
    }

    /// <summary>Enter in the path box. "~" is the home folder (where a new sftp session starts); a path without a leading
    /// "/" is taken from the current folder. A folder that can't be opened shows the sftp error and the listing stays.</summary>
    public Task Navigate(string input)
    {
        var path = input.Trim();
        if (path.Length == 0)
        {
            CancelInput();
            return Task.CompletedTask;
        }
        if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal))
            return LoadAsync(path.Length > 2 ? path[2..] : null);
        return LoadAsync(path.StartsWith('/') || CurrentPath.Length == 0 ? path : PathOf(path));
    }

    /// <summary>Esc in the path box: back to the current folder's path.</summary>
    public void CancelInput() => PathInput = CurrentPath;

    public void Open(RemoteEntry entry)
    {
        if (entry.IsDirectory || entry.IsLink) Load(entry.FullPath);
    }

    public string PathOf(string name) => CurrentPath.TrimEnd('/') + "/" + name;

    /// <summary>One sftp command (mkdir, rename, rm, rmdir), then the folder is listed again.</summary>
    public async Task Run(string command)
    {
        if (Host is not { } host) return;
        var (exitCode, _, error) = await RunSafe(host, command + "\n");
        if (!ReferenceEquals(host, Host)) return;
        if (exitCode != 0) Error = error ?? $"sftp exited with {exitCode}";
        else Refresh();
    }

    /// <summary>cd (when a folder is given), pwd for the real absolute path, then ls -la. Off the UI thread.</summary>
    private async void Load(string? path) => await LoadAsync(path);

    private async Task LoadAsync(string? path)
    {
        if (Host is not { } host) return;
        var version = ++_version;
        var batch = (path is null ? "" : $"cd {Sftp.Quote(path)}\n") + "pwd\nls -la\n";
        var (exitCode, output, error) = await RunSafe(host, batch);
        if (version != _version) return;   // the user moved on while this was listing

        if (exitCode != 0)
        {
            Error = error ?? $"sftp exited with {exitCode}";
            return;
        }

        var (dir, entries) = Parse(output, path ?? "/");
        Error = null;
        CurrentPath = dir;
        PathInput = dir;
        Entries = entries;
    }

    /// <summary>A listing is cut off here (before sorting), so a huge folder can't fill memory.</summary>
    private const int MaxEntries = 20000;

    /// <summary>sftp's stdout for "pwd" + "ls -la": the folder from the pwd line, then folders first, by name.</summary>
    public static (string Dir, List<RemoteEntry> Entries) Parse(string output, string fallbackDir)
    {
        var lines = output.Split('\n').Select(line => line.EndsWith('\r') ? line[..^1] : line);
        var dir = lines.FirstOrDefault(l => l.StartsWith(PwdPrefix, StringComparison.Ordinal))?[PwdPrefix.Length..] ?? fallbackDir;
        var entries = new List<RemoteEntry>();
        foreach (var line in lines)
        {
            if (entries.Count == MaxEntries) break;
            if (LongLine.Match(line) is not { Success: true } m) continue;
            var name = m.Groups[3].Value;
            if (name is "." or "..") continue;
            var type = m.Groups[1].Value[0];
            var size = type == '-' && long.TryParse(m.Groups[2].Value, out var bytes) ? LocalEntry.FormatSize(bytes) : "";
            entries.Add(new RemoteEntry(name, dir.TrimEnd('/') + "/" + name, type == 'd', type == 'l', size));
        }
        return (dir, entries.OrderBy(e => !e.IsDirectory).ThenBy(e => e.Name, StringComparer.Ordinal).ToList());
    }

    private static async Task<(int ExitCode, string Output, string? Error)> RunSafe(HostNode host, string batch)
    {
        try
        {
            return await Task.Run(() => Sftp.RunAsync(host, batch));
        }
        catch (Exception ex) when (ex is Win32Exception or IOException)
        {
            return (-1, "", ex.Message);   // sftp.exe missing, or it quit before reading the batch
        }
    }
}
