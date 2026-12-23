using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Collivon;

public partial class Dashboard : Window
{
    private readonly MainWindow main;

    internal Dashboard(MainWindow main)
    {
        this.main = main;
        InitializeComponent();
        Notifications.IsChecked = main.NotifyEnabled;
        Filter.ItemsSource = new[] { "전체 상태", "실행 중", "승인 · 응답 대기", "완료", "오류 · 중단" };
        Filter.SelectedIndex = 0;
        Filter.SelectionChanged += (_, _) => Refresh();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape && !Filter.IsDropDownOpen) Close(); };
        Refresh();
    }

    internal void Refresh()
    {
        var sessions = main.AllSessions.Where(s => s.Id != 0)
            .OrderByDescending(s => s.Pending != null).ThenByDescending(s => s.Running).ThenByDescending(s => s.Touched).ToList();
        static int Category(Session s) => s.Pending != null ? 2 : s.Running ? 1 : s.Status == "완료" ? 3 : 4;
        var counts = new[] { ActiveCount, WaitingCount, DoneCount, ErrorCount };
        for (var i = 0; i < counts.Length; i++) counts[i].Text = sessions.Count(s => Category(s) == i + 1).ToString();
        Rows.ItemsSource = sessions.Where(s => Filter.SelectedIndex == 0 || Category(s) == Filter.SelectedIndex).ToList();
        Empty.Visibility = Rows.HasItems ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ToggleNotifications(object sender, RoutedEventArgs e)
    {
        try { main.NotifyEnabled = Notifications.IsChecked == true; }
        catch (Exception ex) { Notifications.IsChecked = main.NotifyEnabled; MessageBox.Show(this, ex.Message, Title); }
    }

    private void Cancel(object sender, RoutedEventArgs e) => ((Session)((Button)sender).DataContext).Stop?.Cancel();

    private void Open(object sender, RoutedEventArgs e)
    {
        main.NavigateTo((Session)((Button)sender).DataContext);
        Close();
    }
}
