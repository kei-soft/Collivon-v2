using System.Windows;
using System.Windows.Controls;
using Collivon.Collaboration;
using Microsoft.AspNetCore.SignalR.Client;

namespace Collivon;

// Lists that span rooms, the suggestion queue and the effort choice.
public partial class TeamWindow
{
    static string RoomName(string channel) => channel == "general" ? "전체 대화" : channel;

    // A search box over a list, with details and actions below it.
    (Window Dialog, TextBox Query, ListBox List, TextBox Detail, TextBlock Status, WrapPanel Actions, DockPanel Heading) ListDialog(string title, string search)
    {
        var query = new TextBox { MaxLength = 100 };
        System.Windows.Automation.AutomationProperties.SetName(query, search);
        var heading = new DockPanel { Margin = new(0, 0, 0, 8) };
        heading.Children.Add(new TextBlock { Text = "찾기", VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 8, 0) });
        heading.Children.Add(query);
        var list = new ListBox { DisplayMemberPath = "Label" };
        System.Windows.Automation.AutomationProperties.SetName(list, title);
        var detail = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Height = 120 };
        var status = new TextBlock { Margin = new(0, 6, 0, 6), TextWrapping = TextWrapping.Wrap };
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 8, 0, 0) };
        DockPanel.SetDock(heading, Dock.Top);
        foreach (var element in new UIElement[] { actions, detail, status }) DockPanel.SetDock(element, Dock.Bottom);
        var dialog = new Window { Owner = this, Title = title, Width = 760, Height = 600, Background = Background, Foreground = Foreground, FontFamily = FontFamily,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = new DockPanel { Margin = new(16), Children = { heading, actions, detail, status, list } } };
        return (dialog, query, list, detail, status, actions, heading);
    }

    Button Action(string text, string style, WrapPanel actions)
    {
        var button = new Button { Content = text, Style = (Style)FindResource(style), Margin = new(6, 0, 0, 0) };
        actions.Children.Add(button);
        return button;
    }

    internal void ShowTasks(object sender, RoutedEventArgs e)
    {
        if (!Online) return;
        if (efforts == null) { Notice.Text = "최신 팀 서버에서 사용할 수 있습니다."; return; }
        var (dialog, query, list, detail, status, actions, _) = ListDialog("AI 작업 · 모든 방", "AI 작업 찾기");
        var refresh = Action("새로 고침", "Flat", actions);
        var link = Action("링크 복사", "Flat", actions);
        var open = Action("방에서 열기", "Accent", actions);
        open.IsDefault = true;
        AgentTask[] items = [], shown = [];
        AgentTask? Selected() => list.SelectedIndex >= 0 && list.SelectedIndex < shown.Length ? shown[list.SelectedIndex] : null;
        static bool Running(AgentTask t) => t.Status is "실행 중" or "응답 대기";
        static int Group(AgentTask t) => t.Attention ? 0 : Running(t) ? 1 : 2;
        void Show()
        {
            var word = query.Text.Trim();
            shown = items.Where(t => new[] { t.Command, t.Author, t.Agent, t.Status, RoomName(t.Channel) }.Any(s => s.Contains(word, StringComparison.CurrentCultureIgnoreCase)))
                .OrderBy(Group).ThenByDescending(t => t.Time).ToArray();
            list.ItemsSource = shown.Select(t => new { Label = new[] { "❗ 확인 필요", "▶ 실행 중", "     최근" }[Group(t)] +
                $"   {RoomName(t.Channel)} · {t.Agent.Replace("Centaur · ", "")} · {t.Author}" + (Running(t) ? "" : $" · {t.Time.ToLocalTime():MM-dd HH:mm} · {t.Status}") +
                $"   {TeamAssistant.Clip(t.Command.ReplaceLineEndings(" "), 60)}" }).ToArray();
            status.Text = shown.Length == 0 ? "표시할 작업이 없습니다." : $"확인 필요 {items.Count(t => t.Attention)}건 · 실행 중 {items.Count(Running)}건 · 최근 사용한 방 200개까지, 방마다 최근 10건";
            if (shown.Length > 0) list.SelectedIndex = 0;
        }
        async Task Load()
        {
            refresh.IsEnabled = false;
            try { items = await ConnectionHub.InvokeAsync<AgentTask[]>("AgentTasks"); Show(); }
            catch (Exception ex) { status.Text = ex.GetBaseException().Message; }
            refresh.IsEnabled = true;
        }
        list.SelectionChanged += (_, _) =>
        {
            var t = Selected();
            detail.Text = t == null ? "" : t.Command + "\n\n" + t.Status + (t.Usage == null ? "" : "\n" + t.Usage.Label);
            open.IsEnabled = t != null;
            // Questions are not kept as runs, so they have no page to link to.
            link.IsEnabled = t is { Command: not "질문 답변" };
        };
        query.TextChanged += (_, _) => Show();
        refresh.Click += async (_, _) => await Load();
        link.Click += (_, _) => { if (Selected() is { } t) { CopyLink(true, t.Id); status.Text = "링크를 복사했습니다."; } };
        async void Open()
        {
            if (Selected() is not { } t) return;
            dialog.Close();
            await GoTo(new(t.Channel, Run: Running(t) ? null : t.Id));
            if (Running(t) && InSpace(t.Channel)) ShowStage("work");
        }
        open.Click += (_, _) => Open();
        list.MouseDoubleClick += (_, _) => Open();
        dialog.Loaded += async (_, _) => { query.Focus(); await Load(); };
        dialog.ShowDialog();
    }

    internal void ShowFiles(object sender, RoutedEventArgs e)
    {
        if (!Online) return;
        if (efforts == null) { Notice.Text = "최신 팀 서버에서 사용할 수 있습니다."; return; }
        var (dialog, query, list, detail, status, actions, heading) = ListDialog("파일 · 모든 방", "파일 찾기");
        var kind = new ComboBox { Width = 120, ItemsSource = new[] { "전체", "첨부", "공동 문서" }, SelectedIndex = 0, Margin = new(8, 0, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetName(kind, "파일 종류");
        DockPanel.SetDock(kind, Dock.Right);
        heading.Children.Insert(0, kind);
        detail.Visibility = Visibility.Collapsed;
        var open = Action("방에서 열기", "Accent", actions);
        open.IsDefault = true;
        TeamFile[] items = [], shown = [];
        TeamFile? Selected() => list.SelectedIndex >= 0 && list.SelectedIndex < shown.Length ? shown[list.SelectedIndex] : null;
        void Show()
        {
            var word = query.Text.Trim();
            shown = items.Where(f => (kind.SelectedIndex == 0 || kind.SelectedIndex == 1 == (f.Message != null)) &&
                new[] { f.Name, f.Author, RoomName(f.Channel) }.Any(s => s.Contains(word, StringComparison.CurrentCultureIgnoreCase))).ToArray();
            list.ItemsSource = shown.Select(f => new { Label = $"{(f.Message == null ? "문서" : "첨부")}   {f.Name}   ·   {RoomName(f.Channel)}" +
                (f.Author == "" ? "" : $" · {f.Author}") + (f.Time == default ? "" : $" · {f.Time.ToLocalTime():MM-dd HH:mm}") + $" · {f.Size:N0} B" }).ToArray();
            status.Text = shown.Length == 0 ? "표시할 파일이 없습니다." : $"{shown.Length:N0}개 · 최근 사용한 방 200개, 최근 첨부 500개까지";
            if (shown.Length > 0) list.SelectedIndex = 0;
            open.IsEnabled = shown.Length > 0;
        }
        async void Open()
        {
            if (Selected() is not { } f) return;
            dialog.Close();
            if (!await GoTo(new(f.Channel, f.Message)) || f.Message != null || !Documents.Items.Contains(f.Name)) return;
            ShowStage("docs");
            Documents.SelectedItem = f.Name;
        }
        query.TextChanged += (_, _) => Show();
        kind.SelectionChanged += (_, _) => Show();
        open.Click += (_, _) => Open();
        list.MouseDoubleClick += (_, _) => Open();
        dialog.Loaded += async (_, _) =>
        {
            query.Focus();
            try { items = await ConnectionHub.InvokeAsync<TeamFile[]>("TeamFiles"); Show(); }
            catch (Exception ex) { status.Text = ex.GetBaseException().Message; }
        };
        dialog.ShowDialog();
    }

    Suggestion[]? queue;
    Action? queueChanged;
    bool Suggesting => queue != null && Online && driver != null && driver != self && job?.Agent?.StartsWith("Centaur · ", StringComparison.Ordinal) == true;

    internal void ShowQueue(Suggestion[]? items)
    {
        queue = items;
        var waiting = items?.Count(s => s.Status == "대기") ?? 0;
        SuggestionButton.Visibility = items is { Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        SuggestionButton.Content = waiting == 0 ? "제안" : $"제안 {waiting}건";
        SuggestionButton.FontWeight = waiting == 0 ? FontWeights.Normal : FontWeights.Bold;
        queueChanged?.Invoke();
    }

    void ShowSuggestions(object sender, RoutedEventArgs e)
    {
        if (queue == null) return;
        var origin = spaceId;
        var list = new ListBox { DisplayMemberPath = "Label", Height = 210 };
        System.Windows.Automation.AutomationProperties.SetName(list, "제안 목록");
        var text = new TextBox { MaxLength = MessageLimit, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 110, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        System.Windows.Automation.AutomationProperties.SetName(text, "보낼 지시");
        var status = new TextBlock { Margin = new(0, 8, 0, 8), TextWrapping = TextWrapping.Wrap };
        var note = new TextBox { MaxLength = 500 };
        System.Windows.Automation.AutomationProperties.SetName(note, "거절 사유");
        var reason = new DockPanel { Margin = new(0, 8, 0, 0), Children = { new TextBlock { Text = "거절 사유 (선택)", Margin = new(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center }, note } };
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 12, 0, 0) };
        var dismiss = Action("거절", "Outline", actions);
        var send = Action("AI에 보내기", "Accent", actions);
        var dialog = new Window { Owner = this, Title = "AI 작업 제안 · " + RoomLabel.Text, Width = 600, SizeToContent = SizeToContent.Height, Background = Background, Foreground = Foreground, FontFamily = FontFamily,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = new StackPanel { Margin = new(18), Children = { list, status, text, reason, actions } } };
        Suggestion[] shown = [];
        int? editing = null;
        Suggestion? Selected() => list.SelectedIndex >= 0 && list.SelectedIndex < shown.Length ? shown[list.SelectedIndex] : null;
        void Pick()
        {
            var s = Selected();
            var waiting = s?.Status == "대기";
            var mine = waiting && driver == self && origin == spaceId;
            // Keep the driver's edits when the list refreshes.
            if (s?.Id != editing || !mine) { text.Text = s?.Sent ?? s?.Text ?? ""; note.Clear(); }
            editing = s?.Id;
            text.IsReadOnly = !mine;
            reason.Visibility = actions.Visibility = mine ? Visibility.Visible : Visibility.Collapsed;
            status.Text = s == null ? "제안이 없습니다." : waiting ? (mine ? "내용을 고쳐서 보낼 수 있습니다." : "실행 제어권자가 확인하기를 기다리고 있습니다.") :
                $"{s.By} · {s.Status}" + (s.Note == null ? "" : " · " + s.Note) + (s.Sent == null ? "" : " · 고쳐서 보냄");
        }
        void Show()
        {
            var keep = Selected()?.Id;
            shown = (queue ?? []).OrderBy(s => s.Status == "대기" ? 0 : 1).ThenByDescending(s => s.Id).ToArray();
            list.ItemsSource = shown.Select(s => new { Label = $"[{s.Status}] {s.Author} · {s.Time.ToLocalTime():MM-dd HH:mm}   {TeamAssistant.Clip(s.Text.ReplaceLineEndings(" "), 60)}" }).ToArray();
            list.SelectedIndex = shown.Length == 0 ? -1 : Math.Max(0, Array.FindIndex(shown, s => s.Id == keep));
            Pick();
        }
        async Task Resolve(bool accept)
        {
            if (Selected() is not { } s || origin != spaceId) return;
            Dictionary<string, int>? versions = null;
            if (accept && job?.Status != "실행 중")
            {
                if (drafts.Values.Any(d => d.Dirty)) { status.Text = "공유 파일이 동기화된 뒤 다시 보내세요."; return; }
                if (!Confirm($"{RoomLabel.Text}의 공유 파일 전체, 접속자 이름, 최근 대화와 이 지시를 {job?.Agent}에 전송해 새 작업을 시작할까요? 작업 중 이 방에 새로 올라오는 대화도 전달됩니다.") || origin != spaceId) return;
                versions = drafts.Values.ToDictionary(d => d.Base.Name, d => d.Base.Revision);
            }
            send.IsEnabled = dismiss.IsEnabled = false;
            if (!await Request("ResolveSuggestion", s.Id, accept, accept ? text.Text : null, accept ? null : note.Text, versions)) status.Text = Notice.Text;
            send.IsEnabled = dismiss.IsEnabled = true;
        }
        list.SelectionChanged += (_, _) => Pick();
        send.Click += async (_, _) => await Resolve(true);
        dismiss.Click += async (_, _) => await Resolve(false);
        queueChanged = Show;
        Show();
        dialog.ShowDialog();
        queueChanged = null;
    }

    Dictionary<string, string>? efforts;
    bool showingEffort;

    void ShowEffort()
    {
        var levels = Effort.Levels(Runner.SelectedItem as string);
        showingEffort = true;
        EffortLevel.Visibility = efforts == null || levels.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        EffortLevel.ItemsSource = levels.Prepend("강도 기본").ToArray();
        EffortLevel.SelectedIndex = Array.IndexOf(levels, efforts?.GetValueOrDefault(Runner.SelectedItem as string ?? "")) + 1;
        EffortLevel.IsEnabled = role != "viewer";
        showingEffort = false;
    }

    async void EffortChanged(object sender, SelectionChangedEventArgs e)
    {
        if (showingEffort || Runner.SelectedItem is not string agent || EffortLevel.SelectedIndex < 0) return;
        await SaveEffort(agent, EffortLevel.SelectedIndex == 0 ? "" : (string)EffortLevel.SelectedItem);
    }

    async Task<bool> SaveEffort(string agent, string level)
    {
        var known = efforts;
        var saved = known != null && await Request("SetEffort", agent, level);
        if (saved && known == efforts)
            if (level == "") known!.Remove(agent); else known![agent] = level;
        ShowEffort();
        return saved;
    }
}
