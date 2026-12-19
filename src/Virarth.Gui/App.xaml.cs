using System.IO.Pipes;
using System.Windows;
using System.Windows.Threading;

namespace Virarth.Gui;

public partial class App : Application
{
    // One GUI per user and Virarth home: a second start (double-clicking a .vrx) hands its file to the first.
    static string PipeName => $"virarth-gui-{System.Diagnostics.Process.GetCurrentProcess().SessionId}-"
                              + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(VmStore.Home.ToLowerInvariant())))[..16];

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
        var file = e.Args.FirstOrDefault(a => File.Exists(a));
        if (HandToRunning(file))
        {
            Shutdown();
            return;
        }
        var main = new MainWindow();
        MainWindow = main;
        main.Show();
        if (file is not null) main.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => main.OpenConfigFile(file));
        _ = Task.Run(() => Listen(main));
    }

    static bool HandToRunning(string? file)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            pipe.Connect(300);
            using var w = new StreamWriter(pipe);
            w.WriteLine(file is null ? "show" : "open " + Path.GetFullPath(file));
            return true;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException) { return false; }
    }

    static async Task Listen(MainWindow main)
    {
        while (true)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync();
                var line = await new StreamReader(pipe).ReadLineAsync();
                await main.Dispatcher.InvokeAsync(() =>
                {
                    if (main.WindowState == WindowState.Minimized) main.WindowState = WindowState.Normal;
                    main.Activate();
                    if (line?.StartsWith("open ") == true) main.OpenConfigFile(line[5..]);
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { await Task.Delay(1000); }
        }
    }
}
