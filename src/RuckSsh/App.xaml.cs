using System.IO;
using System.Windows;

namespace RuckSsh;

/// <summary>Every unhandled error goes to crash.log next to the exe. UI-thread and AppDomain errors also show a message box;
/// unobserved background task errors (e.g. the terminal control's read loop after a tab closes) are only logged.</summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // Software rendering for the WPF chrome: hardware-accelerated WPF makes NVIDIA's driver treat the window as a game
        // and switch G-Sync/VRR on, which flickers. The terminals keep their own renderer.
        System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        // Started by ssh as its SSH_ASKPASS (see Services/Askpass.cs): answer the one prompt and exit, no window.
        if (Environment.GetEnvironmentVariable(Services.Askpass.TokenVariable) is { Length: > 0 } token)
            Environment.Exit(Services.Askpass.Run(token, string.Join(' ', e.Args)));

        DispatcherUnhandledException += (_, a) =>
        {
            if (a.Exception is Models.ToolNotFoundException missing)
                MessageBox.Show(missing.Message, "Ruck SSH", MessageBoxButton.OK, MessageBoxImage.Warning);
            else
                Report(a.Exception);
            a.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, a) => Report((Exception)a.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, a) =>
        {
            Log(a.Exception);
            a.SetObserved();
        };
        base.OnStartup(e);
    }

    private static void Report(Exception ex)
    {
        Log(ex);
        MessageBox.Show(ex.ToString(), "Ruck SSH error (also written to crash.log)", MessageBoxButton.OK, MessageBoxImage.Error);
    }

    private static void Log(Exception ex)
    {
        try
        {
            File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "crash.log"), $"[{DateTime.Now:u}] {ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch (Exception)
        {
            // Read-only folder: nothing more to do.
        }
    }
}
