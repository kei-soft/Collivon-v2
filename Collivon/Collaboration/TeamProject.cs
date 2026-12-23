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
    private string[] SelectItems(string title, string[] items, bool multi,string? action=null)
    {
        var list = new ListBox { ItemsSource = items, SelectionMode = multi ? SelectionMode.Multiple : SelectionMode.Single };
        var panel = new DockPanel { Margin = new(16) };
        var ok = new Button { Content = action ?? (multi ? "선택한 파일을 팀에 전송" : "변경 비교"), Style = (Style)FindResource("Accent") };
        DockPanel.SetDock(ok, Dock.Bottom);
        panel.Children.Add(ok);
        if (multi)
        {
            var all = new CheckBox { Content = "모두 선택 · 민감한 파일이 없는지 확인하세요.", Margin = new(2,8,0,10) };
            all.Click += (_, _) => { if (all.IsChecked == true) list.SelectAll(); else list.UnselectAll(); };
            DockPanel.SetDock(all, Dock.Top);
            panel.Children.Add(all);
        }
        panel.Children.Add(list);
        var dialog = new Window { Owner = this, Title = title, Background = Background, Foreground = Foreground, FontFamily = FontFamily,Content = panel, Width = 650, Height = 480,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        ok.Click += (_, _) => dialog.DialogResult = true;
        return dialog.ShowDialog() == true ? list.SelectedItems.Cast<string>().ToArray() : [];
    }

    private async void History(object sender, RoutedEventArgs e)
    {
        if (!Online || current is not { } d) return;
        var origin = activeChannel;
        var version = d.Base;
        try
        {
            var entries = await ConnectionHub.InvokeAsync<VersionInfo[]>("History", version.Name);
            if (!InSpace(origin)) return;
            if (entries.Length == 0) { Notice.Text = "저장된 버전이 없습니다."; return; }
            var labels = entries.Select(v => $"v{v.Revision}    {v.Time} UTC    {v.Author}").ToArray();
            var selected = SelectItems("버전 이력  ·  " + version.Name, labels, false).FirstOrDefault();
            if (selected == null) return;
            var revision = entries[Array.IndexOf(labels, selected)].Revision;
            var page = await ConnectionHub.InvokeAsync<Page>("ReadVersion", version.Name, revision);
            if (!InSpace(origin)) return;
            PreviewChange(page.Name, "현재", "v" + revision, d.Text, page.Text);
            if (role == "viewer" || d.Text == page.Text || !Confirm($"v{revision}을 새 버전으로 복원할까요?")) return;
            if (d.Dirty || d.Base != version) { Notice.Text = "변경된 파일을 먼저 동기화하세요."; return; }
            d.Text = page.Text;
            DisplayDraft();
            Flush();
        }
        catch (Exception ex) { Notice.Text = ex.Message; }
    }

    internal static async Task<List<Page>> Tracked(string folder)
    {
        var files = new List<Page>();
        foreach (var name in (await Files.Git(folder, "ls-files", "-z", "--", ".")).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (name.Length > 200 || name.Split('/').Any(s => s.StartsWith('.') || s.Length == 0) ||
                Path.GetExtension(name).ToLowerInvariant() is ".key" or ".pfx" or ".pem" or ".p12" or ".env") continue;
            try
            {
                var file = new TextFile(folder, Path.Combine(folder, name));
                if (file.Text.Length <= 65536) files.Add(new(name, 0, file.Text));
                if (files.Count > 2000) throw new InvalidOperationException("하위 프로젝트 폴더를 선택하세요.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return files;
    }

    internal static async Task StageTeamFiles(string checkout,Page[] pages)
    {
        foreach(var page in pages)
        {
            var path=checkout;
            var parts=page.Name.Split('/');
            for(int i=0;i<parts.Length;i++)
            {
                var part=parts[i];
                if(!System.Text.RegularExpressions.Regex.IsMatch(part,@"\A[\p{L}\p{N}_][\p{L}\p{N}_. -]*\z") ||
                    part.EndsWith('.') || part.EndsWith(' ')) throw new IOException("잘못된 파일 경로입니다.");
                path=Path.Combine(path,part);
                if(i==parts.Length-1) break;
                if(new DirectoryInfo(path).LinkTarget!=null) throw new IOException("링크 경로는 사용할 수 없습니다.");
                Directory.CreateDirectory(path);
            }
            if(File.Exists(path))
            {
                var file=new TextFile(checkout,path);
                if(file.Text==page.Text) continue;
                file.Save(page.Text);
            }
            else
            {
                using var writer=new StreamWriter(File.Open(path,FileMode.CreateNew,FileAccess.Write));
                writer.Write(page.Text);
            }
            await Files.Stage(checkout,page.Name,true);
        }
    }

    private async void SyncProject(object sender, RoutedEventArgs e)
    {
        if (!Online || drafts.Values.Any(d => d.Dirty)) { Notice.Text = "팀 파일을 먼저 동기화하세요."; return; }
        var origin=activeChannel;
        var snapshot=drafts.Values.Select(d=>d.Base).OrderBy(p=>p.Name).ToArray();
        var store=MessengerSession?.Settings??AccountStore??preferences;
        var scope=spaceId;
        var login=Nickname.Text.Trim();
        var linkedRepo=scope==null?null:store?.Repository(scope,login);
        var tree=new TreeView {Background = Background, Foreground = Foreground, FontFamily = FontFamily};
        System.Windows.Automation.AutomationProperties.SetName(tree,"공유 프로젝트 파일");
        foreach(var page in snapshot)
        {
            var nodes=tree.Items;
            TreeViewItem? leaf=null;
            foreach(var part in page.Name.Split('/'))
            {
                var node=nodes.Cast<TreeViewItem>().FirstOrDefault(x=>Equals(x.Header,part));
                if(node==null) {node=new TreeViewItem {Header=part,IsExpanded=true};nodes.Add(node);}
                leaf=node;
                nodes=node.Items;
            }
            leaf!.Tag=page.Name;
        }
        var dialog=new Window {Owner=this,Title="프로젝트 · "+origin,Width=610,Height=540,
            WindowStartupLocation=WindowStartupLocation.CenterOwner,Background = Background, Foreground = Foreground, FontFamily = FontFamily};
        var actions=new WrapPanel {Margin=new(0,10,0,0)};
        DockPanel.SetDock(actions,Dock.Bottom);
        var repoLabel=new TextBlock {Text="이 PC의 Git 저장소 · "+(linkedRepo??"연결 안 됨"),TextWrapping=TextWrapping.Wrap,Margin=new(0,0,0,10)};
        DockPanel.SetDock(repoLabel,Dock.Top);
        dialog.Content=new DockPanel {Margin=new(16),Children={repoLabel,actions,tree}};
        string command="";
        void Choose(string action) {command=action;dialog.DialogResult=true;}
        foreach(var label in new[]{"파일 열기","빌드·테스트","Windows 미리보기","전체 저장","Git에서 공유","새 브랜치로 내보내기","Git · PR","저장소 연결","연결 해제"})
        {
            var button=new Button {Content=label,Style=(Style)FindResource("Outline"),Margin=new(2),
                IsEnabled=label!="Git에서 공유" || CanEdit};
            if(label=="빌드·테스트") button.IsEnabled=CanEdit && driver==self && job?.Status!="실행 중" && image!=null;
            if(label is "저장소 연결" or "연결 해제" && (store==null || scope==null)) continue;
            if(label=="연결 해제" && linkedRepo==null) continue;
            button.Click+=(_,_)=>Choose(label);
            actions.Children.Add(button);
        }
        tree.MouseDoubleClick+=(_,_)=>{if(tree.SelectedItem is TreeViewItem {Tag:string}) Choose("파일 열기");};
        if(dialog.ShowDialog()!=true || !InSpace(origin) || scope!=spaceId) return;
        try
        {
            if(command=="파일 열기")
            {
                if(tree.SelectedItem is TreeViewItem {Tag:string name}) Documents.SelectedItem=name;
                return;
            }
            if(command=="Windows 미리보기")
            {
                var choices=snapshot.Select(p=>p.Name).Where(n=>n.EndsWith(".csproj",StringComparison.OrdinalIgnoreCase) ||
                    n.EndsWith(".html",StringComparison.OrdinalIgnoreCase)).ToArray();
                if(choices.Length==0) throw new IOException("공유 파일에 .csproj 또는 .html이 필요합니다.");
                var entry=choices.Length==1?choices[0]:SelectItems("실행 파일 선택",choices,false,"선택").FirstOrDefault();
                if(entry==null || scope!=spaceId || !InSpace(origin)) return;
                var pick=new OpenFolderDialog {Title="샌드박스용 사본을 저장할 상위 폴더"};
                if(pick.ShowDialog(this)!=true || !Confirm($"‘{entry}’ 실행용 사본을 저장하고 Windows Sandbox를 열까요?\n공유 파일 사본과 해당 실행 도구 폴더(.NET SDK 또는 웹 도구)를 읽기 전용으로 연결합니다. 네트워크와 클립보드는 차단됩니다. 사본은 종료 후에도 유지됩니다.") ||
                    scope!=spaceId || !InSpace(origin)) return;
                var path=WindowsPreview.Prepare(pick.FolderName,snapshot,entry);
                Notice.Text="샌드박스 실행 파일 · "+path;
                WindowsPreview.Open(path);
                return;
            }
            if(command=="빌드·테스트")
            {
                var file=(tree.SelectedItem as TreeViewItem)?.Tag as string ?? current?.Base.Name;
                if(file!=null && scope!=null && Confirm($"‘{file}’ 기준으로 환경을 선택해 이 방의 공유 파일을 Docker에서 빌드하고 테스트할까요? 출력은 팀에 공유됩니다."))
                    await Request("VerifyProject",scope,snapshot.ToDictionary(p=>p.Name,p=>p.Revision),file);
                return;
            }
            if(command=="전체 저장")
            {
                var picker = new OpenFolderDialog { Title = "새 사본을 만들 상위 폴더" };
                if (picker.ShowDialog(this) != true || !InSpace(origin)) return;
                var target = Directory.CreateDirectory(Path.Combine(picker.FolderName, "Collivon-" + Guid.NewGuid().ToString("N")[..10]));
                foreach (var draft in snapshot)
                {
                    var path = Path.GetFullPath(Path.Combine(target.FullName, draft.Name));
                    if (!path.StartsWith(target.FullName + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                        || draft.Name.Contains(':')) throw new IOException("잘못된 경로입니다.");
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    using var output = new StreamWriter(File.Open(path, FileMode.CreateNew, FileAccess.Write));
                    output.Write(draft.Text);
                }
                Notice.Text = "저장한 폴더  ·  " + target.FullName;
                return;
            }
            if(command=="연결 해제")
            {
                store!.LinkRepository(scope!,login,null);
                Notice.Text="이 방의 로컬 저장소 연결을 해제했습니다.";
                return;
            }
            var folder=linkedRepo;
            if(command=="저장소 연결" || !Directory.Exists(folder))
            {
                var git=new OpenFolderDialog {Title="신뢰하는 로컬 Git 저장소 선택"};
                if(Owner?.DataContext is Session s && Directory.Exists(s.Project.Folder)) git.InitialDirectory=s.Project.Folder;
                if(git.ShowDialog(this)!=true || !InSpace(origin) || scope!=spaceId) return;
                folder=git.FolderName;
                if(command=="저장소 연결")
                {
                    if((await Files.Git(folder,"rev-parse","--show-prefix")).Trim()!="") throw new IOException("저장소 루트 폴더를 선택하세요.");
                    if(!InSpace(origin) || scope!=spaceId) return;
                    store!.LinkRepository(scope!,login,folder);
                    Notice.Text="이 PC에서만 연결했습니다 · "+folder;
                    return;
                }
            }
            if(command=="새 브랜치로 내보내기")
            {
                if((await Files.Git(folder,"rev-parse","--show-prefix")).Trim()!="") throw new IOException("저장소 최상위 폴더를 선택하세요.");
                if(!InSpace(origin)) return;
                var names=SelectItems("새 브랜치 · "+folder,snapshot.Select(p=>p.Name).ToArray(),true,"선택한 파일 스테이징");
                if(names.Length==0 || !InSpace(origin) || !Confirm("HEAD에서 별도 작업 폴더와 브랜치를 만들고 선택한 파일을 스테이징할까요?\n커밋과 원격 전송은 다음 창에서 직접 진행합니다.") || !InSpace(origin)) return;
                folder=await Files.CreateBranch(folder,"collivon/"+Guid.NewGuid().ToString("N")[..10],true);
                try {await StageTeamFiles(folder,snapshot.Where(p=>names.Contains(p.Name)).ToArray());}
                catch(Exception ex) {Notice.Text=$"작업 폴더 확인 · {folder} · {ex.Message}";return;}
                Notice.Text="작업 폴더 · "+folder;
            }
            if(command!="Git에서 공유")
            {
                new GitDialog(folder){Owner=this}.ShowDialog();
                return;
            }
            var files = await Tracked(folder);
            if (!InSpace(origin)) return;
            var changes = new Dictionary<string, Page>();
            foreach (var file in files)
            {
                drafts.TryGetValue(file.Name, out var d);
                if (d?.Text == file.Text) continue;
                var rev = d?.Base.Revision ?? 0;
                changes[(rev == 0 ? "+  " : $"교체 v{rev}  ") + file.Name] = file with { Revision = rev };
            }
            if (changes.Count == 0) { Notice.Text = "공유할 텍스트 변경이 없습니다."; return; }
            var selected = SelectItems("Git 추적 파일  ·  " + folder, changes.Keys.ToArray(), true);
            if (selected.Length == 0 || !Confirm($"{selected.Length}개 파일을 서버로 전송하고, 같은 경로는 새 버전으로 교체할까요?")) return;
            if(!InSpace(origin) || !CanEdit) return;
            var batch = selected.Select(k => changes[k]).ToArray();
            if (batch.Length > 256 || batch.Sum(p => p.Text.Length) > 1048576) throw new IOException("256개, 1,048,576자까지 선택하세요.");
            var result = await ConnectionHub.InvokeAsync<Page[]>("Sync", batch);
            if (!InSpace(origin)) return;
            foreach (var page in result) Receive(page);
            Notice.Text = $"{result.Length}개 파일을 동기화했습니다.";
        }
        catch (Exception ex) { Notice.Text = ex.GetBaseException().Message; }
    }
}
