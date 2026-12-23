using System.IO;
using System.Windows;
using System.Windows.Controls;
using Collivon.Collaboration;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Win32;
using Page = Collivon.Collaboration.Page;

namespace Collivon;

public partial class TeamWindow
{
    private readonly Dictionary<string, Draft> drafts = new(StringComparer.OrdinalIgnoreCase);
    private Draft? current;
    private bool updating;
    private readonly HashSet<Draft> failed = [];

    FileReview[] reviews=[];
    void ShowReviews(FileReview[] items)
    {
        reviews=items;
        RemovalReview.Visibility=items.Length>0?Visibility.Visible:Visibility.Collapsed;
        RemovalReview.Content=$"AI 삭제 요청 {items.Count(r=>!r.Trash)}건   ·   휴지통 {items.Count(r=>r.Trash)}건";
        foreach(var review in items.Where(r=>r.Trash))
        {
            if(!drafts.TryGetValue(review.Name,out var draft) || draft.Latest.Revision>review.Revision) continue;
            if(draft.Dirty)
            {
                failed.Add(draft);
                Notice.Text=$"{review.Name}이 휴지통에 있습니다. 수정본은 사본으로 저장하거나 원본을 복원하세요.";
                continue;
            }
            failed.Remove(draft);
            drafts.Remove(review.Name);
            Documents.Items.Remove(review.Name);
            if((current==draft || Documents.SelectedIndex<0) && Documents.Items.Count>0) Documents.SelectedIndex=0;
        }
        RefreshStatus();
    }

    async void ReviewRemoval(object sender,RoutedEventArgs e)
    {
        var origin=spaceId;
        var entries=reviews;
        var labels=entries.Select(r=>$"{(r.Trash?"휴지통":"삭제 요청")} · {r.Name} · v{r.Revision} · {r.Job[..8]}").ToArray();
        var choice=SelectItems("파일 삭제 검토 · 실행 제어권 필요",labels,false,"검토하기").FirstOrDefault();
        if(choice==null || origin==null || origin!=spaceId || !Online) return;
        var review=entries[Array.IndexOf(labels,choice)];
        if(!CanEdit || driver!=self) {Notice.Text="실행 제어권이 필요합니다.";return;}
        string action;
        if(review.Trash)
        {
            if(!Confirm($"{review.Name} v{review.Revision}을 새 버전으로 복원할까요?")) return;
            action="restore";
        }
        else
        {
            var decision=MessageBox.Show(this,$"{review.Name} v{review.Revision}을 방의 휴지통으로 옮길까요?\n예 · 승인     아니요 · 요청 거절     취소 · 나중에 검토",
                "AI 파일 삭제 요청",MessageBoxButton.YesNoCancel,MessageBoxImage.Warning,MessageBoxResult.Cancel);
            if(decision==MessageBoxResult.Cancel) return;
            action=decision==MessageBoxResult.Yes?"approve":"reject";
            if(action=="approve" && drafts.GetValueOrDefault(review.Name)?.Dirty==true)
            {Notice.Text="수정 내용을 먼저 저장하세요.";return;}
        }
        if(origin==spaceId) await Request("ReviewFile",origin,review,action);
    }

    internal void Receive(Page page)
    {
        if (!drafts.TryGetValue(page.Name, out var draft))
        {
            drafts[page.Name] = new Draft(page);
            Documents.Items.Add(page.Name);
        }
        else
        {
            if(reviews.Any(r=>r.Trash && r.Name==page.Name && page.Revision>r.Revision)) failed.Remove(draft);
            draft.Receive(page);
            if (draft == current) DisplayDraft();
        }
        RefreshStatus();
    }

    private void SwitchPage(object sender, SelectionChangedEventArgs e)
    {
        if (Documents.SelectedItem is not string name) return;
        current = drafts[name];
        Code.SyntaxHighlighting = Practice?.Demo.Key is "planning" or "office" ? null :
            ICSharpCode.AvalonEdit.Highlighting.HighlightingManager.Instance.GetDefinitionByExtension(Path.GetExtension(name));
        DisplayDraft(true);
    }

    private void DisplayDraft(bool switched = false)
    {
        if (current == null) return;
        updating = true;
        try
        {
            if (switched) Code.Text = current.Text;
            else if (Code.Text != current.Text)
            {
                var (start, end, value) = Draft.Change(Code.Text, current.Text);
                Code.Document.Replace(start, end - start, value);
                Code.Document.UndoStack.ClearAll();
            }
        }
        finally { updating = false; }
        DrawCursors();
        RefreshStatus();
    }

    private void Edited(object? sender, EventArgs e)
    {
        if (updating || current == null) return;
        current.Text = Code.Text;
        if (current.Conflict && current.Text == current.Latest.Text) current.Resolve(current.Text);
        failed.Remove(current);
        RefreshStatus();
    }

    private void RefreshStatus()
    {
        var conflicts = drafts.Values.FirstOrDefault(d => d.Conflict || failed.Contains(d));
        Sync.Text = conflicts != null ? "확인 필요 · " + conflicts.Base.Name :
            !Online ? "오프라인" : current?.Dirty == true ? "동기화 중…" : $"공유됨 · v{current?.Base.Revision}";
        Sync.ToolTip = Sync.Text;
        DocumentsButton.Content = conflicts != null ? "공동 문서 · 확인 필요" : "공동 문서";
        Conflict.Visibility = current?.Conflict == true ? Visibility.Visible : Visibility.Collapsed;
        AttachButton.IsEnabled=CanEdit && !attaching;
        Give.IsEnabled = Online && role != "viewer";
        Give.Content = driver == null ? "제어권 가져오기" : driver == self ? "제어권 인계" : "제어권 요청";
        var controls = Online && driver == self && role != "viewer";
        var running = job?.Status == "실행 중";
        Runner.IsEnabled = !running;
        Run.Content = job?.QueuedInstruction!=null ? (job.Agent == "Centaur · Codex" ? "전달 중" : "예약됨") :
            job?.CanSteer == true ? (job.Agent is "Codex" or "Centaur · Codex" ? "추가 지시" : "다음 지시") : "실행";
        if (Suggesting) Run.Content = "제안";
        Run.ToolTip = Suggesting ? "제어권자에게 AI 작업 지시를 제안합니다." : null;
        Run.IsEnabled = Suggesting && current != null || controls && (job?.CanSteer == true || !running && current != null &&
            (Runner.SelectedIndex > 0 || image != null) && !drafts.Values.Any(d => d.Dirty));
        AskActions.Visibility = controls ? Visibility.Visible : Visibility.Collapsed;
        AskWaiting.Visibility = controls ? Visibility.Collapsed : Visibility.Visible;
        TakeControl.Visibility = Online && role != "viewer" && driver != self ? Visibility.Visible : Visibility.Collapsed;
        RunOptions.Visibility = running || Suggesting ? Visibility.Collapsed : Visibility.Visible;
        Command.Tag = Suggesting ? "제어권자에게 제안할 지시" : job?.CanSteer == true ? "진행 중인 작업에 추가로 지시하기" : Runner.SelectedIndex > 0 ? "AI에게 맡길 일" : "실행할 Linux 명령";
        Stop.IsEnabled = controls && running;
        Stop.Visibility = controls && running ? Visibility.Visible : Visibility.Collapsed;
        if (Suggesting && Command.Text == "ls -la") Command.Clear();
        Apply.Visibility = role == "viewer" || job?.Proposal == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Flush()
    {
        if (deleted || !Online || role == "viewer") return;
        foreach (var draft in drafts.Values.ToArray())
            if (draft.Dirty && !reviews.Any(r=>r.Trash && r.Name==draft.Base.Name) && !draft.Conflict && !draft.Sending && !failed.Contains(draft)) SaveDraft(draft);
    }

    private async void SaveDraft(Draft draft)
    {
        WriteResult? result = null;
        try { result = await hub!.InvokeAsync<WriteResult>("Save", draft.Begin()); }
        catch (Exception ex)
        {
            if (Online) failed.Add(draft);
            Notice.Text = "저장 실패 · 수정하거나 사본을 저장하세요. " + ex.GetBaseException().Message;
        }
        draft.Finish(result);
        if (closed) return;
        if (draft == current) DisplayDraft();
        else RefreshStatus();
    }

    private void PreviewChange(string title, string left, string right, string before, string after)
    {
        var dialog = new DiffWindow(title, [new Files.Comparison(before, after, false)]) { Owner = this };
        dialog.Versions.Visibility = Visibility.Collapsed;
        dialog.Viewer.OldTextHeader = left;
        dialog.Viewer.NewTextHeader = right;
        dialog.ShowDialog();
    }

    private void Compare(object sender, RoutedEventArgs e)
    {
        if(current is not { } d) return;
        var latest=d.Latest;
        var mine=d.Text;
        var dialog=new DiffWindow(d.Base.Name,[new Files.Comparison(latest.Text,mine,false)]) {Owner=this};
        dialog.Versions.Visibility=Visibility.Collapsed;
        dialog.Viewer.OldTextHeader="서버 최신본 v"+latest.Revision;
        dialog.Viewer.NewTextHeader="내 수정본";
        dialog.Resolution.Visibility=Visibility.Visible;
        dialog.Note.Text="아래 병합본을 직접 편집하세요. 적용하면 팀에 저장됩니다.";
        dialog.Merged.Text=mine;
        dialog.PickServer.Click+=(_,_)=>dialog.Merged.Text=latest.Text;
        dialog.PickMine.Click+=(_,_)=>dialog.Merged.Text=mine;
        dialog.SaveMerge.Click+=(_,_)=>dialog.DialogResult=true;
        if(dialog.ShowDialog()!=true || !CanEdit || current!=d) return;
        if(latest!=d.Latest || mine!=d.Text || dialog.Merged.Text.Length>65536)
        {Notice.Text="최신 버전과 파일 길이를 확인한 뒤 다시 비교하세요.";return;}
        d.Resolve(dialog.Merged.Text);
        failed.Remove(d);
        DisplayDraft();
        Flush();
    }

    private void UseRemote(object sender, RoutedEventArgs e)
    {
        if(current is not { } d) return;
        var version=d.Latest;
        if(!Confirm("내 수정본을 버리고 서버 최신본을 사용할까요?") || current!=d || d.Latest!=version) return;
        d.Resolve(d.Latest.Text);
        failed.Remove(d);
        DisplayDraft();
    }

    private void UseLocal(object sender, RoutedEventArgs e)
    {
        if (current is not { } d) return;
        var version = d.Latest;
        if (!Confirm($"팀 파일 v{version.Revision}을 내 수정본으로 교체할까요? 다른 팀원의 수정이 사라질 수 있습니다.")) return;
        if (version != d.Latest) { Notice.Text = "다시 변경되었습니다. 최신본을 비교하세요."; return; }
        d.Resolve(d.Text);
        failed.Remove(d);
        DisplayDraft();
        Flush();
    }

    private void Review(object sender, RoutedEventArgs e)
    {
        if (job?.Proposal is not { } proposal || !drafts.TryGetValue(proposal.Name, out var d)) return;
        var version = d.Latest;
        PreviewChange(proposal.Name, "팀 최신본", "샌드박스 변경안", version.Text, proposal.Text);
        if (d.Dirty || version.Revision != proposal.Revision || !Online)
        {
            Notice.Text = "실행 이후 파일이 바뀌었거나 연결이 끊겨 변경안을 적용할 수 없습니다.";
            return;
        }
        if (!Confirm($"샌드박스의 변경을 팀 파일 {proposal.Name}에 반영할까요?")) return;
        if (d.Dirty || d.Latest != version) { Notice.Text = "파일이 다시 변경되었습니다."; return; }
        Documents.SelectedItem = proposal.Name;
        d.Text = proposal.Text;
        DisplayDraft();
        Flush();
    }

    internal async Task AddPage(string name, string text)
    {
        if (!Online || string.IsNullOrWhiteSpace(name)) return;
        var origin = activeChannel;
        if (switching) return;
        var result = await hub!.InvokeAsync<WriteResult>("Save", new Page(name, 0, text));
        if (!InSpace(origin)) return;
        Receive(result.Current);
        if (!result.Accepted) { Notice.Text = "같은 이름의 파일이 있습니다. 원본은 유지했습니다."; return; }
        Documents.SelectedItem = result.Current.Name;
        Notice.Text = "현재 방에 공유했습니다. " + name;
    }

    private async void NewPage(object sender, RoutedEventArgs e)
    {
        if (!Online) { Notice.Text = "먼저 다시 연결하세요."; return; }
        var name = Microsoft.VisualBasic.Interaction.InputBox("팀 파일 이름을 입력하세요.", "새 파일", "example.txt");
        try { await AddPage(name.Trim(), ""); }
        catch (Exception ex) { Notice.Text = ex.GetBaseException().Message; }
    }

    private async void Import(object sender, RoutedEventArgs e)
    {
        if (!Online) { Notice.Text = "먼저 다시 연결하세요."; return; }
        var picker = new OpenFileDialog { Title = "현재 방에 공유할 텍스트 파일 선택" };
        if (Owner?.DataContext is Session session) picker.InitialDirectory = session.Project.Folder;
        if (picker.ShowDialog(this) != true) return;
        try
        {
            var file = new TextFile(Path.GetDirectoryName(picker.FileName)!, picker.FileName);
            if (Confirm($"{picker.SafeFileName}의 전체 내용을 서버와 팀원에게 공유할까요? 비밀 키나 개인 정보가 없는지 확인하세요."))
                await AddPage(picker.SafeFileName, file.Text);
        }
        catch (Exception ex) { Notice.Text = ex.GetBaseException().Message; }
    }

    private void Export(object sender, RoutedEventArgs e)
    {
        if (current is not { } d) return;
        var picker = new SaveFileDialog { Title = "새 파일에 사본 저장", FileName = d.Base.Name, OverwritePrompt = false };
        try
        {
            if (picker.ShowDialog(this) != true) return;
            using var writer = new StreamWriter(File.Open(picker.FileName, FileMode.CreateNew, FileAccess.Write));
            writer.Write(d.Text);
            Notice.Text = "로컬 사본을 저장했습니다.";
        }
        catch (Exception ex) { Notice.Text = ex.Message; }
    }
}
