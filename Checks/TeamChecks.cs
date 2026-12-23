using System.IO;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Collivon;
using Page = Collivon.Collaboration.Page;
using Collivon.Collaboration;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;

internal static class TeamChecks
{
    static void Expect(bool ok, string detail)
    {
        if (!ok) throw new Exception(detail);
    }

    internal static async Task Practice(bool docker, bool record, string scenario = "dev")
    {
        Expect(record || Environment.GetEnvironmentVariable("OPENAI_BASE_URL")?.StartsWith("http://127.0.0.1:") == true
            && Environment.GetEnvironmentVariable("CODEX_HOME") == Environment.CurrentDirectory, "Use loopback.py");
        var run = TeamPractice.Run(start =>
        {
            if (record) throw new IOException("Unexpected AI call in sample");
            var url = Environment.GetEnvironmentVariable("OPENAI_BASE_URL");
            foreach (var arg in new[] { "-c", "model_provider=\"mock\"", "-c",
                $"model_providers.mock={{name=\"Loopback\",base_url=\"{url}\",wire_api=\"responses\"}}", "-m", "gpt-5" })
                start.ArgumentList.Add(arg);
        },scenario);
        TeamWindow[] windows = [];
        try
        {
            for (int i = 0; i < 150 && !run.IsCompleted; i++)
            {
                await Task.Delay(100);
                windows = Application.Current.Windows.OfType<TeamWindow>().ToArray();
                if (windows.Length == 3 && windows.All(w => w.IsVisible && w.People.Items.Count == 4)) break;
            }
            if (run.IsCompleted) await run;
            Expect(windows.Length == 3 && windows.All(w => w.People.Items.Count == 4 && w.Code.Text == w.Practice!.Demo.Input), "practice room");
            if (record) { await TeamDemo.RecordPair(windows); return; }
            var lead = windows.Single(w => w.Nickname.Text == "서연");
            var qa = windows.Single(w => w.Nickname.Text == "민서");
            ((Button)lead.PracticeBar.Children[2]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            qa.Message.Text = "private-test-chat";
            qa.SendChat.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (int i = 0; i < 50 && windows.Any(w => w.Chat.Items.Count == 0); i++) await Task.Delay(50);
            Expect(windows.All(w => w.Chat.Items.Count == 1) && TeamAssistant.Provider("팀원 @Codex 확인") == null, "ordinary chat");
            Expect(TeamAssistant.Provider(lead.Message.Text) == "Codex", "mention");
            Page[] files = [new Page(TeamPractice.FileName, 1, lead.Code.Text)];
            Task<string> LocalFixture(string provider,string prompt) => LocalCliFixture.Query(provider,prompt,lead.Practice?.Configure,CancellationToken.None);
            await lead.AskTeam(new("Codex",lead.Message.Text,"general",null,files,"",0,null),LocalFixture);
            for (int i = 0; i < 50 && windows.Any(w => w.Chat.Items.Count < 4); i++) await Task.Delay(50);
            Expect(windows.All(w => w.Chat.Items.Cast<Post>().Last() is { Author: "Codex", Text: "local-ok" }),
                lead.Notice.Text + " " + lead.Chat.Items.Cast<Post>().Last().Text);
            Program.Render(lead, Path.Combine(AppContext.BaseDirectory, "practice"));
            Console.WriteLine("PASS: three practice windows, ordinary chat, Codex CLI reply on all clients");
            await lead.AskTeam(new("Codex","@Codex /협업 pair-practice","general",null,files,"history-visible",2,
                docker ? "cat review.txt" : null),LocalFixture);
            for (int i=0; i<50 && windows.Any(w => w.cards.Count != 1); i++) await Task.Delay(50);
            Expect(windows.All(w => w.cards.Count == 1 && w.cards.Values.Single().Detail.Contains("approved-in-review")),
                "pair proposal " + lead.Notice.Text);
            Expect(!lead.Documents.Items.Contains("review.txt"), "no silent writes");
            var card = lead.cards.Values.Single();
            if (docker)
            {
                for (int i=0; i<160 && !windows.All(w=>w.JobStatus.Text.Contains("완료")); i++) await Task.Delay(100);
                Expect(windows.All(w=>w.Log.Text.Contains("corrected-by-agent") && !w.Documents.Items.Contains("review.txt")), "AI proposal trial");
            }
            await qa.ConnectionHub.InvokeAsync("DecideCard",card.Id,card.Version,false);
            Console.WriteLine("PASS: Codex change, independent Claude review and team rejection");
            await lead.AskTeam(new("Codex","@Codex /병렬 parallel-practice","general",null,files,"",3,null),LocalFixture);
            for (int i=0; i<60 && windows.Any(w=>w.cards.Count != 2); i++) await Task.Delay(50);
            Expect(windows.All(w => w.cards.Count == 2),"parallel report " + lead.Notice.Text);
            var report = qa.cards.Values.Single(c=>c.Files>0);
            var document = (await qa.ConnectionHub.InvokeAsync<Page[]>("Changes",report.Id,report.Version)).Single();
            Expect(document.Text == "parallel-report" && !lead.Documents.Items.Contains(document.Name), "report synthesis");
            await qa.ConnectionHub.InvokeAsync("DecideCard",report.Id,report.Version,false);
            Console.WriteLine("PASS: parallel CLI plan and risk analysis, combined report awaits approval");
            if (docker)
            {
                lead.People.SelectedItem = lead.People.Items.Cast<Member>().Single(m => m.Name == "민서");
                lead.Give.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                for (int i = 0; i < 80 && !qa.Run.IsEnabled; i++) await Task.Delay(50);
                Expect(qa.Run.IsEnabled && !lead.Run.IsEnabled, "QA control");
                qa.Run.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                for (int i = 0; i < 200 && !windows.All(w => w.JobStatus.Text.Contains("종료 코드 1")); i++) await Task.Delay(80);
                Expect(windows.All(w => w.Log.Text.Contains("FAIL  30000")), qa.Log.Text);
                var dev = windows.Single(w => w.Nickname.Text == "지훈");
                dev.Code.Text = dev.Code.Text.Replace("-gt", "-ge");
                for (int i = 0; i < 80 && !windows.All(w => w.Sync.Text.Contains("v2")); i++) await Task.Delay(50);
                Expect(windows.All(w => w.Code.Text.Contains("-ge") && w.Sync.Text.Contains("v2")), "team correction");
                qa.Run.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                for (int i = 0; i < 200 && !windows.All(w => w.JobStatus.Text.Contains("완료")); i++) await Task.Delay(80);
                Expect(windows.All(w => w.Log.Text.Split("PASS").Length == 4), qa.Log.Text);
                Console.WriteLine("PASS: QA handover, failing case, live correction, all three cases passed");
            }
        }
        finally
        {
            foreach (var w in windows) w.Close();
            await run.WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    private static async Task TestWindows(string address, string key, bool render, bool docker)
    {
        async Task<TeamWindow> Open(string name)
        {
            var window = new TeamWindow { ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000, Top = -20000 };
            window.Show();
            window.Endpoint.Text = address;
            window.Secret.Password = key;
            window.Nickname.Text = name;
            await window.Connect(false);
            Expect(window.Workspace.IsEnabled, window.Notice.Text);
            return window;
        }

        async Task Wait(Func<bool> check, string label)
        {
            for (int i = 0; i < 150 && !check(); i++) await Task.Delay(50);
            Expect(check(), label);
        }

        var first = await Open("서연");
        var second = await Open("지훈");
        await Wait(() => first.People.Items.Count == 2, "members UI");
        first.Documents.SelectedItem = second.Documents.SelectedItem = "notes.md";
        first.Code.Text = "# 출시 점검\n\n- 로그인 화면 테스트\n- 빌드 결과 확인\n";
        await Wait(() => second.Code.Text == first.Code.Text, "first edit");
        first.Code.Document.Insert(0, "Collivon  ·  스프린트 4\n\n");
        second.Code.AppendText("- 배포 문서 검토\n");
        await Wait(() => second.Code.Text == first.Code.Text && first.Code.Text.Contains("스프린트") &&
            first.Code.Text.Contains("배포 문서") && first.Sync.Text.StartsWith("공유됨"), "merge in WPF");
        second.Message.Text = "체크리스트에 배포 문서 검토를 추가했어요.";
        second.SendChat.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Wait(() => first.Chat.Items.Count == 2, "chat UI");
        first.OpenBoard(first, new RoutedEventArgs());
        var board = first.board!;
        board.Subject.Text = "동시 편집 변경사항 확인";
        board.Person.Text = "서연";
        board.Detail.Text = "파일 이력과 동기화 상태를 확인합니다.";
        board.SaveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Wait(() => second.cards.Count == 3 && board.Number.Text.StartsWith("#"), "board UI " + board.Status.Text);
        Expect(second.cards.Values.Any(c => c.Owner == "서연" && c.Stage == "대기"), "board live assignment");
        if (render) Program.Render(board, "board");
        board.Close();
        if (docker)
        {
            first.Command.Text = "cat notes.md && wc -l *.md";
            await Wait(() => first.Run.IsEnabled, "driver UI");
            first.Run.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Wait(() => second.JobStatus.Text.Contains("완료") && second.Log.Text.Contains("배포 문서"), "live execution UI");
        }
        if (render) Program.Render(first, "team");
        await first.ConnectionHub.InvokeAsync("PostMessage", "@지훈 배포 일정", "release", (string?)null);
        await Wait(() => second.Channels.Items.Contains("release") && second.Notice.Text.Contains("멘션"), "channel mention");
        second.Channels.SelectedItem = "release";
        await Wait(() => second.InSpace("release") && second.Chat.Items.Count == 1, "release history");
        var parent = (Post)second.Chat.Items[0];
        await second.ConnectionHub.InvokeAsync("PostMessage", "확인했습니다", "release", parent.Id);
        first.Channels.SelectedItem = "release";
        await Wait(() => first.Chat.Items.Count == 2 && first.InSpace("release") && second.InSpace("release"), "thread");
        first.FindChat.Text = "확인";
        Expect(first.Chat.Items.Count == 1 && ((Post)first.Chat.Items[0]).Parent == parent.Id, "thread search");
        Expect(first.Code.Text == "" && second.Code.Text == "" && first.cards.Count == 0, "release room is empty");
        first.Channels.SelectedItem = second.Channels.SelectedItem = "general";
        await Wait(() => first.InSpace("general") && second.InSpace("general") && first.Code.Text.Contains("배포 문서") &&
            second.Code.Text == first.Code.Text && first.cards.Count == 3, "original workspace restored");
        first.Code.Text = "서연의 수정";
        second.Code.Text = "지훈의 수정";
        await Wait(() => new[] { first, second }.Any(w => (string)w.DocumentsButton.Content == "공동 문서 · 확인 필요"), "conflict on the tab");
        first.ShowStage("docs");
        second.ShowStage("docs");
        await Wait(() => first.Conflict.IsVisible || second.Conflict.IsVisible, "conflict UI");
        Expect(first.Code.Text == "서연의 수정" && second.Code.Text == "지훈의 수정", "conflict preserved both drafts");
        var conflict = first.Conflict.IsVisible ? first : second;
        var winner = conflict == first ? second : first;
        var original=conflict.Code.Text;
        var latest=winner.Code.Text;
        var picks=false;
        _=conflict.Dispatcher.InvokeAsync(()=>
        {
            var compare=conflict.OwnedWindows.OfType<DiffWindow>().Single();
            compare.PickServer.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            picks=compare.Merged.Text==latest;
            compare.PickMine.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            picks&=compare.Merged.Text==original;
            compare.Merged.Text=latest+"\n"+original;
            compare.SaveMerge.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        },System.Windows.Threading.DispatcherPriority.Background);
        conflict.CompareConflict.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Wait(()=>winner.Code.Text==latest+"\n"+original && picks,"manual merge UI");
        await Wait(() => !conflict.Conflict.IsVisible && winner.Sync.Text.StartsWith("공유됨"), "resolution");
        first.Close();
        second.Close();
        Console.WriteLine("PASS: two WPF clients, live editing, chat and conflict preservation");
    }

    internal static async Task Peer(string url)
    {
        Expect(new Uri(url) is { Scheme:"https", IsLoopback:true }, "local test URL");
        var window = new TeamWindow { ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        window.Show();
        window.Endpoint.Text = url;
        window.Nickname.Text = "동시접속";
        window.Password.Password = "test-editor-123456";
        window.Secret.Password = Console.ReadLine()!;
        await window.Connect(false);
        Expect(window.Workspace.IsEnabled && window.People.Items.Count == 3,window.Notice.Text);
        await window.ConnectionHub.InvokeAsync("SaveCard",new WorkCard(0,0,"원격 검토","동료","검토"),(Page[]?)null);
        await window.ConnectionHub.InvokeAsync("PostMessage","별도 PC 연결 테스트","qa",(string?)null);
        window.Code.AppendText(" / 다른 프로세스");
        for (int i = 0; i < 120 && !window.Sync.Text.Contains("v3"); i++) await Task.Delay(50);
        Expect(window.Sync.Text.Contains("v3"), "peer edit");
        window.Close();
    }

    public static async Task TestHttps(bool docker)
    {
        var home = Directory.CreateTempSubdirectory("CollivonHttps-");
        var releases = home.CreateSubdirectory("releases").FullName;
        var msi = Path.Combine(releases, "Collivon-Setup-x64.msi");
        File.WriteAllText(msi, "test package");
        using var keypair = RSA.Create(2048);
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(msi)));
        var sig = keypair.SignData(Encoding.UTF8.GetBytes("1.2.0|"+hash),HashAlgorithmName.SHA256,RSASignaturePadding.Pss);
        var publicKey = Convert.ToBase64String(keypair.ExportSubjectPublicKeyInfo());
        File.WriteAllText(Path.Combine(releases,"release.json"),JsonSerializer.Serialize(new Release("1.2.0",hash,Convert.ToBase64String(sig))));
        string address = "https://127.0.0.1:0";
        Process? server = null;
        async Task Start()
        {
            var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Server", "Collivon.Team.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                ArgumentList = { "--urls", address }
            };
            start.Environment["COLLIVON_TEAM_HOME"] = home.FullName;
            start.Environment["COLLIVON_RELEASE_DIR"] = releases;
            start.Environment["COLLIVON_AGENT_BUDGET_USD"] = "0";
            start.Environment.Remove("COLLIVON_TEAM_KEY");
            if (docker) start.Environment["COLLIVON_SANDBOX_IMAGE"] = "alpine:3.22";
            server = Process.Start(start)!;
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (await server.StandardOutput.ReadLineAsync(limit.Token) is { } line)
                if (line.StartsWith("READY ")) { address = line[6..]; return; }
            throw new Exception("HTTPS server did not start");
        }

        void Stop()
        {
            if (server == null) return;
            if (!server.HasExited) server.Kill();
            server.WaitForExit();
            server.Dispose();
            server = null;
        }

        try
        {
            await Start();
            var key = File.ReadAllText(Path.Combine(home.FullName, "invite.key"));
            using var preferences = new Store(Path.Combine(home.FullName,"client.db"));
            var window = new TeamWindow(preferences) { ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000, Top = -20000 };
            window.Show();
            window.Endpoint.Text = address.Replace("127.0.0.1", "localhost");
            Expect((await TeamConnection.Probe(window.Endpoint.Text)).Contains("Collivon"),"TLS probe");
            var feed = new Uri(window.Endpoint.Text + "/updates/release.json");
            var downloads = Path.Combine(home.FullName,"downloads");
            var download = await Release.Download(feed,publicKey,downloads,new Version(1,1,0));
            Expect(download != null && download.Value.Item.Matches(download.Value.Path),"update accepted");
            Expect(await Release.Download(feed,publicKey,downloads,new Version(1,2,0)) == null,"version check");
            File.AppendAllText(msi,"changed");
            try { await Release.Download(feed,publicKey,downloads+"2",new Version(1,1,0)); throw new Exception("accepted tamper"); }
            catch (InvalidDataException) { }
            Expect(!Directory.EnumerateFiles(downloads+"2").Any(),"update partial cleanup");
            Console.WriteLine("PASS: health, signed HTTPS update, tamper rejection and partial cleanup");
            window.Secret.Password = key;
            window.Password.Password = "test-only-password123";
            window.Nickname.Text = "복구계정";
            window.Remember.IsChecked = true;
            await window.Connect(false);
            Expect(window.Workspace.IsEnabled, window.Notice.Text);
            Stop();
            for (int i = 0; i < 100 && !window.Retry.IsVisible; i++) await Task.Delay(50);
            Expect(window.Retry.IsVisible, "connection drop");
            window.Code.Text = "오프라인에서 수정";
            await Start();
            for (int i = 0; i < 240 && !window.Sync.Text.Contains("v2"); i++) await Task.Delay(50);
            Expect(window.Sync.Text.Contains("v2"), "offline recovery " + window.Notice.Text);
            var url = window.Endpoint.Text;
            var manager = window.ConnectionHub;
            var invite = await manager.InvokeAsync<string>("Invite", "viewer");
            var guest = new Credentials("동료", "another-test-only-456", invite);
            try { await TeamConnection.Login(url, guest with { Password = "1234" }); throw new Exception("Short password accepted by independent server"); }
            catch (IOException) { }
            var guestToken = await TeamConnection.Login(url, guest);
            try { await TeamConnection.Login(url, guest with { Name = "재사용" }); throw new Exception("invite reuse"); }
            catch (IOException) { }
            await using var peer = TeamConnection.Create(url, guestToken);
            await peer.StartAsync();
            var welcome = await peer.InvokeAsync<Welcome>("Join", "동료");
            Expect(welcome.Pages.Single().Text == "오프라인에서 수정", "restored text");
            if (docker)
            {
                var done = new TaskCompletionSource<RunInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
                peer.On<RunInfo>("Run", r => { if (r.Status != "실행 중") done.TrySetResult(r); });
                window.Command.Text = "cat notes.md";
                window.Run.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var result = await done.Task.WaitAsync(TimeSpan.FromSeconds(15));
                Expect(result.Status == "완료", "remote shell");
                Expect(result.Output.Contains("오프라인에서 수정"), "sandbox over TLS");
                done=new(TaskCreationOptions.RunContinuationsAsynchronously);
                await manager.InvokeAsync("Start","sleep 20","notes.md",welcome.Pages.Single().Revision);
                var job=(await manager.InvokeAsync<ActiveJob[]>("ActiveJobs")).Single();
                try {await peer.InvokeAsync("StopJob",job.Id);throw new Exception("viewer stopped job");}
                catch(HubException){}
                await manager.InvokeAsync("StopJob",job.Id);
                Expect((await done.Task.WaitAsync(TimeSpan.FromSeconds(15))).Status=="중지됨","admin stop");
                try {await manager.InvokeAsync("StopJob",job.Id);throw new Exception("stale stop");}
                catch(HubException){}
                var login=(await manager.InvokeAsync<Report>("Dashboard")).Accounts.Single(u=>u.Role=="admin").Name;
                var limit=new JobLimit(login,1,2,500,128);
                try {await peer.InvokeAsync("JobLimits",limit);throw new Exception("viewer limit");} catch(HubException){}
                try {await peer.InvokeAsync("ClusterStatus");throw new Exception("viewer cluster");} catch(HubException){}
                try {await manager.InvokeAsync("JobLimits",limit with {Seconds=-1});throw new Exception("negative");} catch(HubException){}
                foreach(var bad in new[]{limit with {CpuMilli=99},limit with {MemoryMiB=1025}})
                    try {await manager.InvokeAsync("JobLimits",bad);throw new Exception("invalid resource limit");} catch(HubException){}
                Expect((await manager.InvokeAsync<JobLimit[]>("JobLimits",limit with {Seconds=0})).Contains(limit with {Seconds=0}),"saved resources");
                done=new(TaskCreationOptions.RunContinuationsAsynchronously);
                await manager.InvokeAsync("Start","sleep 15","notes.md",welcome.Pages.Single().Revision);
                var probe=(await manager.InvokeAsync<ActiveJob[]>("ActiveJobs")).Single();
                string measured="";
                for(int i=0;i<20;i++)
                {
                    await Task.Delay(250);
                    using var inspect=Process.Start(new ProcessStartInfo("docker")
                    {
                        CreateNoWindow=true,UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true,
                        ArgumentList={"inspect","--format","{{.HostConfig.NanoCpus}} {{.HostConfig.Memory}} {{.HostConfig.MemorySwap}}","collivon-job-"+probe.Id}
                    })!;
                    measured=(await inspect.StandardOutput.ReadToEndAsync()).Trim();
                    await inspect.WaitForExitAsync();
                    if(inspect.ExitCode==0) break;
                }
                await manager.InvokeAsync("StopJob",probe.Id);
                await done.Task.WaitAsync(TimeSpan.FromSeconds(15));
                Expect(measured=="500000000 134217728 134217728","Docker CPU/memory: "+measured);
                Console.WriteLine("PASS Docker 500m CPU and 128 MiB");
                Expect((await manager.InvokeAsync<JobLimit[]>("JobLimits",limit)).Contains(limit),"saved limits");
                done=new(TaskCreationOptions.RunContinuationsAsynchronously);
                await manager.InvokeAsync("Start","sleep 20","notes.md",welcome.Pages.Single().Revision);
                await manager.InvokeAsync("OpenSpace","qa");
                try { await manager.InvokeAsync("Start","echo unexpected","notes.md",1); throw new Exception("cross-room quota"); }
                catch(HubException ex) when(ex.Message.Contains("동시 작업 한도")) {}
                await manager.InvokeAsync("OpenSpace","general");
                Expect((await done.Task.WaitAsync(TimeSpan.FromSeconds(12))).Status=="중지됨","automatic stop");
                Expect((await manager.InvokeAsync<ActiveJob[]>("ActiveJobs")).Length==0,"cleanup");
                await manager.InvokeAsync("JobLimits",new JobLimit(login,0,0));
                Console.WriteLine("PASS admin job cancellation, limits, automatic stop and stale ID guard");
            }
            try { await peer.InvokeAsync("Save", new Page("unallowed.txt", 0, "bad")); throw new Exception("viewer wrote"); }
            catch (HubException) { }
            try { await peer.InvokeAsync("SaveAgentConfiguration",new AgentPolicy()); throw new Exception("viewer policy"); }
            catch(HubException) {}
            var policy = new AgentPolicy("test-model",false,true,false);
            await manager.InvokeAsync("SaveAgentConfiguration",policy);
            Expect((await manager.InvokeAsync<AgentSettings>("AgentConfiguration")).Policy==policy,"admin configuration");
            try { await manager.InvokeAsync("SaveAgentConfiguration",new AgentPolicy("bad model")); throw new Exception("bad model"); }
            catch(HubException) {}
            await manager.InvokeAsync("SaveAgentConfiguration",new AgentPolicy());
            try { await peer.InvokeAsync("Diagnostics"); throw new Exception("viewer diagnostics"); }
            catch (HubException) { }
            Expect((await manager.InvokeAsync<string>("Diagnostics")).Contains("MinIO"),"administrator diagnostics");
            try { await peer.InvokeAsync("Dashboard"); throw new Exception("viewer admin"); }
            catch (HubException) { }
            try { await peer.InvokeAsync("SaveCard", new WorkCard(0,0,"제목","동료","대기"),(Page[]?)null); throw new Exception("viewer tasks"); }
            catch (HubException) { }
            try { await peer.InvokeAsync("AgentPost","Codex","hi","general",(string?)null); throw new Exception("viewer AI"); }
            catch (HubException) { }
            var dm = await manager.InvokeAsync<string>("PrivateChat","",new[]{welcome.Self});
            await manager.InvokeAsync("PostMessage","비공개 확인",dm,(string?)null);
            var summary = await manager.InvokeAsync<Report>("Dashboard");
            Expect(summary.Budget == 0,"budget configuration");
            try { await manager.InvokeAsync("AgentRun","Codex","test","notes.md",2); throw new Exception("zero budget"); }
            catch (HubException ex) when (ex.Message.Contains("예산")) { }
            var adminWindow = new AdminWindow(manager) { ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
            adminWindow.Show();
            for (int i = 0; i < 80 && adminWindow.Users.Items.Count == 0; i++) await Task.Delay(50);
            Expect(adminWindow.Users.Items.Count == 2, "admin UI");
            Program.Render(adminWindow, "admin");
            adminWindow.Close();
            Expect(summary.Accounts.Length == 2 && summary.Events.Length > 0 && summary.Online == 2, "admin dashboard");
            var child = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"Checks.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, ArgumentList = { "--team-peer", url }
            };
            using (var other = Process.Start(child)!)
            {
                await other.StandardInput.WriteLineAsync(await manager.InvokeAsync<string>("Invite","editor"));
                await other.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                Expect(other.ExitCode==0 && window.Code.Text.Contains("다른 프로세스") && window.cards.Count==1 && window.Channels.Items.Contains("qa"),"multi-process sync");
                Console.WriteLine("PASS: independent WPF process over HTTPS, shared chat, file and board");
            }
            window.Channels.SelectedItem = "qa";
            for (int i=0; i<100 && !window.InSpace("qa"); i++) await Task.Delay(50);
            Expect(window.InSpace("qa") && window.cards.Count == 0, "qa isolated");
            await window.AddPage("qa.txt","qa-only");
            var backup = await manager.InvokeAsync<string>("Backup");
            Expect(File.Exists(Path.Combine(home.FullName, "backups", backup, "accounts.db")), "account backup");
            var restore = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"Server","Collivon.Team.exe"))
            {
                CreateNoWindow = true, UseShellExecute = false, RedirectStandardError = true,
                ArgumentList = { "--restore",Path.Combine(home.FullName,"backups",backup),Path.Combine(home.FullName,"restored") }
            };
            foreach (var expected in new[] { 0, 1 })
            {
                using var tool = Process.Start(restore)!;
                await tool.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(12));
                Expect(tool.ExitCode == expected,tool.StandardError.ReadToEnd());
            }
            Expect(File.Exists(Path.Combine(home.FullName,"restored","accounts.db")) && Directory.GetFiles(Path.Combine(home.FullName,"restored"),"space-*.db").Length == 1, "restore files");
            var recovered = await TeamConnection.Host(Path.Combine(home.FullName,"restored"), accounts:true);
            try
            {
                var token = await TeamConnection.Login(recovered.Address, guest with { Invite = null });
                await using var client = TeamConnection.Create(recovered.Address, token);
                await client.StartAsync();
                var state = await client.InvokeAsync<Welcome>("Join", "동료");
                Expect(state.Pages.Any(p => p.Text.Contains("다른 프로세스")), "restored PostgreSQL pages");
                Expect(await client.InvokeAsync<bool>("OpenSpace","qa"), "restored PostgreSQL room");
                Console.WriteLine("PASS: SQLite backup imported to PostgreSQL, account and room reopened");
            }
            finally { await TeamConnection.Stop(recovered.Server); }
            await manager.InvokeAsync("ChangeRole", "동료", "disabled");
            try { await TeamConnection.Login(url, guest with { Invite = null }); throw new Exception("disabled login"); }
            catch (IOException) { }
            window.Close();
            var again = new TeamWindow(preferences) {ShowInTaskbar=false, WindowStartupLocation=WindowStartupLocation.Manual,Left=-20000,Top=-20000};
            again.Show();
            Expect(again.Nickname.Text=="복구계정" && again.Endpoint.Text==url && again.Password.Password=="" && again.Secret.Password=="", "no stored credentials");
            again.Password.Password="test-only-password123";
            await again.Connect(false);
            Expect(again.Channels.Items.Contains(dm), "DM membership after reconnect");
            Expect(again.Channels.SelectedItem as string == "qa" && again.cards.Count==0 && again.Documents.Items.Contains("qa.txt"), "restore remembered channel and tasks");
            again.Close();
            Console.WriteLine("PASS: admin, invitations, roles, backup and revocation");
            Console.WriteLine("PASS: standalone HTTPS / WebSocket, service restart, offline changes");
        }
        finally { Stop(); TestHome.Delete(home); }
    }

    private static async Task CheckAgents(HubConnection observer, HubConnection driver, string observerId, string driverId, CancellationToken token)
    {
        foreach (var provider in new[] { "Codex", "Claude Code" })
        {
            var finished = new TaskCompletionSource<RunInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            var approved = false;
            using var sub = observer.On<RunInfo>("Run", async info =>
            {
                if (info.Agent != provider) return;
                if (info.Pending is { } request && !approved)
                {
                    approved = true;
                    await driver.InvokeAsync("Transfer", observerId, token);
                    try { await driver.InvokeAsync("Answer", request.Id, (string?)null, token); throw new Exception("old controller retained access"); }
                    catch (HubException) { }
                    await observer.InvokeAsync("Answer", request.Id, (string?)null, token);
                    await observer.InvokeAsync("Transfer", driverId, token);
                }
                if (info.Status != "실행 중") finished.TrySetResult(info);
            });
            await driver.InvokeAsync("AgentRun", provider, provider == "Codex" ? "hello" : "test-approval", "hello.txt", 1, token);
            var result = await finished.Task.WaitAsync(TimeSpan.FromSeconds(40));
            Expect(result.Status == "완료" && result.Output.Contains("local-ok") && (provider == "Codex" || approved), provider+" "+result.Status+" "+result.Output);
            Console.WriteLine("PASS: container " + provider);
        }
    }

    public static async Task Run(bool docker, bool render)
    {
        var context = TeamAssistant.History([new("a","hidden",DateTimeOffset.Now,"x"),new("b","inside",DateTimeOffset.Now,"general","thread"),
            new("c","reply",DateTimeOffset.Now,"general","r","thread"),new("d","outside",DateTimeOffset.Now)],"general","thread");
        Expect(context.Contains("inside") && context.Contains("reply") && !context.Contains("hidden") && !context.Contains("outside"), "thread isolation");
        var plan = TeamAssistant.Parse("""{"summary":"review","files":[{"name":"app.cs","revision":100,"text":"updated"}]}""",
            [new Page("app.cs",4,"old")]);
        Expect(plan.Files.Single().Revision == 4, "use acknowledged revision only");
        var resume=TeamWindow.ResumeDraft(new("id","owner","@Codex /공동코딩 요청",new string('x',3000)+"end","서버 재시작으로 중단됨"));
        Expect(resume.Length<=2000 && resume.StartsWith("@Codex /공동코딩") && resume.EndsWith("end"),"resume prompt");
        Expect(Draft.Merge("A😀한글B", "A😀와한글B", "A😀한글!") == "A😀와한글!", "Unicode CRDT");
        Expect(Draft.Merge("abc", "xabc", "abcy") == "xabcy", "independent edits");
        Expect(Draft.Merge("a😃c", "a🤔c", "a😎c") == null, "emoji overlap");
        Expect(Draft.Merge("ab", "a1b", "a2b") == "a21b", "same offset");
        var draft = new Draft(new("notes.md", 1, "abc")) { Text = "mine" };
        draft.Receive(new("notes.md", 2, "theirs"));
        Expect(draft.Conflict && draft.Text == "mine", "conflict preserves local buffer");
        draft.Resolve("abc");
        draft.Begin();
        draft.Text = "abc!";
        draft.Receive(new("notes.md", 4, "Xabc"));
        draft.Finish(new(true, new("notes.md", 3, "abc")));
        Expect(!draft.Conflict && draft.Text == "Xabc!" && draft.Base.Revision == 4, "early notification");
        try { await using var invalid = TeamConnection.Create("http://example.com", new string('x', 32)); throw new Exception("plain HTTP"); }
        catch (IOException) { }

        foreach (bool excel in new[] { false,true })
        {
            var content = "회의록 & 기획 <제안>\n가\t\t나\n=1+2\t42\n";
            using var document = new MemoryStream(Office.Write(content,excel));
            Expect(Office.Read(document,excel)==content, "Office text roundtrip");
        }
        Console.WriteLine("PASS: Word / Excel text round trip");
        var home = Directory.CreateTempSubdirectory("CollivonTeam-");
        try
        {
            var (server, address, key) = await TeamConnection.Host(home.FullName);
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(110));
                var token = timeout.Token;
                await using var denied = TeamConnection.Create(address, new string('z', 64));
                try { await denied.StartAsync(token); throw new Exception("wrong key"); }
                catch (System.Net.WebSockets.WebSocketException) { }
                await using var a = TeamConnection.Create(address, key);
                await using var b = TeamConnection.Create(address, key);
                await a.StartAsync(token);
                await b.StartAsync(token);
                var owner = await a.InvokeAsync<Welcome>("Join", "지우", token);
                var guest = await b.InvokeAsync<Welcome>("Join", "도윤", token);
                Expect(guest.Roster.Members.Length == 2 && guest.Roster.Driver == owner.Self, "members");
                var chat = new TaskCompletionSource<Post>(TaskCreationOptions.RunContinuationsAsynchronously);
                b.On<Post>("Chat", p => chat.TrySetResult(p));
                await a.InvokeAsync("Chat", "함께 검토해 주세요.", token);
                Expect((await chat.Task.WaitAsync(token)).Author == "지우", "chat");
                await using (var observer = TeamConnection.Create(address,key))
                {
                    await observer.StartAsync(token);
                    var other = await observer.InvokeAsync<Welcome>("Join","관찰자",token);
                    int seen = 0;
                    observer.On<Post>("Chat",p => Interlocked.Increment(ref seen));
                    observer.On<Post>("Marked",p => Interlocked.Increment(ref seen));
                    var dm = await a.InvokeAsync<string>("PrivateChat","", new[]{guest.Self},token);
                    var group = await a.InvokeAsync<string>("PrivateChat","실무",new[]{guest.Self,other.Self},token);
                    Expect(dm != group && group.Contains("실무"), "private group");
                    chat = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    await a.InvokeAsync("OpenSpace",dm,token);
                    await b.InvokeAsync("OpenSpace",dm,token);
                    await a.InvokeAsync("PostMessage","DM",dm,(string?)null,token);
                    var secret = await chat.Task.WaitAsync(token);
                    var mark = new TaskCompletionSource<Post>(TaskCreationOptions.RunContinuationsAsynchronously);
                    a.On<Post>("Marked",p => mark.TrySetResult(p));
                    await b.InvokeAsync("Mark",secret.Id,"👍",token);
                    Expect((await mark.Task.WaitAsync(token)).Marks?["도윤"] == "👍", "DM reaction");
                    try { await observer.InvokeAsync("PostMessage","uninvited",dm,(string?)null,token); throw new Exception("private write"); }
                    catch (HubException) { }
                    try { await observer.InvokeAsync("Mark",secret.Id,"읽음",token); throw new Exception("private mark"); }
                    catch (HubException) { }
                    var unseen = await observer.InvokeAsync<Post[]>("Earlier",(string?)null,token);
                    Expect(seen == 0 && unseen.Length == 1 && unseen[0].Text != "DM","private broadcast/history");
                    await a.InvokeAsync("OpenSpace","general",token);
                    await b.InvokeAsync("OpenSpace","general",token);
                    Console.WriteLine("PASS: private channels, delivery, history, reactions and membership");
                }
                var changed = new TaskCompletionSource<Page>(TaskCreationOptions.RunContinuationsAsynchronously);
                b.On<Page>("Page", p => changed.TrySetResult(p));
                var edit = new Page("hello.txt", 0, "공동 편집\n");
                var saved = await a.InvokeAsync<WriteResult>("Save", edit, token);
                Expect(saved.Accepted && await changed.Task.WaitAsync(token) == saved.Current, "live edit");
                var stale = await b.InvokeAsync<WriteResult>("Save", edit with { Text = "overwrite" }, token);
                Expect(!stale.Accepted && stale.Current == saved.Current, "revision check");
                try { await a.InvokeAsync("Save", new Page("../escape", 0, ""), token); throw new Exception("invalid path accepted"); }
                catch (HubException) { }
                var feed = new TaskCompletionSource<SessionFeed>(TaskCreationOptions.RunContinuationsAsynchronously);
                b.On<SessionFeed>("Feed", entry => feed.TrySetResult(entry));
                await a.InvokeAsync("Feed", "Codex", "작업 진행 중입니다.", token);
                Expect((await feed.Task.WaitAsync(token)).Author == "지우", "feed");
                try { await b.InvokeAsync("Start", "echo denied", edit.Name, 1, token); throw new Exception("driver check"); }
                catch (HubException) { }
                var asked=new TaskCompletionSource<Member>();
                a.On<Member>("ControlRequest",m=>asked.TrySetResult(m));
                await b.InvokeAsync("RequestControl",token);
                Expect((await asked.Task.WaitAsync(token)).Id==guest.Self,"control request");
                await a.InvokeAsync("Transfer", guest.Self, token);
                if (docker)
                {
                    var finished = new TaskCompletionSource<RunInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    a.On<RunInfo>("Run", info =>
                    {
                        if (info.Status != "실행 중") finished.TrySetResult(info);
                        else if (info.Output.Contains("ready")) started.TrySetResult(true);
                    });
                    await b.InvokeAsync("Start", "id -u; cat hello.txt; ls /sys/class/net; echo test >> hello.txt; test ! -w /etc", edit.Name, 1, token);
                    var result = await finished.Task.WaitAsync(token);
                    Expect(result.Status == "완료" && result.Output.Contains("65534") && result.Output.Contains("공동 편집") &&
                        !result.Output.Contains("eth0") && result.Proposal?.Text == "공동 편집\ntest\n",
                        "Docker run " + result.Status + " " + result.Output + " " + result.Proposal);
                    finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    await b.InvokeAsync("Start", "echo ready; sleep 20", edit.Name, 1, token);
                    await started.Task.WaitAsync(token);
                    await b.InvokeAsync("Cancel", token);
                    var cancelled = await finished.Task.WaitAsync(token);
                    Expect(cancelled.Status == "중지됨", "cancel " + cancelled.Output + cancelled.Status);
                    Console.WriteLine("PASS: Docker sandbox, selected-file proposal, live output, cancellation");
                }
                var batch = await a.InvokeAsync<Page[]>("Sync", new Page[] { new("src/demo.txt",0,"one") },token);
                await a.InvokeAsync("Save",batch[0] with { Text = "two" },token);
                var history = await a.InvokeAsync<VersionInfo[]>("History","src/demo.txt",token);
                Expect(history.Length == 2 && (await b.InvokeAsync<Page>("ReadVersion","src/demo.txt",1,token)).Text == "one", "version history");
                var todo = await a.InvokeAsync<WorkCard>("SaveCard",new WorkCard(0,0,"배송비 검토","지훈","대기",Due:new DateOnly(2025,1,1)), (Page[]?)null,token);
                Expect(todo.Schedule.Contains("2025-01-01"),"task deadline");
                var card = await b.InvokeAsync<WorkCard>("SaveCard", todo with { Owner="민서", Stage="진행" },(Page[]?)null,token);
                try { await a.InvokeAsync("SaveCard",todo,(Page[]?)null,token); throw new Exception("stale update"); }
                catch (HubException) { }
                Page[] patch = [new("src/demo.txt",2,"after"),new("check.sh",0,"grep -q after src/demo.txt && echo verified")];
                card = await a.InvokeAsync<WorkCard>("SaveCard",card,patch,token);
                Expect(card.Stage=="검토" && card.Files==2, "card pending");
                if (docker)
                {
                    var tested = new TaskCompletionSource<RunInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
                    a.On<RunInfo>("Run", r => { if (r.CardId == card.Id && r.Status!="실행 중") tested.TrySetResult(r); });
                    try { await a.InvokeAsync("TryCard",card.Id,card.Version,"sh check.sh",token); throw new Exception("non driver test"); }
                    catch (HubException) { }
                    await b.InvokeAsync("TryCard",card.Id,card.Version,"sh check.sh",token);
                    var check = await tested.Task.WaitAsync(token);
                    Expect(check.Status=="완료" && check.Output.Contains("verified"), "test on proposed snapshot " + check.Output);
                }
                Expect((await a.InvokeAsync<VersionInfo[]>("History","src/demo.txt",token)).Length==2,"trial must not commit");
                var accepted = await b.InvokeAsync<Page[]>("DecideCard",card.Id,card.Version,true,token);
                Expect(accepted[0].Revision==3 && accepted[1].Revision==1,"proposal commit");
                var stalePlan = await b.InvokeAsync<WorkCard>("SaveCard",new WorkCard(0,0,"변경 충돌","민서","진행"),
                    new Page[]{new("check.sh",1,"old"),new("other.txt",0,"new")},token);
                await a.InvokeAsync("Save",new Page("check.sh",1,"updated"),token);
                try { await b.InvokeAsync("DecideCard",stalePlan.Id,stalePlan.Version,true,token); throw new Exception("stale proposal"); }
                catch (HubException) { }
                await b.InvokeAsync("DecideCard",stalePlan.Id,stalePlan.Version,false,token);
                Console.WriteLine("PASS: board concurrency, review, atomic multi-file commit and conflict rejection");
                var cursor = new TaskCompletionSource<Pointer>(TaskCreationOptions.RunContinuationsAsynchronously);
                a.On<Pointer>("Pointer", p => cursor.TrySetResult(p));
                await b.InvokeAsync("Cursor","src/demo.txt",accepted[0].Revision,2,token);
                Expect((await cursor.Task.WaitAsync(token)).Column == 3, "presence cursor");
                if (Environment.GetEnvironmentVariable("COLLIVON_TEST_AGENTS") == "1")
                    await CheckAgents(a,b,owner.Self,guest.Self,token);
                await b.StopAsync(token);
                var roster = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                a.On<Roster>("Roster", current => { if (current.Driver == owner.Self) roster.TrySetResult(true); });
                for (var i = 0; i < 50; i++)
                {
                    try { await a.InvokeAsync("Transfer", owner.Self, token); break; }
                    catch (HubException) { await Task.Delay(50); }
                }
                await roster.Task.WaitAsync(token);
                Console.WriteLine("PASS: team authentication, presence, chat, control transfer, agent sharing, revisions");
            }
            finally { await TeamConnection.Stop(server); }
            var restart = await TeamConnection.Host(home.FullName);
            try
            {
                await using var c = TeamConnection.Create(restart.Address, restart.Key);
                await c.StartAsync();
                var restored = await c.InvokeAsync<Welcome>("Join", "민서");
                var saved = Path.Combine(home.FullName,"copy","team.db");
                TeamPractice.SaveCheckpoint(Path.Combine(home.FullName,await c.InvokeAsync<string>("Checkpoint")),saved);
                using (var snapshot = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={saved};Pooling=False"))
                {
                    snapshot.Open();
                    using var rows = snapshot.CreateCommand();
                    rows.CommandText="SELECT count(*) FROM board";
                    Expect((long)rows.ExecuteScalar()! == 2L, "practice checkpoint");
                }
                if (docker) Expect((await c.InvokeAsync<RunInfo[]>("Runs")).Length >= 3,"persistent run history");
                Expect(restored.Board!.Any(t => t.Due == new DateOnly(2025,1,1)), "deadline persisted");
                Expect(restored.Board?.Length == 2 && restored.Board.Any(t => t.Stage=="완료") &&
                    restored.Pages.All(p=>p.Name!="other.txt") && (!docker || restored.Run?.Output.Contains("verified")==true), "restore board/run");
                await c.StopAsync();
                Expect(restored.Pages.Any(p => p.Text == "공동 편집\n") && restored.Posts.Length == 1, "server restart");
                await TestWindows(restart.Address, restart.Key, render, docker);
                await Task.Delay(200);
                var group = Enumerable.Range(0, 24).Select(_ => TeamConnection.Create(restart.Address, restart.Key)).ToArray();
                try
                {
                    using var load = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    await Task.WhenAll(group.Select(async (client,i) =>
                    {
                        await client.StartAsync(load.Token);
                        await client.InvokeAsync<Welcome>("Join", "user"+i, load.Token);
                    }));
                    await Task.WhenAll(group.Select(async (client,i) =>
                    {
                        await client.InvokeAsync("Chat", "check-"+i, load.Token);
                        await client.InvokeAsync("Save", new Page($"test/{i}.txt",0,"동시 편집"), load.Token);
                    }));
                    Console.WriteLine("PASS: 24 concurrent clients");
                    for (var n = 0; n < 85; n++) await group[0].InvokeAsync("Chat","history-"+n,load.Token);
                    await group[^1].StopAsync(load.Token);
                    await using var late = TeamConnection.Create(restart.Address,restart.Key);
                    await late.StartAsync(load.Token);
                    var recent = await late.InvokeAsync<Welcome>("Join","late",load.Token);
                    var old = await late.InvokeAsync<Post[]>("Earlier",recent.Posts.First().Id,load.Token);
                    Expect(recent.Posts.Length==100 && old.First().Text=="함께 검토해 주세요.", "chat pagination");
                    await late.InvokeAsync("PostMessage","과거 답글","general",old[0].Id,load.Token);
                    Console.WriteLine("PASS: earlier chat and older thread reply");
                }
                finally { foreach (var client in group) await client.DisposeAsync(); }
            }
            finally { await TeamConnection.Stop(restart.Server); }
        }
        finally { TestHome.Delete(home); }
    }
}
