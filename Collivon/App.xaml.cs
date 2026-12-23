using System.IO;
using System.Windows;

namespace Collivon;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        Compatibility.ImportSettings();
        base.OnStartup(e);
        try
        {
            var home = Compatibility.DataHome;
            Directory.CreateDirectory(home);
            var threeWindows = e.Args is ["--accounts", ..] ||
                (e.Args.Length == 0 && Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "Collivon-Team-Practice");
            if (!threeWindows && e.Args.Length == 0)
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                await Messenger.Run(home);
                Shutdown();
                return;
            }
            if (threeWindows || e.Args is ["--team-practice", ..])
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                using var settings = new Store(Path.Combine(home, "history.db"));
                Themes.Apply(settings.Theme);
                if (e.Args is ["--team-practice", ..])
                    await TeamPractice.Run(settings: settings, scenario: e.Args is ["--team-practice", var scenario] ? scenario : "dev");
                else await AccountRoom.Run(Path.Combine(home, "ThreeAccounts"), settings);
                Shutdown();
                return;
            }
            var store = new Store(Path.Combine(home, "history.db"));
            var window = new MainWindow(store, e.Args is ["--personal"] ? null : e.Args.FirstOrDefault());
            window.Loaded += Collivon.MainWindow.CheckUpdates;
            window.Show();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Collivon 시작 오류", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }
}
