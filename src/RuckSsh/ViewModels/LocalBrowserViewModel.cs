using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RuckSsh.Models;
using RuckSsh.Services;

namespace RuckSsh.ViewModels;

/// <summary>Bottom-left local file pane. Empty path = drive list ("This PC").</summary>
public partial class LocalBrowserViewModel : ObservableObject
{
    private const FileAttributes Skip = FileAttributes.Hidden | FileAttributes.System;
    private bool _syncingInput;

    /// <summary>Bumped by typing, Enter and Esc. A slow suggestion or Enter check that finishes after a newer one is dropped.</summary>
    private int _inputVersion;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayPath))]
    private string _currentPath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>Editable path box. Typing fills <see cref="Suggestions"/>; Enter calls <see cref="Navigate"/>.</summary>
    [ObservableProperty] private string _pathInput = "";

    [ObservableProperty] private bool _showSuggestions;

    /// <summary>Read off the UI thread and swapped in whole: an offline network drive must not freeze the window (and every terminal).</summary>
    [ObservableProperty] private IReadOnlyList<LocalEntry> _entries = [];

    public ObservableCollection<string> Suggestions { get; } = new();

    public string DisplayPath => CurrentPath.Length == 0 ? "This PC" : CurrentPath;

    public LocalBrowserViewModel()
    {
        SyncInput();
        Load();
    }

    partial void OnCurrentPathChanged(string value)
    {
        SyncInput();
        Load();
    }

    partial void OnPathInputChanged(string value)
    {
        if (_syncingInput) return;
        _inputVersion++;
        Suggest(value);
    }

    [RelayCommand]
    private void Refresh() => Load();

    [RelayCommand]
    private void Up()
    {
        if (CurrentPath.Length == 0) return;
        CurrentPath = Directory.GetParent(CurrentPath)?.FullName ?? "";
    }

    public void Open(LocalEntry entry)
    {
        if (entry.IsDirectory)
        {
            CurrentPath = entry.FullPath;
            return;
        }
        // Same as Explorer's double-click. A cancelled UAC prompt or a file with no association is not an app error.
        try { Askpass.Start(new ProcessStartInfo(entry.FullPath) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { }
    }

    /// <summary>Go to a typed path. Accepts %VARS% and ~. Blank = drive list. A file path opens its folder.
    /// The existence checks run off the UI thread (an offline share can take seconds to answer).</summary>
    public async Task Navigate(string input)
    {
        ShowSuggestions = false;
        var version = ++_inputVersion;
        var path = Expand(input);
        if (path.Length == 0)
        {
            CurrentPath = "";
            return;
        }
        var (isDirectory, isFile) = await Task.Run(() => (Directory.Exists(path), File.Exists(path)));
        if (version != _inputVersion) return;   // typed, pressed Enter or Esc again meanwhile
        if (isDirectory) CurrentPath = Path.GetFullPath(path);
        else if (isFile) CurrentPath = Path.GetDirectoryName(Path.GetFullPath(path)) ?? CurrentPath;
        else SyncInput();
    }

    /// <summary>Put the box back to the current folder (Esc).</summary>
    public void CancelInput()
    {
        _inputVersion++;
        ShowSuggestions = false;
        SyncInput();
    }

    /// <summary>Accept a suggestion into the box and keep completing inside it.</summary>
    public void Accept(string suggestion) => PathInput = suggestion.EndsWith('\\') ? suggestion : suggestion + "\\";

    /// <summary>Folder suggestions for the typed text, read off the UI thread; dropped if anything was typed or
    /// Enter/Esc pressed meanwhile.</summary>
    private async void Suggest(string input)
    {
        var version = _inputVersion;
        var path = Expand(input);
        var found = await Task.Run(() => ReadSuggestions(path));
        if (version != _inputVersion) return;
        Suggestions.Clear();
        foreach (var s in found) Suggestions.Add(s);
        ShowSuggestions = Suggestions.Count > 0;
    }

    private static List<string> ReadSuggestions(string path)
    {
        try
        {
            // Up to 2 characters: drive letters only, with no readiness probe.
            if (path.Length <= 2)
                return Environment.GetLogicalDrives().Where(d => d.StartsWith(path, StringComparison.OrdinalIgnoreCase)).ToList();

            var dir = path.EndsWith('\\') ? path : Path.GetDirectoryName(path);
            var prefix = path.EndsWith('\\') ? "" : Path.GetFileName(path);
            return dir is not null && Directory.Exists(dir)
                ? new DirectoryInfo(dir).EnumerateDirectories(prefix + "*")
                    .Where(d => (d.Attributes & Skip) == 0).OrderBy(d => d.Name).Take(15).Select(d => d.FullName).ToList()
                : [];
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException)
        {
            return [];   // unreadable or half-typed path
        }
    }

    private static string Expand(string input)
    {
        var s = Environment.ExpandEnvironmentVariables(input.Trim().Trim('"'));
        if (s == "~" || s.StartsWith("~\\") || s.StartsWith("~/"))
            s = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + s[1..];
        return s.Replace('/', '\\');
    }

    private void SyncInput()
    {
        _syncingInput = true;
        PathInput = CurrentPath;
        _syncingInput = false;
    }

    private async void Load()
    {
        var path = CurrentPath;
        var entries = await Task.Run(() => Read(path));
        if (path == CurrentPath) Entries = entries;   // the user may have moved on while this was reading
    }

    private static List<LocalEntry> Read(string path)
    {
        var entries = new List<LocalEntry>();
        try
        {
            if (path.Length == 0)
            {
                foreach (var d in DriveInfo.GetDrives().Where(d => d.IsReady))
                    entries.Add(new LocalEntry($"{d.Name}  {d.VolumeLabel}".Trim(), d.RootDirectory.FullName, true, ""));
                return entries;
            }

            var dir = new DirectoryInfo(path);
            foreach (var d in dir.EnumerateDirectories().Where(d => (d.Attributes & Skip) == 0).OrderBy(d => d.Name))
                entries.Add(new LocalEntry(d.Name, d.FullName, true, ""));
            foreach (var f in dir.EnumerateFiles().Where(f => (f.Attributes & Skip) == 0).OrderBy(f => f.Name))
                entries.Add(new LocalEntry(f.Name, f.FullName, false, LocalEntry.FormatSize(f.Length)));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // Folder or drive not readable: show what was read so far.
        }
        return entries;
    }
}
