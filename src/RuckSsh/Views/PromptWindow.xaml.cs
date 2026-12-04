using System.Windows;
using System.Windows.Input;

namespace RuckSsh.Views;

/// <summary>Asks for one line of text. Returns null when cancelled or left blank.</summary>
public partial class PromptWindow : Window
{
    private PromptWindow(string title, string label, string text, string ok)
    {
        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        LabelText.Text = label;
        Input.Text = text;
        OkButton.Content = ok;
    }

    /// <summary>allowBlank: OK on an empty box returns "" instead of null.</summary>
    public static string? Ask(Window owner, string title, string label, string text, string ok = "OK", bool allowBlank = false)
    {
        var dialog = new PromptWindow(title, label, text, ok) { Owner = owner };
        return dialog.ShowDialog() == true && (allowBlank || !string.IsNullOrWhiteSpace(dialog.Input.Text)) ? dialog.Input.Text.Trim() : null;
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        Input.Focus();
        Input.SelectAll();
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => DragMove();

    private void Ok_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
