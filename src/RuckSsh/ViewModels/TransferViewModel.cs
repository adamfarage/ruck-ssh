using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;

namespace RuckSsh.ViewModels;

public partial class TransferViewModel : ObservableObject
{
    public TransferViewModel(string fileName, string target)
    {
        FileName = fileName;
        Target = target;
    }

    public string FileName { get; }
    public string Target { get; }

    /// <summary>The running scp.exe, so the card's X can stop it.</summary>
    public Process? Process { get; set; }
    public bool IsCancelled { get; private set; }

    [ObservableProperty] private double _progress;
    [ObservableProperty] private bool _isIndeterminate = true;
    [ObservableProperty] private string _status = "";

    public void Cancel()
    {
        IsCancelled = true;
        try
        {
            if (Process is { HasExited: false } p) p.Kill(true);
        }
        catch (InvalidOperationException)
        {
            // Already gone.
        }
    }
}
