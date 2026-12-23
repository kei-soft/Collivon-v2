using System.IO;
using System.Windows;
using System.Windows.Media;

namespace Collivon;

public partial class App : Application
{
    internal static void SwitchTheme(Store? settings)
    {
        var dark = !Application.Current.Resources.MergedDictionaries.Any(d => d == darkPalette);
        if (settings != null) settings.Dark = dark;
        ApplyTheme(dark);
    }

    private static ResourceDictionary? darkPalette;

    internal static void ApplyTheme(bool dark)
    {
        var app = Application.Current;
#pragma warning disable WPF0001
        app.ThemeMode = dark ? ThemeMode.Dark : ThemeMode.Light;
#pragma warning restore WPF0001
        var dictionaries = app.Resources.MergedDictionaries;
        if (darkPalette != null) dictionaries.Remove(darkPalette);
        if (dark)
        {
            darkPalette ??= new ResourceDictionary { Source = new Uri("/Collivon;component/Dark.xaml", UriKind.Relative) };
            dictionaries.Add(darkPalette);
        }
        var colors = dark ? ColorCode.Styling.StyleDictionary.DefaultDark : ColorCode.Styling.StyleDictionary.DefaultLight;
        foreach (var style in colors)
            if (!string.IsNullOrEmpty(style.Foreground))
                app.Resources["Code." + style.ScopeName] = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#" + style.Foreground.Replace("#", "")));
        app.Resources["ThemeGlyph"] = dark ? "\uE706" : "\uE708";
        app.Resources["ThemeAction"] = dark ? "라이트 모드로 전환" : "다크 모드로 전환";
    }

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
                ApplyTheme(settings.Dark);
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
