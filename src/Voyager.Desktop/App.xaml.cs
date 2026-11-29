using System.IO;
using System.Windows;
using MessageBox = System.Windows.MessageBox;

namespace Voyager.Desktop;

public partial class App : System.Windows.Application
{
    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += (_, args) =>
        {
            LogCrash(args.Exception);
            MessageBox.Show($"Voyager Desktop encountered an error:\n{args.Exception.Message}", "Voyager Remote Access", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex) LogCrash(ex);
        };

        base.OnStartup(e);
        _mainWindow = new MainWindow();
        _mainWindow.Show();
        _mainWindow.Activate();
    }

    public void ExitApplication()
    {
        _mainWindow?.ForceCloseFromTray();
        Shutdown();
    }

    private static void LogCrash(Exception ex)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VoyagerRemoteAccess");
            Directory.CreateDirectory(dir);
            File.AppendAllText(
                Path.Combine(dir, "desktop-crash.log"),
                $"[{DateTimeOffset.Now:u}] {ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch { }
    }
}
