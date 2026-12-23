using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Collivon.Collaboration;
using Microsoft.AspNetCore.SignalR.Client;

namespace Collivon;

public partial class TeamWindow : Window
{
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly Dictionary<string, SessionFeed> streams = [];
    private HubConnection? hub;
    internal HubConnection ConnectionHub => hub ?? throw new InvalidOperationException("팀 연결이 필요합니다.");
    readonly HashSet<string> previousNames = [];

    void EditProfile(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        if (new ProfileWindow(this, null, ChatName) { Owner = this }.ShowDialog() == true)
            Notice.Text = "계정 정보를 저장했습니다.";
    }

    internal async Task UpdateProfile(string? target, string name, string currentPassword, string password)
    {
        await ConnectionHub.InvokeAsync("UpdateProfile", target, name, currentPassword, password);
        if (target == null && password.Length > 0) Password.Password = password;
    }

    internal string ChatName { get; private set; } = "";
    private string role = "viewer";
    private Process? server;
    private string self = "";
    private string? driver, image, lastAnswer;
    private Session? shared;
    private RunInfo? job;
    private bool closed, sendingFeed;
    private bool Online => hub?.State == HubConnectionState.Connected && self != "";

    readonly Store? preferences;
    string? roomId;
    int attempt;
    bool connecting;
    public TeamWindow() : this(null) { }
    internal TeamWindow(Store? store)
    {
        InitializeComponent();
        Nickname.Text = Environment.UserName;
        preferences = store;
        if (store?.LastTeam is { } last)
        {
            Remember.IsChecked = true;
            Nickname.Text = last.Nickname;
            if (last.Endpoint.Length > 0) Endpoint.Text = last.Endpoint;
        }
        Message.Options.EnableHyperlinks = Message.Options.EnableEmailHyperlinks = false;
        Message.Options.EnableTextDragDrop = false;
        Message.TextArea.TextView.LineTransformers.Add(new MentionColors(this));
        Message.TextArea.Caret.PositionChanged += (_, _) => UpdateMentions();
        Message.TextArea.SelectionChanged += (_, _) => UpdateMentions();
        Message.TextChanged += (_, _) => { MessageHint.Visibility = Message.Document.TextLength == 0 ? Visibility.Visible : Visibility.Collapsed; UpdateMentions(); draftChanged = DateTime.UtcNow; TellTyping(); };
        Message.TextArea.TextEntering += (_, e) => { if (!FitsMessage(e.Text.Length)) e.Handled = true; };
        DataObject.AddPastingHandler(Message.TextArea, (_, e) =>
        {
            if (e.DataObject.GetData(DataFormats.UnicodeText) is string text && !FitsMessage(text.Length)) e.CancelCommand();
        });
        Code.TextArea.TextView.BackgroundRenderers.Add(new Carets(this));
        Code.TextArea.TextView.LineTransformers.Add(new EditorWindow.Contrast());
        ICSharpCode.AvalonEdit.Search.SearchPanel.Install(Code);
        ShowStage("chat");
        ((System.Collections.Specialized.INotifyCollectionChanged)Channels.Items).CollectionChanged += (_, _) => ArrangeRooms();
        RoomList.SelectionChanged += (_, _) =>
        {
            if (!arranging && RoomList.SelectedItem is string channel) Channels.SelectedItem = channel;
        };
        Activated+=(_,_)=>ReadVisible();
        ConversationTabs.SelectionChanged+=(_,e)=>{if(e.OriginalSource==ConversationTabs) ReadVisible();};
        timer.Tick += (_, _) => { Flush(); ShareAnswer(); SendCursor(); SaveDrafts(); ShowTypists(); };
    }

    private async void Host(object sender, RoutedEventArgs e) => await Connect(true);
    private async void Join(object sender, RoutedEventArgs e)
    {
        if (AccountStore != null && (Password.Password.Length < Credentials.LocalMinimum || Secret.Password.Length != 0 || FirstKey != ""))
        { AccountHelp.Text = "가입 전에는 회원가입을 누르세요. 기존 회원은 가입 코드를 비우고 암호를 4자 이상 입력하세요."; return; }
        await Connect(false);
    }
    private async void Reconnect(object sender, RoutedEventArgs e) => await Connect(false);
    private void CopyInvite(object sender, RoutedEventArgs e) => MainWindow.CopyText(Secret.Password);
    private async void Probe(object sender, RoutedEventArgs e)
    {
        var address = Endpoint.Text;
        try
        {
            var result = await TeamConnection.Probe(address);
            if (!Online && address == Endpoint.Text) Notice.Text = result;
        }
        catch (Exception ex) { if (!Online) Notice.Text = ex.GetBaseException().Message; }
    }

    internal async Task Connect(bool local, string? home = null)
    {
        if (connecting || closed) return;
        if (string.IsNullOrWhiteSpace(Nickname.Text)) { Notice.Text = "표시 이름을 입력하세요."; return; }
        connecting = true;
        attempt++;
        Login.IsEnabled = Retry.IsEnabled = false;
        Connection.Text = "연결 중…";
        try
        {
            if (local)
            {
                var host = await TeamConnection.Host(home);
                if (closed) { await TeamConnection.Stop(host.Server); return; }
                server = host.Server;
                Endpoint.Text = host.Address;
                Password.Clear();
                Secret.Password = host.Key;
            }
            if (hub != null)
            {
                var previous = hub;
                hub = null;
                await previous.DisposeAsync();
            }
            if (closed) return;
            var key = Secret.Password.Trim();
            if (Password.Password.Length != 0)
            {
                key = await TeamConnection.Login(Endpoint.Text, new(Nickname.Text.Trim(), Password.Password, key, key.Length == 0 ? null : SignupName.Text.Trim()));
                if (MessengerSession != null && Endpoint.Text == MessengerSession.Endpoint)
                    MessengerSession.FirstKey = "";
                Secret.Clear();
            }
            var client = hub = TeamConnection.Create(Endpoint.Text, key);
            var queued = new List<Action>();
            failed.Clear();
            bool ready = false;
            void Listen<T>(string name, Action<T> apply) => client.On<T>(name, value =>
            {
                Dispatcher.InvokeAsync(() =>
                {
                    if (hub != client || closed) return;
                    if (ready) apply(value);
                    else queued.Add(() => apply(value));
                });
            });
            Listen<Roster>("Roster", Members);
            Listen<Member>("ControlRequest", async member =>
            {
                if (driver!=self || !People.Items.OfType<Member>().Any(m=>m.Id==member.Id)) return;
                var channel=activeChannel;
                var approve=Confirm($"{member.Name}님이 실행 제어권을 요청했습니다. 넘겨줄까요?");
                if (channel==activeChannel && driver==self) await Request(approve ? "Transfer" : "DeclineControl",member.Id);
            });
            Listen<string[]>("ChatAgents", agents => { chatAgents = agents; ShowChatAgents(); });
            Listen<string>("PublicChannel", AddPrivate);
            Listen<string>("SpaceDeleted", SpaceDeleted);
            Listen<string>("Incoming",Incoming);
            Listen<Dictionary<string,int>>("Unread",counts => { if(RoomList.Tag!=null) { RoomList.Tag=counts; CountHidden(); } });
            Listen<bool>("Attention",_=>RefreshAttention());
            Listen<string>("Typing", name => { typists[name] = DateTime.UtcNow.AddSeconds(4); ShowTypists(); });
            Listen<RoomPrefs>("Rooms", ShowRooms);
            Listen<Suggestion[]>("Suggestions", ShowQueue);
            Listen<string>("RoomNotice", name =>
            {
                if (Muted(name)) return;
                Notice.Text = name.StartsWith("🔒", StringComparison.Ordinal) ? "비공개 대화 도착 · " + name : "멘션 · #" + name;
                if (Owner is MainWindow main) main.MentionAlert();
                Alert();
            });
            Listen<Welcome>("Space", EnterSpace);
            Listen<SandboxState>("Sandbox", state =>
            {
                image = state.Image;
                Runner.ItemsSource = new[] { "Shell" }.Concat(state.Agents).ToArray();
                Runner.SelectedIndex = 0;
                ShowRun(job);
                Notice.Text = state.Enabled ? "관리자가 샌드박스를 켰습니다." : "관리자가 샌드박스를 껐습니다.";
            });
            Listen<Post>("Chat", AddPost);
            Listen<string>("PrivateChannel", NotifyInvitation);
            Listen<Post>("Marked", p =>
            {
                var index = posts.FindIndex(m => m.Id == p.Id);
                if (index >= 0) { posts[index] = p; FilterPosts(true); }
            });
            Listen<WorkCard>("Card", ReceiveCard);
            Listen<Page>("Page", Receive);
            Listen<FileReview[]>("Reviews",ShowReviews);
            Listen<Pointer>("Pointer", pointer => { pointers[pointer.Member] = pointer; DrawCursors(); });
            Listen<RunInfo>("Run", ShowRun);
            Listen<SessionFeed>("Feed", feed =>
            {
                streams[feed.Id] = feed;
                ShowStreams();
                if (feed.Id.StartsWith("activity:", StringComparison.Ordinal))
                    ShowLiveLink($"{feed.Author} · {feed.Agent} · {feed.Text.Split('\n')[^1]}");
            });
            Listen<string>("EndFeed", id =>
            {
                streams.Remove(id);
                ShowStreams();
                if (job != null) ShowLiveLink(LiveStatus.Text);
                else if (!streams.Keys.Any(k => k.StartsWith("activity:", StringComparison.Ordinal)))
                { LiveSummary.Text = ""; ShowLiveLink(); }
            });
            client.Closed += _ => Dispatcher.InvokeAsync(() =>
            {
                if (!closed && hub == client && ready) Disconnected();
            }).Task;
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await client.StartAsync(limit.Token);
            var saved = Remember.IsChecked == true ? preferences?.LastTeam : null;
            var resume = roomId != null ? activeChannel : saved?.Channel;
            var welcome = resume is not (null or "general") && (roomId ?? saved?.Room) is string team
                ? await client.InvokeAsync<Welcome>("ResumeSpace", Nickname.Text.Trim(), resume, team, limit.Token)
                : await client.InvokeAsync<Welcome>("Join", Nickname.Text.Trim(), limit.Token);
            if (closed) return;
            if (roomId != null && roomId != welcome.RoomId)
                throw new InvalidOperationException("다른 팀 작업 공간입니다. 기존 수정은 사본으로 저장한 뒤 새 창으로 연결하세요.");
            if (roomId != null && (welcome.Channel != activeChannel || spaceId != welcome.SpaceId))
            {
                if (drafts.Values.Any(d => d.Dirty))
                    throw new InvalidOperationException("이전 방이 삭제되었거나 교체되었습니다. 변경 파일을 사본으로 저장한 뒤 다시 로그인하세요.");
                current = null;
                Documents.Items.Clear();
                drafts.Clear();
                failed.Clear();
                linked = null;
                board?.Close();
                Command.Text = "ls -la";
            }
            deleted = false;
            roomId = welcome.RoomId;
            self = welcome.Self;
            activeChannel = welcome.Channel ?? "general";
            switching = false;
            var me = welcome.Roster.Members.Single(m => m.Id == self);
            role = me.Role;
            ChatName = me.Name;
            previousNames.Clear();
            previousNames.UnionWith(welcome.PreviousNames ?? []);
            MyProfile.Visibility = welcome.PreviousNames != null ? Visibility.Visible : Visibility.Collapsed;
            Code.IsReadOnly = role == "viewer";
            BoardButton.Visibility = BoardTab.Visibility = BoardLink.Visibility = welcome.Board != null ? Visibility.Visible : Visibility.Collapsed;
            TasksButton.Visibility = FilesButton.Visibility = welcome.Efforts != null ? Visibility.Visible : Visibility.Collapsed;
            FindButton.Visibility = RoomSidebar.Visibility = Visibility.Visible;
            NewWork.Visibility = role == "viewer" ? Visibility.Collapsed : Visibility.Visible;
            AiTools.Visibility = welcome.Board != null && role != "viewer" ? Visibility.Visible : Visibility.Collapsed;
            Manage.Visibility = role == "admin" ? Visibility.Visible : Visibility.Collapsed;
            Upload.IsEnabled = NewDocument.IsEnabled = Share.IsEnabled = role != "viewer";
            var selectedDocument = Documents.SelectedItem as string;
            RoomInvite.Visibility = Visibility.Collapsed;
            posts.Clear();
            RememberDrafts(welcome.Drafts);
            ShowRooms(welcome.Rooms);
            Channels.Items.Clear();
            Channels.Items.Add("general");
            foreach (var name in welcome.PrivateChannels ?? []) AddPrivate(name);
            foreach (var name in welcome.PublicChannels ?? []) AddPrivate(name);
            if (!Channels.Items.Contains(activeChannel)) Channels.Items.Add(activeChannel);
            Channels.SelectedItem = activeChannel;
            acknowledged=null;
            RoomList.Tag=welcome.Unread;
            AttentionButton.Visibility=welcome.Unread!=null ? Visibility.Visible : Visibility.Collapsed;
            LoadSpace(welcome, selectedDocument ?? (saved?.Room == roomId ? saved?.Document : null));
            ready = true;
            foreach (var apply in queued) apply();
            Login.Visibility = Retry.Visibility = Visibility.Collapsed;
            LoginBar.Visibility = PracticeBar.Visibility;
            CopyKey.Visibility = Password.Password.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            Connection.Text = $"{welcome.Workspace}   ·   {ChatName} ({role})   ·   {Endpoint.Text}";
            Workspace.IsEnabled = true;
            Notice.Text = role == "viewer" ? "열람 권한으로 참여했습니다. 채팅과 내용 확인이 가능합니다." : "파일을 수정하면 현재 방에 자동으로 공유됩니다. 로컬 원본은 변경되지 않습니다.";
            if (AccountStore != null) AccountConnected();
            if (MessengerSession != null) MessengerConnected();
            if (!Online) Disconnected();
            else timer.Start();
        }
        catch (Exception ex)
        {
            var old = hub;
            hub = null;
            if (old != null) await old.DisposeAsync();
            if (local && server != null) { await TeamConnection.Stop(server); server = null; }
            Connection.Text = "연결 실패";
            Notice.Text = (MessengerSession == null ? "주소, 접속 키와 표시 이름을 확인하세요.  " : "") + ex.GetBaseException().Message;
        }
        finally { Login.IsEnabled = Retry.IsEnabled = true; connecting = false; }
        ReadVisible();
        RefreshAttention();
    }

    private void Disconnected()
    {
        timer.Stop();
        if (switching) { Channels.SelectedItem = activeChannel; Workspace.IsEnabled = BoardButton.IsEnabled = true; }
        switching = false;
        foreach (var pending in questions.Values.ToArray()) pending.Cancel();
        self = "";
        shared = null;
        Share.Content = "현재 세션 응답 공유";
        Retry.Visibility = Visibility.Visible;
        UpdateBoard();
        Connection.Text = "연결 끊김";
        Notice.Text = "미전송 수정은 이 창에 남아 있습니다. 사본을 저장하거나 다시 연결하세요.";
        RefreshStatus();
        if (Password.Password.Length > 0) _ = RetryRemote(attempt);
    }

    async Task RetryRemote(int generation)
    {
        foreach (var delay in new[] { 3000, 6000, 12000, 24000, 30000 })
        {
            await Task.Delay(delay);
            if (closed || Online || connecting || generation != attempt) return;
            await Connect(false);
            if (++generation != attempt || Online) return;
        }
    }

    private void SaveView()
    {
        if (preferences == null || roomId == null) return;
        try
        {
            preferences.LastTeam = Remember.IsChecked == true ?
                new(roomId, Password.Password.Length == 0 ? "" : Endpoint.Text.Trim(), Nickname.Text.Trim(),
                    activeChannel, current?.Base.Name ?? "") : null;
        }
        catch (Exception ex) { Debug.WriteLine(ex); }
    }

    private void Members(Roster roster)
    {
        if (roster.Members.FirstOrDefault(m => m.Id == self) is { } me && ChatName != me.Name)
        {
            previousNames.Add(ChatName);
            ChatName = me.Name;
            if (MessengerSession != null) MessengerConnected();
            else if (AccountStore != null) AccountConnected();
            else Connection.Text = $"{ChatName} ({role})   ·   {Endpoint.Text}";
            FilterPosts();
        }
        var selected = People.SelectedValue as string;
        foreach (var id in pointers.Keys.Except(roster.Members.Select(m => m.Id)).ToArray()) pointers.Remove(id);
        onlineMembers = roster.Online ?? roster.Members;
        PeopleTitle.Text = $"이 방에 접속 중  {roster.Members.Length}";
        PeopleButton.Content = $"{roster.Members.Length}명 접속 중";
        People.ItemsSource = roster.Members;
        Message.TextArea.TextView.Redraw();
        if (MentionMenu.IsVisible) UpdateMentions();
        driver = roster.Driver;
        UpdateBoard();
        People.SelectedValue = selected != self && roster.Members.Any(m => m.Id == selected && m.Role != "viewer") ? selected :
            roster.Members.FirstOrDefault(m => m.Id != self && m.Role != "viewer")?.Id ?? self;
        DrawCursors();
        Driver.Text = driver == null ? "실행 제어권 대기 중" : "실행 제어  ·  " + roster.Members.FirstOrDefault(m => m.Id == driver)?.Name;
        RefreshStatus();
    }

    private async Task<bool> Request(string method, params object?[] args)
    {
        if (!Online) { Notice.Text = "팀 서버에 다시 연결하세요."; return false; }
        try { await hub!.InvokeCoreAsync(method, args); return true; }
        catch (Exception ex) { Notice.Text = ex.GetBaseException().Message; return false; }
    }

    private async void Transfer(object sender, RoutedEventArgs e)
    {
        if (Practice != null && People.SelectedItem is Member { Name: "Codex" })
        {
            Notice.Text = "Codex는 채팅으로 답합니다. 실행 제어권은 사람에게 넘겨 주세요.";
            return;
        }
        if (driver!=null && driver!=self)
        {
            if(await Request("RequestControl")) Notice.Text="현재 실행자에게 제어권을 요청했습니다.";
            return;
        }
        var target = driver == null ? self : People.SelectedValue as string;
        if (driver != null && (target == self || target == null))
        {
            if (!Confirm("제어권을 내려놓을까요? 다른 팀원이 가져갈 수 있습니다.")) return;
            target = null;
        }
        await Request("Transfer", target);
    }

    internal TeamPractice? Practice { get; set; }

    private async void Send(object sender, RoutedEventArgs e)
    {
        if (Message.Text.Length > MessageLimit) { Notice.Text = "메시지는 2,000자까지 전송할 수 있습니다."; return; }
        var text = Message.Text.Trim();
        if (text.Length == 0 || !SendChat.IsEnabled) return;
        if (deleted || switching || Channels.SelectedItem as string != activeChannel) return;
        var channel = activeChannel;
        var parent = thread;
        if (TeamAssistant.Provider(text) is { } provider)
        {
            await PrepareQuestion(provider, text, channel, parent);
            return;
        }
        SendChat.IsEnabled = false;
        if (await Request("PostMessage", text, channel, parent) && activeChannel == channel && Message.Text.Trim() == text) Message.Clear();
        SendChat.IsEnabled = true;
    }

    private void ChatKey(object sender, KeyEventArgs e)
    {
        MentionKey(sender, e);
        if (e.Handled || e.Key != Key.Enter) return;
        e.Handled = true;
        if (Keyboard.Modifiers == ModifierKeys.Shift) InsertChatLine();
        else if (Keyboard.Modifiers == ModifierKeys.None) Send(sender, e);
    }

    private void OpenLive(object sender, RoutedEventArgs e)
    {
        if (job != null && streams.Count == 0) ShowStage("work");
        else LiveTab.IsSelected = true;
    }

    private void ShowLiveLink(string? text = null)
    {
        if (text != null) LiveSummary.Text = "실시간  ›  " + text;
        // The work view already shows the run.
        LiveLink.Visibility = LiveSummary.Text == "" || StageName == "work" && !streams.Keys.Any(k => k.StartsWith("activity:", StringComparison.Ordinal))
            ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowStreams()
    {
        ShowChatAgents();
        Feeds.ItemsSource = streams.Values.ToArray();
        LiveEmpty.Visibility = streams.Count == 0 && job == null ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void ToggleFeed(object sender, RoutedEventArgs e)
    {
        if (!Online) { Notice.Text = "공유하려면 다시 연결하세요."; return; }
        if (shared != null)
        {
            var previous = shared;
            shared = null;
            Share.Content = "현재 세션 응답 공유";
            await Request("Feed", previous.Agent, null);
            return;
        }
        if (Owner?.DataContext is not Session { Id: > 0 } session)
        {
            Notice.Text = "메인 창에서 공유할 세션을 선택하세요.";
            return;
        }
        if (!Confirm($"‘{session.Title}’ 세션의 최근 답변과 이후 답변이 현재 방에 실시간으로 표시됩니다. 공유할까요?")) return;
        shared = session;
        Share.Content = "응답 공유 중지";
        lastAnswer = null;
        ShareAnswer();
    }

    private async void ShareAnswer()
    {
        if (switching || shared is not { } session || sendingFeed || !Online) return;
        var text = session.Live.Length > 0 ? session.Live : session.Entries.LastOrDefault(x => x.Kind == "answer")?.Body ?? "응답 대기 중";
        if (text.Length > 16000)
        {
            int start = text.Length - 15999;
            if (char.IsLowSurrogate(text[start])) start++;
            text = "…" + text[start..];
        }
        if (text == lastAnswer) return;
        sendingFeed = true;
        if (await Request("Feed", session.Agent, text)) lastAnswer = text;
        sendingFeed = false;
    }

    internal void ShowRun(RunInfo? info)
    {
        job = info;
        RecoverRun.Visibility=info is {Status:"서버 재시작으로 중단됨",CardId:0,Agent:not null} && CanEdit
            ? Visibility.Visible : Visibility.Collapsed;
        ShowChatAgents();
        SandboxLabel.Text = image == null && Runner.Items.Count <= 1 ? "샌드박스 꺼짐" : "원격 샌드박스";
        JobStatus.Text = info == null ? image ?? "셸 비활성화" : $"{info.Author}  ·  {info.Status}  ·  {info.Agent ?? info.ShellImage ?? "Shell"}";
        Log.Text = info == null ? (image == null ? "관리자에게 샌드박스 설정을 확인해 달라고 요청하세요." :
            "Linux 셸에서 팀 파일 사본으로 실행합니다. 명령과 결과는 현재 방에 공유됩니다. 네트워크 연결은 차단됩니다.") :
            $"$ {info.Command}\n{info.Output}" + (info.Pending is { } ask ? $"\n{ask.Title}\n{ask.Detail}" : "");
        if (info?.Effort != null) JobStatus.Text += "  ·  추론 " + info.Effort;
        if (info?.Usage != null) JobStatus.Text += "  ·  " + info.Usage.Label;
        if (info?.CardId > 0) JobStatus.Text = $"작업 #{info.CardId}  ·  " + JobStatus.Text;
        if(info?.QueuedInstruction is string instruction) Log.Text+="\n추가 지시 전달 대기 · "+instruction;
        LiveRun.Visibility = info == null ? Visibility.Collapsed : Visibility.Visible;
        if (info != null)
        {
            LiveEmpty.Visibility = Visibility.Collapsed;
            LiveStatus.Text = JobStatus.Text + (info.Status == "완료" && info.Agent == null ? " · 종료 코드 0" : "");
            ShowLiveLink(LiveStatus.Text);
            LiveOutput.ScrollToEnd();
        }
        JobStatus.ToolTip = JobStatus.Text;
        ShowWork(info);
        UpdateBoard();
        Log.ScrollToEnd();
        RefreshStatus();
    }

    private void CommandKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || !Run.IsEnabled) return;
        e.Handled = true;
        StartRun(sender, e);
    }

    private async void StartRun(object sender, RoutedEventArgs e)
    {
        if (current == null || !Run.IsEnabled) return;
        if (Suggesting)
        {
            var idea = Command.Text.Trim();
            if (idea is "" or "ls -la") { Notice.Text = "AI에게 제안할 지시를 입력하세요."; return; }
            if (await Request("Suggest", idea))
            {
                if (Command.Text.Trim() == idea) Command.Clear();
                Notice.Text = "제안을 보냈습니다. 제어권자가 확인하면 AI에 전달됩니다.";
            }
            return;
        }
        if (job is { CanSteer: true } running)
        {
            var next=Command.Text;
            if (await Request("Direct", running.Id, next) && Command.Text==next) Command.Clear();
        }
        else if (Runner.SelectedIndex == 0) await Request("Start", Command.Text, current.Base.Name, current.Base.Revision);
        else if (Runner.SelectedItem is string agent && agent.StartsWith("Centaur · "))
        {
            var channel = activeChannel;
            var files = drafts.Values.Select(d => d.Base).ToArray();
            var command = Command.Text;
            if (!Confirm($"{RoomLabel.Text}의 공유 파일 전체, 접속자 이름, 최근 대화 12건, 서버 인증 시 이전 작업 보드 요약과 요청을 {agent}에 전송해 코딩, 빌드 및 테스트할까요? 작업 중 이 방에 새로 올라오는 대화도 전달됩니다. 검증 오류 로그를 에이전트로 보내 최대 2회 재시도하며 결과는 이 방에 공유됩니다.")) return;
            var permit = agent == "Centaur · Codex" && !command.Contains("/공동코딩") ? TeamConnection.CentaurPermit(Endpoint.Text) : null;
            if (permit != null && !Confirm("이번 작업에 내 Codex 로그인을 사용하시겠어요? 인증 정보가 로컬 K3s Centaur로 전달되어 샌드박스에 남을 수 있습니다. 아니요를 선택하면 서버 기본 인증으로 실행합니다.")) permit = null;
            if (await RunCentaur(channel, agent, command, null, files,permit) && InSpace(channel) && Command.Text == command) Command.Clear();
        }
        else if (Confirm("팀 파일과 요청이 서버의 AI 게이트웨이로 전달될 수 있습니다. 원격 에이전트를 실행할까요?") &&
            await Request("AgentRun", Runner.SelectedItem, Command.Text, current.Base.Name, current.Base.Revision)) Command.Clear();
    }

    private async void StopRun(object sender, RoutedEventArgs e) => await Request("Cancel");

    private bool Confirm(string text) => MessageBox.Show(this, text, Title, MessageBoxButton.YesNo,
        MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    internal bool CanLeave()
    {
        if (drafts.Values.Any(d => d.Dirty) && !Confirm("서버에 반영되지 않은 수정이 있습니다. 버리고 닫을까요?")) return false;
        return server == null || Confirm("로컬 팀 서버가 종료되고 다른 참여자의 연결 및 실행 중인 작업이 중단됩니다. 닫을까요?");
    }

    private void CheckClose(object? sender, CancelEventArgs e) => e.Cancel = !CanLeave();

    private async void End(object? sender, EventArgs e)
    {
        closed = true;
        notifications?.Dispose();
        SaveView();
        foreach (var pending in questions.Values.ToArray()) pending.Cancel();
        timer.Stop();
        await FinishDrafts();
        var shutdown = server == null ? Task.CompletedTask : TeamConnection.Stop(server);
        if (hub != null) await hub.DisposeAsync();
        await shutdown;
    }
}
