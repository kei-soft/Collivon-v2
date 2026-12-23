using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Collivon;

internal static class Program
{
    private const string ThreadId = "0199a213-81c0-7800-8aa1-bbab2a035a53";

    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["pr", var operation, ..] && Path.GetFileName(Environment.ProcessPath) == "gh.exe")
        {
            if (!args.Contains("owner/demo")) return 2;
            if (operation == "list") Console.WriteLine("""[{"number":12,"title":"편집 이력 추가","headRefName":"feature/history","baseRefName":"main","headRefOid":"1234567890123456789012345678901234567890","isDraft":false}]""");
            else if (operation == "diff") Console.WriteLine("-before\n+after");
            else return 3;
            return 0;
        }
        if (args.FirstOrDefault() == "--local-cli")
        {
            try { LocalCli().GetAwaiter().GetResult(); }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
            return 0;
        }
        if (args.FirstOrDefault() == "app-server") return FakeServer();
        if (args.FirstOrDefault() == "-p")
        {
            Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
            var message = JsonSerializer.Deserialize<JsonElement>(Console.ReadLine()!).GetProperty("message");
            if (message.GetProperty("content")[0].GetProperty("text").GetString() == "second") Expect(args.Contains(ThreadId), "Claude resume");
            Console.WriteLine(JsonSerializer.Serialize(new { type = "result", result = "answer", session_id = ThreadId }));
            return 0;
        }
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/Collivon;component/Theme.xaml", UriKind.Relative) });
#pragma warning disable WPF0001
        app.ThemeMode = ThemeMode.Light;
#pragma warning restore WPF0001
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        app.Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                if (args is ["--branding"])
                {
                    var home = Directory.CreateTempSubdirectory("Collivon-");
                    try
                    {
                        var current = Path.Combine(home.FullName,"Collivon");
                        Expect(Compatibility.ResolveHome(home.FullName) == current,"new data path");
                        var previous = home.CreateSubdirectory("AtriumWpf");
                        Expect(Compatibility.ResolveHome(home.FullName) == previous.FullName,"legacy data path");
                        Directory.CreateDirectory(current);
                        Expect(Compatibility.ResolveHome(home.FullName) == current,"existing data path");
                        Environment.SetEnvironmentVariable("ATRIUM_TEAM_HOME",previous.FullName);
                        Environment.SetEnvironmentVariable("COLLIVON_TEAM_HOME",null);
                        Compatibility.ImportSettings();
                        Expect(Environment.GetEnvironmentVariable("COLLIVON_TEAM_HOME") == previous.FullName,"legacy settings");
                        Environment.SetEnvironmentVariable("ATRIUM_TEAM_HOME",current);
                        Compatibility.ImportSettings();
                        Expect(Environment.GetEnvironmentVariable("COLLIVON_TEAM_HOME") == previous.FullName,"setting precedence");
                        Expect(typeof(Collivon.App).Assembly.GetName().Name == "Collivon","client name");
                        Expect(File.Exists(Path.Combine(AppContext.BaseDirectory,"Server","Collivon.Team.exe")),"server name");
                        Console.WriteLine("PASS Collivon branding and compatibility");
                    }
                    finally { home.Delete(true); }
                    app.Shutdown(0);
                    return;
                }
                if (args is ["--team-peer",var url])
                {
                    await TeamChecks.Peer(url);
                    app.Shutdown(0);
                    return;
                }
                if (args is ["--terminal", var folder])
                {
                    await CheckTerminal(folder);
                    app.Shutdown(0);
                    return;
                }
                if(args is ["--web-sample",var demoRoot])
                {
                    Console.WriteLine(WindowsPreview.Prepare(demoRoot,[
                        new("index.html",1,"<div id='root'></div><div id='vue'></div><script type='module' src='/main.jsx'></script>"),
                        new("main.jsx",1,"import React from 'react'; import {createRoot} from 'react-dom/client'; import {createApp} from 'vue'; import App from './App.vue'; createRoot(document.querySelector('#root')).render(<h1>React</h1>); createApp(App).mount('#vue');"),
                        new("App.vue",1,"<template><p>Vue</p></template>")],"index.html"));
                    app.Shutdown(0);
                    return;
                }
                if(args is ["--sandbox-sample",var parent])
                {
                    Console.WriteLine(WindowsPreview.Prepare(parent,VerificationChecks.Wpf(false),"LogViewer/LogViewer.csproj"));
                    app.Shutdown(0);
                    return;
                }
                if(args is ["--attachments"])
                {
                    await AttachmentChecks.Run();
                    app.Shutdown(0);
                    return;
                }
                if (args is ["--verify"] or ["--verify-ai"])
                {
                    await VerificationChecks.Run(args[0] == "--verify-ai");
                    app.Shutdown(0);
                    return;
                }
                if (args is ["--centaur-live"] or ["--centaur"] or ["--centaur-chat"] or ["--centaur-pair"])
                {
                    await CentaurChecks.Run(args[0] != "--centaur",args[0] == "--centaur-chat",args[0]=="--centaur-pair");
                    app.Shutdown(0);
                    return;
                }
                if (args is ["--messenger"] or ["--messenger", "--docker"])
                {
                    await TeamDemo.CheckMessenger(args.Contains("--docker"));
                    app.Shutdown(0);
                    return;
                }
                if (args is ["--accounts-demo"])
                {
                    await TeamDemo.RecordAccounts();
                    app.Shutdown(0);
                    return;
                }
                if (args is ["--office-demo"])
                {
                    foreach (var scenario in new[] { "planning", "office" })
                        await TeamChecks.Practice(false,true,scenario);
                    app.Shutdown(0);
                    return;
                }
                if (args.FirstOrDefault() == "--team-practice" || args is ["--ai-demo"])
                {
                    await TeamChecks.Practice(args.Contains("--docker"), args is ["--ai-demo"]);
                    app.Shutdown(0);
                    return;
                }
                if (args is ["--team-demo"])
                {
                    await TeamDemo.Record();
                    app.Shutdown(0);
                    return;
                }
                if (args.Contains("--team") || args.Contains("--docker") || args.Contains("--https"))
                {
                    await TeamChecks.Run(args.Contains("--docker"), args.Contains("--render"));
                    if (args.Contains("--https")) await TeamChecks.TestHttps(args.Contains("--docker"));
                    app.Shutdown(0);
                    return;
                }
                await Check(args.Contains("--render"));
                Console.WriteLine("PASS: WPF, themes, Markdown, SQLite, Git workflow, Codex RPC, approval, steer, resume, cancellation, Claude stream");
                app.Shutdown(0);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.ToString());
                app.Shutdown(1);
            }
        });
        return app.Run();
    }

    private static void Expect(bool ok, string name)
    {
        if (!ok) throw new Exception(name);
    }

    private static async Task LocalCli()
    {
        Expect(Environment.GetEnvironmentVariable("ANTHROPIC_BASE_URL")?.StartsWith("http://127.0.0.1:") == true
            && Environment.GetEnvironmentVariable("CODEX_HOME") == Environment.CurrentDirectory, "Use loopback.py");
        File.WriteAllText("note.txt", "attachment-test");
        File.WriteAllBytes("point.png", Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
        Attachment[] attachments = [Attachment.Read("note.txt"), Attachment.Read("point.png")];
        foreach (var provider in new[] { "Codex", "Claude Code" })
        {
            var session = new Session(new Project(Environment.CurrentDirectory)) { Agent = provider,
                Model = provider == "Codex" ? "gpt-5" : "sonnet", Effort = "low" };
            var deltas = 0;
            session.PropertyChanged += (_, e) => { if (e.PropertyName == "Live" && session.Live.Length > 0) deltas++; };
            var answers = new List<string>();
            for (var i = 1; i <= 2; i++)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await Agent.Run(Agent.StartInfo(session), session, "test", (kind, _, text) =>
                {
                    if (kind == "answer") answers.Add(text);
                }, timeout.Token, i == 1 ? attachments : []);
                Console.WriteLine($"{provider} turn {i}: {answers.Count} answers, {deltas} deltas, {session.Usage}");
                Expect(answers.Count == i && answers.Last() == "local-ok" && deltas >= i && session.Thread != null, "installed CLI");
            }
            if (provider == "Claude Code")
            {
                var edit = new Session(session.Project) { Agent = provider, Edit = true, Model = "sonnet" };
                var rejected = false;
                edit.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName != "Pending" || edit.Pending == null) return;
                    rejected = edit.Pending.Detail.Contains("denied.txt");
                    edit.Pending.Response.TrySetResult(null);
                };
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await Agent.Run(Agent.StartInfo(edit), edit, "test-approval", (_, _, _) => { }, timeout.Token);
                Expect(rejected && !File.Exists("denied.txt"), "Claude tool approval");
                Console.WriteLine("Claude Code: rejected Write request, file absent");
            }
        }
    }

    private static int FakeServer()
    {
        Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
        JsonElement Read() => JsonSerializer.Deserialize<JsonElement>(Console.ReadLine()!);
        void Send(object message) => Console.WriteLine(JsonSerializer.Serialize(message));
        Expect(Read().GetProperty("method").GetString() == "initialize", "initialize");
        Send(new { id = 1, result = new { } });
        Read();
        var start = Read();
        var resume = start.GetProperty("method").GetString() == "thread/resume";
        var options = start.GetProperty("params");
        if (resume) Expect(options.GetProperty("threadId").GetString() == ThreadId, "thread");
        Expect(options.GetProperty("model").GetString() == "test-model", "model");
        Send(new { id = 2, result = new { thread = new { id = ThreadId } } });
        var turn = Read().GetProperty("params");
        Expect(turn.GetProperty("effort").GetString() == "high", "effort");
        var input = turn.GetProperty("input")[0].GetProperty("text").GetString();
        Send(new { id = 3, result = new { turn = new { id = "turn" } } });
        if (input == "wait") Thread.Sleep(15000);
        if (input == "계속")
        {
            Expect(resume, "resume");
            Send(new { id = 99, method = "item/commandExecution/requestApproval", @params = new { threadId = ThreadId, turnId = "turn", command = "git status" } });
            var responses = new[] { Read(), Read() }.ToDictionary(r => r.GetProperty("id").GetInt32());
            Expect(responses[99].GetProperty("result").GetProperty("decision").GetString() == "accept", "approval");
            Expect(responses[4].GetProperty("method").GetString() == "turn/steer", "steer");
            Send(new { id = 4, result = new { turnId = "turn" } });
            Send(new { id = 100, method = "item/tool/requestUserInput", @params = new { threadId = ThreadId, turnId = "turn",
                questions = new[] { new { id = "q", question = "어느 파일을 열까요?" } } } });
            Expect(Read().GetProperty("result").GetProperty("answers").GetProperty("q").GetProperty("answers")[0].GetString() == "README", "question");
        }
        Send(new { method = "item/started", @params = new { threadId = ThreadId, item = new { type = "commandExecution", command = "git status" } } });
        Send(new { method = "item/agentMessage/delta", @params = new { threadId = ThreadId, delta = "작업" } });
        Send(new { method = "item/completed", @params = new { threadId = ThreadId, item = new { type = "agentMessage", text = "## 구현 결과\n**세션**에서 `Title`을 읽습니다.\n\n```csharp\npublic string Title => \"새 세션\";\n```" } } });
        Send(new { method = "thread/tokenUsage/updated", @params = new { threadId = ThreadId, tokenUsage = new { total = new { totalTokens = 123 } } } });
        Send(new { method = "turn/completed", @params = new { threadId = ThreadId, turn = new { id = "turn", status = "completed" } } });
        return 0;
    }

    private static async Task CheckTools(string root, bool render)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "샘플 프로젝트")).FullName;
        var path = Path.Combine(folder, "Greeting.cs");
        const string sample = "namespace Demo;\r\n\r\npublic static class Greeting\r\n{\r\n    // 기본 인사말\r\n    public static string Hello(string name)\r\n    {\r\n        return $\"안녕하세요, {name}!\";\r\n    }\r\n}\r\n";
        File.WriteAllText(path, sample, Encoding.UTF8);
        var snapshot = new TextFile(folder, path);
        var editor = new EditorWindow(folder, path) { ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        editor.Show();
        Expect(!editor.SaveButton.IsEnabled && !editor.Editor.IsModified, "clean editor");
        editor.Editor.AppendText("// 확인\r\n");
        Expect(editor.SaveButton.IsEnabled && editor.Editor.IsModified, "dirty editor");
        editor.Editor.Undo();
        Expect(!editor.SaveButton.IsEnabled && !editor.Editor.IsModified, "undo clean");
        editor.Editor.Redo();
        editor.SaveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Expect(!editor.Editor.IsModified && File.ReadAllBytes(path).SequenceEqual(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sample + "// 확인\r\n"))), "editor save UTF-8 BOM CRLF");
        if (render) Render(editor, "editor");
        editor.Close();
        try { snapshot.Save("stale"); throw new Exception("stale write accepted"); }
        catch (IOException) { }
        Expect(File.ReadAllText(path).EndsWith("// 확인\r\n"), "external changes preserved");
        snapshot.Save(sample, path + ".copy");
        try { snapshot.Save("collision", path + ".copy"); throw new Exception("existing copy overwritten"); }
        catch (IOException) { }
        File.WriteAllBytes(path, [0xff, 0x01]);
        try { _ = new TextFile(folder, path); throw new Exception("invalid encoding accepted"); }
        catch (IOException) { }
        File.WriteAllText(path, sample, Encoding.Unicode);
        new TextFile(folder, path).Save("다시");
        Expect(File.ReadAllText(path) == "다시" && File.ReadAllBytes(path)[0] == 0xff, "UTF-16");
        var diff = new DiffWindow("Greeting.cs", [new(sample, sample.Replace("안녕하세요", "반갑습니다"), true),
            new("before", "after", false)]) { ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        diff.Show();
        await Task.Delay(150);
        Expect(diff.Viewer.IsSideBySideViewMode && diff.Viewer.NewText.Contains("반갑습니다"), "side by side");
        if (render) Render(diff, "diff");
        diff.Versions.SelectedIndex = 1;
        Expect(diff.Viewer.OldText == "before" && diff.Viewer.NewText == "after", "index vs working");
        diff.Close();
        Console.WriteLine("PASS: editor and diff");
        // ConPTY inherits redirected standard handles from console runners. Start with a private console.
        using var child = Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Checks.exe"))
        {
            UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden,
            ArgumentList = { "--terminal", folder }
        })!;
        try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(25)); }
        catch (TimeoutException) { child.Kill(true); throw; }
        Expect(child.ExitCode == 0, "ConPTY launch, input, directory and exit");
        Console.WriteLine("PASS: ConPTY");
    }

    private static async Task CheckTerminal(string folder)
    {
        var terminal = new TerminalWindow(new Project(folder)) { ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        terminal.Shell.LogConPTYOutput = true;
        var owner = new Window { Left = -20000, Top = -20000, ShowInTaskbar = false };
        owner.Show();
        terminal.Owner = owner;
        terminal.Show();
        var term = terminal.Shell.ConPTYTerm;
        for (var i = 0; i < 120 && !term.TermProcIsStarted; i++) await Task.Delay(50);
        Expect(term.TermProcIsStarted, "terminal start");
        await Task.Delay(800);
        term.WriteToTerm("Write-Output ('check-' + (21*2)); [IO.File]::WriteAllText((Join-Path $pwd 'location.txt'), $pwd.Path)\r");
        var location = Path.Combine(folder, "location.txt");
        for (var i = 0; i < 100 && !File.Exists(location); i++) await Task.Delay(50);
        await Task.Delay(250);
        var log = term.GetConsoleText();
        term.WriteToTerm("exit\r");
        for (var i = 0; i < 100 && terminal.Running; i++) await Task.Delay(50);
        var exited = !terminal.Running;
        if (!exited) term.StopExternalTermOnly();
        await Task.Delay(200);
        Expect(exited, "terminal exit");
        Expect(log.Contains("check-42") && File.ReadAllText(location) == folder, "terminal I/O and directory: " + log);
        await terminal.Shell.RestartTerm();
        var next = terminal.Shell.ConPTYTerm;
        for (var i = 0; i < 120 && !next.TermProcIsStarted; i++) await Task.Delay(50);
        Expect(next.TermProcIsStarted && terminal.Running, "restart");
        owner.Close();
        for (var i = 0; i < 60 && !next.Process.HasExited; i++) await Task.Delay(50);
        Expect(next.Process.HasExited, "owner stops terminal");
    }

    private static async Task CheckGit(string root, bool render)
    {
        var repo = Directory.CreateDirectory(Path.Combine(root, "sample")).FullName;
        var remote = Path.Combine(root, "local.git");
        var other = Path.Combine(root, "peer");
        await Files.Git(repo, "init", "-b", "main");
        await Files.Git(repo, "config", "user.name", "Collivon Checks");
        await Files.Git(repo, "config", "user.email", "check@example.invalid");
        var file = Path.Combine(repo, "a b.txt");
        File.WriteAllText(file, "first");
        await Files.Stage(repo, "a b.txt", true);
        await Files.Stage(repo, "a b.txt", false);
        Expect((await Files.Changes(repo)).Single().Code == "??", "unstage on initial branch");
        await Files.Stage(repo, "a b.txt", true);
        await Files.Git(repo, "commit", "-m", "first");
        await Files.CreateBranch(repo, "feature/local", false);
        Expect(await Files.CurrentBranch(repo) == "feature/local", "branch creation");
        await Files.Git(repo, "switch", "--no-guess", "--", "main");
        await Files.Git(root, "init", "--bare", "-b", "main", remote);
        await Files.Git(repo, "remote", "add", "origin", remote);
        await Files.Git(repo, "push", "--set-upstream", "origin", "refs/heads/main:refs/heads/main");
        await Files.Git(root, "clone", remote, other);
        File.WriteAllText(Path.Combine(other, "a b.txt"), "remote");
        await Files.Git(other, "-c", "user.name=Checks", "-c", "user.email=test@example.invalid", "commit", "-am", "peer");
        await Files.Git(other, "push", "origin", "main");
        await Files.Git(repo, "pull", "--ff-only", "--no-rebase");
        Expect(File.ReadAllText(file) == "remote", "local pull");
        File.WriteAllText(file, "unstaged");
        var checkout = await Files.CreateBranch(repo, "feature/isolated", true);
        try
        {
            Expect(await Files.CurrentBranch(checkout) == "feature/isolated" && await Files.CurrentBranch(repo) == "main"
                && File.ReadAllText(Path.Combine(checkout, "a b.txt")) == "remote" && File.ReadAllText(file) == "unstaged", "clean worktree");
            await TeamWindow.StageTeamFiles(checkout,[new("a b.txt",1,"team")]);
            Expect((await Files.Changes(checkout)).Single().Code=="M " && File.ReadAllText(file)=="unstaged","isolated export");
            try {await TeamWindow.StageTeamFiles(checkout,[new("../escape",1,"bad")]);throw new Exception("path traversal");}
            catch(IOException){}
            await Files.Git(checkout,"restore","--staged","--worktree","--","a b.txt");
        }
        finally
        {
            await Files.Git(repo, "worktree", "remove", checkout);
            var parent = Directory.GetParent(checkout)!;
            if (parent.Name.StartsWith("collivon-") && !parent.EnumerateFileSystemInfos().Any()) parent.Delete();
        }
        await Files.Stage(repo, "a b.txt", true);
        Expect((await Files.Diff(repo, (await Files.Changes(repo)).Single())).Single() == new Files.Comparison("remote", "unstaged", true), "HEAD vs index");
        Expect((await TeamWindow.Tracked(repo)).Single().Text == "unstaged", "tracked sync");
        Expect(PullRequests.Repository("git@github.com:owner/demo.git") == "owner/demo", "origin parse");
        try { PullRequests.Repository("https://bad.example/owner/demo"); throw new Exception("origin not allowed"); }
        catch (IOException) { }
        var gh = Path.Combine(AppContext.BaseDirectory, "gh.exe");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Checks.exe"), gh);
        try
        {
            Expect(Agent.Find("gh") == gh, "mock gh");
            var pulls = new PullRequests(repo, "feature/history") { ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
            pulls.Show();
            for (var i = 0; i < 100 && pulls.Status.Text == ""; i++) await Task.Delay(40);
            pulls.Repo.Text = "owner/demo";
            pulls.RefreshButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (var i = 0; i < 100 && !pulls.Body.IsEnabled; i++) await Task.Delay(50);
            Expect(pulls.Requests.Items.Count == 1, "PR listing " + pulls.Status.Text);
            pulls.Requests.SelectedIndex = 0;
            for (var i = 0; i < 100 && !pulls.Body.IsEnabled; i++) await Task.Delay(50);
            Expect(pulls.MergeButton.IsEnabled && pulls.Patch.Text.Contains("+after"), "PR diff " + pulls.Status.Text);
            if (render) Render(pulls, "pulls");
            pulls.Close();
        }
        finally { File.Delete(gh); }
        var dialog = new GitDialog(repo) { ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        dialog.Show();
        for (var i = 0; i < 120 && !dialog.Actions.IsEnabled; i++) await Task.Delay(50);
        Expect(dialog.BranchName.Text == "main" && dialog.Staged.Text.Contains("a b.txt"), "Git management UI");
        if (render) Render(dialog, "git");
        dialog.Close();
        var app = new MainWindow(new Store(Path.Combine(root, "test.db")), repo)
        {
            ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000
        };
        app.Show();
        var session = (Session)app.DataContext;
        session.Attachments.Add(Attachment.Read(file));
        app.ChangesTab.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        for (var i = 0; i < 100 && app.Changes.Items.Count == 0; i++) await Task.Delay(40);
        app.Changes.SelectedIndex = 0;
        Expect(app.Branch.Text == "main" && app.Unstage.IsEnabled && !app.AddChange.IsEnabled, "git panel");
        if (render) Render(app, "workspace");
        session.Model = "test-model";
        session.Effort = "high";
        session.Draft = "검토";
        await app.Submit();
        Expect(session.Status == "완료" && session.Attachments.Count == 0 && session.Entries[0].Body.Contains("a b.txt")
            && !session.Entries[0].Body.Contains("unstaged"), "attachment history");
        app.DashboardButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var dashboard = app.OwnedWindows.OfType<Dashboard>().Single();
        Expect(dashboard.Rows.Items.OfType<Session>().Any(s => s.Agent == "Claude Code") && dashboard.Rows.Items.Contains(session), "all projects");
        if (render) Render(dashboard, "dashboard");
        dashboard.Close();
        app.Close();
    }

    private static async Task Check(bool render)
    {
        var temp = Directory.CreateTempSubdirectory("Collivon-check-");
        var bin = AppContext.BaseDirectory;
        var fake = Path.Combine(bin, "codex.exe");
        File.Copy(Path.Combine(bin, "Checks.exe"), fake);
        try
        {
            Environment.SetEnvironmentVariable("PATH", bin + ";" + Environment.GetEnvironmentVariable("PATH"));
            Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", "NUL");
            Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", "1");
            Expect(Agent.Find("codex") == fake, "test CLI");
            var root = temp.FullName;
            using (var rsa = System.Security.Cryptography.RSA.Create(2048))
            {
                var key = Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo());
                var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(fake)));
                var signature = rsa.SignData(Encoding.UTF8.GetBytes("1.1.0|" + hash), System.Security.Cryptography.HashAlgorithmName.SHA256,
                    System.Security.Cryptography.RSASignaturePadding.Pss);
                var release = new Release("1.1.0", hash, Convert.ToBase64String(signature));
                Expect(release.Verify(key) && release.Matches(fake) && !(release with { Version = "2.0" }).Verify(key), "update verification");
            }
            var file = Path.Combine(root, "한 글.txt");
            using (var git = Process.Start(new ProcessStartInfo(Agent.Find("git")!, "init -q")
                { WorkingDirectory = root, CreateNoWindow = true }))
            {
                await git!.WaitForExitAsync();
                Expect(git.ExitCode == 0, "git init");
            }
            File.WriteAllText(file, "내용");
            var change = (await Files.Changes(root)).Single();
            Expect(Attachment.Read(file).Data == "내용", "UTF-8 attachment");
            var binary = Path.Combine(root, "data.bin");
            File.WriteAllBytes(binary, [0, 1]);
            try { Attachment.Read(binary); throw new Exception("binary attachment accepted"); }
            catch (IOException) { }
            File.Delete(binary);
            Expect(change.Path == "한 글.txt" && (await Files.Diff(root, change)).Single() == new Files.Comparison("", "내용", false), "untracked");
            using (var git = Process.Start(new ProcessStartInfo(Agent.Find("git")!, "add .")
                { WorkingDirectory = root, CreateNoWindow = true })) await git!.WaitForExitAsync();
            File.WriteAllText(file, "수정");
            var diff = await Files.Diff(root, (await Files.Changes(root)).Single());
            Expect(diff is [{ Before: "", After: "내용", Staged: true }, { Before: "내용", After: "수정", Staged: false }], "staged and working diff");

            var db = Path.Combine(root, "test.db");
            using (var legacy = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                { DataSource = db, Pooling = false }.ToString()))
            {
                legacy.Open();
                using var cmd = legacy.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE sessions(id INTEGER PRIMARY KEY, folder TEXT COLLATE NOCASE, title TEXT, agent TEXT, edit INTEGER, thread TEXT, touched INTEGER);
                    CREATE TABLE entries(id INTEGER PRIMARY KEY, session INTEGER, kind TEXT, sender TEXT, body TEXT, time TEXT);
                    INSERT INTO sessions VALUES (1,'legacy','old','Codex',0,NULL,0);
                    INSERT INTO entries VALUES (1,1,'done','old','record','00:00');
                    """;
                cmd.ExecuteNonQuery();
            }
            using (var store = new Store(db))
            {
                var old = store.Sessions(new Project("legacy")).Single();
                store.Load(old);
                Expect(old.Model == "" && !old.Pinned && old.Entries.Single().Body == "record", "upgrade");
                store.Update(old, "새 이름", true);
                Expect(store.Sessions(old.Project).Single() is { Pinned: true, Title: "새 이름" }, "update");
                store.LinkRepository("one","A",root);
                Expect(store.Repository("one","A")==root && store.Repository("two","A")==null && store.Repository("one","B")==null,"repository scope");
                store.LinkRepository("one","A",null);
                Expect(store.Repository("one","A")==null,"unlink");
                store.Notifications = true;
                Expect(store.Notifications && store.Theme == "Work", "independent notification setting");
                store.Delete(old);
                Expect(!store.Sessions(old.Project).Any(), "delete");
            }
            MainWindow Open(string? folder)
            {
                var store = new Store(db);
                MainWindow w;
                try { w = new MainWindow(store, folder)
                {
                    ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -20000, Top = -20000, Width = 1280, Height = 820
                }; }
                catch { store.Dispose(); throw; }
                w.Show();
                return w;
            }
            var w = Open(null);
            void PickTheme(string key) => Themes.Picker(w, w.store, text => throw new Exception(text)).Children.OfType<Button>()
                .Single(b => (string)b.Tag == key).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Expect(w.NotifyEnabled, "tray restored");
            foreach (var (key, _) in Themes.All)
            {
                PickTheme(key);
                Expect(w.store.Theme == key && Themes.Current == key, "theme saved");
                await Task.Delay(80);
                if (render) Render(w, "personal-" + key);
            }
            PickTheme("Work");
            w.NotifyEnabled = false;
            if (render) Render(w, "welcome");
            Directory.CreateDirectory(Path.Combine(root, "sub"));
            w.Prompt.Text = "한국어 작업 요청";
            w.ActivateFolder(root);
            if (render) Render(w, "project");
            var s = (Session)w.DataContext;
            Expect(s.Draft == "한국어 작업 요청" && w.Providers.SelectedItem?.ToString() == "Codex", "initial view");
            var sub = (TreeViewItem)w.Tree.Items[0];
            sub.IsExpanded = true;
            Expect(sub.Items.Count == 0, "expand folder");
            s.Model = "test-model";
            s.Effort = "high";
            var dialog = new SessionDialog(s) { ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
            dialog.Show();
            Expect(dialog.Model.Text == "test-model" && dialog.Effort.SelectedItem?.ToString() == "high", "model settings");
            if (render) Render(dialog, "settings");
            dialog.Close();
            s.Edit = true;
            await w.Submit();
            Expect(s.Status == "완료" && s.Entries.Count == 4 && s.Thread == ThreadId, $"turn {s.Status} {s.Entries.LastOrDefault()?.Body}");
            if (render) Render(w, "chat");
            var document = MessageDocument.Render(s.Entries[2].Body);
            Expect(document.Blocks.Count == 4 && document.Blocks.LastBlock is Paragraph code &&
                code.Inlines.OfType<Span>().Any(), "Markdown and syntax coloring");
            PickTheme("Dark");
            await Task.Delay(80);
            Expect(((SolidColorBrush)w.FindResource("Surface")).Color.R < 50, "dark theme");
            if (render) Render(w, "dark");
            Expect(((SolidColorBrush)((Grid)w.Content).Background).Color.R < 50, "live window palette");
            w.Close();
            w = Open(null);
            Expect(((SolidColorBrush)w.FindResource("Surface")).Color.R < 50, "theme restored");
            PickTheme("Work");
            Expect(((SolidColorBrush)w.FindResource("Surface")).Color.R == 255, "light theme");
            s = (Session)w.DataContext;
            Expect(s.Entries.Count == 4 && s.Entries[0].Body == "한국어 작업 요청" && !s.Configurable, "restored");
            Expect(s.Effort == "high" && s.Model == "test-model" && s.Usage == "" && s.Entries.Last().Body.Contains("123"), "settings and usage");
            s.Draft = "계속";
            var resume = w.Submit();
            for (var i = 0; i < 100 && s.Pending == null && !resume.IsCompleted; i++) await Task.Delay(40);
            Expect(s.Pending?.Detail == "git status", $"approval: {s.Entries.Last().Body}");
            if (render) Render(w, "approval");
            w.DashboardButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var dashboard = w.OwnedWindows.OfType<Dashboard>().Single();
            Expect(dashboard.WaitingCount.Text == "1" && dashboard.Rows.Items[0] == s && !w.NotifyEnabled, "pending dashboard");
            dashboard.Filter.SelectedIndex = 2;
            Expect(dashboard.Rows.Items.Count == 1, "pending filter");
            s.Pending!.Response.SetResult("");
            while (s.Pending != null) await Task.Delay(10);
            Expect(!dashboard.Rows.HasItems && dashboard.ActiveCount.Text == "1", "live dashboard");
            dashboard.Close();
            s.Draft = "추가";
            w.FollowUp(w, new RoutedEventArgs());
            for (var i = 0; i < 100 && s.Pending == null && !resume.IsCompleted; i++) await Task.Delay(40);
            Expect(s.Pending?.Question == true, "question UI");
            s.Pending!.Response.SetResult("README");
            await resume.WaitAsync(TimeSpan.FromSeconds(5));
            Expect(s.Status == "완료" && s.Entries.Any(x => x.Body == "추가"), "resume");
            s.Draft = "wait";
            var task = w.Submit();
            await Task.Delay(200);
            w.ActivateFolder(Path.Combine(root, "sub"));
            Expect(w.DataContext != s && s.Running, "switch projects");
            var fakeClaude = Path.Combine(bin, "claude.exe");
            File.Copy(Path.Combine(bin, "Checks.exe"), fakeClaude);
            try
            {
                var queue = (Session)w.DataContext;
                queue.Agent = "Claude Code";
                queue.Draft = "변경 사항 검토";
                var first = w.Submit();
                queue.Draft = "second";
                w.FollowUp(w, new RoutedEventArgs());
                queue.Draft = "draft";
                w.DashboardButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                dashboard = w.OwnedWindows.OfType<Dashboard>().Single();
                Expect(dashboard.ActiveCount.Text == "2" && w.RunningCount.Text == "2", "two agents");
                if (render) Render(dashboard, "agents");
                dashboard.Close();
                w.NavigateTo(s);
                Expect(w.DataContext == s && s.Running, "restore running session");
                s.Stop!.Cancel();
                await task.WaitAsync(TimeSpan.FromSeconds(5));
                Expect(!s.Running && s.Status == "중단됨", "cancel");
                await first.WaitAsync(TimeSpan.FromSeconds(6));
                Expect(queue.Status == "완료" && queue.Entries.Count == 6 && queue.Draft == "draft" && queue.Queued == "", "queued follow-up");
            }
            finally
            {
                for(int retry=0;;retry++)
                {
                    try { File.Delete(fakeClaude); break; }
                    catch(Exception e) when(retry<20 && e is IOException or UnauthorizedAccessException) {await Task.Delay(100);}
                }
            }
            w.Close();
            var claude = new Session(new Project(root)) { Agent = "Claude Code" };
            var messages = new List<string>();
            using var writer = new StreamWriter(new MemoryStream());
            var parser = new Transcript(claude, (_, _, body) => messages.Add(body), writer, default);
            await parser.Receive("""{"type":"assistant","message":{"content":[{"type":"text","text":"ok"}]}}""");
            await parser.Receive("""{"type":"result","result":"ok","is_error":false}""");
            Expect(messages.Single() == "ok" && parser.Completed, "Claude result");
            try { await parser.Receive("""{"type":"result","is_error":true,"result":"error"}"""); throw new Exception("Claude error"); }
            catch (IOException ex) when (ex.Message == "error") { }
            await CheckGit(root, render);
            await CheckTools(root, render);
        }
        finally
        {
            foreach (var window in Application.Current.Windows.OfType<MainWindow>().ToArray())
                if (window.IsLoaded && window.DataContext is Session { Running: false }) window.Close();
            File.Delete(fake);
            foreach (var file in temp.EnumerateFiles("*", SearchOption.AllDirectories))
                if (file.IsReadOnly) file.IsReadOnly = false;
            temp.Delete(true);
        }
    }

    internal static void Render(Window window, string name) => File.WriteAllBytes(name + ".local.png", Snapshot(window));

    internal static byte[] Snapshot(Window window)
    {
        window.UpdateLayout();
        return Snapshot((FrameworkElement)window.Content);
    }

    internal static byte[] Snapshot(FrameworkElement root)
    {
        var image = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        image.Render(root);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(image));
        using var output = new MemoryStream();
        png.Save(output);
        return output.ToArray();
    }
}
