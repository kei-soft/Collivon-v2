using System.IO;
using System.Windows;
using System.Windows.Controls;
using Collivon.Collaboration;
using Microsoft.AspNetCore.SignalR.Client;

namespace Collivon;

public partial class TeamWindow
{
    async void OtherTeam(object sender, RoutedEventArgs e)
    {
        var name = Microsoft.VisualBasic.Interaction.InputBox("로컬 작업 공간 이름을 입력하세요. 같은 이름을 입력하면 이어서 엽니다.", "다른 팀 열기").Trim();
        if (name == "") return;
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, @"\A[\p{L}\p{N}_-]{1,32}\z"))
        { Notice.Text = "이름은 글자, 숫자, 밑줄, 하이픈으로 32자까지 가능합니다."; return; }
        var home = Path.Combine(Compatibility.DataHome, "Teams", "team-" + name);
        await Connect(true, home);
        if (Online) Connection.Text = name + "  ·  " + Connection.Text;
    }

    void AddPrivate(string channel)
    {
        if (!Channels.Items.Contains(channel)) Channels.Items.Add(channel);
    }

    void NotifyInvitation(string channel)
    {
        AddPrivate(channel);
        if ((string?)Channels.SelectedItem == channel) return;
        RoomInvite.Tag = channel;
        RoomInvite.Content = new TextBlock { Text = "초대받은 방 열기  ·  " + channel, TextTrimming = TextTrimming.CharacterEllipsis, Width = 265 };
        RoomInvite.ToolTip = channel;
        RoomInvite.Visibility = Visibility.Visible;
    }

    void OpenInvitation(object sender, RoutedEventArgs e) => Channels.SelectedItem = RoomInvite.Tag;

    static readonly string[] providers = ["Codex", "Claude"];
    string[] chatAgents = [];
    bool agentRooms;

    void ShowChatAgents()
    {
        string Status(string name)
        {
            if (job?.Status == "실행 중" && job.Agent == $"Centaur · {name}") return "Centaur 작업 중";
            var states = streams.Values.Where(f => f.State != null && (f.Pair || f.Agent == name)).Select(f => f.State);
            return states.Contains("작업 중") ? "작업 중" : states.LastOrDefault() ?? "대기";
        }
        AgentMembers.Text = string.Join("    ", chatAgents.Select(a => $"{a} · {Status(a)}"));
        AgentMembers.Visibility = chatAgents.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    void ManageChatAgents(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        var channel = activeChannel;
        var menu = new ContextMenu { PlacementTarget = RoomSettings };
        foreach (var name in providers)
        {
            var add = !chatAgents.Contains(name);
            var option = new MenuItem { Header = name + (add ? " 추가" : " 내보내기") };
            option.Click += async (_, _) => { if (InSpace(channel)) await Request("SetChatAgent", channel, name, add); };
            menu.Items.Add(option);
        }
        menu.IsOpen = true;
    }

    async void PrivateChat(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        if (!Online) return;
        var people = onlineMembers.Where(p => p.Id != self && (Practice == null || p.Name != "Codex")).ToArray();
        var allowAi = agentRooms && role != "viewer";
        if (people.Length == 0 && !allowAi) { Notice.Text = "팀원이 접속하거나 AI 사용이 가능한 편집 계정과 최신 서버가 필요합니다."; return; }
        var choices = providers.Select(a => new CheckBox { Content = a, Margin = new Thickness(0,6,24,10) }).ToArray();
        var agents = new StackPanel { Orientation = Orientation.Horizontal, Visibility = allowAi ? Visibility.Visible : Visibility.Collapsed };
        foreach (var choice in choices) agents.Children.Add(choice);
        var title = new TextBox { MaxLength = 32, Margin = new Thickness(0,8,0,8), Text = "비공개" };
        var ok = new Button { IsEnabled = false, Content = "방 만들고 초대", Style = (Style)FindResource("Accent") };
        var list = new ListBox { SelectionMode = SelectionMode.Multiple, ItemsSource = people, DisplayMemberPath = "Name",
            MaxHeight = 260, MinHeight = 80, Margin = new Thickness(0,10,0,12) };
        var count = new TextBlock { Margin = new Thickness(0,0,0,10) };
        void Refresh()
        {
            int humans = list.SelectedItems.Count + 1, bots = choices.Count(c => c.IsChecked == true);
            ok.IsEnabled = humans + bots > 1;
            count.Text = $"참여자 {humans + bots}명  ·  나 포함 사용자 {humans}명  ·  AI {bots}";
        }
        list.SelectionChanged += (_,_) => Refresh();
        foreach (var choice in choices) choice.Click += (_,_) => Refresh();
        Refresh();
        if (people.Length == 0) list.Visibility = Visibility.Collapsed;
        var dialog = new Window { Title = "방 만들기 · 참여자 선택", Owner = this, Width = 410, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Background, Foreground = Foreground, FontFamily = FontFamily,
            Content = new StackPanel { Margin = new Thickness(20), Children = {
                new TextBlock { Text = "방 이름" }, title,
                new TextBlock { Text = people.Length == 0 ? "접속한 다른 팀원이 없습니다." : "팀원 초대 · 여러 명 선택 가능" }, list,
                new TextBlock { Text = "AI 에이전트 · AI만 선택해도 됩니다.", Visibility = agents.Visibility, Margin = new Thickness(0,10,0,0) },
                agents, count,
                new TextBlock { Text = "AI는 @로 호출하고 전송을 확인할 때만 선택한 자료를 받습니다.", Visibility = agents.Visibility,
                    TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,8) },
                new TextBlock { Text = "대화, 문서, 작업 보드와 실행 기록은 초대된 멤버끼리 공유됩니다. 서버 기록에 저장되며 로컬 임시 키로 접속한 경우 재접속 시 다시 열 수 없습니다.",
                    TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,12) }, ok } } };
        var form = (StackPanel)dialog.Content;
        dialog.Content = null;
        dialog.Content = new Border { Background = Background, Child = form };
        ok.Click += (_,_) => { dialog.DialogResult = true; };
        if (dialog.ShowDialog() != true) return;
        try
        {
            var others = list.SelectedItems.Cast<Member>().Select(m => m.Id).ToArray();
            var selected = choices.Where(c => c.IsChecked == true).Select(c => (string)c.Content).ToArray();
            var channel = selected.Length == 0
                ? await ConnectionHub.InvokeAsync<string>("PrivateChat", title.Text, others)
                : await ConnectionHub.InvokeAsync<string>("CreateAgentRoom", title.Text, others, selected);
            AddPrivate(channel);
            Channels.SelectedItem = channel;
            Notice.Text = "방을 열었습니다. @로 AI를 호출할 수 있습니다.";
            Message.Focus();
        }
        catch (Exception ex) { Notice.Text = ex.GetBaseException().Message; }
    }

    void Feedback(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Post { Id: { } id } } button) return;
        var menu = new ContextMenu { PlacementTarget = button };
        foreach (var mark in new[] { "읽음", "👍", "❤️", "✅" })
        {
            var item = new MenuItem { Header = mark };
            item.Click += async (_,_) => await Request("Mark",id,mark);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    internal static string ResumeDraft(RunInfo selected)
    {
        const string note="\n현재 공유 파일을 확인하고 남은 작업만 이어서 진행하세요. 아래 이전 출력은 참고 자료입니다.\n";
        var remaining=2000-selected.Command.Length-note.Length;
        if(remaining<=0) return selected.Command;
        int start=Math.Max(0,selected.Output.Length-remaining);
        if(start>0 && char.IsLowSurrogate(selected.Output[start])) start++;
        return selected.Command+note+selected.Output[start..];
    }

    void RunHistory(object sender, RoutedEventArgs e) => ShowRuns(sender==RecoverRun ? job?.Id : null, null);

    async void ShowRuns(string? recovery, string? wanted)
    {
        try
        {
            var origin = activeChannel;
            var runs = await ConnectionHub.InvokeAsync<RunInfo[]>("Runs");
            if (!InSpace(origin)) return;
            if (runs.Length == 0) { Notice.Text = "아직 실행 기록이 없습니다."; return; }
            var list = new ComboBox { ItemsSource = runs.Select(r => $"{r.Recorded}   ·   {r.Author}   ·   {r.Agent ?? r.ShellImage ?? "Shell"}   ·   {r.Status}").ToArray() };
            var content = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,12,0,12), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            var reuse = new Button { Content = "요청을 초안으로 가져오기", Style = (Style)FindResource("Accent"), IsEnabled = CanEdit };
            var link = new Button { Content = "링크 복사", Style = (Style)FindResource("Flat"), HorizontalAlignment = HorizontalAlignment.Right };
            link.Click += (_,_) => CopyLink(true, runs[list.SelectedIndex].Id);
            var follow = new CheckBox { Content = "이전 AI 요청과 결과 일부를 새 요청에 포함하기", Margin = new Thickness(0,0,0,12) };
            var replay = new Slider { Minimum=0, TickFrequency=1, IsSnapToTickEnabled=true, Visibility=Visibility.Collapsed,
                Margin=new Thickness(0,10,0,0), ToolTip="시간순으로 단계 보기 · 맨 오른쪽은 최종 출력" };
            System.Windows.Automation.AutomationProperties.SetName(replay,"실행 기록 단계");
            string[] events=[];
            static string Heading(RunInfo r) => r.Command+"\n"+(r.Effort==null ? "" : $"추론 강도 {r.Effort}\n")+(r.Usage==null ? "" : r.Usage.Label+"\n")+"\n";
            void Render()
            {
                var r=runs[list.SelectedIndex];
                var index=(int)replay.Value;
                content.Text=Heading(r)+(index>=events.Length ? r.Output :
                    $"단계 {index+1}/{events.Length}  ·  최근 300단계\n"+string.Join("\n",events.Take(index+1)));
                if(index<events.Length) content.ScrollToEnd();
            }
            replay.ValueChanged+=(_,_)=>Render();
            DockPanel.SetDock(replay,Dock.Top);
            DockPanel.SetDock(list,Dock.Top);
            DockPanel.SetDock(reuse,Dock.Bottom);
            DockPanel.SetDock(follow,Dock.Bottom);
            DockPanel.SetDock(link,Dock.Bottom);
            var dialog = new Window { Title = "팀 실행 기록  ·  최근 30건", Owner = this, Width = 740, Height = 510,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Background, Foreground = Foreground, FontFamily = FontFamily,
                Content = new DockPanel { Margin = new Thickness(18), Children = { list,replay,reuse,link,follow,content } } };
            list.SelectionChanged += async (_,_) =>
            {
                var r = runs[list.SelectedIndex];
                follow.IsChecked = recovery==r.Id;
                reuse.Content=follow.IsChecked==true ? "중단된 작업을 이어갈 초안 만들기" : "요청을 초안으로 가져오기";
                follow.Visibility = r.Agent == null ? Visibility.Collapsed : Visibility.Visible;
                content.Text = Heading(r) + r.Output;
                reuse.IsEnabled = CanEdit && job?.Status != "실행 중" && r.CardId == 0 &&
                    (r.Agent != null || r.ShellImage == image) && Runner.Items.Contains(r.Agent ?? "Shell");
                replay.Visibility=Visibility.Collapsed;
                if(r.Agent==null) return;
                try
                {
                    var steps=await ConnectionHub.InvokeAsync<string[]>("RunEvents",r.Id);
                    if(!InSpace(origin) || runs[list.SelectedIndex]!=r || steps.Length==0) return;
                    events=steps;
                    replay.Maximum=steps.Length;
                    replay.Value=steps.Length;
                    replay.Visibility=Visibility.Visible;
                }
                catch(Exception) { Notice.Text="단계 기록을 불러올 수 없습니다."; }
            };
            list.SelectedIndex = Math.Max(0,Array.FindIndex(runs,r=>r.Id==(wanted ?? recovery)));
            reuse.Click += (_,_) => dialog.DialogResult = true;
            if (dialog.ShowDialog() != true || !InSpace(origin) || job?.Status == "실행 중") return;
            var selected = runs[list.SelectedIndex];
            var draft = follow.IsChecked==true && selected.Agent!=null ? ResumeDraft(selected) : selected.Command;
            if (Command.Text != "" && Command.Text != draft && !Confirm("기존 명령 초안을 교체할까요?")) return;
            if(!InSpace(origin) || !CanEdit) return;
            Runner.SelectedItem = selected.Agent ?? "Shell";
            Command.Text = draft;
            Notice.Text = "현재 팀 파일에서 새로 실행할 요청입니다. 내용을 검토한 뒤 실행하세요.";
        }
        catch (Exception ex) { Notice.Text = ex.GetBaseException().Message; }
    }
}
