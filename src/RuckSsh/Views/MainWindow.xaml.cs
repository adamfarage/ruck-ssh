using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using EasyWindowsTerminalControl;
using RuckSsh.Models;
using RuckSsh.Services;
using RuckSsh.Terminal;
using RuckSsh.ViewModels;

namespace RuckSsh.Views;

public partial class MainWindow : Window
{
    private Point _dragStart;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = Vm;
        SessionTabViewModel.ShortcutFilter = TerminalShortcut;
        Closed += (_, _) =>
        {
            foreach (var tab in Vm.Tabs) tab.Kill();
            Vm.StopAllTunnels();
            Vm.KillTransfers();
            Vm.Save();
        };
    }

    public MainViewModel Vm { get; } = new();

    // ---------- Window chrome ----------

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        // A chrome-less maximized window hangs over the screen edge by the resize border.
        var t = SystemParameters.WindowResizeBorderThickness;
        RootBorder.Margin = WindowState == WindowState.Maximized ? new Thickness(t.Left + 2, t.Top + 2, t.Right + 2, t.Bottom + 2) : new Thickness(0);
        MaxButton.Content = WindowState == WindowState.Maximized ? "" : "";
    }

    // ---------- Keyboard ----------
    // Ctrl+K/T/W/Tab/1-9. WPF raises a focused terminal's key-downs here first (source = its HwndHost), and a key
    // handled here never reaches the terminal. Keys left alone here (auto-repeats, plain Ctrl+W/K/T) go on to the
    // terminal, whose input intercept sends them to TerminalShortcut. Inside a terminal, plain Ctrl+W/K/T
    // belong to the shell (readline: delete word, kill line, transpose; nano: search, cut), so only Ctrl+Shift+W/K/T
    // are taken there, as in Windows Terminal. AltGr (Ctrl+Alt) is never a shortcut: it types { [ ] on many layouts.
    // Alt+Shift+Plus / Alt+Shift+Minus split the tab side by side / stacked, as in Windows Terminal.

    private long _lastTerminalClose;

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // With Alt down WPF reports Key.System and the real key in SystemKey.
        if (!e.IsRepeat && Keyboard.Modifiers == (ModifierKeys.Alt | ModifierKeys.Shift) && e.SystemKey is Key.OemPlus or Key.OemMinus)
        {
            Vm.SelectedTab?.Split(e.SystemKey == Key.OemMinus);
            e.Handled = true;
            return;
        }
        if (e.IsRepeat || (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != ModifierKeys.Control || !IsShortcut(e.Key)) return;
        // A key of the focused terminal (its native window is the event's source): plain Ctrl+W/K/T are the shell's.
        if (e.OriginalSource is HwndHost && e.Key is Key.W or Key.K or Key.T && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) return;
        RunShortcut(e.Key, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
        e.Handled = true;
    }

    /// <summary>Called from the terminal's input path: true = it's ours, swallow it.</summary>
    private bool TerminalShortcut(TerminalKey key)
    {
        var wpfKey = key.VirtualKey != 0
            ? KeyInterop.KeyFromVirtualKey(key.VirtualKey)
            : key.Char switch { '\x0b' => Key.K, '\x14' => Key.T, '\x17' => Key.W, _ => Key.None };
        if (key is { Alt: true, Shift: true } && wpfKey is Key.OemPlus or Key.OemMinus)
        {
            Dispatcher.BeginInvoke(() => Vm.SelectedTab?.Split(wpfKey == Key.OemMinus));
            return true;
        }
        if (!key.Ctrl || !IsShortcut(wpfKey)) return false;
        if (wpfKey is Key.W or Key.T or Key.K && !key.Shift) return false;

        // Win32 input mode sends auto-repeat as fresh key-downs. Holding Ctrl+Shift+W must close one tab, not one
        // per repeat: a W within the keyboard repeat delay of the previous W is a repeat and is swallowed.
        if (wpfKey == Key.W)
        {
            var now = Environment.TickCount64;
            var repeat = now - _lastTerminalClose < (SystemParameters.KeyboardDelay + 1) * 250 + 100;
            _lastTerminalClose = now;
            if (repeat) return true;
        }

        Dispatcher.BeginInvoke(() => RunShortcut(wpfKey, key.Shift));
        return true;
    }

    private static bool IsShortcut(Key key) => key is Key.K or Key.T or Key.W or Key.Tab or (>= Key.D1 and <= Key.D9);

    private void RunShortcut(Key key, bool shift)
    {
        switch (key)
        {
            case Key.K:
            case Key.T:
                ShowQuickConnect();
                break;
            case Key.W:
                // Stamped here too: after a close from the tree, focus moves into the next terminal and the held
                // key's repeats arrive there; TerminalShortcut must see them as repeats.
                _lastTerminalClose = Environment.TickCount64;
                if (Vm.SelectedTab is { IsSplit: true } split) split.ClosePane();
                else Vm.CloseTabCommand.Execute(null);
                break;
            case Key.Tab:
                Vm.CycleTab(shift ? -1 : 1);
                break;
            case >= Key.D1 and <= Key.D9:
                Vm.SelectTab(key - Key.D1);
                break;
        }
    }

    // ---------- Tabs ----------

    private void QuickConnect_Click(object sender, RoutedEventArgs e) => ShowQuickConnect();

    private void TabMenu_Click(object sender, RoutedEventArgs e)
    {
        TabMenuButton.ContextMenu.PlacementTarget = TabMenuButton;
        TabMenuButton.ContextMenu.IsOpen = true;
    }

    private void BroadcastMenu_Click(object sender, RoutedEventArgs e)
    {
        BroadcastOffItem.IsChecked = Vm.Broadcast == BroadcastScope.Off;
        BroadcastFolderItem.IsChecked = Vm.Broadcast == BroadcastScope.Folder;
        BroadcastAllItem.IsChecked = Vm.Broadcast == BroadcastScope.All;
        BroadcastButton.ContextMenu.PlacementTarget = BroadcastButton;
        BroadcastButton.ContextMenu.IsOpen = true;
    }

    private void Broadcast_Click(object sender, RoutedEventArgs e)
    {
        Vm.Broadcast = (BroadcastScope)((MenuItem)sender).Tag;
        Vm.SelectedTab?.FocusedPane.FocusTerminal();
    }

    private void LocalShell_Click(object sender, RoutedEventArgs e) => Vm.OpenLocalShell(null);

    private void CloseTab_Click(object sender, RoutedEventArgs e) =>
        Vm.CloseTabCommand.Execute(DataOf<SessionTabViewModel>(sender));

    private void RenameTab_Click(object sender, RoutedEventArgs e)
    {
        if (DataOf<SessionTabViewModel>(sender) is { } tab && PromptWindow.Ask(this, "Rename tab", "Tab name", tab.Title, "Rename") is { } name)
            tab.Title = name;
    }

    private void DuplicateTab_Click(object sender, RoutedEventArgs e)
    {
        if (DataOf<SessionTabViewModel>(sender) is { } tab) Vm.DuplicateCommand.Execute(tab);
    }

    /// <summary>The tab's command line in a new Windows Terminal window. Saved passwords are not auto-typed there.</summary>
    private void OpenInWindowsTerminal_Click(object sender, RoutedEventArgs e)
    {
        if (DataOf<SessionTabViewModel>(sender) is not { } tab) return;
        if (!File.Exists(SshCommand.WindowsTerminalExe))
        {
            MessageBox.Show(this, "Windows Terminal is not installed.", "Ruck SSH", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        Askpass.Start(new ProcessStartInfo(SshCommand.WindowsTerminalExe, SshCommand.WindowsTerminalArguments(tab.Title, tab.WorkingDirectory, tab.CommandLine)));
    }

    private void Terminal_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is EasyTerminalControl control && control.DataContext is SessionTabViewModel tab) tab.Attach(control);
    }

    /// <summary>
    /// Plain Tab and Shift+Tab belong to the focused terminal (shell completion). The terminal is a native window in an
    /// HwndHost, and WPF sees its keys first: an unhandled Tab is WPF's focus-navigation key, so focus left the terminal
    /// for the tab strip and the shell never got the key. Here the key message is handed to the terminal's own window,
    /// as the message loop does for every other key, and marked handled so WPF doesn't navigate.
    /// Ctrl+Tab never gets here (Window_PreviewKeyDown takes it first).
    /// </summary>
    private void Terminal_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (ClipboardKey(sender, e)) return;
        if (e.Key != Key.Tab || (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0) return;
        var msg = ComponentDispatcher.CurrentKeyboardMessage;
        // Only a key-down that is on its way to a native child window (the terminal), never one for the WPF window itself.
        if (msg.message != 0x0100 || msg.hwnd == IntPtr.Zero || msg.hwnd == new WindowInteropHelper(this).Handle) return;
        TranslateMessage(ref msg);
        DispatchMessage(ref msg);
        e.Handled = true;
    }

    private bool _copyHeld;

    /// <summary>
    /// Copy and paste keys in a terminal, Windows Terminal's defaults. Ctrl+C copies when text is selected, otherwise it
    /// is left alone and reaches the shell as ^C. Ctrl+V pastes. Ctrl+Shift+C, Ctrl+Insert, Ctrl+Shift+V and Shift+Insert
    /// always copy and paste. A handled key is never dispatched to the terminal, so the shell and broadcast don't see it.
    /// AltGr (Ctrl+Alt) is not Ctrl.
    /// </summary>
    private bool ClipboardKey(object sender, KeyEventArgs e)
    {
        if (DataOf<SessionTabViewModel>(sender) is not { } pane) return false;
        var mods = Keyboard.Modifiers;
        var ctrl = (mods & ~ModifierKeys.Shift) == ModifierKeys.Control;
        var shift = mods.HasFlag(ModifierKeys.Shift);

        if (ctrl && e.Key == Key.V || mods == ModifierKeys.Shift && e.Key == Key.Insert)
        {
            if (!e.IsRepeat) pane.Paste();
            return e.Handled = true;
        }
        if (ctrl && e.Key == Key.C || mods == ModifierKeys.Control && e.Key == Key.Insert)
        {
            // Holding the key after a copy must not send ^C once the selection is gone.
            if (!e.IsRepeat) _copyHeld = pane.Copy();
            return e.Handled = _copyHeld || shift || e.Key == Key.Insert;
        }
        return false;
    }

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG msg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG msg);

    /// <summary>A split tab remembers which pane was focused last (typing in a pane also sets it).</summary>
    private void Terminal_GotFocus(object sender, RoutedEventArgs e)
    {
        if (DataOf<SessionTabViewModel>(sender) is { } pane) (pane.Owner ?? pane).FocusedPane = pane;
    }

    // ---------- Quick connect / settings dialogs ----------

    private void ShowQuickConnect()
    {
        var dialog = new QuickConnectWindow(new QuickConnectViewModel(Vm)) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Vm.Selected is not { } item) return;

        // Snippet mode: every Enter variant sends it to the active tab.
        if (item.Snippet is not null)
        {
            Vm.SelectedTab?.FocusedPane.Send(item.Snippet);
            return;
        }

        switch (dialog.Mode)
        {
            case QuickConnectMode.Edit when item.Host is { IsEditable: true } editable:
                EditNode(editable);
                break;
            case QuickConnectMode.Edit:
                break;
            case QuickConnectMode.Save when item.Host is { CanSaveToFolder: true } peer:
                var menu = new ContextMenu { PlacementTarget = ConnectionsTree, Placement = PlacementMode.Relative, HorizontalOffset = 8, VerticalOffset = 8 };
                foreach (var folderItem in SaveToFolderItems(peer)) menu.Items.Add(folderItem);
                menu.IsOpen = true;
                break;
            case QuickConnectMode.Save:
                break;
            default:
                var replace = dialog.Mode == QuickConnectMode.ThisTab;
                if (item.Host is not null) Vm.Connect(item.Host, replace);
                else if (item.AdHoc is not null) Vm.ConnectAdHoc(item.AdHoc, replace);
                break;
        }
    }

    private bool EditNode(ConnectionNode node)
    {
        var dialog = new SettingsWindow(new SettingsViewModel(node)) { Owner = this };
        if (dialog.ShowDialog() != true) return false;
        Vm.RefreshInherited();
        Vm.Save();
        return true;
    }

    // ---------- Connections tree ----------

    private void Tree_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataOf<HostNode>(e.OriginalSource) is { } host)
        {
            Vm.Connect(host);
            e.Handled = true;
        }
    }

    private void Tree_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && ConnectionsTree.SelectedItem is HostNode host)
        {
            Vm.Connect(host);
            e.Handled = true;
        }
    }

    // ---------- Transfers ----------
    // Tab strip and tree share these: HostOf finds the host behind a tree row or a host's tab.

    private void Upload_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = FileDrop(e) is not null && HostOf(e.OriginalSource) is not null ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Upload_Drop(object sender, DragEventArgs e)
    {
        if (FileDrop(e) is { } files && HostOf(e.OriginalSource) is { } host) await Vm.StartUpload(files, host);
    }

    private void Download_Click(object sender, RoutedEventArgs e)
    {
        if (HostOf(sender) is { } host) Download(host);
    }

    /// <summary>Ask for a remote path, then scp it into the local pane's folder (Downloads when the pane shows This PC).</summary>
    private void Download(HostNode host)
    {
        var folder = Vm.DownloadFolder;
        // Starts empty: Enter on a prefilled "~/" would copy the whole remote home folder (scp -r).
        if (PromptWindow.Ask(this, $"Download from {host.Name}", $"Remote file or folder, e.g. ~/logs/app.log (lands in {folder})", "", "Download") is { } remote)
            Vm.StartDownload(host, remote, folder);
    }

    private ConnectionNode? SelectedNode => ConnectionsTree.SelectedItem as ConnectionNode;

    /// <summary>From a row's menu: next to that row. From the toolbar: next to the selected row.</summary>
    private void NewHost_Click(object sender, RoutedEventArgs e) => AddAndEdit(Vm.NewHost(DataOf<ConnectionNode>(sender) ?? SelectedNode));

    private void NewFolder_Click(object sender, RoutedEventArgs e) => AddAndEdit(Vm.NewFolder(DataOf<ConnectionNode>(sender) ?? SelectedNode));

    /// <summary>The toolbar button: into the selected saved folder, else at the top level.</summary>
    private void NewFolderToolbar_Click(object sender, RoutedEventArgs e) => AddAndEdit(Vm.NewFolder(SelectedNode as FolderNode));

    /// <summary>From the menu on the tree's empty space: at the top level.</summary>
    private void NewHostTop_Click(object sender, RoutedEventArgs e) => AddAndEdit(Vm.NewHost(null));

    private void NewFolderTop_Click(object sender, RoutedEventArgs e) => AddAndEdit(Vm.NewFolder(null));

    // Drag a saved host or folder onto a saved folder to move it in, or onto empty space to move it to the top level.
    // A live peer dragged onto a saved folder is saved there. File drops (upload) on hosts keep working.

    private const string NodeFormat = "RuckSsh.Node";
    private ConnectionNode? _pressedNode;
    private ConnectionNode? _draggedNode;

    private void Tree_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(null);
        _pressedNode = DataOf<ConnectionNode>(e.OriginalSource);
    }

    private void Tree_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) _pressedNode = null;
        if (_pressedNode is not { } node || !IsDragging(e)) return;
        _pressedNode = null;
        if (!node.IsDeletable && !node.CanSaveToFolder) return;   // the live folders themselves stay put
        _draggedNode = node;
        DragDrop.DoDragDrop(ConnectionsTree, new DataObject(NodeFormat, node.Name), node.CanSaveToFolder ? DragDropEffects.Copy : DragDropEffects.Move);
        _draggedNode = null;
    }

    /// <summary>Where the dragged node may land: a saved folder (not itself, its own sub-folder or the one it is in), or
    /// empty space = the top level (saved nodes only). False = not here.</summary>
    private bool NodeDropTarget(DragEventArgs e, out FolderNode? folder)
    {
        folder = null;
        if (_draggedNode is not { } node) return false;
        var over = DataOf<ConnectionNode>(e.OriginalSource);
        if (over is null) return !node.IsInLiveFolder && node.Parent is not null;
        if (over is not FolderNode target || target is LiveFolder) return false;
        folder = target;
        return node.IsInLiveFolder || node.Parent != target && Vm.MoveTargets(node).Contains(target);
    }

    private void Tree_DragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(NodeFormat))
        {
            Upload_DragOver(sender, e);
            return;
        }
        e.Effects = !NodeDropTarget(e, out _) ? DragDropEffects.None
            : _draggedNode!.IsInLiveFolder ? DragDropEffects.Copy : DragDropEffects.Move;
        e.Handled = true;
    }

    private void Tree_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(NodeFormat))
        {
            Upload_Drop(sender, e);
            return;
        }
        e.Handled = true;
        if (!NodeDropTarget(e, out var folder) || _draggedNode is not { } node) return;
        if (node is HostNode { IsInLiveFolder: true } peer) Vm.SaveToFolder(peer, folder);
        else Vm.Move(node, folder);
    }

    private void AddAndEdit(ConnectionNode node)
    {
        if (!EditNode(node)) Vm.Delete(node);
    }

    private void ImportMenu_Click(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        button.ContextMenu.PlacementTarget = button;
        button.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        button.ContextMenu.IsOpen = true;
    }

    /// <summary>source: "tailnet", "netbird" or "ssh" (a folder's ImportSource).</summary>
    private void ShowImported(ImportResult? result, string source)
    {
        var from = source switch { "tailnet" => "Tailnet", "netbird" => "NetBird", _ => ".ssh" };
        MessageBox.Show(this, result switch
        {
            null => source switch
            {
                "tailnet" => "Tailscale is not installed or didn't answer.",
                "netbird" => $"NetBird is not installed ({NetBird.ExePath}) or didn't answer.",
                _ => $"No SSH config or known_hosts found in {Path.GetDirectoryName(SshConfigImport.ConfigPath)}."
            },
            { Added: 0 } => $"Nothing new to import from {from}: everything is already in \"{result.Folder}\".",
            var r => $"Imported {r.Added} host{(r.Added == 1 ? "" : "s")} from {from} into \"{r.Folder}\"."
        }, "Import", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async void ImportTailnet_Click(object sender, RoutedEventArgs e) => ShowImported(await Vm.ImportTailnetAsync(), "tailnet");

    private async void ImportNetBird_Click(object sender, RoutedEventArgs e) => ShowImported(await Vm.ImportNetBirdAsync(), "netbird");

    private async void Import_Click(object sender, RoutedEventArgs e) => ShowImported(await Vm.ImportSshAsync(), "ssh");

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        var (count, skipped) = Vm.ExportSshConfig();
        MessageBox.Show(this,
            $"Wrote {count} host{(count == 1 ? "" : "s")} to {Services.SshConfigExport.FilePath}.\n\n" +
            "To use them from any terminal, add this as the first line of .ssh\\config:\n\nInclude sshapp.conf\n\n" +
            "Hosts whose name .ssh\\config already defines are left out, so your own blocks always win. Passwords are never written." +
            (skipped.Count == 0 ? "" : "\n\nSkipped names that cannot be exported as SSH aliases:\n" + string.Join("\n", skipped)),
            "Ruck SSH");
    }

    /// <summary>Bring-your-own sync: point ruck.location at a synced folder. Blank = back to config.json next to the exe.</summary>
    private void ConfigLocation_Click(object sender, RoutedEventArgs e)
    {
        if (PromptWindow.Ask(this, "Config location", "config.json or a synced folder (OneDrive, Git). Blank = next to ruck.exe",
                Services.ConfigStore.ConfigPath, "Save", allowBlank: true) is not { } location) return;
        string target;
        try
        {
            target = Services.ConfigStore.SetLocation(location);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            MessageBox.Show(this, $"That location can't be used:\n\n{ex.Message}", "Ruck SSH", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        MessageBox.Show(this,
            $"Restart Ruck to load {target}.\n\nThe file holds DPAPI passwords (this Windows user and PC only) and ssh options, " +
            "so keep the folder private to you." +
            (Services.ConfigStore.CommandLinePath != null ? "\n\nRuck was started with --config, and the command line wins over this setting." : ""),
            "Ruck SSH");
    }

    /// <summary>Install Bitwarden desktop if needed and turn off the Windows agent (see BitwardenAgent). winget runs off the UI thread.</summary>
    private async void ImportBitwarden_Click(object sender, RoutedEventArgs e)
    {
        Mouse.OverrideCursor = Cursors.AppStarting;
        string message;
        var failed = false;
        try
        {
            var names = await Task.Run(BitwardenAgent.ImportKeys);
            message = $"Saved {names.Count} public key{(names.Count == 1 ? "" : "s")} from the SSH agent to {BitwardenAgent.KeysFolder}:\n\n" +
                      string.Join("\n", names.Select(n => $"  {n}.pub")) +
                      "\n\nPick one with Browse in a host's or folder's Identity file: ssh then offers only that key from Bitwarden.";
        }
        catch (InvalidOperationException ex)
        {
            message = ex.Message;
            failed = true;
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
        MessageBox.Show(this, message, "Import from Bitwarden", MessageBoxButton.OK, failed ? MessageBoxImage.Warning : MessageBoxImage.Information);
    }

    private async void Bitwarden_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this,
                "Ruck will install Bitwarden desktop with winget if it's missing, then turn off the Windows OpenSSH agent (one admin prompt).\n\n" +
                "Bitwarden then holds your SSH keys and ssh.exe gets them from it. Keys loaded into the Windows agent with ssh-add are no longer offered.",
                "Use Bitwarden for SSH keys", MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK) return;

        Mouse.OverrideCursor = Cursors.AppStarting;
        string message;
        var failed = false;
        try
        {
            message = await Task.Run(Services.BitwardenAgent.Setup);
        }
        catch (InvalidOperationException ex)
        {
            message = ex.Message;
            failed = true;
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
        MessageBox.Show(this, message, "Use Bitwarden for SSH keys", MessageBoxButton.OK, failed ? MessageBoxImage.Warning : MessageBoxImage.Information);
    }

    private void ConnectMenu_Click(object sender, RoutedEventArgs e)
    {
        if (DataOf<HostNode>(sender) is { } host) Vm.Connect(host);
    }

    private void EditMenu_Click(object sender, RoutedEventArgs e)
    {
        if (DataOf<ConnectionNode>(sender) is { } node) EditNode(node);
    }

    private void StartTunnels_Click(object sender, RoutedEventArgs e)
    {
        if (DataOf<HostNode>(sender) is { } host) Vm.StartTunnels(host);
    }

    private void StopTunnels_Click(object sender, RoutedEventArgs e)
    {
        if (DataOf<HostNode>(sender) is { } host) Vm.StopTunnels(host);
    }

    /// <summary>On a folder made by the Import menu: that import again, into the folder (only new hosts are added).
    /// Anywhere else: the live folders.</summary>
    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (DataOf<FolderNode>(sender) is not { ImportSource: { } source } folder) _ = Vm.RefreshLiveAsync();
        else if (source == "bitwarden") ImportBitwarden_Click(sender, e);
        else ShowImported(await Vm.ReimportAsync(folder), source);
    }

    private void SaveToFolder_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem menu || !ReferenceEquals(e.OriginalSource, menu) || DataOf<HostNode>(menu) is not { } peer) return;
        menu.Items.Clear();
        foreach (var item in SaveToFolderItems(peer)) menu.Items.Add(item);
    }

    /// <summary>"Top level" plus every saved folder; clicking one copies the peer there.</summary>
    private IEnumerable<MenuItem> SaveToFolderItems(HostNode peer) => FolderItems(Vm.SavedFolders(), folder => Vm.SaveToFolder(peer, folder));

    private void MoveTo_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem menu || !ReferenceEquals(e.OriginalSource, menu) || DataOf<ConnectionNode>(menu) is not { } node) return;
        menu.Items.Clear();
        foreach (var item in FolderItems(Vm.MoveTargets(node), folder => Vm.Move(node, folder))) menu.Items.Add(item);
    }

    private static List<MenuItem> FolderItems(IEnumerable<FolderNode> folders, Action<FolderNode?> pick) =>
        folders
            .Select(f => (Header: f.PathText, Folder: (FolderNode?)f))
            .Prepend(("Top level", null))
            .Select(x =>
            {
                var item = new MenuItem { Header = x.Header.Replace("_", "__") };
                item.Click += (_, _) => pick(x.Folder);
                return item;
            })
            .ToList();

    private void DeleteMenu_Click(object sender, RoutedEventArgs e)
    {
        if (DataOf<ConnectionNode>(sender) is not { } node) return;
        var what = node is FolderNode ? $"the folder \"{node.Name}\" and everything in it" : $"\"{node.Name}\"";
        if (MessageBox.Show(this, $"Delete {what}?", "Ruck SSH", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
            Vm.Delete(node);
    }

    // ---------- Local files ----------

    private void ShellHere_Click(object sender, RoutedEventArgs e) =>
        Vm.OpenLocalShell(Vm.Local.CurrentPath.Length == 0 ? null : Vm.Local.CurrentPath);

    private void PathBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var local = Vm.Local;
        var count = local.ShowSuggestions ? SuggestionList.Items.Count : 0;
        switch (e.Key)
        {
            case Key.Down when count > 0:
                SuggestionList.SelectedIndex = Math.Min(SuggestionList.SelectedIndex + 1, count - 1);
                SuggestionList.ScrollIntoView(SuggestionList.SelectedItem);
                break;
            case Key.Up when count > 0:
                SuggestionList.SelectedIndex = Math.Max(SuggestionList.SelectedIndex - 1, 0);
                SuggestionList.ScrollIntoView(SuggestionList.SelectedItem);
                break;
            case Key.Tab when count > 0:
                local.Accept(SuggestionList.SelectedItem as string ?? local.Suggestions[0]);
                PathBox.CaretIndex = PathBox.Text.Length;
                break;
            case Key.Enter:
                NavigateTo(count > 0 && SuggestionList.SelectedItem is string pick ? pick : PathBox.Text);
                break;
            case Key.Escape:
                local.CancelInput();
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private async void NavigateTo(string input)
    {
        await Vm.Local.Navigate(input);
        PathBox.CaretIndex = PathBox.Text.Length;
    }

    private void PathBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!SuggestionList.IsMouseOver) Vm.Local.ShowSuggestions = false;
    }

    private void Suggestion_Click(object sender, MouseButtonEventArgs e)
    {
        if (DataOf<string>(e.OriginalSource) is not { } pick) return;
        Vm.Local.Accept(pick);
        PathBox.Focus();
        PathBox.CaretIndex = PathBox.Text.Length;
    }

    private void Files_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataOf<LocalEntry>(e.OriginalSource) is { } entry) Vm.Local.Open(entry);
    }

    private void Files_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && FilesList.SelectedItem is LocalEntry entry) Vm.Local.Open(entry);
        else if (e.Key == Key.Back) Vm.Local.UpCommand.Execute(null);
    }

    private void Files_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) => _dragStart = e.GetPosition(null);

    private void Files_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        // Files and folders can be dragged; drive roots on "This PC" can't (that would upload a whole drive).
        if (IsDragging(e) && Vm.Local.CurrentPath.Length > 0 && DataOf<LocalEntry>(e.OriginalSource) is { } entry)
            DragDrop.DoDragDrop(FilesList, new DataObject(DataFormats.FileDrop, new[] { entry.FullPath }), DragDropEffects.Copy);
    }

    private bool IsDragging(MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return false;
        var delta = e.GetPosition(null) - _dragStart;
        return Math.Abs(delta.X) >= SystemParameters.MinimumHorizontalDragDistance ||
               Math.Abs(delta.Y) >= SystemParameters.MinimumVerticalDragDistance;
    }

    /// <summary>A remote entry dropped on the local list: sftp get into the local folder.</summary>
    private void Local_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(RemoteFormat) && Vm.Remote.Host is not null ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Local_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(RemoteFormat) is string remotePath && Vm.Remote.Host is { } host)
            Vm.StartRemoteDownload(host, remotePath, Vm.DownloadFolder);
    }

    // ---------- Remote files (sftp) ----------
    // A remote row drags as its full path in a private format; the local list takes it. Local files drag as FileDrop
    // (from the local list or Explorer) and the remote list takes them. Hovering LOCAL or REMOTE during a drag
    // flips the pane, since only one of the two is shown at a time.

    private const string RemoteFormat = "RuckSsh.RemotePath";

    private RemoteEntry? SelectedRemote => RemoteList.SelectedItem as RemoteEntry;

    private void PaneSwitch_DragEnter(object sender, DragEventArgs e)
    {
        if (sender is RadioButton button) button.IsChecked = true;
    }

    /// <summary>Enter goes to the typed remote folder, Esc puts the current folder back.</summary>
    private async void RemotePathBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape)) return;
        e.Handled = true;
        var box = (TextBox)sender;
        if (e.Key == Key.Enter) await Vm.Remote.Navigate(box.Text);
        else Vm.Remote.CancelInput();
        box.CaretIndex = box.Text.Length;
    }

    private void Remote_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataOf<RemoteEntry>(e.OriginalSource) is { } entry) Vm.Remote.Open(entry);
    }

    private void Remote_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && SelectedRemote is { } entry) Vm.Remote.Open(entry);
        else if (e.Key == Key.Back) Vm.Remote.UpCommand.Execute(null);
    }

    private void Remote_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (IsDragging(e) && DataOf<RemoteEntry>(e.OriginalSource) is { } entry)
            DragDrop.DoDragDrop(RemoteList, new DataObject(RemoteFormat, entry.FullPath), DragDropEffects.Copy);
    }

    private void Remote_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = FileDrop(e) is not null && Vm.Remote.CurrentPath.Length > 0 ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Remote_Drop(object sender, DragEventArgs e)
    {
        if (FileDrop(e) is { } files && Vm.Remote.Host is { } host && Vm.Remote.CurrentPath.Length > 0)
            await Vm.StartRemoteUpload(files, host, Vm.Remote.CurrentPath);
    }

    private void RemoteDownload_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRemote is { } entry && Vm.Remote.Host is { } host) Vm.StartRemoteDownload(host, entry.FullPath, Vm.DownloadFolder);
    }

    private async void RemoteNewFolder_Click(object sender, RoutedEventArgs e)
    {
        var remote = Vm.Remote;
        if (remote.Host is null || remote.CurrentPath.Length == 0) return;
        if (PromptWindow.Ask(this, "New folder", $"Folder name in {remote.CurrentPath}", "", "Create") is { } name)
            await remote.Run($"mkdir {Sftp.Quote(remote.PathOf(name))}");
    }

    private async void RemoteRename_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRemote is not { } entry) return;
        if (PromptWindow.Ask(this, "Rename", $"New name for {entry.Name}", entry.Name, "Rename") is { } name && name != entry.Name)
            await Vm.Remote.Run($"rename {Sftp.Quote(entry.FullPath)} {Sftp.Quote(Vm.Remote.PathOf(name))}");
    }

    private async void RemoteDelete_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRemote is not { } entry || Vm.Remote.Host is not { } host) return;
        var what = entry.IsDirectory ? $"the folder \"{entry.Name}\" (only if it is empty)" : $"\"{entry.Name}\"";
        if (MessageBox.Show(this, $"Delete {what} on {host.Name}?", "Ruck SSH", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
            await Vm.Remote.Run($"{(entry.IsDirectory ? "rmdir" : "rm")} {Sftp.Quote(entry.FullPath)}");
    }

    // ---------- Helpers ----------

    private static T? DataOf<T>(object? source) where T : class => source switch
    {
        FrameworkElement fe => fe.DataContext as T,
        FrameworkContentElement fce => fce.DataContext as T,
        _ => null
    };

    private static HostNode? HostOf(object? source) => DataOf<HostNode>(source) ?? DataOf<SessionTabViewModel>(source)?.Host;

    private static string[]? FileDrop(DragEventArgs e) =>
        e.Data.GetDataPresent(DataFormats.FileDrop) ? e.Data.GetData(DataFormats.FileDrop) as string[] : null;
}
