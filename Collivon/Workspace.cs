using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Forms;

namespace Collivon;

public partial class MainWindow
{
    private readonly Dictionary<Project, TerminalWindow> terminals = [];
    private Dashboard? dashboard;
    private NotifyIcon? tray;

    private ObservableCollection<Session> HistoryFor(Project p)
    {
        if (!histories.TryGetValue(p, out var items)) histories[p] = items = new(store.Sessions(p));
        return items;
    }

    internal IEnumerable<Session> AllSessions => projects.SelectMany(HistoryFor);

    internal void NavigateTo(Session session)
    {
        Search.Clear();
        Projects.SelectedItem = session.Project;
        History.SelectedItem = session;
        History.ScrollIntoView(session);
        Activate();
    }

    private static void BringForward(Window window)
    {
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    private void ShowDashboard(object? sender, EventArgs e)
    {
        if (closing || !IsEnabled) return;
        BringForward(this);
        if (dashboard != null) { BringForward(dashboard); return; }
        dashboard = new(this) { Owner = this };
        dashboard.Closed += (_, _) => dashboard = null;
        dashboard.Show();
    }

    private void ShowTerminal(object sender, RoutedEventArgs e)
    {
        if (Projects.SelectedItem is not Project p) return;
        if (terminals.TryGetValue(p, out var existing)) { BringForward(existing); return; }
        try
        {
            var window = new TerminalWindow(p) { Owner = this };
            window.Closed += (_, _) => { terminals.Remove(p); if (!closing && IsVisible) RefreshPanel(); };
            window.Show();
            terminals.Add(p, window);
        }
        catch (Exception ex) { Alert(ex.GetBaseException().Message); }
    }

    internal bool NotifyEnabled
    {
        get => tray != null;
        set
        {
            store.Notifications = value;
            SetTray(value);
        }
    }

    private void SetTray(bool enabled)
    {
        tray?.Dispose();
        tray = null;
        if (!enabled) return;
        tray = new NotifyIcon { Icon = System.Drawing.SystemIcons.Application, Text = "Collivon", Visible = true };
        tray.BalloonTipClicked += ShowDashboard;
        tray.DoubleClick += ShowDashboard;
    }

    private void SessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not Session s || e.PropertyName != nameof(Session.Pending)) return;
        RefreshDashboard();
        if (s.Pending != null) Notify(s);
    }

    private void RefreshDashboard()
    {
        dashboard?.Refresh();
        var count = Active.Count();
        RunningCount.Text = count == 0 ? "" : count.ToString();
    }

    internal void MentionAlert()
    {
        if (tray != null && !closing)
            try { tray.ShowBalloonTip(5000, "Collivon", "팀 채팅에서 나를 멘션했습니다.", ToolTipIcon.Info); }
            catch (Win32Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
    }

    private void Notify(Session s)
    {
        if (tray == null || closing || (IsActive && Current == s && WindowState != WindowState.Minimized)) return;
        try
        {
            tray.ShowBalloonTip(5000, "Collivon", $"{s.Agent}  ·  {s.Status}",
                s.Status == "오류" ? ToolTipIcon.Error : ToolTipIcon.Info);
        }
        catch (Win32Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
    }
}
