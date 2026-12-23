using System.ComponentModel;
using System.IO;
using System.Windows;

namespace Collivon;

public partial class GitDialog : Window
{
    private readonly string folder;
    private string staged = "";
    private bool busy;
    internal string? Checkout { get; private set; }

    internal GitDialog(string folder)
    {
        this.folder = folder;
        InitializeComponent();
        FolderLabel.Text = folder;
    }

    private void GuardClose(object? sender, CancelEventArgs e) => e.Cancel = busy;
    private void InitializeGit(object sender, RoutedEventArgs e) => Run(() => Task.FromResult(""));

    private async Task<string> StagedPaths() =>
        await Files.Git(folder, "diff", "--cached", "--name-status", "--no-renames", "--no-ext-diff");

    private async void Run(Func<Task<string>> action)
    {
        if (busy) return;
        busy = true;
        Actions.IsEnabled = false;
        Status.Text = "Git 작업 중…";
        try
        {
            Status.Text = await action();
            if (Checkout != null) return;
            var branch = await Files.CurrentBranch(folder);
            BranchName.Text = branch;
            Branches.ItemsSource = (await Files.Git(folder, "for-each-ref", "--format=%(refname:short)", "refs/heads"))
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            Branches.SelectedItem = branch;
            staged = await StagedPaths();
            Staged.Text = staged == "" ? "Git 변경 탭에서 파일을 스테이징하세요." : staged.TrimEnd();
            CommitButton.IsEnabled = staged != "";
        }
        catch (Exception ex)
        {
            Status.Text = "Git 작업을 완료하지 못했습니다.";
            MessageBox.Show(this, ex.Message, "Git", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            Actions.IsEnabled = true;
            busy = false;
            if (Checkout != null) DialogResult = true;
        }
    }

    private bool Confirm(string question) => MessageBox.Show(this, question, "Git 작업 확인", MessageBoxButton.YesNo,
        MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    private async Task RequireClean()
    {
        if ((await Files.Git(folder, "status", "--porcelain")).Length > 0)
            throw new IOException("미커밋 변경이 있습니다. 먼저 변경을 정리하거나 별도 워크트리를 만드세요.");
    }

    private void Switch(object sender, RoutedEventArgs e) => Run(async () =>
    {
        if (Branches.SelectedItem is not string branch || branch == BranchName.Text) return "";
        await RequireClean();
        await Files.Git(folder, "switch", "--no-guess", "--", branch);
        return $"{branch} 브랜치로 전환했습니다.";
    });

    private void Create(object sender, RoutedEventArgs e) => Run(async () =>
    {
        var separate = Separate.IsChecked == true;
        var name = NameInput.Text.Trim();
        if (!separate) await RequireClean();
        var path = await Files.CreateBranch(folder, name, separate);
        if (separate) Checkout = path;
        NameInput.Clear();
        return $"{name} 브랜치를 만들었습니다.";
    });

    private void Commit(object sender, RoutedEventArgs e) => Run(async () =>
    {
        var message = CommitMessage.Text.Trim();
        if (message.Length == 0) return "커밋 메시지를 입력하세요.";
        if (staged != await StagedPaths() || BranchName.Text != await Files.CurrentBranch(folder))
            return "변경 사항이 바뀌었습니다. 목록을 다시 확인하세요.";
        if (!Confirm($"{BranchName.Text} 브랜치에 저장소 전체의 스테이징된 변경을 커밋할까요?\n\n{message}")) return "";
        await Files.Git(folder, "commit", "-m", message);
        CommitMessage.Clear();
        return "커밋했습니다.";
    });

    private void Pull(object sender, RoutedEventArgs e) => Run(async () =>
    {
        await RequireClean();
        var upstream = (await Files.Git(folder, "rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{upstream}")).Trim();
        if (!Confirm($"{upstream}의 변경을 현재 브랜치로 가져올까요?")) return "";
        await Files.Git(folder, "pull", "--ff-only", "--no-rebase");
        return "원격 변경을 확인했습니다.";
    });

    private void OpenPullRequests(object sender, RoutedEventArgs e) =>
        new PullRequests(folder, BranchName.Text) { Owner = this }.ShowDialog();

    private void Push(object sender, RoutedEventArgs e) => Run(async () =>
    {
        var branch = (await Files.Git(folder, "symbolic-ref", "--short", "HEAD")).Trim();
        if (!Confirm($"{branch}의 커밋을 origin의 같은 이름 브랜치에 전송하고 추적하도록 설정할까요?")) return "";
        await Files.Git(folder, "push", "--set-upstream", "origin", $"refs/heads/{branch}:refs/heads/{branch}");
        return "origin으로 전송했습니다.";
    });
}
