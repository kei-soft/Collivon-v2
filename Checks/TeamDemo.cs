using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Collivon;
using Collivon.Collaboration;
using Microsoft.AspNetCore.SignalR.Client;

internal sealed class TeamDemo(TeamWindow[] team)
{
    public static async Task Record()
    {
        var home = Directory.CreateTempSubdirectory("CollivonDemo-");
        try
        {
            var (server, address, key) = await TeamConnection.Host(home.FullName);
            try { await new TeamDemo([new(), new(), new()]).Play(address, key); }
            finally { await TeamConnection.Stop(server); }
        }
        finally { TestHome.Delete(home); }
    }

    async Task Play(string address, string key)
    {
        var lead = team[0];
        var dev = team[1];
        var qa = team[2];
        const string file = "delivery.sh";
        const string original = """
            # 주문 금액이 30,000원 이상이면 무료 배송
            fee() {
                if [ "$1" -gt 30000 ]; then echo 0; else echo 3000; fi
            }

            check() {
                actual=$(fee "$1")
                if [ "$actual" = "$2" ]; then
                    echo "PASS    $1 원    배송비 $actual 원"
                else
                    echo "FAIL    $1 원    배송비 $actual 원 (예상 $2 원)"
                    exit 1
                fi
            }

            check 30000 0
            """;
        const string extra = "check 29999 3000\ncheck 30001 0";
        const string command = "sh delivery.sh";

        foreach (var w in team)
        {
            w.ShowInTaskbar = w.ShowActivated = false;
            w.WindowStartupLocation = WindowStartupLocation.Manual;
            w.Left = w.Top = -20000;
            w.Width = 1216;
            w.Height = 932;
            w.Show();
            w.Endpoint.Text = address;
            w.Secret.Password = key;
            w.Nickname.Text = names[Array.IndexOf(team, w)];
            await w.Connect(false);
            if (!w.Workspace.IsEnabled) throw new Exception(w.Notice.Text);
            w.Command.Text = command;
        }
        await lead.AddPage(file, original.ReplaceLineEndings("\n"));
        await Wait(() => team.All(w => w.People.Items.Count == 3 && w.Documents.Items.Contains(file)));
        foreach (var w in team) w.Documents.SelectedItem = file;
        lead.People.SelectedItem = lead.People.Items.Cast<Member>().Single(m => m.Name == names[2]);
        lead.Code.CaretOffset = lead.Code.Text.Length;
        dev.Code.CaretOffset = dev.Code.Text.IndexOf("-gt", StringComparison.Ordinal);
        qa.Code.CaretOffset = qa.Code.Text.Length;
        await Wait(() => team.All(w => w.Locations.Text.Contains('·')));
        Capture(lead, "세 사람이 같은 대화방에서 배송비 코드를 엽니다", 2200);
        await Say(lead, "3만 원인데 배송비가 붙어요. 같이 볼까요?", "서연이 무료 배송 오류를 제보합니다");
        Click(lead.Give);
        await Wait(() => qa.Run.IsEnabled && team.All(w => w.Driver.Text.Contains("민서")));
        Capture(qa, "서연이 민서에게 샌드박스 실행 권한을 넘깁니다", 2000);
        Click(qa.Run);
        await Wait(() => team.All(w => w.JobStatus.Text.Contains("종료 코드 1") && w.Log.Text.Contains("FAIL")));
        Capture(qa, "30,000원 주문에 배송비 3,000원이 붙습니다", 2600);
        await Say(qa, "@지훈 3만 원일 때 실패해요. 전 앞뒤 금액도 테스트할게요.", "민서가 실행 결과를 공유하고 지훈을 부릅니다");
        await Say(dev, "‘초과’로 돼 있네요. ‘이상’으로 고칠게요.", "지훈이 비교 조건에서 원인을 찾습니다");
        dev.Code.Select(dev.Code.Text.IndexOf("-gt", StringComparison.Ordinal), 3);
        Capture(dev, "지훈은 비교 조건을, 민서는 테스트를 맡습니다", 1900);
        dev.Code.SelectedText = "-ge";
        qa.Code.AppendText("\n" + extra);
        qa.Code.CaretOffset = qa.Code.Text.Length;
        Capture(dev, "지훈이 -gt를 -ge로 바꿉니다", 1800);
        Capture(qa, "같은 시점에 민서는 29,999원과 30,001원을 추가합니다", 2200);
        var merged = original.ReplaceLineEndings("\n").Replace("-gt", "-ge") + "\n" + extra;
        await Wait(() => team.All(w => w.Code.Text == merged && w.Sync.Text.StartsWith("공유됨") && !w.Conflict.IsVisible));
        await Wait(() => team.All(w => w.Locations.Text.Contains('·')));
        Capture(lead, "서연의 화면에도 두 사람의 수정이 모두 반영됩니다", 2500);
        await Say(dev, "@민서 수정됐어요. 다시 돌려 주세요.", "지훈이 민서에게 재검증을 요청합니다");
        Click(qa.Run);
        await Wait(() => team.All(w => w.JobStatus.Text.Contains("완료") && w.Log.Text.Split("PASS").Length == 4));
        Capture(qa, "세 금액의 배송비가 모두 예상과 일치합니다", 2700);
        await Say(qa, "세 건 모두 통과했어요. 3만 원부터 무료예요.", "민서가 테스트 결과를 팀에 알립니다");
        await Say(lead, "제 화면에도 다 반영됐어요. 고마워요!", "서연이 함께 수정한 코드와 실행 결과를 확인합니다");
        if (team.Any(w => w.Chat.Items.Count != 6 || w.Code.Text != merged || w.Log.Text != qa.Log.Text))
            throw new Exception("Team views diverged");
        foreach (var w in team) w.Close();
        Export("Collivon-Team-Demo", false);
    }

    readonly DirectoryInfo folder = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "demo", Guid.NewGuid().ToString("N")));
    readonly List<object> steps = [];
    static readonly string[] names = ["서연", "지훈", "민서"];

    async Task Wait(Func<bool> ready)
    {
        for (int i = 0; i < 250 && !ready(); i++) await Task.Delay(60);
        if (!ready()) throw new Exception($"Scene {steps.Count}: {team[2].Notice.Text} {team[2].JobStatus.Text} {team[2].Log.Text}");
    }

    void Capture(TeamWindow view, string caption, int ms, Window? overlay = null)
    {
        var frames = team.Select(w => Convert.ToBase64String(Program.Snapshot(w == view && overlay != null ? overlay : w))).ToArray();
        steps.Add(new { view = Array.IndexOf(team, view), caption, ms, frames });
    }

    static void Click(Button button)
    {
        if (!button.IsEnabled) throw new Exception($"{button.Name} disabled");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    async Task Say(TeamWindow sender, string text, string caption)
    {
        sender.Message.Text = text;
        if (sender.Practice == null) Capture(sender, caption, 900);
        Click(sender.SendChat);
        await Wait(() => team.All(w => w.Chat.Items.Cast<Post>().LastOrDefault()?.Text == text));
        await Task.Delay(120);
        Capture(sender, caption, sender.Practice == null ? 2100 : 4000);
    }

    void Export(string name, bool pair)
    {
        var template = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Replay.html"));
        if (name == "Collivon-Accounts")
            template = template.Replace("세 사람의 배송비 오류 수정","계정 가입과 방 초대").Replace("배송비 오류 함께 고치기","세 명의 가입부터 방 초대와 공동 편집까지");
        if (pair)
        {
            var title = team[0].Practice!.Demo.Key switch {
                "planning" => "기획팀 · 신제품 출시 계획", "office" => "사무팀 · 회의록과 후속 업무", _ => "팀원 3명과 AI의 배송비 오류 수정" };
            template = template.Replace("세 사람의 배송비 오류 수정", title)
                .Replace("배송비 오류 함께 고치기", title)
                .Replace("WPF 시연 기록", team[0].Practice!.Demo.Key == "dev" ? "모의 AI 응답 · 실제 Docker 실행" : "WPF 시연 · 모의 AI 응답");
        }
        var path = Path.Combine(folder.FullName, name + ".html");
        File.WriteAllText(path, template.Replace("/*RECORDING*/null", JsonSerializer.Serialize(new { names, steps })));
        Console.WriteLine($"PASS: 3 WPF clients, {steps.Count} scenes. {path}");
    }

    public static async Task CheckMessenger(bool docker)
    {
        var home = Directory.CreateTempSubdirectory("CollivonMessenger-");
        try
        {
            var run = Messenger.Run(home.FullName);
            async Task Until(Func<bool> ready)
            {
                for (int i=0; i<200 && !ready() && !run.IsCompleted; i++) await Task.Delay(50);
                if (run.IsCompleted) await run;
                if (!ready()) throw new Exception("Messenger timeout " + Application.Current.Windows.OfType<MessengerLogin>().FirstOrDefault()?.Error.Text);
            }
            const string password = "1234";
            async Task<TeamWindow> Login(string name, bool admin, bool existing = false, string? loginId = null, string secret = password)
            {
                await Until(() => Application.Current.Windows.OfType<MessengerLogin>().Any());
                var login = Application.Current.Windows.OfType<MessengerLogin>().Single();
                if (existing != (login.Heading.Text == "로그인") || login.CodeArea.IsVisible) throw new Exception("Wrong form");
                if (login.NameArea.IsVisible == existing) throw new Exception("Signup name visibility");
                login.User.Text = loginId ?? (name switch { "서연" => "test01", "지훈" => "test02", _ => name });
                if (!existing && name != "민서") login.ProfileName.Text = name;
                if (admin || existing) Program.Render(login, Path.Combine(AppContext.BaseDirectory, existing ? "login" : "signup"));
                login.Pass.Password = "123";
                Click(login.Submit);
                if (!login.Error.Text.Contains("4자")) throw new Exception("Short password accepted");
                login.Pass.Password = secret;
                if (!existing && name == "지훈")
                {
                    login.ProfileName.Text = "서연";
                    Click(login.Submit);
                    await Until(() => login.Form.IsEnabled);
                    if (!login.Error.Text.Contains("중복")) throw new Exception("Duplicate name");
                    login.ProfileName.Text = name;
                }
                Click(login.Submit);
                await Until(() => !login.IsVisible);
                var chat = Application.Current.Windows.OfType<TeamWindow>().Single(w => w.ChatName == name);
                if ((chat.InviteMember.Visibility == Visibility.Visible) != admin || !chat.RoomSidebar.IsVisible) throw new Exception("Wrong permissions or layout");
                return chat;
            }
            try
            {
                var lead = await Login("서연",true);
                var choose = lead.Dispatcher.InvokeAsync(() =>
                {
                    var dialog = lead.OwnedWindows.Cast<Window>().Single(w => w.Title.StartsWith("방 만들기"));
                    try
                    {
                        var form = (StackPanel)((Border)dialog.Content).Child;
                        form.Children.OfType<TextBox>().Single().Text = "혼자 개발";
                        var create = form.Children.OfType<Button>().Single();
                        if (create.IsEnabled) throw new Exception("Empty room");
                        foreach (var choice in form.Children.OfType<StackPanel>().Single().Children.OfType<CheckBox>())
                        {
                            choice.IsChecked = true;
                            choice.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                        }
                        dialog.UpdateLayout();
                        Program.Render(dialog, Path.Combine(AppContext.BaseDirectory,"create-ai"));
                        Click(create);
                    }
                    finally { if (dialog.IsVisible) dialog.Close(); }
                }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                Click(lead.CreateRoom);
                await choose;
                await Until(() => lead.AgentMembers.Text.Contains("Codex") && lead.AgentMembers.Text.Contains("Claude"));
                var solo = (string)lead.Channels.SelectedItem;
                if (!solo.Contains("혼자 개발") || lead.People.Items.Count != 1) throw new Exception("Solo AI room");
                await lead.ConnectionHub.InvokeAsync("SetChatAgent", solo, "Claude", false);
                await Until(() => !lead.AgentMembers.Text.Contains("Claude"));
                await SelectRoom(lead, "general");
                await SelectRoom(lead, solo);
                if (lead.AgentMembers.Text != "Codex · 대기") throw new Exception("AI persistence");
                await lead.AskTeam(new("Claude", "@Claude 확인", solo, null, [new Collivon.Collaboration.Page("notes.md",1,"")], "", 0, null),
                    (_,_) => Task.FromResult("solo response"));
                await Until(() => lead.AgentMembers.Text.Contains("Claude · 완료"));
                await SelectRoom(lead, "general");
                if (lead.AgentMembers.Text != "") throw new Exception("AI list leaked");
                Console.WriteLine("PASS: AI-only room, remove, reopen and mention");

                Click(lead.InviteMember);
                var second = await Login("지훈",false);
                Click(lead.InviteMember);
                var third = await Login("민서",false);
                await Until(() => lead.People.Items.Count == 3);
                var report = await lead.ConnectionHub.InvokeAsync<Report>("Dashboard");
                if (!report.Accounts.Any(a => a.Name == "test01" && a.DisplayName == "서연") ||
                    !report.Accounts.Any(a => a.Name == "민서" && a.DisplayName == "민서")) throw new Exception("Profile mapping");
                Console.WriteLine("PASS: ID, display name, fallback and duplicate signup retry");
                lead.Activate();
                lead.Message.Focus();
                await Until(() => lead.Message.IsKeyboardFocusWithin);
                void Type(string text)
                {
                    lead.Message.Text = text;
                    lead.Message.CaretOffset = text.Length;
                }
                void Press(Key key)
                {
                    var e = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(lead.Message), 0, key)
                        { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                    lead.Message.RaiseEvent(e);
                    if (!e.Handled) throw new Exception($"Unhandled mention key {key}");
                }
                lead.UpdateLayout();
                var single = lead.Message.ActualHeight;
                Type("@지훈 첫 줄");
                lead.InsertChatLine();
                lead.Message.TextArea.PerformTextInput("@민서 두 번째 줄입니다. @Codex 검토 부탁해요.");
                if (lead.Message.Text != "@지훈 첫 줄\n@민서 두 번째 줄입니다. @Codex 검토 부탁해요.") throw new Exception("Line break: " + lead.Message.Text);
                await Task.Delay(180);
                lead.UpdateLayout();
                if (lead.Message.ActualHeight <= single) throw new Exception($"Message height {single} => {lead.Message.ActualHeight}");
                Program.Render(lead, Path.Combine(AppContext.BaseDirectory,"multiline"));
                Themes.Apply("Dark");
                await Task.Delay(150);
                Program.Render(lead, Path.Combine(AppContext.BaseDirectory,"multiline-dark"));
                Themes.Apply("Work");
                Type(new string('가', 250));
                await Task.Delay(150);
                if (lead.Message.ActualHeight <= single || lead.Message.ActualHeight > lead.Message.MaxHeight) throw new Exception("Wrap height " + lead.Message.ActualHeight);
                Type(new string('a', 2000));
                lead.InsertChatLine();
                if (lead.Message.Text.Length != 2000) throw new Exception("Message limit");
                Type("@Codex");
                lead.InsertChatLine();
                lead.Message.TextArea.PerformTextInput("코드 검토");
                if (TeamAssistant.Provider(lead.Message.Text) != "Codex" || TeamAssistant.Provider("@Claude\r\n검토") != "Claude"
                    || TeamAssistant.Provider("@Codex2 검토") != null) throw new Exception("Multiline AI routing");
                Type("name@example");
                await Task.Delay(120);
                if (lead.Message.ActualHeight > single + 1) throw new Exception("Message shrink");
                Console.WriteLine("PASS: multiline input, auto height, wrapping and message length");
                if (lead.MentionMenu.IsVisible) throw new Exception("Email triggered mentions");
                Type("@");
                await Until(() => lead.MentionMenu.IsVisible && lead.MentionList.Items.Count == 6);
                await Task.Delay(200);
                Program.Render(lead, Path.Combine(AppContext.BaseDirectory,"mentions"));
                Press(Key.Down);
                if (lead.MentionList.SelectedIndex != 1) throw new Exception("Mention selection");
                Press(Key.Escape);
                if (lead.MentionMenu.IsVisible || lead.Message.Text != "@") throw new Exception("Escape");
                Type("@민");
                lead.MentionList.UpdateLayout();
                var row = (ListBoxItem)lead.MentionList.ItemContainerGenerator.ContainerFromIndex(0);
                row.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                    { RoutedEvent = Mouse.PreviewMouseDownEvent });
                if (lead.Message.Text != "@민서 ") throw new Exception("Mouse mention");
                Type("확인 부탁해요 @지");
                Press(Key.Enter);
                if (lead.Message.Text != "확인 부탁해요 @지훈 " || lead.Chat.Items.Count != 0) throw new Exception("User mention");
                Type("오류 확인 @cl");
                Press(Key.Tab);
                if (lead.Message.Text.Trim() != "@Claude 오류 확인" || lead.MentionMenu.IsVisible) throw new Exception("Claude mention");
                Type("@cod");
                Press(Key.Enter);
                if (lead.Message.Text != "@Codex " || lead.Chat.Items.Count != 0) throw new Exception("Codex mention");
                lead.Message.Clear();
                Console.WriteLine("PASS: mentions, keyboard, AI routing, email");
                var ids = lead.People.Items.Cast<Member>().Where(m => m.Name != "서연").Select(m => m.Id).ToArray();
                var channel = await lead.ConnectionHub.InvokeAsync<string>("CreateAgentRoom", "기획팀", ids, new[] { "Codex", "Claude" });
                await Until(() => second.RoomInvite.IsVisible && third.RoomInvite.IsVisible);
                async Task SelectRoom(TeamWindow w, string target)
                {
                    w.RoomList.SelectedItem = target;
                    await Until(() => w.InSpace(target));
                }
                await SelectRoom(lead, channel);
                Click(second.RoomInvite);
                Click(third.RoomInvite);
                TeamWindow[] team = [lead, second, third];
                await Until(() => team.All(w => w.InSpace(channel) && w.People.Items.Count == 3));
                await Until(() => team.All(w => w.AgentMembers.Text.Contains("Codex") && w.AgentMembers.Text.Contains("Claude")));
                Program.Render(lead, Path.Combine(AppContext.BaseDirectory,"ai-group"));
                await lead.ConnectionHub.InvokeAsync("SetChatAgent",channel,"Claude",false);
                await Until(() => team.All(w => w.AgentMembers.Text == "Codex · 대기"));
                foreach (var w in team)
                {
                    if ((string?)w.RoomList.SelectedItem != channel) throw new Exception("Channel mismatch");
                    w.Message.Text = w.ChatName + "입니다.\n반갑습니다!";
                    if (w == lead) Press(Key.Enter);
                    else Click(w.SendChat);
                    await Until(() => team.All(t => t.Chat.Items.Count >= Array.IndexOf(team,w)+1));
                }
                if (!team.All(w => w.Chat.Items.Cast<Post>().Any(p => p.Text == "서연입니다.\n반갑습니다!")))
                    throw new Exception("Multiline delivery");
                await Task.Delay(300);
                Program.Render(lead,Path.Combine(AppContext.BaseDirectory,"chat"));
                lead.ShowStage("docs");
                if (!lead.DocumentsPanel.IsVisible) throw new Exception("Documents hidden");
                if (!lead.Run.IsEnabled) throw new Exception("Default sandbox unavailable");
                var admin = new AdminWindow(lead.ConnectionHub) { Owner = lead };
                admin.Show();
                await Until(() => admin.Users.Items.Count == 3);
                admin.Users.SelectedIndex = 1;
                admin.UpdateLayout();
                Program.Render(admin, Path.Combine(AppContext.BaseDirectory,"admin-profile"));
                admin.SandboxTab.IsSelected = true;
                await Until(() => admin.SandboxSwitch.IsEnabled);
                Program.Render(admin, Path.Combine(AppContext.BaseDirectory, "admin-sandbox"));
                try
                {
                    await second.ConnectionHub.InvokeAsync("SetSandbox",false);
                    throw new Exception("Editor switched sandbox");
                }
                catch (Microsoft.AspNetCore.SignalR.HubException) { }
                Click(admin.SandboxSwitch);
                await Until(() => !lead.Run.IsEnabled && admin.SandboxSwitch.IsEnabled);
                try
                {
                    await lead.ConnectionHub.InvokeAsync("Start","true","notes.md",1);
                    throw new Exception("Disabled shell still running");
                }
                catch (Microsoft.AspNetCore.SignalR.HubException) { }
                Click(admin.SandboxSwitch);
                await Until(() => lead.Run.IsEnabled && admin.SandboxSwitch.IsEnabled);
                admin.Close();
                lead.ShowStage("chat");
                await lead.AddPage("group.txt","group-data");
                await Until(() => third.Documents.Items.Contains("group.txt"));
                foreach (var w in team) await SelectRoom(w, "general");
                if (team.Any(w => w.Documents.Items.Contains("group.txt"))) throw new Exception("Group leaked into general");
                await lead.AddPage("project.txt","general-data");
                await Until(() => second.Documents.Items.Contains("project.txt"));
                await RoomChecks.Run(lead, second, third, SelectRoom, Until);
                var dm = await lead.ConnectionHub.InvokeAsync<string>("PrivateChat", "", new[]{ids[0]});
                var invited = second.ChatName == lead.People.Items.Cast<Member>().Single(m => m.Id == ids[0]).Name ? second : third;
                var outsider = invited == second ? third : second;
                await Until(() => lead.Channels.Items.Contains(dm) && invited.Channels.Items.Contains(dm));
                var dmSnapshot=new TaskCompletionSource<Welcome>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var listen=lead.ConnectionHub.On<Welcome>("Space",s=>dmSnapshot.TrySetResult(s));
                await SelectRoom(lead, dm);
                var dmId=(await dmSnapshot.Task.WaitAsync(TimeSpan.FromSeconds(4))).SpaceId;
                if(!lead.AttachButton.IsEnabled) throw new Exception("attach button");
                await lead.ConnectionHub.InvokeAsync("UploadFile",dmId,"공유 문서.docx",Office.Write("첨부 미리보기 확인",false),(string?)null);
                await Until(()=>invited.RoomList.Tag is Dictionary<string,int> counts && counts.GetValueOrDefault(dm)==1);
                if(((Dictionary<string,int>)outsider.RoomList.Tag).ContainsKey(dm)) throw new Exception("private unread leak");
                await lead.AddPage("private.txt", "members-only");
                await SelectRoom(invited, dm);
                await Until(() => invited.Documents.Items.Contains("private.txt"));
                invited.Activate();
                await Until(()=>!((Dictionary<string,int>)invited.RoomList.Tag).ContainsKey(dm));
                invited.UpdateLayout();
                var balloon=(ContentPresenter)invited.Chat.ItemContainerGenerator.ContainerFromIndex(0);
                var preview=(Button)invited.Chat.ItemTemplate.FindName("ShowFile",balloon);
                Program.Render(invited,Path.Combine(AppContext.BaseDirectory,"attachment-chat"));
                Click(preview);
                await Until(()=>invited.OwnedWindows.OfType<Window>().Any(w=>w.Title.StartsWith("미리보기")));
                var view=invited.OwnedWindows.OfType<Window>().First(w=>w.Title.StartsWith("미리보기"));
                if(((DockPanel)view.Content).Children.OfType<TextBox>().Single().Text!="첨부 미리보기 확인") throw new Exception("document preview");
                Program.Render(view,Path.Combine(AppContext.BaseDirectory,"attachment"));
                view.Close();
                var matches=await lead.ConnectionHub.InvokeAsync<SearchHit[]>("SearchRoom",dmId,"members-only");
                if(!matches.Any(h=>h.Kind=="파일" && h.Title=="private.txt")) throw new Exception("file search");
                Console.WriteLine("PASS: WPF private attachment preview, search and unread badge");
                try
                {
                    await outsider.ConnectionHub.InvokeAsync("OpenSpace", dm);
                    throw new Exception("Uninvited access");
                }
                catch (Microsoft.AspNetCore.SignalR.HubException) { }
                try
                {
                    await outsider.ConnectionHub.InvokeAsync("SetChatAgent",dm,"Claude",true);
                    throw new Exception("Outsider changed DM agents");
                }
                catch (Microsoft.AspNetCore.SignalR.HubException) { }
                if (outsider.Documents.Items.Contains("private.txt") || invited.Documents.Items.Contains("project.txt"))
                    throw new Exception("DM document leak");
                await invited.AskTeam(new("Codex", "@Codex DM", dm, null,
                    [new Collivon.Collaboration.Page("notes.md",1,"")], "", 0, null), (_,_) => Task.FromResult("DM response"));
                await Until(() => lead.AgentMembers.Text.Contains("Codex · 완료") && lead.Chat.Items.Cast<Post>().Any(p => p.Text == "DM response"));
                if (outsider.AgentMembers.Text != "" || outsider.Channels.Items.Contains(solo)) throw new Exception("Private agent leak");
                Program.Render(lead, Path.Combine(AppContext.BaseDirectory,"ai-dm"));
                Console.WriteLine("PASS: group AI presence and private DM replies");
                async Task DenyDelete(TeamWindow w, string name)
                {
                    try
                    {
                        await w.ConnectionHub.InvokeAsync("DeleteSpace", name);
                        throw new Exception("Unexpected delete " + name);
                    }
                    catch (Microsoft.AspNetCore.SignalR.HubException) { }
                }
                await DenyDelete(outsider,"general");
                await DenyDelete(invited,dm);
                if (lead.DeleteRoom.Visibility != Visibility.Visible || invited.DeleteRoom.Visibility == Visibility.Visible) throw new Exception("DM delete menu");
                await lead.ConnectionHub.InvokeAsync("DeleteSpace", dm);
                await Until(() => team.All(w => w.InSpace("general") && !w.Channels.Items.Contains(dm)));
                if (team.Any(w => !w.Documents.Items.Contains("project.txt"))) throw new Exception("General changed");
                const string tempRoom = "정리할방";
                invited.SelectPublicChannel(tempRoom);
                await Until(() => invited.InSpace(tempRoom) && outsider.Channels.Items.Contains(tempRoom));
                await SelectRoom(outsider, tempRoom);
                await invited.AddPage("erase.txt","temporary document");
                await invited.ConnectionHub.InvokeAsync("PostMessage","temporary chat",tempRoom,(string?)null);
                await Until(() => outsider.Chat.Items.Count == 1);
                if (invited.DeleteRoom.Visibility != Visibility.Visible || outsider.DeleteRoom.Visibility == Visibility.Visible) throw new Exception("Owner permissions");
                await DenyDelete(outsider, tempRoom);
                var delayed = new TaskCompletionSource<string>();
                var delayedAsk = outsider.AskTeam(new("Codex", "@Codex 늦은 답변", tempRoom, null,
                    [new Collivon.Collaboration.Page("notes.md",1,"")], "", 0, null), (_,_) => delayed.Task);
                await Until(() => invited.LiveSummary.Text.Contains("답변 작성 중"));
                await invited.ConnectionHub.InvokeAsync("DeleteSpace", tempRoom);
                await Until(() => team.All(w => w.InSpace("general") && !w.RoomList.Items.Contains(tempRoom)));
                try
                {
                    await invited.ConnectionHub.InvokeAsync("AgentPost","Codex","late answer",tempRoom,(string?)null);
                    throw new Exception("Deleted channel was reopened by AI");
                }
                catch (Microsoft.AspNetCore.SignalR.HubException) { }
                lead.SelectPublicChannel(tempRoom);
                await Until(() => lead.InSpace(tempRoom));
                delayed.SetResult("late answer");
                await delayedAsk;
                if ((await lead.ConnectionHub.InvokeAsync<Post[]>("Earlier",(string?)null)).Length != 0 ||
                    lead.Chat.Items.Count != 0 || lead.Documents.Items.Contains("erase.txt")) throw new Exception("Recreated room leak");
                await lead.ConnectionHub.InvokeAsync("DeleteSpace", tempRoom);
                await Until(() => team.All(w => w.InSpace("general") && !w.Channels.Items.Contains(tempRoom)));
                Console.WriteLine("PASS: delete DM and public rooms, permissions, fallback and clean recreation");
                lead.Channels.Items.Add("memo");
                await SelectRoom(lead, "memo");
                await Until(() => invited.Channels.Items.Contains("memo"));
                await SelectRoom(invited, "memo");
                await lead.AddPage("memo.txt", "memo-data");
                int wrongRoom = 0;
                using var monitor = outsider.ConnectionHub.On<Post>("Chat", post =>
                {
                    if (post.Channel == "memo" || post.Channel == dm) Interlocked.Increment(ref wrongRoom);
                });
                var answer = new TaskCompletionSource<string>();
                var pending = lead.AskTeam(new("Codex", "@Codex /수정 확인", "memo", null,
                    [new Collivon.Collaboration.Page("memo.txt",1,"memo-data")], "", 1, null), (_,_) => answer.Task);
                await Until(() => invited.LiveSummary.Text.Contains("수정안 작성 중") && invited.AgentMembers.Text.Contains("Codex · 작업 중"));
                if (outsider.Feeds.Items.Count != 0) throw new Exception("Activity escaped memo");
                await SelectRoom(lead,"general");
                answer.SetResult("""{"summary":"memo-only","files":[{"name":"memo.txt","text":"updated"}]}""");
                await pending;
                await Until(() => invited.cards.Count == 1 && invited.Chat.Items.Cast<Post>().Any(p => p.Text == "memo-only"));
                if (wrongRoom != 0 || lead.Feeds.Items.Count != 0 || lead.cards.Count != 0 || lead.Chat.Items.Cast<Post>().Any(p => p.Channel == "memo"))
                    throw new Exception("Late AI result in wrong room");
                invited.ShowStage("docs");
                Themes.Apply("Dark");
                await Task.Delay(180);
                Program.Render(invited, Path.Combine(AppContext.BaseDirectory, "room-memo"));
                invited.ShowStage("chat");
                Themes.Apply("Work");
                await SelectRoom(invited, "general");
                await Until(() => lead.People.Items.Count == 3);
                if (!lead.Run.IsEnabled)
                {
                    var driver = team.Single(w => w.Run.IsEnabled);
                    var id = driver.People.Items.Cast<Member>().Single(m => m.Name == "서연").Id;
                    await driver.ConnectionHub.InvokeAsync("Transfer",id);
                    await Until(() => lead.Run.IsEnabled);
                }
                var reply = new TaskCompletionSource<string>();
                var asking = lead.AskTeam(new("Codex", "@Codex 테스트", "general", null,
                    [new Collivon.Collaboration.Page("notes.md",1,"")], "", 0, null), (_,_) => reply.Task);
                await Until(() => team.All(w => w.Feeds.Items.OfType<SessionFeed>().Any(f => f.Text.Contains("답변 작성 중"))));
                reply.SetResult("테스트 답변");
                await asking;
                await Until(() => team.All(w => w.LiveSummary.Text.Contains("완료")));
                if (docker)
                {
                    foreach (var w in team) Click(w.LiveLink);
                    lead.Command.Text = Environment.GetEnvironmentVariable("COLLIVON_SANDBOX_IMAGE") == "python:3.13-alpine"
                        ? "echo 'print(12345)' > check.py && python -m py_compile check.py && echo verified && python check.py && echo Hello-Collivon"
                        : "printf 'echo Hello-Collivon\\n' > check.sh && sh -n check.sh && echo verified && sh check.sh";
                    Click(lead.Run);
                    await Until(() => team.All(w => w.LiveStatus.Text.Contains("종료 코드 0") &&
                        w.LiveOutput.Text.Contains("\nverified") && w.LiveOutput.Text.TrimEnd().EndsWith("Hello-Collivon")));
                    await Task.Delay(160);
                    Program.Render(second,Path.Combine(AppContext.BaseDirectory,"live-sandbox"));
                    lead.Command.Text = "exit 7";
                    Click(lead.Run);
                    await Until(() => team.All(w => w.LiveStatus.Text.Contains("종료 코드 7")));
                    lead.Command.Text = "echo active; sleep 20";
                    Click(lead.Run);
                    await Until(() => team.All(w => w.LiveStatus.Text.Contains("실행 중") && w.Log.Text.Contains("\nactive")));
                    await lead.ConnectionHub.InvokeAsync("SetSandbox",false);
                    await Until(() => team.All(w => w.LiveStatus.Text.Contains("중지됨")));
                    var history = await third.ConnectionHub.InvokeAsync<RunInfo[]>("Runs");
                    if (history.Length != 3 || !history.Last().Output.Contains("Hello-Collivon")) throw new Exception("Run history");
                }
                foreach (var w in team)
                {
                    w.ConversationTabs.SelectedIndex = 0;
                    await SelectRoom(w, channel);
                    if (w.Feeds.Items.Count > 0 || w.LiveRun.IsVisible || w.cards.Count != 0 ||
                        !w.Documents.Items.Contains("group.txt") || (await w.ConnectionHub.InvokeAsync<RunInfo[]>("Runs")).Length != 0)
                        throw new Exception("Room state leak");
                }
                async Task DenyProfile(string? target, string name, string current, string next)
                {
                    try { await third.UpdateProfile(target, name, current, next); throw new Exception("Invalid profile change"); }
                    catch (Microsoft.AspNetCore.SignalR.HubException) { }
                }
                await DenyProfile("test02", "가짜", password, "5432");
                await DenyProfile(null, "민준", "nope", "5432");
                await DenyProfile(null, "민준", password, "123");
                await DenyProfile(null, "서연", password, "5432");
                var edit = third.Dispatcher.InvokeAsync(async () =>
                {
                    var profile = third.OwnedWindows.OfType<ProfileWindow>().Single();
                    try
                    {
                        profile.ProfileName.Text = "민준";
                        Program.Render(profile,Path.Combine(AppContext.BaseDirectory,"profile"));
                        profile.Current.Password = password;
                        profile.Next.Password = "5432";
                        Click(profile.Save);
                        if (!profile.Error.Text.Contains("일치")) throw new Exception("Password confirmation");
                        profile.Confirm.Password = "5432";
                        Click(profile.Save);
                        await Until(() => profile.Form.IsEnabled);
                        if (profile.IsVisible) throw new Exception("Profile save: " + profile.Error.Text);
                    }
                    finally { if (profile.IsVisible) profile.Close(); }
                }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                Click(third.MyProfile);
                await (await edit);
                await Until(() => third.ChatName == "민준" && lead.People.Items.Cast<Member>().Any(m => m.Name == "민준"));
                if (!third.Chat.Items.Cast<Post>().Any(p => p.Author == "민서" && p.Mine)) throw new Exception("Old post ownership");
                try { await TeamConnection.Login(lead.Endpoint.Text, new("민서", password, null)); throw new Exception("Old password accepted"); }
                catch (IOException) { }
                await lead.UpdateProfile("test02", "지훈님", password, "");
                await Until(() => second.ChatName == "지훈님");
                await DenyProfile(null, "지훈", "5432", "");
                await lead.UpdateProfile("test02", "지훈", password, "");
                await Until(() => second.ChatName == "지훈");
                Console.WriteLine("PASS: current password, confirmation, role checks, name history and password rotation");
                lead.Close();
                await Messenger.Run(home.FullName);
                await Messenger.Run(home.FullName);
                await Until(() => Application.Current.Windows.OfType<MessengerLogin>().Count() == 2);
                foreach (var w in Application.Current.Windows.OfType<MessengerLogin>().ToArray()) w.Close();
                await Until(() => second.People.Items.Count == 2);
                second.Message.Text = "연결 유지";
                Click(second.SendChat);
                await Until(() => third.Chat.Items.Count == 4);
                Click(third.SignOut);
                var renamed = await Login("민준", false, true, "민서", "5432");
                await SelectRoom(renamed, channel);
                if (!renamed.Chat.Items.Cast<Post>().Any(p => p.Author == "민서" && p.Mine)) throw new Exception("Rejoined post ownership");
                if (docker)
                {
                    foreach (var w in Application.Current.Windows.Cast<Window>().ToArray()) w.Close();
                    await run.WaitAsync(TimeSpan.FromSeconds(15));
                    run = Messenger.Run(home.FullName);
                    var reopened = await Login("서연",true,true);
                    if (!reopened.Channels.Items.Contains(solo) || !reopened.Channels.Items.Contains(channel))
                        throw new Exception("Account membership lost");
                    if (reopened.Run.IsEnabled || !reopened.LiveStatus.Text.Contains("중지됨"))
                        throw new Exception("Sandbox settings or results lost after restart");
                    if (reopened.Channels.Items.Contains(dm) || reopened.Channels.Items.Contains(tempRoom))
                        throw new Exception("Deleted rooms returned");
                    await SelectRoom(reopened, "memo");
                    await reopened.UpdateProfile("test02", "지훈", password, "8765");
                    await TeamConnection.Login(reopened.Endpoint.Text, new("test02", "8765", null));
                    Console.WriteLine("PASS: administrator reset");
                    if (reopened.cards.Count != 1 || !reopened.Documents.Items.Contains("memo.txt"))
                        throw new Exception("Room persistence");
                }
                Console.WriteLine("Messenger OK");
            }
            finally
            {
                foreach (var w in Application.Current.Windows.Cast<Window>().ToArray()) w.Close();
                await run.WaitAsync(TimeSpan.FromSeconds(15));
            }
        }
        finally { TestHome.Delete(home); }
    }

    public static async Task RecordAccounts()
    {
        var home = Directory.CreateTempSubdirectory("CollivonAccounts-");
        try
        {
            using var settings = new Store(Path.Combine(home.FullName,"settings.db"));
            Themes.Apply("Work");
            var run = AccountRoom.Run(home.FullName,settings);
            TeamWindow[] windows = [];
            try
            {
                for (var i=0; i<150 && !run.IsCompleted; i++)
                {
                    await Task.Delay(100);
                    windows = Application.Current.Windows.OfType<TeamWindow>().OrderBy(w => w.Title).ToArray();
                    if (windows.Length == 3) break;
                }
                if (run.IsCompleted) await run;
                if (windows.Length != 3) throw new Exception("Three account windows required");
                var demo = new TeamDemo(windows);
                var lead = windows[0];
                var dev = windows[1];
                var qa = windows[2];
                foreach(var w in windows) { w.Left=w.Top=-20000; w.Width=1260; w.Height=880; }
                async Task Scene(TeamWindow w,string caption,Window? overlay=null)
                {
                    await Task.Delay(200);
                    demo.Capture(w,caption,4200,overlay);
                }
                for (int i=0;i<3;i++)
                {
                    var w = windows[i];
                    var password = Guid.NewGuid().ToString("N");
                    w.Nickname.Text = names[i];
                    w.Password.Password = password;
                    if (i > 0) w.Secret.Password = await lead.ConnectionHub.InvokeAsync<string>("Invite","editor");
                    await Scene(w, i==0 ? "첫 창에서 이름과 4자 이상의 암호를 입력하고 관리자 가입을 누릅니다." :
                        $"{names[i]}의 이름과 암호, 새로 발급한 1회용 가입 코드를 입력하고 회원가입을 누릅니다.");
                    Click(w.RegisterButton);
                    await demo.Wait(()=>w.Login.IsEnabled);
                    if (!w.AccountHelp.Text.Contains("가입 완료")) throw new Exception(w.AccountHelp.Text);
                    w.Password.Password = password;
                    if(i<2) await Scene(w,"가입 코드를 비우고 같은 암호를 다시 입력해 로그인합니다.");
                    Click(w.JoinButton);
                    await demo.Wait(()=>w.Workspace.IsEnabled && w.Login.Visibility == Visibility.Collapsed);
                    if((w.Manage.Visibility == Visibility.Visible) != (i==0)) throw new Exception("Unexpected admin access");
                    if (i==0)
                    {
                        await Scene(lead,"서연만 오른쪽 위에 관리자 버튼이 보입니다.");
                        var admin = new AdminWindow(lead.ConnectionHub) { Owner=lead,Width=950 };
                        admin.Show();
                        await demo.Wait(()=>admin.Users.Items.Count==1);
                        admin.Role.SelectedItem="editor";
                        await Scene(lead,"계정과 초대에서 editor를 선택합니다. 한 명씩 초대 코드를 발급해 사용합니다.",admin);
                        admin.Close();
                    }
                }
                await demo.Wait(()=>windows.All(w=>w.People.Items.Count==3));
                await Scene(lead,"세 명이 로그인했습니다. 서연이 채팅 위 방 만들기를 누릅니다.");
                var pick = new System.Windows.Threading.DispatcherTimer { Interval=TimeSpan.FromMilliseconds(300) };
                pick.Tick += (_,_) =>
                {
                    pick.Stop();
                    var dialog = lead.OwnedWindows.OfType<Window>().Single();
                    var form = (StackPanel)((Border)dialog.Content).Child;
                    form.Children.OfType<TextBox>().Single().Text="신제품 출시";
                    form.Children.OfType<ListBox>().Single().SelectAll();
                    dialog.UpdateLayout();
                    demo.Capture(lead,"지훈과 민서를 모두 선택하고 방 이름을 쓴 뒤 방 만들고 초대를 누릅니다.",4800,dialog);
                    Click(form.Children.OfType<Button>().Single());
                };
                pick.Start();
                Click(lead.CreateRoom);
                await demo.Wait(()=>dev.RoomInvite.IsVisible && qa.RoomInvite.IsVisible);
                await Scene(dev,"지훈이 채팅 위의 초대받은 방 열기를 누릅니다.");
                Click(dev.RoomInvite);
                await Scene(qa,"민서도 초대받은 방 열기를 누릅니다.");
                Click(qa.RoomInvite);
                await demo.Wait(()=>windows.All(w=>w.Channels.SelectedItem is string name && name.Contains("신제품 출시") && w.InSpace(name)));
                await lead.AddPage("출시계획.txt","신제품 출시 회의\n\n목표 · 예약 주문 300건\n");
                await demo.Wait(()=>windows.All(w=>w.Documents.Items.Contains("출시계획.txt")));
                foreach(var w in windows) w.Documents.SelectedItem="출시계획.txt";
                await demo.Say(lead,"지훈 님은 일정, 민서 님은 예산을 적어 주세요.","서연이 팀 문서를 만들고 방에서 업무를 나눕니다.");
                dev.Code.AppendText("지훈 · 다음 주 월요일 예약 판매 시작\n");
                await demo.Wait(()=>windows.All(w=>w.Sync.Text.Contains("v2")));
                await demo.Say(dev,"예약 판매 일정을 추가했어요.","지훈이 문서에 일정을 추가하면 다른 두 창에도 반영됩니다.");
                qa.Code.AppendText("민서 · 홍보 예산 300만 원\n");
                await demo.Wait(()=>windows.All(w=>w.Sync.Text.Contains("v3") && w.Code.Text==dev.Code.Text));
                await demo.Say(qa,"예산까지 반영했습니다.","민서가 예산을 적고 같은 방에서 결과를 알립니다.");
                await Scene(lead,"세 창에 대화 3건과 같은 문서 v3가 보입니다. 문서는 팀 전체에 공유됩니다.");
                if (windows.Any(w=>w.Chat.Items.Count!=3)) throw new Exception("Chat sync");
                demo.Export("Collivon-Accounts",false);
            }
            finally
            {
                foreach(var w in windows) w.Close();
                await run.WaitAsync(TimeSpan.FromSeconds(15));
            }
        }
        finally { TestHome.Delete(home); }
    }

    public static async Task RecordPair(TeamWindow[] windows)
    {
        var team = names.Select(name => windows.Single(w => w.Nickname.Text == name)).ToArray();
        var demo = new TeamDemo(team);
        var lead = team[0];
        var dev = team[1];
        var qa = team[2];
        foreach (var w in team)
        {
            w.Width = 1260;
            w.Height = 940;
            w.Left = w.Top = -20000;
        }
        async Task Scene(TeamWindow w, string caption, Window? overlay = null)
        {
            await Task.Delay(180);
            demo.Capture(w, caption, 4000, overlay);
        }
        var sample = new Button();
        sample.Click += lead.SamplePair;
        var scenario = lead.Practice!.Demo;
        if (scenario.Key != "dev")
        {
            await Scene(lead, "서연이 팀 문서와 담당자별 마감일을 확인합니다.");
            await demo.Say(dev, scenario.Key == "planning" ? "광고비와 체험단 예산을 나눠 봅시다." : "배송 문의 비중과 목표를 확인해 주세요.", "지훈이 검토할 사항을 팀에 알립니다.");
            Click(sample);
            await demo.Wait(() => lead.Chat.Items.Count >= 5);
            await Scene(lead, "모의 AI 협업으로 실행 계획과 위험 검토를 동시에 시작합니다.");
            await demo.Wait(() => lead.Chat.Items.Count >= 7);
            await Scene(dev, "Codex와 Claude의 분석을 세 사람이 함께 확인합니다.");
            await demo.Wait(() => team.All(w => w.cards.Count == 3));
            var pending = qa.cards.Values.Single(c => c.Files == 1);
            Click(qa.BoardButton);
            var panel = qa.board!;
            panel.ShowCard(pending);
            Themes.Apply("Dark");
            await Task.Delay(220);
            if (team.Append<Window>(panel).Any(w => w.Background is not System.Windows.Media.SolidColorBrush { Color.R: < 50 }))
                throw new Exception("Team dark theme");
            Program.Render(lead,Path.Combine(AppContext.BaseDirectory,"team-dark"));
            Program.Render(panel,Path.Combine(AppContext.BaseDirectory,"board-dark"));
            Themes.Apply("Work");
            await Task.Delay(120);
            if (team.Append<Window>(panel).Any(w => w.Background is not System.Windows.Media.SolidColorBrush { Color.R: 255 }))
                throw new Exception("Team light theme");
            await Scene(qa, "민서가 검토 열에 올라온 통합 보고서를 선택합니다.",panel);
            var proposed = (await qa.ConnectionHub.InvokeAsync<Collivon.Collaboration.Page[]>("Changes",pending.Id,pending.Version)).Single();
            if (team.Any(w => w.Documents.Items.Contains(proposed.Name)) || !proposed.Text.Contains(scenario.Report))
                throw new Exception("Unexpected report before acceptance");
            var preview = qa.PreviewChange(pending,proposed,panel);
            preview.Show();
            await Scene(qa, "비교 후 반영에서 새 문서를 검토하고 승인합니다.",preview);
            preview.Close();
            foreach (var file in await qa.ConnectionHub.InvokeAsync<Collivon.Collaboration.Page[]>("DecideCard",pending.Id,pending.Version,true))
                qa.Receive(file);
            panel.Close();
            await demo.Wait(() => team.All(w => w.Documents.Items.Contains(proposed.Name) && w.cards[pending.Id].Stage == "완료"));
            foreach (var w in team) w.Documents.SelectedItem = proposed.Name;
            await Scene(qa, "승인된 보고서가 세 창의 파일 목록에 추가됩니다.");
            dev.Code.AppendText("\n\n다음 점검 · 금요일 오전 10시");
            await demo.Wait(() => team.All(w => w.Sync.Text.Contains("v2") && w.Code.Text == dev.Code.Text));
            await Scene(dev, "지훈이 다음 점검 일정을 추가합니다. 세 사람에게 바로 반영됩니다.");
            await demo.Say(lead, "금요일 일정 확인했어요. 공유 문서를 저장하겠습니다.", "업무 문서에서 Word, Excel 또는 PDF로 내보낼 수 있습니다.");
            demo.Export(scenario.Key == "planning" ? "Collivon-Planning" : "Collivon-Office",true);
            return;
        }
        await Scene(lead, "서연이 실행을 눌러 배송비 테스트 세 건을 돌립니다.");
        Click(lead.Run);
        await demo.Wait(() => team.All(w => w.JobStatus.Text.Contains("종료 코드 1") && w.Log.Text.Contains("FAIL  30000")));
        await Scene(qa, "민서도 같은 로그를 봅니다. 딱 3만 원일 때만 배송비가 붙습니다.");
        await demo.Say(dev, "3만 원은 무료여야 해요. AI에게 수정을 맡겨 볼까요?", "지훈이 팀 채팅으로 수정을 제안합니다.");
        Click(sample);
        await demo.Wait(() => lead.Chat.Items.Count >= 3);
        await Scene(lead, "서연이 분석을 요청합니다. 외부 전송 없이 예시 답변을 받습니다.");
        await demo.Wait(() => dev.Chat.Items.Cast<Post>().Any(p => p.Author == "Codex" && p.Text.Contains("-ge")));
        await Scene(dev, "Codex가 초과를 이상으로 바꾸는 변경안을 제시합니다.");
        await demo.Wait(() => sample.IsEnabled && team.All(w => w.cards.Count == 1 && w.Chat.Items.Count >= 7));
        var card = lead.cards.Values.Single();
        if (card.Stage != "검토" || !card.Detail.Contains("Claude 리뷰") || !card.Detail.Contains("세 테스트"))
            throw new Exception("Missing review");
        lead.People.SelectedItem = lead.People.Items.Cast<Member>().Single(m => m.Name == "민서");
        await Scene(lead, "Claude의 검토가 끝나면 서연이 민서를 선택하고 제어권 인계를 누릅니다.");
        Click(lead.Give);
        await demo.Wait(() => qa.Run.IsEnabled && !lead.Run.IsEnabled);
        Click(qa.BoardButton);
        var board = qa.board!;
        board.ShowCard(card);
        if (!board.Try.IsEnabled || board.Command.Text != "sh delivery.sh") throw new Exception("QA test disabled");
        await Scene(qa, "민서가 검토 열의 카드를 선택하고 변경안 테스트를 누릅니다.", board);
        await qa.ConnectionHub.InvokeAsync("TryCard", card.Id, card.Version, board.Command.Text);
        board.Close();
        bool Passed(TeamWindow w) => w.JobStatus.Text.Contains("완료") && w.Log.Text.Split("PASS").Length == 4;
        await demo.Wait(() => team.All(w => Passed(w) && w.JobStatus.Text.Contains("작업 #")));
        if (team.Any(w => !w.Code.Text.Contains("-gt 30000"))) throw new Exception("Trial changed team files");
        await Scene(qa, "사본에서 세 건 모두 통과했습니다. 팀 파일은 여전히 v1입니다.");
        await demo.Say(qa, "@지훈 사본에서 모두 통과했어요. 비교 후 반영해 주세요.", "민서가 검증 결과를 공유합니다.");
        Click(dev.BoardButton);
        var review = dev.board!;
        review.ShowCard(card);
        if (!review.Apply.IsEnabled || review.Try.IsEnabled) throw new Exception("Unexpected reviewer controls");
        await Scene(dev, "지훈이 작업 보드에서 같은 카드를 열고 비교 후 반영을 누릅니다.", review);
        var edits = await dev.ConnectionHub.InvokeAsync<Collivon.Collaboration.Page[]>("Changes", card.Id, card.Version);
        var diff = dev.PreviewChange(card, edits.Single(), review);
        diff.Show();
        await Scene(dev, "지훈이 -gt와 -ge의 차이를 확인하고 창을 닫은 뒤 ‘예’를 누릅니다.", diff);
        diff.Close();
        foreach (var file in await dev.ConnectionHub.InvokeAsync<Collivon.Collaboration.Page[]>("DecideCard", card.Id, card.Version, true))
            dev.Receive(file);
        await demo.Wait(() => team.All(w => w.Sync.Text.Contains("v2") && w.Code.Text.Contains("-ge 30000") && w.cards[card.Id].Stage == "완료"));
        review.ShowCard(dev.cards[card.Id]);
        await Scene(dev, "카드가 완료로 이동하고 세 창에 v2가 공유됩니다.", review);
        review.Close();
        Click(qa.Run);
        await demo.Wait(() => team.All(w => Passed(w) && !w.JobStatus.Text.Contains("작업 #")));
        await Scene(qa, "민서가 반영된 팀 파일을 다시 실행합니다. 세 건 모두 통과합니다.");
        await demo.Say(lead, "3만 원부터 무료 배송, 확인했어요. 수고하셨습니다!", "서연이 결과를 확인합니다. 시연 저장을 누르면 다음에 이어갈 수 있습니다.");
        Click(sample);
        if (!lead.Notice.Text.Contains("원본") || !sample.IsEnabled) throw new Exception("Sample ran on changed file");
        demo.Export("Collivon-AI-Demo", true);
    }
}
