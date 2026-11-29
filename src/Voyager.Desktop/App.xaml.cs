using System.Windows;

namespace Voyager.Desktop;

public partial class App : System.Windows.Application
{
    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _mainWindow = new MainWindow();
        _mainWindow.Show();
    }

    public void ExitApplication()
    {
        _mainWindow?.ForceCloseFromTray();
        Shutdown();
    }
}
