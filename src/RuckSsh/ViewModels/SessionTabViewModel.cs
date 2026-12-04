using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using EasyWindowsTerminalControl;
using EasyWindowsTerminalControl.Internals;
using Microsoft.Terminal.Wpf;
using RuckSsh.Models;
using RuckSsh.Services;
using RuckSsh.Terminal;

namespace RuckSsh.ViewModels;

public enum SessionState { Connecting, Connected, Closed }

public partial class SessionTabViewModel : ObservableObject
{
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private EasyTerminalControl? _control;
    private TermPTY? _term;

    public SessionTabViewModel(string title, string commandLine, string? workingDirectory = null, HostNode? host = null, string? adHocTarget = null)
    {
        _title = title;
        _commandLine = commandLine;
        WorkingDirectory = workingDirectory;
        Host = host;
        IsLocal = host is null && adHocTarget is null;
        Target = host is not null ? SshCommand.Target(host) : adHocTarget ?? "local";
        KeyInfo = host is null ? null : SshCommand.KeyInfo(host);
        FocusedPane = this;
    }

    /// <summary>Tab text; Rename tab changes it.</summary>
    [ObservableProperty] private string _title;

    /// <summary>What the terminal runs (tab tooltip). Rebuilt on reconnect.</summary>
    [ObservableProperty] private string _commandLine;

    public string? WorkingDirectory { get; }
    public HostNode? Host { get; }
    public bool IsLocal { get; }
    public string Target { get; }
    public string? KeyInfo { get; }

    /// <summary>The host's resolved color: a stripe on the tab. Null for local and ad hoc tabs.</summary>
    public string? Color => Host is null ? null : SshCommand.Resolve(Host).Color;

    public void RefreshColor() => OnPropertyChanged(nameof(Color));

    [ObservableProperty] private bool _isSelected;

    /// <summary>Connecting until the first output, Closed when the process exits.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    private SessionState _state = SessionState.Connecting;

    public string StatusText => $"{State} · {Target}";

    partial void OnIsSelectedChanged(bool value)
    {
        if (value) FocusedPane.FocusTerminal();
    }

    // ---------- Split panes ----------
    // The tab is its own first pane. A split adds Second: its own terminal and session, same command and host.
    // Status bar, Duplicate, session restore and broadcast targets go by the first pane.

    /// <summary>The tab a second pane belongs to; null for the tab itself.</summary>
    public SessionTabViewModel? Owner { get; private init; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSplit))]
    private SessionTabViewModel? _second;

    /// <summary>Second pane below the first instead of beside it.</summary>
    [ObservableProperty] private bool _stacked;

    public bool IsSplit => Second is not null;

    /// <summary>The pane typed in or focused last (this tab or Second): Ctrl+Shift+W and snippets go there.</summary>
    public SessionTabViewModel FocusedPane { get; set; }

    /// <summary>Alt+Shift+Plus (side by side) / Alt+Shift+Minus (stacked). A split tab stays as it is.</summary>
    public void Split(bool stacked)
    {
        if (IsSplit || Owner is not null) return;
        Stacked = stacked;
        Second = new SessionTabViewModel(Title, Host is not null ? SshCommand.Build(Host) : CommandLine, WorkingDirectory, Host,
            IsLocal || Host is not null ? null : Target) { Owner = this };
        FocusedPane = Second;
    }

    /// <summary>Close the focused pane; the other one stays and fills the tab.</summary>
    public void ClosePane()
    {
        if (Second is not { } second) return;
        if (ReferenceEquals(FocusedPane, second) || !TakeOver(second)) second.Kill();
        Second = null;
        FocusedPane = this;
        FocusTerminal();
    }

    /// <summary>The first pane closes: its control takes over the second pane's running session (ConPTYTerm swap).</summary>
    private bool TakeOver(SessionTabViewModel pane)
    {
        if (_control is null || pane._control is null || pane._term is not { } term) return false;
        term.InterceptInputToTermApp -= pane.OnInput;
        pane.CloseLog();
        pane._term = null;
        pane._control.DisconnectConPTYTerm();
        Kill();
        CommandLine = pane.CommandLine;
        _control.ConPTYTerm = term;
        Hook(term);
        _bracketedPaste = pane._bracketedPaste;   // _mouseMode stays off: this control's terminal never saw that mode
        State = pane.State;
        return true;
    }

    // ---------- Terminal process ----------

    /// <summary>Called when this tab's terminal control is loaded (before its inner terminal is, so before the control
    /// would start its own process): Ruck starts the session and hands the running TermPTY to the control.</summary>
    public void Attach(EasyTerminalControl control)
    {
        if (ReferenceEquals(_control, control)) return;
        _control = control;
        // The terminal's native window: right-click is taken there, before the native control's own (raw) copy/paste.
        if (control.Terminal?.Content is Panel panel && panel.Children.OfType<HwndHost>().FirstOrDefault() is { } host)
            host.MessageHook += OnTerminalMessage;
        if (_term is { } running)
            control.ConPTYTerm = running;
        else
        {
            var term = StartTerm();
            Hook(term);
            control.ConPTYTerm = term;
        }
        if (IsSelected || Owner is { IsSelected: true }) FocusTerminal();
    }

    /// <summary>A TermPTY that Ruck starts itself. The starting thread doesn't read output: the terminal control's
    /// connection does, once it is attached, so nothing printed before that is lost.</summary>
    private sealed class SessionTerm : TermPTY
    {
        [ThreadStatic] public static bool StartThread;

        protected override void ReadOutputLoop()
        {
            if (!StartThread) base.ReadOutputLoop();
        }
    }

    /// <summary>Creates processes for the terminals: sets the session's askpass environment (if any) just for its
    /// CreateProcess. One lock for every session, so no other terminal starts with another session's environment.</summary>
    private sealed class SessionProcessFactory(Dictionary<string, string> environment) : IProcessFactory
    {
        public IProcess Start(string command, nuint attributes, PseudoConsole console, string? workingDirectory = null)
        {
            lock (Askpass.EnvironmentLock)
            {
                foreach (var (name, value) in environment) Environment.SetEnvironmentVariable(name, value);
                try { return ProcessFactory.Start(command, attributes, console, workingDirectory); }
                finally { foreach (var name in environment.Keys) Environment.SetEnvironmentVariable(name, null); }
            }
        }
    }

    /// <summary>Starts this session's command on its own thread (it stays there until the process exits) and returns
    /// once the process exists, a few ms. A host with a saved auto-type password gets the askpass environment.</summary>
    private TermPTY StartTerm()
    {
        var term = new SessionTerm();
        var ready = new TaskCompletionSource();
        term.TermReady += (_, _) => ready.TrySetResult();
        // Use the same current host settings for the process and its askpass decision, including restored tabs.
        if (Host is not null) CommandLine = SshCommand.Build(Host);
        var (command, folder) = (CommandLine, Directory.Exists(WorkingDirectory) ? WorkingDirectory : null);
        var (columns, rows) = _control?.Terminal is { Columns: > 0, Rows: > 0 } t ? (t.Columns, t.Rows) : (120, 30);
        var factory = new SessionProcessFactory(Askpass.Environment(Host));
        var run = Task.Factory.StartNew(() =>
        {
            SessionTerm.StartThread = true;
            term.Start(command, columns, rows, false, factory, folder);
        }, TaskCreationOptions.LongRunning);
        Task.WaitAny(ready.Task, run);
        if (run.IsFaulted) run.GetAwaiter().GetResult();
        return term;
    }

    private void Hook(TermPTY term)
    {
        _term = term;
        State = SessionState.Connecting;
        _bracketedPaste = _mouseMode = false;

        var sawOutput = false;
        term.TerminalOutput += (_, e) =>
        {
            if (ReferenceEquals(term, _term)) WatchModes(e.Data);
            if (sawOutput) return;
            sawOutput = true;
            OnUi(() =>
            {
                if (ReferenceEquals(term, _term) && State == SessionState.Connecting) State = SessionState.Connected;
            });
        };

        var watching = false;
        void WatchExit()
        {
            if (watching || term.Process is not { } process) return;
            watching = true;
            // IProcess only has a blocking WaitForExit: give it its own thread instead of parking a pool thread per tab.
            Task.Factory.StartNew(() =>
            {
                process.WaitForExit();
                OnUi(() =>
                {
                    if (!ReferenceEquals(term, _term)) return;
                    CloseLog();
                    State = SessionState.Closed;
                    term.WriteToUITerminal("\r\n\x1b[90m[session closed · press Enter to reconnect]\x1b[0m\r\n");
                });
            }, TaskCreationOptions.LongRunning);
        }
        term.TermReady += (_, _) => WatchExit();
        if (term.TermProcIsStarted) WatchExit();

        term.InterceptInputToTermApp += OnInput;
        OpenLog(term);
    }

    // ---------- Session log ----------
    // LogSession on: the session's output is appended to logs\<host>\<yyyy-MM-dd>.log next to the exe, streamed
    // (written and flushed per output chunk, never kept in memory), with VT escape sequences stripped for Notepad.

    /// <summary>CSI ("ESC [ ... final"), OSC ("ESC ] ... BEL or ESC \\") and the short ESC ( B / ESC = / ESC 7 kind.</summary>
    private static readonly Regex Escapes = new(@"\x1b(\[[0-?]*[ -/]*[@-~]|\][^\x07\x1b]*(\x07|\x1b\\)?|[()][0-9A-Za-z]|[=>78DEHM])", RegexOptions.Compiled);

    /// <summary>One lock for every tab: two tabs to the same host on the same day share a file, and each write seeks to its end.</summary>
    private static readonly object LogLock = new();

    /// <summary>A session stops logging once its file passes this (100 MB).</summary>
    private const long LogLimit = 100L * 1024 * 1024;

    private StreamWriter? _log;
    private TermPTY? _logTerm;
    private string? _logError;

    /// <summary>Opens this session's log if the host's resolved LogSession is on. The file is picked here, at session start.</summary>
    private void OpenLog(TermPTY term)
    {
        CloseLog();
        if (Host is null || SshCommand.Resolve(Host).LogSession != true) return;
        lock (LogLock)
        {
            try
            {
                var name = string.Join("_", (string.IsNullOrWhiteSpace(Host.Name) ? Host.HostName : Host.Name).Split(Path.GetInvalidFileNameChars()));
                var folder = Path.Combine(AppContext.BaseDirectory, "logs", name);
                Directory.CreateDirectory(folder);
                var file = Owner is null ? $"{DateTime.Now:yyyy-MM-dd}.log" : $"{DateTime.Now:yyyy-MM-dd}-pane2.log";
                var stream = new FileStream(Path.Combine(folder, file), FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                _log = new StreamWriter(stream) { AutoFlush = true };
                if (stream.Length > 0) _log.WriteLine();
                _log.WriteLine($"=== {DateTime.Now:yyyy-MM-dd HH:mm:ss} {Target} ===");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log = null;
                _logError = ex.Message;
            }
            _logTerm = term;
            term.TerminalOutput += WriteLog;
        }
    }

    private void WriteLog(object? sender, TerminalOutputEventArgs e)
    {
        lock (LogLock)
        {
            if (_logError is { } error && _logTerm is { } term)
            {
                _logError = null;
                OnUi(() => term.WriteToUITerminal($"\r\n\x1b[90m[session log can't be written: {error}]\x1b[0m\r\n"));
            }
            if (_log is null) return;
            try
            {
                _log.BaseStream.Seek(0, SeekOrigin.End);
                _log.Write(Escapes.Replace(e.Data, ""));
                if (_log.BaseStream.Length > LogLimit && _logTerm is { } logTerm)
                {
                    // A noisy host can't fill the disk: this session stops logging, the session itself goes on.
                    CloseLog();
                    OnUi(() => logTerm.WriteToUITerminal("\r\n\x1b[90m[log limit reached, logging stopped]\x1b[0m\r\n"));
                }
            }
            catch (IOException)
            {
                // Disk full or the file went away: stop logging this session rather than fail its output.
                CloseLog();
            }
        }
    }

    /// <summary>Session exited, killed or reconnecting: detach and close the file.</summary>
    private void CloseLog()
    {
        lock (LogLock)
        {
            if (_logTerm is { } term) term.TerminalOutput -= WriteLog;
            _logTerm = null;
            _logError = null;
            try { _log?.Dispose(); }
            catch (IOException) { }
            _log = null;
        }
    }

    // ---------- Copy and paste ----------
    // As in Windows Terminal: copy takes the selection and clears it, paste turns line ends into CR, drops control
    // characters and is wrapped in the bracketed-paste markers when the program in the session asked for them.

    /// <summary>DEC private mode set/reset in the session's output: "ESC [ ? n ; n h" or "... l".</summary>
    private static readonly Regex Modes = new(@"\x1b\[\?([0-9;]+)([hl])", RegexOptions.Compiled);

    /// <summary>Set from the output (reader thread): the program wants pastes bracketed (2004) / gets the mouse itself (9, 1000, 1002, 1003).</summary>
    private volatile bool _bracketedPaste, _mouseMode;

    /// <summary>The last right-button press was taken by OnTerminalMessage, so its release is too.</summary>
    private bool _rightDownHandled;

    private void WatchModes(string output)
    {
        if (output.Contains("\x1bc")) _bracketedPaste = _mouseMode = false;   // full reset (the reset command)
        if (!output.Contains("\x1b[?")) return;
        foreach (Match m in Modes.Matches(output))
        {
            var on = m.Groups[2].Value == "h";
            foreach (var mode in m.Groups[1].Value.Split(';'))
            {
                if (mode == "2004") _bracketedPaste = on;
                else if (mode is "9" or "1000" or "1002" or "1003") _mouseMode = on;
            }
        }
    }

    /// <summary>The selected text goes to the clipboard and the selection is cleared. False when nothing is selected.</summary>
    public bool Copy()
    {
        var text = _control?.Terminal?.GetSelectedText();
        if (string.IsNullOrEmpty(text)) return false;
        try { Clipboard.SetText(text); }
        catch (ExternalException) { }   // another program holds the clipboard
        return true;
    }

    /// <summary>The clipboard text goes to the session, and to the other tabs when broadcast is on.</summary>
    public void Paste()
    {
        (Owner ?? this).FocusedPane = this;
        string clipboard;
        try { clipboard = Clipboard.GetText(); }
        catch (ExternalException) { return; }

        // Windows Terminal's paste filter: CRLF and LF become CR; other control characters (ESC, ^C...) are dropped.
        var text = new StringBuilder(clipboard.Length);
        foreach (var c in clipboard.Replace("\r\n", "\r").Replace('\n', '\r'))
            if (c is '\t' or '\r' or >= ' ' and (< '\x7f' or > '\x9f')) text.Append(c);
        if (text.Length == 0 || State == SessionState.Closed) return;

        _control?.Terminal?.GetSelectedText();   // a paste clears the selection
        var data = text.ToString();
        MirrorPane(data, true);
        Broadcast?.Invoke(this, data, true);
    }

    /// <summary>
    /// Right-click in the terminal: copy when text is selected, otherwise paste. A program with mouse reporting on
    /// (vim, htop, tmux) gets the click itself unless Shift is held; the native control sends it when this isn't handled.
    /// </summary>
    private IntPtr OnTerminalMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int RightButtonDown = 0x0204, RightButtonUp = 0x0205;
        if (msg == RightButtonUp && _rightDownHandled)
        {
            // The release of a click taken here: the program never saw the press.
            _rightDownHandled = false;
            handled = true;
        }
        else if (msg == RightButtonDown && (!_mouseMode || (Keyboard.Modifiers & ModifierKeys.Shift) != 0))
        {
            if (!Copy()) Paste();
            _rightDownHandled = handled = true;
        }
        return IntPtr.Zero;
    }

    /// <summary>App shortcuts typed in a terminal (set by the main window). Returns true when the key was handled.</summary>
    public static Func<TerminalKey, bool>? ShortcutFilter { get; set; }

    /// <summary>Broadcast input (set by the main view model): gets what is typed or pasted (true) into a live tab, shortcuts already taken out.</summary>
    public static Action<SessionTabViewModel, string, bool>? Broadcast { get; set; }

    /// <summary>
    /// App shortcuts are taken out first. Input to a live tab is then also handed to Broadcast.
    /// In a closed tab, Enter reconnects and everything else is dropped.
    /// </summary>
    private void OnInput(ref Span<char> data)
    {
        (Owner ?? this).FocusedPane = this;
        var keys = TerminalKeys.KeyDowns(data);
        if (ShortcutFilter is { } filter && keys.Any(filter))
        {
            data = Span<char>.Empty;
            return;
        }
        if (State != SessionState.Closed)
        {
            Broadcast?.Invoke(this, data.ToString(), false);
            return;
        }
        if (keys.Any(k => k.Char == '\r')) OnUi(Reconnect);
        data = Span<char>.Empty;
    }

    /// <summary>Restart in place. The command is built again, so settings edited since the tab opened apply.</summary>
    public async void Reconnect()
    {
        if (_control is null || State != SessionState.Closed) return;
        var term = StartTerm();
        _control.StartupCommandLine = CommandLine;
        Hook(term);
        await _control.RestartTerm(term);
    }

    /// <summary>Kill the ssh/shell process, and the second pane's (tab closed or app exiting).</summary>
    public void Kill()
    {
        Second?.Kill();
        CloseLog();
        var term = _term;
        _term = null;
        try
        {
            if (term?.Process is { HasExited: false } process) process.Kill(true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already gone.
        }
    }

    /// <summary>Types a snippet into the session as if entered, then puts the focus back in the terminal.</summary>
    public void Send(string text)
    {
        _term?.WriteToTerm((text + "\r").AsSpan());
        FocusTerminal();
    }

    /// <summary>Raw input from another tab (broadcast), written as is, to both panes. A closed or not yet started pane drops it.</summary>
    public void Mirror(string data, bool paste = false)
    {
        Second?.MirrorPane(data, paste);
        MirrorPane(data, paste);
    }

    /// <summary>Input to this pane only (the other pane of a split tab gets broadcast input this way). A paste is
    /// bracketed when this pane's program asked for that; otherwise a single line loses its trailing blanks, so a
    /// copied command with a line end after it doesn't run on paste.</summary>
    public void MirrorPane(string data, bool paste = false)
    {
        if (State == SessionState.Closed || _term is not { TermProcIsStarted: true } term) return;
        if (paste && _bracketedPaste) data = "\x1b[200~" + data + "\x1b[201~";
        else if (paste && data.TrimEnd(' ', '\t', '\r') is var trimmed && !trimmed.Contains('\r')) data = trimmed;
        term.WriteToTerm(data.AsSpan());
    }

    public void FocusTerminal() =>
        _dispatcher.BeginInvoke(DispatcherPriority.Input, () => _control?.Terminal?.Focus());

    private void OnUi(Action action) => _dispatcher.BeginInvoke(action);
}
