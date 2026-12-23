using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;

namespace Collivon;

public partial class PullRequests : Window
{
    internal record Pull(int Number, string Title, string HeadRefName, string BaseRefName, string HeadRefOid, bool IsDraft)
    {
        public string Label => $"#{Number}  {Title}";
    }

    private readonly string folder, branch;
    private string loadedRepo = "";
    private bool busy;

    public PullRequests(string folder, string branch)
    {
        this.folder = folder;
        this.branch = branch;
        InitializeComponent();
        Head.Text = "원본 브랜치  ·  " + branch;
        Loaded += async (_, _) =>
        {
            try { Repo.Text = Repository((await Files.Git(folder, "remote", "get-url", "origin")).Trim()); }
            catch { Status.Text = "소유자/저장소를 입력하세요. GitHub CLI 로그인이 필요합니다."; }
        };
        Closing += (_, e) => e.Cancel = busy;
        Repo.TextChanged += (_, _) => { loadedRepo = ""; Requests.ItemsSource = null; ClearPreview(); };
    }

    internal static string Repository(string input)
    {
        var match = Regex.Match(input, @"\A(?:(?:https://github\.com/|git@github\.com:|ssh://git@github\.com/))?([a-zA-Z0-9][\w-]*/[\w-][\w.-]*?)(?:\.git)?/?\z");
        return match.Success ? match.Groups[1].Value : throw new IOException("github.com의 소유자/저장소를 입력하세요.");
    }

    void ClearPreview() { Patch.Clear(); Summary.Text = ""; MergeButton.IsEnabled = false; }
    bool Confirm(string prompt) => MessageBox.Show(this, prompt, "GitHub", MessageBoxButton.YesNo,
        MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    async Task Work(Func<string,Task> action)
    {
        if (busy) return;
        busy = true;
        Repo.IsEnabled = Body.IsEnabled = false;
        Status.Text = "GitHub 요청 중…";
        try { await action(Repository(Repo.Text.Trim())); if (Status.Text == "GitHub 요청 중…") Status.Text = ""; }
        catch (Exception ex) { Status.Text = ex.Message; Status.ToolTip = ex.Message; }
        finally { busy = false; Repo.IsEnabled = Body.IsEnabled = true; }
    }

    async void Connect(object sender, RoutedEventArgs e) => await Work(async repo =>
    {
        if (!Confirm($"현재 프로젝트에 https://github.com/{repo}.git 을 origin으로 추가할까요?")) return;
        await Files.Git(folder, "remote", "add", "origin", $"https://github.com/{repo}.git");
        Status.Text = "origin을 연결했습니다.";
    });

    async Task List(string repo)
    {
        var json = await Files.GitHub(folder, "pr", "list", "--repo", repo, "--limit", "100", "--state", "open",
            "--json", "number,title,headRefName,baseRefName,headRefOid,isDraft");
        var rows = JsonSerializer.Deserialize<Pull[]>(json, JsonSerializerOptions.Web)!;
        Requests.ItemsSource = rows;
        loadedRepo = repo;
        ClearPreview();
        Status.Text = $"열린 PR {rows.Length}개 · 최대 100개";
    }

    async void Refresh(object sender, RoutedEventArgs e) => await Work(List);

    async void SelectPr(object sender, SelectionChangedEventArgs e)
    {
        ClearPreview();
        if (Requests.SelectedItem is not Pull pr) return;
        await Work(async repo =>
        {
            if (loadedRepo != repo) return;
            Patch.Text = await Files.GitHub(folder, "pr", "diff", pr.Number.ToString(), "--repo", repo, "--color", "never");
            Summary.Text = $"{pr.HeadRefName} → {pr.BaseRefName}  ·  {pr.HeadRefOid[..7]}";
            MergeButton.IsEnabled = !pr.IsDraft;
        });
    }

    async void Create(object sender, RoutedEventArgs e) => await Work(async repo =>
    {
        if (Subject.Text.Trim() == "" || Base.Text.Trim() == "" || Base.Text.StartsWith('-')) throw new IOException("대상 브랜치와 PR 제목을 입력하세요.");
        if (Repository((await Files.Git(folder, "remote", "get-url", "origin")).Trim()) != repo ||
            (await Files.CurrentBranch(folder)) != branch) throw new IOException("origin과 현재 브랜치를 다시 확인하세요.");
        if (!Confirm($"{repo}\n{branch} → {Base.Text}\n원격에 푸시한 커밋으로 PR을 만들까요?")) return;
        var url = await Files.GitHub(folder, "pr", "create", "--repo", repo, "--head", branch, "--base", Base.Text.Trim(),
            "--title", Subject.Text.Trim(), "--body", Details.Text);
        Subject.Clear();
        Details.Clear();
        await List(repo);
        Status.Text = url.Trim();
    });

    async void Merge(object sender, RoutedEventArgs e) => await Work(async repo =>
    {
        if (Requests.SelectedItem is not Pull pr || loadedRepo != repo || pr.IsDraft) return;
        if (!Confirm($"{repo}  ·  {pr.Label}\n{pr.HeadRefName} → {pr.BaseRefName}\n검토한 커밋을 병합할까요?")) return;
        await Files.GitHub(folder, "pr", "merge", pr.Number.ToString(), "--repo", repo, "--merge", "--match-head-commit", pr.HeadRefOid);
        await List(repo);
    });
}
