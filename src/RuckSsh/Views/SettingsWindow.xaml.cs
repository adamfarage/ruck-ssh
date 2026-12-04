using System.IO;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using RuckSsh.ViewModels;

namespace RuckSsh.Views;

public partial class SettingsWindow : Window
{
    public SettingsWindow(SettingsViewModel vm)
    {
        InitializeComponent();
        Vm = vm;
        DataContext = vm;
        MaxHeight = SystemParameters.WorkArea.Height;

        if (vm.IsHost)
        {
            HeaderIcon.Text = "";
            HeaderIcon.Foreground = (System.Windows.Media.Brush)FindResource("AccentBrush");
        }
    }

    public SettingsViewModel Vm { get; }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => DragMove();

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!Vm.IsPortValid)
        {
            MessageBox.Show(this, "Port must be a number from 1 to 65535, or blank to inherit.", "Ruck SSH", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        Vm.NewPassword = PasswordInput.Password;
        Vm.Save();
        DialogResult = true;
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        // Keys imported from Bitwarden (keys\*.pub next to the exe) first; else .ssh for a private key file.
        var sshDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        var keys = Services.BitwardenAgent.KeysFolder;
        var hasKeys = Directory.Exists(keys) && Directory.EnumerateFiles(keys, "*.pub").Any();
        var dialog = new OpenFileDialog
        {
            Title = hasKeys ? "Choose a key (.pub = from Bitwarden's agent)" : "Choose a private key",
            InitialDirectory = hasKeys ? keys : Directory.Exists(sshDir) ? sshDir : null,
            Filter = hasKeys ? "Bitwarden public keys (*.pub)|*.pub|All files|*.*" : "All files|*.*"
        };
        if (dialog.ShowDialog(this) == true) Vm.IdentityFile = dialog.FileName;
    }

    private void Copy_Click(object sender, RoutedEventArgs e) => Clipboard.SetText(Vm.EffectiveCommand);
}
