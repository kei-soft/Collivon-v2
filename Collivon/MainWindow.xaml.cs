using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using Path = System.IO.Path;

namespace Collivon;

public partial class MainWindow : Window
{
    private readonly Store store;
    private readonly ObservableCollection<Project> projects;
    private readonly Dictionary<Project, ObservableCollection<Session>> histories = [];
    private Session Current => (Session)DataContext;
    private bool closing;
    private bool panelOpen = true;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };

    internal MainWindow(Store store, string? folder)
    {
        this.store = store;
        InitializeComponent();
        App.ApplyTheme(store.Dark);
        timer.Tick += (_, _) => UpdateClock();
        SetTray(store.Notifications);
        Closed += (_, _) => { timer.Stop(); tray?.Dispose(); };
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        Providers.ItemsSource = new[] { "Codex", "Claude Code" };
        Suggestions.ItemsSource = new[]
        {
            new { Icon = "\uE8B7", Color = "#5E51DB", Title = "프로젝트 분석", Subtitle = "구조와 흐름 파악하기",
                  Prompt = "이 프로젝트의 구조와 핵심 기능, 실행 흐름을 한국어로 정리해 줘." },
            new { Icon = "\uE943", Color = "#16866F", Title = "코드 리뷰", Subtitle = "변경 사항 검토하기",
                  Prompt = "현재 Git 변경 사항을 검토하고 버그 가능성과 빠진 테스트를 중요도순으로 알려 줘." },
            new { Icon = "\uE9D9", Color = "#BD742B", Title = "테스트 설계", Subtitle = "테스트 시나리오 찾기",
                  Prompt = "핵심 기능의 테스트 범위를 분석하고 우선순위가 높은 테스트 시나리오를 제안해 줘." }
        };
        CliStatus(CodexDot, CodexState, Agent.Find("codex"));
        CliStatus(ClaudeDot, ClaudeState, Agent.Find("claude"));
        projects = new(store.Projects());
        Projects.ItemsSource = projects;
        if (Directory.Exists(folder)) ActivateFolder(folder);
        else if (projects.Count > 0) Projects.SelectedIndex = 0;
        else
        {
            Projects.Visibility = Panel.Visibility = PanelButton.Visibility = Visibility.Collapsed;
            Display(new Session(new Project("")));
        }
    }

    private static void CliStatus(Ellipse dot, TextBlock state, string? path)
    {
        state.Text = path == null ? "찾을 수 없음" : "설치됨";
        state.ToolTip = path ?? "CLI 설치와 PATH를 확인하세요.";
        dot.Fill = path == null ? Brushes.SlateGray : new SolidColorBrush(Color.FromRgb(22, 163, 120));
    }

    private void OpenFolder(object sender, RoutedEventArgs e) => PickFolder();

    private bool PickFolder()
    {
        var picker = new OpenFolderDialog { Title = "신뢰할 수 있는 프로젝트 폴더 선택" };
        if (picker.ShowDialog(this) != true) return false;
        ActivateFolder(picker.FolderName);
        return true;
    }

    internal void ActivateFolder(string folder)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var project = projects.FirstOrDefault(p => p.Folder.Equals(folder, StringComparison.OrdinalIgnoreCase));
        if (project == null)
        {
            project = new(folder);
            projects.Insert(0, project);
        }
        Projects.SelectedItem = project;
    }

    private void SelectProject(object sender, SelectionChangedEventArgs e)
    {
        if (Projects.SelectedItem is not Project p) return;
        store.Touch(p);
        var previous = DataContext as Session;
        Projects.Visibility = PanelButton.Visibility = Visibility.Visible;
        AddProject.Visibility = Visibility.Collapsed;
        Search.Clear();
        var items = HistoryFor(p);
        if (items.Count == 0) items.Add(new(p));
        History.ItemsSource = items;
        History.SelectedIndex = 0;
        if (previous?.Project.Folder.Length == 0) CopyDraft(previous, items[0]);
        Panel.Visibility = panelOpen ? Visibility.Visible : Visibility.Collapsed;
        RefreshPanel();
    }

    private static void CopyDraft(Session from, Session to)
    {
        to.Draft = from.Draft;
        foreach (var file in from.Attachments) to.Attachments.Add(file);
        to.Agent = from.Agent;
        to.Model = from.Model;
        to.Effort = from.Effort;
        to.Edit = from.Edit;
    }

    private void NewSession(object sender, RoutedEventArgs e)
    {
        if (Projects.SelectedItem is not Project p)
        {
            if (!PickFolder()) return;
            p = Current.Project;
        }
        Search.Clear();
        var items = histories[p];
        var session = items.FirstOrDefault(s => s.Id == 0 && s.Draft.Length == 0 && s.Attachments.Count == 0);
        if (session == null)
        {
            session = new(p) { Agent = Current.Agent, Model = Current.Model, Effort = Current.Effort };
            items.Insert(items.Count(x => x.Pinned), session);
        }
        History.SelectedItem = session;
        Prompt.Focus();
    }

    private void Filter(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (History?.ItemsSource == null) return;
        History.Items.Filter = item => ((Session)item).Title.Contains(Search.Text.Trim(), StringComparison.OrdinalIgnoreCase);
        EmptyHistory.Text = "검색 결과가 없습니다.";
        EmptyHistory.Visibility = History.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SelectSession(object sender, SelectionChangedEventArgs e)
    {
        if (History.SelectedItem is Session s)
        {
            store.Load(s);
            EmptyHistory.Visibility = Visibility.Collapsed;
            Display(s);
        }
    }

    private void Display(Session s)
    {
        DataContext = s;
        UpdateState();
        Conversation.ScrollToEnd();
    }

    private void UpdateState()
    {
        var s = Current;
        UpdateClock();
        Welcome.Visibility = s.Entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Conversation.Visibility = s.Entries.Count != 0 ? Visibility.Visible : Visibility.Collapsed;
        Subtitle.Text = s.Project.Folder.Length == 0 ? "프로젝트 폴더를 열고 로컬 에이전트와 작업을 시작하세요."
            : $"{s.Project.Name} 프로젝트에서 새 작업을 시작하세요.";
        SendIcon.Text = s.Running ? "\uE71A" : "\uE74A";
        Send.Background = s.Running ? Brushes.IndianRed : new SolidColorBrush(Color.FromRgb(87, 77, 218));
        Send.ToolTip = s.Running ? "실행 중지" : "보내기 (Enter)";
        AutomationProperties.SetName(Send, Send.ToolTip.ToString());
        PromptHint.Text = s.Running ? (s.Agent == "Codex" ? "진행 중인 작업에 추가 지시 보내기…" : "완료 후 이어서 실행할 요청을 작성하세요…") : "에이전트에게 작업을 요청하세요…";
        RunState.SetResourceReference(TextBlock.ForegroundProperty, s.Running ? "Positive" : "Muted");
    }

    private void UseSuggestion(object sender, RoutedEventArgs e)
    {
        var card = (Button)sender;
        Current.Draft = (string)card.ToolTip;
        Prompt.CaretIndex = Prompt.Text.Length;
        Prompt.Focus();
    }

    private void Attach(object sender, RoutedEventArgs e)
    {
        if (Current.Running) return;
        var dialog = new OpenFileDialog { Multiselect = true, Title = "선택한 텍스트와 이미지가 AI 서비스에 전송됩니다" };
        if (dialog.ShowDialog(this) == true) AttachFiles(dialog.FileNames);
    }

    private void AttachFiles(string[] paths)
    {
        var files = Current.Attachments;
        if (files.Count + paths.Length > 4) { Alert("한 번에 파일을 4개까지 첨부할 수 있습니다."); return; }
        try
        {
            var added = paths.Select(Attachment.Read).ToArray();
            foreach (var file in added) files.Add(file);
            Prompt.Focus();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Alert(ex.Message); }
    }

    private void Detach(object sender, RoutedEventArgs e) => Current.Attachments.Remove((Attachment)((Button)sender).DataContext);

    private void DragAttachment(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Effects = Current.Running ? DragDropEffects.None : DragDropEffects.Copy;
        e.Handled = true;
    }

    private void DropAttachment(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
        e.Handled = true;
        if (!Current.Running) AttachFiles(files);
    }

    private void PromptChanged(object sender, TextChangedEventArgs e) =>
        PromptHint.Visibility = Prompt.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void PromptKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None) return;
        e.Handled = true;
        if (Current.Running) FollowUp(sender, e);
        else _ = Submit();
    }

    private void SendClick(object sender, RoutedEventArgs e)
    {
        if (Current.Running) Current.Stop?.Cancel();
        else _ = Submit();
    }

    private void UpdateClock()
    {
        foreach (var session in Active) session.Duration = session.Clock.Elapsed.ToString(@"hh\:mm\:ss");
        Elapsed.Text = Current.Running ? Current.Duration : "";
    }

    private void LiveChanged(object sender, SizeChangedEventArgs e)
    {
        if (Conversation.ScrollableHeight - Conversation.VerticalOffset < 80) Conversation.ScrollToEnd();
    }

    private void ToggleTheme(object sender, RoutedEventArgs e)
    {
        try { App.SwitchTheme(store); }
        catch (Microsoft.Data.Sqlite.SqliteException ex) { Alert(ex.Message); }
    }

    private void RenderAnswer(object sender, RoutedEventArgs e)
    {
        if (sender is RichTextBox { DataContext: Entry entry } box)
            box.Document = MessageDocument.Render(entry.Body);
    }

    private void CopyEntry(object sender, RoutedEventArgs e) => CopyText(((Entry)((Button)sender).DataContext).Body);

    internal static void CopyText(string text)
    {
        try { Clipboard.SetText(text); }
        catch (System.Runtime.InteropServices.COMException ex) { MessageBox.Show(ex.Message, "복사 실패"); }
    }

    private void Settings(object sender, RoutedEventArgs e)
    {
        var s = Current;
        var dialog = new SessionDialog(s) { Owner = this };
        if (dialog.ShowDialog() != true || s.Configurable) return;
        var items = histories[s.Project];
        Search.Clear();
        try
        {
            if (dialog.Deleted)
            {
                store.Delete(s);
                items.Remove(s);
                RefreshDashboard();
                if (items.Count == 0) items.Add(new(s.Project));
                History.SelectedIndex = 0;
            }
            else
            {
                store.Update(s, dialog.SessionName.Text.Trim(), dialog.Pinned.IsChecked == true);
                MoveToTop(s);
            }
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex) { Alert(ex.Message); }
    }

    private void MoveToTop(Session s)
    {
        var items = histories[s.Project];
        var index = s.Pinned ? 0 : items.Count(x => x.Pinned);
        items.Move(items.IndexOf(s), index);
    }

    private void Confirm(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is not Interaction request || request != Current.Pending) return;
        if (request.Question && string.IsNullOrWhiteSpace(request.Answer)) { Alert("답변을 입력하세요."); return; }
        request.Response.TrySetResult(request.Answer.Trim());
    }

    private void Decline(object sender, RoutedEventArgs e) => Current.Pending?.Response.TrySetResult(null);

    private void UndoQueue(object sender, RoutedEventArgs e) => RestoreQueue(Current);
    private static void RestoreQueue(Session s)
    {
        if (s.Queued == "") return;
        s.Draft = (s.Queued + "\n" + s.Draft).TrimEnd();
        s.Queued = "";
    }

    internal async void FollowUp(object sender, RoutedEventArgs e)
    {
        var s = Current;
        var text = s.Draft.Trim();
        if (!s.Running || text.Length == 0) return;
        if (s.Pending != null) { Alert("먼저 에이전트 요청에 응답하세요."); return; }
        if (s.Agent == "Claude Code")
        {
            if (s.Queued.Length > 0) { Alert("이미 다음 요청이 예약되어 있습니다."); return; }
            s.Queued = text;
            s.Draft = "";
            return;
        }
        if (s.Steer == null) { Alert("Codex 작업이 시작된 후 추가 지시를 보내세요."); return; }
        s.Draft = "";
        try { await s.Steer(text); }
        catch (Exception ex)
        {
            s.Draft = (text + "\n" + s.Draft).TrimEnd();
            if (!closing) Alert(ex.Message);
        }
    }

    private void Append(Session s, string kind, string sender, string text)
    {
        var scroll = Conversation.ScrollableHeight - Conversation.VerticalOffset < 40;
        store.Append(s, kind, sender, text);
        if (Current == s && scroll) Conversation.ScrollToEnd();
    }

    internal async Task Submit()
    {
        if (staging) { Alert("스테이징이 끝난 뒤 다시 시도하세요."); return; }
        var s = Current;
        var prompt = s.Draft.Trim();
        if (s.Running || prompt.Length == 0) { Prompt.Focus(); return; }
        if (s.Project.Folder.Length == 0)
        {
            if (!PickFolder()) return;
            s = Current;
        }
        await RunTurn(s, prompt);
    }

    private async Task RunTurn(Session s, string prompt)
    {
        if (!Directory.Exists(s.Project.Folder))
        {
            RestoreQueue(s);
            Alert("폴더를 찾을 수 없습니다. 다른 프로젝트 폴더를 열어 주세요.");
            return;
        }
        var items = histories[s.Project];
        if (s.Edit && items.Any(other => other.Edit && other.Running))
        {
            RestoreQueue(s);
            Alert("이 프로젝트에서 다른 세션이 파일을 수정 중입니다. 완료 후 다시 시도하세요.");
            return;
        }
        using var stop = new CancellationTokenSource();
        s.Stop = stop;
        try
        {
            var info = Agent.StartInfo(s);
            if (s.Id == 0)
            {
                var title = prompt.Split('\n')[0].Trim();
                s.Title = title.Length <= 58 ? title : title[..58] + "…";
            }
            var files = s.Attachments.ToArray();
            var labels = files.Length == 0 ? "" : "\n\n첨부 · " + string.Join(", ", files.Select(f => f.Name));
            Append(s, "user", "나", prompt + labels);
            s.Attachments.Clear();
            if (s.Queued.Length > 0) s.Queued = "";
            else s.Draft = "";
            s.Clock.Restart();
            timer.Start();
            s.Usage = "";
            s.Status = "실행 중";
            s.Running = true;
            s.PropertyChanged += SessionChanged;
            RefreshDashboard();
            UpdateGitActions();
            MoveToTop(s);
            if (Current == s)
            {
                Search.Clear();
                History.SelectedItem = s;
                UpdateState();
                Conversation.ScrollToEnd();
            }
            await Agent.Run(info, s, prompt, (kind, name, body) => Append(s, kind, name, body), stop.Token, files);
            s.Status = "완료";
            Append(s, "done", "작업 완료", (s.Clock.Elapsed.ToString(@"hh\:mm\:ss") + "   " + s.Usage).TrimEnd());
        }
        catch (Exception ex)
        {
            s.Status = stop.IsCancellationRequested ? "중단됨" : "오류";
            if (!s.Running) Alert(ex.Message);
            else
            {
                try
                {
                    if (s.Live.Length > 0) Append(s, "answer", s.Agent + " · 미완료", s.Live);
                    if (stop.IsCancellationRequested) Append(s, "stop", "실행 중지", "요청에 따라 중지했습니다.");
                    else Append(s, "error", "실행 오류", ex.Message);
                }
                catch (Microsoft.Data.Sqlite.SqliteException saveError) { Alert(saveError.Message); }
            }
        }
        finally
        {
            s.Clock.Stop();
            s.Live = "";
            s.Stop = null;
            s.PropertyChanged -= SessionChanged;
            if (s.Running && (s.Status == "오류" || (s.Status == "완료" && s.Queued.Length == 0))) Notify(s);
            s.Running = false;
            RefreshDashboard();
            if (!Active.Any()) timer.Stop();
            if (Current == s) UpdateState();
            if (closing && !Active.Any()) Close();
            else if (Current.Project == s.Project && Panel.IsVisible) RefreshPanel();
        }
        if (s.Queued.Length > 0)
        {
            if (!closing && s.Status == "완료" && s.Thread != null) await RunTurn(s, s.Queued);
            else RestoreQueue(s);
        }
    }

    private IEnumerable<Session> Active => histories.Values.SelectMany(x => x).Where(s => s.Running);

    private TeamWindow? team;

    private void ShowTeam(object sender, RoutedEventArgs e)
    {
        if (team != null) { BringForward(team); return; }
        team = new TeamWindow(store) { Owner = this };
        team.Closed += (_, _) => team = null;
        team.Show();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!closing && team?.CanLeave() == false) { e.Cancel = true; return; }
        if (!closing && terminals.Values.Any(t => t.Running) && MessageBox.Show(this,
            "열려 있는 터미널도 종료됩니다. 계속할까요?", "Collivon", MessageBoxButton.YesNo,
            MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) { e.Cancel = true; return; }
        if (!Active.Any()) { closing = true; store.Dispose(); return; }
        e.Cancel = true;
        if (closing || MessageBox.Show(this, "실행 중인 모든 에이전트를 중지하고 종료할까요?", "Collivon",
            MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        closing = true;
        IsEnabled = false;
        foreach (var session in Active.ToArray()) session.Stop?.Cancel();
    }

    private void WindowKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.T && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift)) ShowTeam(sender, e);
        else if (e.Key == Key.F5) RefreshPanel();
        else if (Keyboard.Modifiers != ModifierKeys.Control) return;
        else if (e.Key == Key.D) ShowDashboard(sender, e);
        else if (e.Key == Key.Oem3) ShowTerminal(sender, e);
        else if (e.Key == Key.N) NewSession(sender, e);
        else if (e.Key == Key.O) PickFolder();
        else if (e.Key == Key.U) Attach(sender, e);
        else if (e.Key == Key.B) TogglePanel(sender, e);
        else if (e.Key == Key.F) Search.Focus();
        else return;
        e.Handled = true;
    }

    private void Alert(string message) => MessageBox.Show(this, message, "Collivon", MessageBoxButton.OK, MessageBoxImage.Information);

    private void ShowHelp(object sender, RoutedEventArgs e) => Alert("""
        Ctrl+O   프로젝트 열기       Ctrl+N   새 세션
        Ctrl+F   세션 제목 검색       Ctrl+B   파일 패널
        Ctrl+D   에이전트 대시보드   Ctrl+`   PowerShell 터미널
        Ctrl+U   텍스트 또는 이미지 첨부
        Ctrl+Shift+T   팀 채팅, 실시간 편집 및 원격 샌드박스
        F5         파일 및 Git 변경 새로 고침

        상단 설정에서 모델과 추론 강도를 선택하거나 저장된 세션을 관리합니다.
        작업 중 Enter는 Codex에 추가 지시를 보내거나 Claude Code의 다음 요청을 예약합니다.
        승인 요청의 명령과 경로를 확인한 뒤 한 번만 허용하거나 거절하세요.
        Git 변경 탭에서 새 브랜치와 별도 작업 공간을 만들 수 있습니다.

        선택한 CLI에 먼저 로그인하세요. 설치 표시는 실행 파일이 있다는 의미입니다.
        요청과 프로젝트 내용이 선택한 AI 서비스로 전송될 수 있습니다.
        신뢰하는 폴더에서만 실행하세요. 파일 수정 권한은 새 세션에서 선택합니다.
        중지해도 이미 적용된 파일 변경은 남습니다.

        대화와 명령 출력은 사용자별 앱 데이터 폴더의 history.db에 저장됩니다.
        """);
}
