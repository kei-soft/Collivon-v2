using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Collivon.Collaboration;
using DiffPlex.DiffBuilder;
using DiffPlex.DiffBuilder.Model;
using Microsoft.AspNetCore.SignalR.Client;
using Page = Collivon.Collaboration.Page;

namespace Collivon;

// "🔒 DM 서연, 지훈 · 1a2b3c4d" is stored; people see "서연, 지훈".
public sealed class RoomTitle : IValueConverter
{
    internal static string Short(string name)
    {
        if (name == "general") return "전체 대화";
        if (!name.StartsWith("🔒", StringComparison.Ordinal)) return name;
        var end = name.LastIndexOf(" · ", StringComparison.Ordinal);
        var text = end > 0 ? name[..end] : name;
        return text.Replace("🔒 DM ", "🔒 ").Replace("🔒 그룹 ", "🔒 ").Replace("🔒 AI ", "🔒 ");
    }
    public object Convert(object value, Type type, object parameter, CultureInfo culture) => value is string name ? Short(name) : "";
    public object ConvertBack(object value, Type type, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class Initial : IValueConverter
{
    static readonly Brush[] colors = new[] { "#F7B79B", "#C9B8EE", "#8FD0C0", "#F4D77A", "#F2A9BC", "#A9CBEF" }.Select(c =>
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(c));
        brush.Freeze();
        return (Brush)brush;
    }).ToArray();
    public object Convert(object value, Type type, object parameter, CultureInfo culture)
    {
        var name = value as string ?? "";
        return parameter == null ? StringInfo.GetNextTextElement(name) : colors[name.Sum(c => c) % colors.Length];
    }
    public object ConvertBack(object value, Type type, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

// One row of room tabs. Rooms that do not fit stay in the "모든 방" menu; the open room always has a tab.
public sealed class RoomStrip : Panel
{
    string[] hidden = [];
    readonly HashSet<UIElement> shown = [];
    public RoomStrip() => AddHandler(ListBoxItem.SelectedEvent, new RoutedEventHandler((_, _) => InvalidateMeasure()));

    protected override Size MeasureOverride(Size room)
    {
        double height = 0, used = 0;
        foreach (UIElement child in InternalChildren)
        {
            child.Measure(new Size(double.PositiveInfinity, room.Height));
            height = Math.Max(height, child.DesiredSize.Height);
        }
        shown.Clear();
        if (InternalChildren.OfType<ListBoxItem>().FirstOrDefault(i => i.IsSelected) is { } open)
        {
            shown.Add(open);
            used = open.DesiredSize.Width;
        }
        foreach (UIElement child in InternalChildren)
            if (!shown.Contains(child))
            {
                if (used + child.DesiredSize.Width > room.Width) break;
                shown.Add(child);
                used += child.DesiredSize.Width;
            }
        return new Size(Math.Min(used, room.Width), height);
    }

    protected override Size ArrangeOverride(Size size)
    {
        double x = 0;
        foreach (UIElement child in InternalChildren)
        {
            var visible = shown.Contains(child);
            child.Arrange(visible ? new Rect(x, 0, child.DesiredSize.Width, size.Height) : new Rect(-9999, 0, child.DesiredSize.Width, size.Height));
            if (visible) x += child.DesiredSize.Width;
        }
        var next = InternalChildren.OfType<ListBoxItem>().Where(i => !shown.Contains(i)).Select(i => i.Content as string ?? "").ToArray();
        if (!next.SequenceEqual(hidden))
        {
            hidden = next;
            Dispatcher.InvokeAsync(() => (Window.GetWindow(this) as TeamWindow)?.HiddenRooms(next), DispatcherPriority.Background);
        }
        return size;
    }

    protected override Geometry GetLayoutClip(Size size) => new RectangleGeometry(new Rect(size));
}

// The middle of the window: AI work, shared documents or the board beside the chat, or the chat alone.
public partial class TeamWindow
{
    internal sealed record WorkStep(string Name, string Detail, string State, bool Last = false);
    internal sealed record ChangeLine(string Text, string Kind);

    internal string StageName { get; private set; } = "chat";

    internal void ShowStage(string name)
    {
        StageName = name;
        var chat = name == "chat";
        Stage.Visibility = chat ? Visibility.Collapsed : Visibility.Visible;
        RoomInfo.Visibility = chat ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetColumn(Talk, chat ? 0 : 2);
        Talk.SetResourceReference(Border.BackgroundProperty, chat ? "TalkFill" : "Canvas");
        Talk.SetResourceReference(Border.BorderBrushProperty, "Line");
        if (chat) Talk.SetResourceReference(Border.BorderThicknessProperty, "PanelLine");
        else Talk.BorderThickness = new(0);
        Talk.Padding = chat ? new(26, 18, 26, 14) : new(0);
        Workspace.ColumnDefinitions[2].Width = new(chat ? 290 : 360);
        SandboxPanel.Visibility = name == "work" ? Visibility.Visible : Visibility.Collapsed;
        DocumentsPanel.Visibility = name == "docs" ? Visibility.Visible : Visibility.Collapsed;
        WorkSummary.Visibility = name == "board" ? Visibility.Visible : Visibility.Collapsed;
        WorkTab.IsChecked = name == "work";
        DocumentsButton.IsChecked = name == "docs";
        BoardTab.IsChecked = name == "board";
        ShowLiveLink();
        if (name == "work") Log.ScrollToEnd();
        // The width changed, so the last message may have moved out of view.
        if (thread == null && FindChat.Text.Length == 0) Dispatcher.InvokeAsync(ChatScroll.ScrollToEnd, DispatcherPriority.Loaded);
    }

    void ShowChat(object sender, RoutedEventArgs e) => ShowStage("chat");
    void OpenWork(object sender, RoutedEventArgs e) => ShowStage("work");
    void OpenDocuments(object sender, RoutedEventArgs e) => ShowStage("docs");
    void OpenSummary(object sender, RoutedEventArgs e) => ShowStage("board");

    void OpenDocument(object sender, RoutedEventArgs e)
    {
        Documents.SelectedItem = ((Button)sender).Content;
        ShowStage("docs");
    }

    void BeginWork(object sender, RoutedEventArgs e)
    {
        ShowStage("work");
        if (Runner.SelectedIndex == 0 && Runner.IsEnabled && Runner.Items.Cast<string>().FirstOrDefault(r => r.StartsWith("Centaur · ", StringComparison.Ordinal)) is { } agent)
            Runner.SelectedItem = agent;
        Command.Focus();
    }

    void OpenMe(object sender, RoutedEventArgs e)
    {
        ThemeHost.Children.Clear();
        ThemeHost.Children.Add(Themes.Picker(this, Settings, text => Notice.Text = text));
        MeMenu.IsOpen = true;
    }

    Store? Settings => MessengerSession?.Settings ?? AccountStore ?? Practice?.ThemeStore ?? preferences;
    void OpenAdd(object sender, RoutedEventArgs e) => AddMenu.IsOpen = true;
    void OpenRooms(object sender, RoutedEventArgs e) => RoomsMenu.IsOpen = true;
    void OpenPeople(object sender, RoutedEventArgs e) => PeopleMenu.IsOpen = true;
    void CloseMenus() => MeMenu.IsOpen = AddMenu.IsOpen = RoomsMenu.IsOpen = PeopleMenu.IsOpen = RoomPopup.IsOpen = false;

    void CloseRooms(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement((ItemsControl)sender, e.OriginalSource as DependencyObject) is ListBoxItem)
            Dispatcher.InvokeAsync(() => RoomsMenu.IsOpen = false);
    }

    // Leaves room for "모든 방" and "+" after the last tab.
    void FitRooms(object sender, SizeChangedEventArgs e) => RoomTabs.MaxWidth = Math.Max(60, e.NewSize.Width - 142);

    internal void HiddenRooms(string[] names)
    {
        hiddenRooms = names;
        CountHidden();
    }

    string[] hiddenRooms = [];
    void CountHidden()
    {
        var waiting = RoomList.Tag is Dictionary<string, int> counts ? hiddenRooms.Count(n => counts.ContainsKey(n) && !Muted(n)) : 0;
        MoreRooms.Content = waiting == 0 ? "모든 방" : $"모든 방 +{waiting}";
        MoreRooms.FontWeight = waiting == 0 ? FontWeights.Normal : FontWeights.Bold;
    }

    void ToggleFind(object sender, RoutedEventArgs e)
    {
        RoomPopup.IsOpen = false;
        var open = FindBar.Visibility != Visibility.Visible;
        FindBar.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (open) FindChat.Focus(); else FindChat.Clear();
    }

    // Steps are read from the work log, so every client and the phone page show the same ones.
    internal static WorkStep[] Steps(RunInfo? run, WorkCard? card)
    {
        if (run?.Agent?.StartsWith("Centaur · ", StringComparison.Ordinal) != true) return [];
        var log = run.Output;
        var edits = Regex.Matches(log, "파일 변경 · ").Count;
        var check = Regex.Matches(log, @"독립 검증 \d/\d");
        var worked = Math.Max(log.LastIndexOf("에이전트 작업 중", StringComparison.Ordinal), log.LastIndexOf("파일 변경 · ", StringComparison.Ordinal));
        var checking = check.Count > 0 && check[^1].Index > worked;
        var running = run.Status is "실행 중" or "응답 대기";
        var review = card is { Files: > 0 };
        var broken = !running && !review && Regex.IsMatch(run.Status, "실패|중지|중단|오류|한도|끊김");
        var at = running || broken ? checking ? 2 : worked >= 0 || run.Pending != null ? 1 : 0 : review ? 3 : 4;
        string State(int i) => i < at ? "done" : i > at ? "next" : broken || run.Pending != null || i == 3 ? "wait" : "now";
        return
        [
            new("준비", at == 0 && running ? "작업 공간 여는 중" : "작업 공간", State(0)),
            new("작업", run.Pending != null ? "답을 기다림" : at == 1 && broken ? run.Status : edits > 0 ? $"변경 {edits}회" : at == 1 ? "진행 중" : "", State(1)),
            new("검증", at == 2 && broken ? run.Status : check.Count > 0 ? $"{check.Count}회 확인" : at > 2 ? "자동 검증 없음" : "", State(2)),
            new("팀 검토", review ? $"작업 #{card!.Id}" : card?.Stage == "완료" ? "반영됨" : at == 4 ? "바뀐 파일 없음" : "", State(3), true)
        ];
    }

    string? stagedRun;
    void ShowWork(RunInfo? run)
    {
        var card = run?.CardId > 0 ? cards.GetValueOrDefault(run.CardId) : null;
        JobTitle.Text = run?.Command.ReplaceLineEndings(" ") ?? "AI에게 맡길 일을 아래에 적어 주세요";
        JobTitle.ToolTip = run?.Command;
        var steps = Steps(run, card);
        StepList.ItemsSource = steps;
        StepList.Visibility = steps.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        AskPanel.Visibility = run?.Pending == null ? Visibility.Collapsed : Visibility.Visible;
        if (run?.Pending is { } ask && AskPanel.Tag as string != ask.Id)
        {
            AskPanel.Tag = ask.Id;
            AskTitle.Text = ask.Title;
            AskDetail.Text = ask.Detail;
            AskInput.Clear();
            AskInput.Visibility = ask.Question ? Visibility.Visible : Visibility.Hidden;
            AnswerRequest.Content = ask.Question ? "응답" : "한 번 허용";
        }
        if (run == null) AskPanel.Tag = null;
        LastRun.Text = run == null ? "시작하면 진행 상황이 가운데에 나타납니다." : $"최근 작업: {TeamAssistant.Clip(run.Command.ReplaceLineEndings(" "), 80)}\n{run.Status}";
        // A new run opens the work view for everyone in the room.
        if (run?.Status == "실행 중" && stagedRun != run.Id && StageName == "chat") ShowStage("work");
        stagedRun = run?.Id;
        LoadChanges(card);
    }

    (int Id, int Version) loadedCard;
    async void LoadChanges(WorkCard? card)
    {
        if (card is not { Files: > 0 })
        {
            loadedCard = default;
            Changes.ItemsSource = null;
            ChangesTab.Visibility = Visibility.Collapsed;
            LogTab.IsChecked = true;
            ShowResult(this, new());
            return;
        }
        ChangesTab.Content = $"바뀐 파일 {card.Files}개";
        if (loadedCard == (card.Id, card.Version) || !Online) return;
        loadedCard = (card.Id, card.Version);
        var origin = spaceId;
        try
        {
            var edits = await ConnectionHub.InvokeAsync<Page[]>("Changes", card.Id, card.Version);
            if (origin != spaceId || loadedCard != (card.Id, card.Version)) return;
            Changes.ItemsSource = Difference(edits.Select(e => (e.Name, drafts.GetValueOrDefault(e.Name)?.Base.Text ?? "", e.Text)));
            ChangesTab.Visibility = Visibility.Visible;
            ChangesTab.IsChecked = true;
            ShowResult(this, new());
        }
        catch (Exception ex)
        {
            if (loadedCard == (card.Id, card.Version)) loadedCard = default;
            System.Diagnostics.Debug.WriteLine(ex.Message);
        }
    }

    // Changed lines with three lines around them.
    internal static ChangeLine[] Difference(IEnumerable<(string Name, string Before, string After)> files)
    {
        List<ChangeLine> result = [];
        foreach (var (name, before, after) in files)
        {
            result.Add(new(name, "#"));
            var lines = InlineDiffBuilder.Diff(before, after).Lines;
            var near = new bool[lines.Count];
            for (var i = 0; i < lines.Count; i++)
                if (lines[i].Type is ChangeType.Inserted or ChangeType.Deleted)
                    for (var j = Math.Max(0, i - 3); j <= Math.Min(lines.Count - 1, i + 3); j++) near[j] = true;
            for (var i = 0; i < lines.Count; i++)
            {
                if (!near[i]) { if (i > 0 && near[i - 1]) result.Add(new("  …", "")); continue; }
                var mark = lines[i].Type switch { ChangeType.Inserted => "+", ChangeType.Deleted => "-", _ => "" };
                result.Add(new((mark == "" ? " " : mark) + " " + lines[i].Text, mark));
                if (result.Count >= 2000) { result.Add(new("  이후 내용은 ‘검토하고 반영’에서 확인하세요.", "")); return [.. result]; }
            }
        }
        return [.. result];
    }

    void ShowResult(object sender, RoutedEventArgs e)
    {
        var changes = ChangesTab.IsChecked == true && ChangesTab.Visibility == Visibility.Visible;
        Changes.Visibility = OpenChange.Visibility = changes ? Visibility.Visible : Visibility.Collapsed;
        Log.Visibility = changes ? Visibility.Collapsed : Visibility.Visible;
    }

    void ReviewChange(object sender, RoutedEventArgs e)
    {
        if (cards.GetValueOrDefault(loadedCard.Id) is not { } card) return;
        OpenBoard(sender, e);
        board!.ShowCard(card);
    }

    async void RefuseAgent(object sender, RoutedEventArgs e)
    {
        if (job?.Pending is { } pending) await Request("Answer", pending.Id, null);
    }

    void AskKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        AnswerAgent(sender, e);
    }
}
