using System.Windows;
using System.Windows.Input;
using RuckSsh.ViewModels;

namespace RuckSsh.Views;

public enum QuickConnectMode { NewTab, ThisTab, Edit, Save }

public partial class QuickConnectWindow : Window
{
    private bool _closing;

    public QuickConnectWindow(QuickConnectViewModel vm)
    {
        InitializeComponent();
        Vm = vm;
        DataContext = vm;
    }

    public QuickConnectViewModel Vm { get; }
    public QuickConnectMode Mode { get; private set; } = QuickConnectMode.NewTab;

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (Owner is { } owner)
        {
            var bounds = owner.WindowState == WindowState.Maximized
                ? SystemParameters.WorkArea
                : new Rect(owner.Left, owner.Top, owner.ActualWidth, owner.ActualHeight);
            Left = bounds.Left + (bounds.Width - ActualWidth) / 2;
            Top = bounds.Top + 64;
        }
        QueryBox.Focus();
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        if (!_closing) Finish(false);
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        switch (key)
        {
            case Key.Escape:
                Finish(false);
                break;
            case Key.Enter:
                Mode = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt) ? QuickConnectMode.Edit
                     : Keyboard.Modifiers.HasFlag(ModifierKeys.Control) ? QuickConnectMode.ThisTab
                     : QuickConnectMode.NewTab;
                Finish(Vm.Selected is not null);
                break;
            case Key.S when Keyboard.Modifiers.HasFlag(ModifierKeys.Control):
                Mode = QuickConnectMode.Save;
                Finish(Vm.Selected?.Host is { CanSaveToFolder: true });
                break;
            case Key.Down:
                Move(1);
                break;
            case Key.Up:
                Move(-1);
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private void Results_MouseDoubleClick(object sender, MouseButtonEventArgs e) => Finish(Vm.Selected is not null);

    private void Move(int delta)
    {
        var count = ResultsList.Items.Count;
        if (count == 0) return;
        var index = Math.Clamp(ResultsList.SelectedIndex + delta, 0, count - 1);
        ResultsList.SelectedIndex = index;
        ResultsList.ScrollIntoView(ResultsList.SelectedItem);
    }

    private void Finish(bool result)
    {
        if (_closing) return;
        _closing = true;
        DialogResult = result;
    }
}
