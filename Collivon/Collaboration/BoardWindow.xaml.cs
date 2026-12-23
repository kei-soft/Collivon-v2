using System.IO;
using System.Windows;
using System.Windows.Controls;
using Collivon.Collaboration;
using Microsoft.AspNetCore.SignalR.Client;
using Page = Collivon.Collaboration.Page;

namespace Collivon;

public partial class TeamWindow
{
    internal readonly Dictionary<int, WorkCard> cards = [];
    internal BoardWindow? board;
    internal bool CanEdit => Online && role != "viewer";
    internal bool CanTest => CanEdit && driver == self && image != null && job?.Status != "실행 중";
    internal string TestStatus => job is { CardId: > 0 } ? JobStatus.Text : "";
    internal void OpenBoard(object sender, RoutedEventArgs e)
    {
        if (board != null) { board.WindowState = WindowState.Normal; board.Activate(); return; }
        board = new BoardWindow(this) { Owner = this, Title = $"작업 보드  ·  {RoomLabel.Text}" };
        board.Closed += (_,_) => board = null;
        board.Show();
    }

    void ReceiveCard(WorkCard c)
    {
        if (cards.TryGetValue(c.Id, out var old) && old.Version >= c.Version) return;
        cards[c.Id] = c;
        if (job?.CardId == c.Id) ShowWork(job);
        UpdateBoard();
    }

    void UpdateBoard()
    {
        BoardButton.Content = "작업 보드 열기";
        BoardTab.Content = cards.Count == 0 ? "작업 보드" : $"작업 보드 {cards.Values.Count(c => c.Stage == "완료")}/{cards.Count}";
        BoardLink.Content = cards.Count == 0 ? "작업 추가하기" : $"전체 {cards.Count}건 · 완료 {cards.Values.Count(c => c.Stage == "완료")}건";
        WorkItems.ItemsSource = cards.Values.OrderBy(c => c.Stage == "완료").ThenByDescending(c => c.Id).ToArray();
        WorkHint.Text = cards.Count == 0 ? "아직 작업이 없습니다. 작업 보드를 열어 추가하세요." : "카드 내용과 담당자, 변경안 검토는 작업 보드에서 할 수 있습니다.";
        if (AccountStore != null || Practice?.Demo.Key is "planning" or "office")
        {
            WorkHint.Text = AccountStore != null ? "대화, 문서와 작업 보드는 현재 방에서 공유됩니다." :
                cards.Values.Any(c => c.Files > 0) ? "민서 창에서 작업 보드를 열고 검토 카드 → 비교 후 반영을 선택하세요." :
                cards.Values.Any(c => c.Stage == "완료") ? "왼쪽 위 파일 목록에서 협업보고서를 열고 공동 편집하세요. 업무 문서에서 Word와 Excel로 내보낼 수 있습니다." :
                "서연이 병렬 분석 요청을 전송하면 Codex가 실행 계획을, Claude가 위험과 검증 기준을 나누어 분석합니다.";
        }
        board?.Refresh();
    }

    internal void Assign(WorkCard c)
    {
        if (Message.Text.Trim().Length > 0 && !Confirm("현재 채팅 초안을 이 작업으로 교체할까요?")) return;
        linked = c;
        Message.Text = TeamAssistant.Clip($"@{(c.Owner == "Claude" ? "Claude" : "Codex")} /수정 {c.Title}\n{c.Detail}".Trim(), 2000);
        board?.Close();
        ConversationTabs.SelectedIndex = 0;
        Activate();
        Message.Focus();
    }

    internal DiffWindow PreviewChange(WorkCard card, Page file, Window owner)
    {
        var before = drafts.GetValueOrDefault(file.Name)?.Text ?? "";
        var dialog = new DiffWindow(file.Name, [new Files.Comparison(before, file.Text, false)]) { Owner = owner };
        dialog.Versions.Visibility = Visibility.Collapsed;
        dialog.Viewer.OldTextHeader = "팀 파일";
        dialog.Viewer.NewTextHeader = $"변경안 #{card.Id}";
        return dialog;
    }

    internal async Task CompareCard(WorkCard c, Window owner)
    {
        var origin = activeChannel;
        var client = ConnectionHub;
        var edits = await client.InvokeAsync<Page[]>("Changes", c.Id, c.Version);
        void Check()
        {
            if (!InSpace(origin) || hub != client || cards[c.Id].Version != c.Version ||
                edits.Any(f => drafts.TryGetValue(f.Name, out var d) ? d.Dirty || d.Base.Revision != f.Revision : f.Revision != 0))
                throw new IOException("팀 파일 또는 작업이 변경되었습니다. 기존 변경안을 반려하고 다시 작성하세요.");
        }
        if (!InSpace(origin) || hub != client) return;
        foreach (var f in edits) PreviewChange(c, f, owner).ShowDialog();
        Check();
        if (!CanEdit || MessageBox.Show(owner, $"{edits.Length}개 파일을 팀에 반영하고 작업을 완료할까요?", "변경안 반영",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        Check();
        foreach (var file in await client.InvokeAsync<Page[]>("DecideCard", c.Id, c.Version, true)) if (InSpace(origin)) Receive(file);
    }
}

public partial class BoardWindow : Window
{
    static readonly string[] stages = ["대기", "진행", "검토", "완료"];
    readonly TeamWindow team;
    WorkCard selected = new(0,0,"","","대기");

    internal BoardWindow(TeamWindow team)
    {
        this.team = team;
        InitializeComponent();
        Stage.ItemsSource = stages;
        Command.Text = team.Runner.SelectedIndex == 0 ? team.Command.Text : "";
        if (team.AccountStore != null || team.Practice?.Demo.Key is "planning" or "office")
            Try.Visibility = Command.Visibility = Visibility.Collapsed;
        ShowCard(selected);
    }

    internal void Refresh()
    {
        var cards = team.cards.Values.OrderBy(c => c.Due ?? DateOnly.MaxValue).ThenByDescending(c => c.Id).ToArray();
        Lanes.ItemsSource = stages.Select(s => new { Name = s, Count = cards.Count(c => c.Stage == s), Cards = cards.Where(c => c.Stage == s) }).ToList();
        var finished = cards.Count(c => c.Stage == "완료");
        Progress.Value = cards.Length == 0 ? 0 : 100.0 * finished / cards.Length;
        var overdue = cards.Count(c => c.Stage != "완료" && c.Due < DateOnly.FromDateTime(DateTime.Today));
        Summary.Text = $"완료 {finished} / {cards.Length}   ·   {Progress.Value:0}%   ·   기한 지남 {overdue}";
        var stale = selected.Id > 0 && team.cards.GetValueOrDefault(selected.Id)?.Version != selected.Version;
        var edit = team.CanEdit && !stale;
        var pending = selected.Files > 0;
        Subject.IsReadOnly = Detail.IsReadOnly = Person.IsReadOnly = !edit;
        Due.IsEnabled = Person.IsEnabled = SaveButton.IsEnabled = edit;
        Stage.IsEnabled = edit && !pending;
        NewButton.IsEnabled = team.CanEdit;
        Delegate.IsEnabled = edit && !pending && selected.Id > 0 && selected.Stage != "완료";
        Reject.IsEnabled = edit && pending;
        Try.IsEnabled = edit && pending && team.CanTest;
        Apply.IsEnabled = pending && !stale;
        Apply.Content = team.CanEdit ? "비교 후 반영" : "비교";
        Status.Text = stale ? "작업이 변경되었습니다. 카드를 다시 선택하세요." :
            team.AccountStore != null || team.Practice?.Demo.Key is "planning" or "office" ? "검토 카드에서 비교 후 반영을 누르고 문서를 확인하세요. 창을 닫으면 승인 여부를 묻습니다." :
            team.TestStatus != "" ? team.TestStatus + "   ·   실행 로그는 팀 창에서 확인하세요." :
            "카드를 선택해 단계와 담당자를 변경하세요. 변경안은 실행 제어권을 가진 팀원이 테스트할 수 있습니다.";
    }

    internal void ShowCard(WorkCard c)
    {
        selected = c;
        Number.Text = c.Id == 0 ? "새 작업" : $"#{c.Id}  v{c.Version}";
        Person.ItemsSource = team.People.Items.Cast<Member>().Where(m => m.Role != "viewer").Select(m => m.Name)
            .Concat(["Codex","Claude"]).Distinct().ToList();
        Person.Text = c.Owner;
        Subject.Text = c.Title;
        Stage.SelectedItem = c.Stage;
        Due.SelectedDate = c.Due?.ToDateTime(TimeOnly.MinValue);
        Detail.Text = c.Detail;
        Refresh();
    }

    void ClearDue(object sender, RoutedEventArgs e) { if (Due.IsEnabled) Due.SelectedDate = null; }
    void Pick(object sender, RoutedEventArgs e) => ShowCard((WorkCard)((Button)sender).DataContext);
    void New(object sender, RoutedEventArgs e) { ShowCard(new(0,0,"","","대기")); Subject.Focus(); }
    void Ask(object sender, RoutedEventArgs e) => team.Assign(selected);
    async void Save(object sender, RoutedEventArgs e)
    {
        var card = selected with { Due = Due.SelectedDate is { } date ? DateOnly.FromDateTime(date) : null, Title = Subject.Text.Trim(), Owner = Person.Text.Trim(), Detail = Detail.Text, Stage = (string)Stage.SelectedItem };
        if (card.Title == "") { Status.Text = "제목을 입력하세요."; return; }
        SaveButton.IsEnabled = false;
        try { ShowCard(await team.ConnectionHub.InvokeAsync<WorkCard>("SaveCard", card, (Page[]?)null)); }
        catch (Exception ex) { Refresh(); Status.Text = ex.GetBaseException().Message; }
    }

    async void Compare(object sender, RoutedEventArgs e)
    {
        try { await team.CompareCard(selected, this); }
        catch (Exception ex) { Status.Text = ex.GetBaseException().Message; }
    }

    async void RejectChanges(object sender, RoutedEventArgs e)
    {
        var card = selected;
        if (MessageBox.Show(this, "변경안을 폐기하고 진행 단계로 돌릴까요?", Title, MessageBoxButton.YesNo,
            MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try { await team.ConnectionHub.InvokeAsync("DecideCard", card.Id, card.Version, false); }
        catch (Exception ex) { Status.Text = ex.GetBaseException().Message; }
    }

    async void Test(object sender, RoutedEventArgs e)
    {
        var card = selected;
        if (MessageBox.Show(this, $"파일 사본에 변경안을 적용하고 Docker에서 실행할까요?\n{Command.Text}",
            Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try { await team.ConnectionHub.InvokeAsync("TryCard", card.Id, card.Version, Command.Text); }
        catch (Exception ex) { Status.Text = ex.GetBaseException().Message; }
    }
}
