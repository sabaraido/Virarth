using System.Windows;
using System.Windows.Threading;

namespace Virarth.Gui;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Virarth reports user-facing problems as VirarthException; show those instead of crashing.
        DispatcherUnhandledException += (_, args) =>
        {
            var msg = args.Exception is VirarthException k ? k.Message : args.Exception.ToString();
            MessageBox.Show(msg, "Virarth", MessageBoxButton.OK, MessageBoxImage.Warning);
            args.Handled = true;
        };
    }
}
