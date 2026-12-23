using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace Collivon;

// Four looks over one layout. Each file in Themes defines the same keys.
internal static class Themes
{
    internal static readonly (string Key, string Name)[] All = [("Work", "작업"), ("Document", "문서"), ("Messenger", "메신저"), ("Dark", "다크")];
    internal static string Current { get; private set; } = "Work";
    internal static event Action? Changed;
    static ResourceDictionary? palette;

    // Standard controls take the Windows accent color from these keys, so they need the theme's color too.
    static readonly string[] Accents = ["AccentFillColorDefaultBrush", "AccentFillColorSecondaryBrush", "AccentFillColorTertiaryBrush", "AccentFillColorSelectedTextBackgroundBrush",
        "CheckBoxCheckBackgroundFillChecked", "CheckBoxCheckBackgroundFillCheckedPointerOver", "CheckBoxCheckBackgroundFillCheckedPressed",
        "CheckBoxCheckBackgroundStrokeChecked", "CheckBoxCheckBackgroundStrokeCheckedPointerOver", "CheckBoxCheckBackgroundStrokeCheckedPressed",
        "RadioButtonOuterEllipseCheckedFill", "RadioButtonOuterEllipseCheckedStroke", "ComboBoxItemPillFillBrush", "ListViewItemPillFillBrush",
        "TreeViewItemSelectionIndicatorForeground", "DataGridRowSelectedBackgroundThemeBrush", "TextControlFocusedBorderBrush", "TextControlElevationBorderFocusedBrush"];

    static ResourceDictionary Load(string key) => new() { Source = new Uri($"/Collivon;component/Themes/{key}.xaml", UriKind.Relative) };

    internal static void Apply(string key)
    {
        var app = Application.Current;
        var dark = key == "Dark";
#pragma warning disable WPF0001
        app.ThemeMode = dark ? ThemeMode.Dark : ThemeMode.Light;
#pragma warning restore WPF0001
        var next = Load(key);
        app.Resources.MergedDictionaries.Add(next);
        if (palette != null) app.Resources.MergedDictionaries.Remove(palette);
        palette = next;
        Current = key;
        foreach (var name in Accents) app.Resources[name] = next["AccentFill"];
        foreach (var name in new[] { "TextOnAccentFillColorPrimaryBrush", "CheckBoxCheckGlyphForegroundChecked", "DataGridRowSelectedForegroundThemeBrush" }) app.Resources[name] = next["OnAccent"];
        var colors = dark ? ColorCode.Styling.StyleDictionary.DefaultDark : ColorCode.Styling.StyleDictionary.DefaultLight;
        foreach (var style in colors)
            if (!string.IsNullOrEmpty(style.Foreground))
                app.Resources["Code." + style.ScopeName] = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#" + style.Foreground.Replace("#", "")));
        Changed?.Invoke();
    }

    // A row for each theme with a small picture of its bar, background and accent.
    internal static StackPanel Picker(FrameworkElement owner, Store? settings, Action<string> failed, Action? picked = null)
    {
        var panel = new StackPanel();
        foreach (var (key, name) in All)
        {
            var look = Load(key);
            var bar = new Border { Height = 8, Background = (Brush)look["Bar"] };
            DockPanel.SetDock(bar, Dock.Top);
            var picture = new Border { Width = 50, Height = 30, BorderThickness = new(1), BorderBrush = Brushes.Gray, Background = (Brush)look["Canvas"],
                Child = new DockPanel { Children = { bar, new Border { Width = 18, Height = 7, Margin = new(6, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Left,
                    Background = (Brush)look[key is "Dark" ? "StrongFill" : key is "Messenger" ? "Ask" : "AccentFill"] } } } };
            var used = new TextBlock { Text = key == Current ? "사용 중" : "", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new(18, 0, 0, 0) };
            used.SetResourceReference(TextBlock.ForegroundProperty, "Primary");
            DockPanel.SetDock(picture, Dock.Left);
            DockPanel.SetDock(used, Dock.Right);
            var button = new Button { Style = (Style)owner.FindResource("Flat"), HorizontalContentAlignment = HorizontalAlignment.Stretch, Tag = key,
                Content = new DockPanel { Children = { picture, used, new TextBlock { Text = name, Margin = new(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center } } } };
            AutomationProperties.SetName(button, name + " 테마" + (key == Current ? ", 사용 중" : ""));
            button.Click += (_, _) =>
            {
                Apply(key);
                foreach (var row in panel.Children.OfType<Button>())
                {
                    var on = (string)row.Tag == key;
                    ((TextBlock)((DockPanel)row.Content).Children[1]).Text = on ? "사용 중" : "";
                    AutomationProperties.SetName(row, All.First(t => t.Key == (string)row.Tag).Name + " 테마" + (on ? ", 사용 중" : ""));
                }
                try { if (settings != null) settings.Theme = key; }
                catch (Microsoft.Data.Sqlite.SqliteException ex) { failed(ex.Message); }
                picked?.Invoke();
            };
            panel.Children.Add(button);
        }
        return panel;
    }

    internal static Popup Open(FrameworkElement target, Store? settings, Action<string> failed)
    {
        var card = new Border { Padding = new(8), Width = 240, BorderThickness = new(1), Child = null };
        card.SetResourceReference(Border.BackgroundProperty, "Surface");
        card.SetResourceReference(Border.BorderBrushProperty, "Frame");
        card.SetResourceReference(Border.CornerRadiusProperty, "CardRound");
        card.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Ink");
        var popup = new Popup { PlacementTarget = target, StaysOpen = false, AllowsTransparency = true, Child = card };
        card.Child = Picker(target, settings, failed);
        popup.IsOpen = true;
        return popup;
    }
}
