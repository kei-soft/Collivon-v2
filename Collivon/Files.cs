using System.Diagnostics;
using System.IO;
using System.Text;

namespace Collivon;

internal sealed record Change(string Code, string Path);

internal static class Files
{
    internal static async Task<string> Git(string folder, params string[] args) =>
        Encoding.UTF8.GetString(await GitBytes(folder, args));

    private static Task<byte[]> GitBytes(string folder, params string[] args) => Execute(folder, "git", args);

    internal static async Task<string> GitHub(string folder, params string[] args) =>
        Encoding.UTF8.GetString(await Execute(folder, "gh", args));

    private static async Task<byte[]> Execute(string folder, string tool, string[] args)
    {
        var exe = Agent.Find(tool) ?? throw new FileNotFoundException(tool == "git" ? "Git을 설치한 후 다시 시작하세요." : "GitHub CLI를 설치하고 gh auth login을 실행하세요.");
        var start = new ProcessStartInfo(exe)
        {
            WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        if (tool == "git")
        {
            start.ArgumentList.Add("--literal-pathspecs");
            start.ArgumentList.Add("--no-optional-locks");
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("core.quotepath=false");
        }
        else
        {
            start.Environment["GH_PROMPT_DISABLED"] = "1";
            start.Environment["GH_HOST"] = "github.com";
            start.Environment["GH_NO_UPDATE_NOTIFIER"] = "1";
        }
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var p = Process.Start(start)!;
        var errors = p.StandardError.ReadToEndAsync();
        try
        {
            var buf = new byte[8192];
            var result = new MemoryStream();
            using var timeout = new CancellationTokenSource();
            if (tool == "gh") timeout.CancelAfter(TimeSpan.FromMinutes(1));
            while (await p.StandardOutput.BaseStream.ReadAsync(buf, timeout.Token) is var n && n > 0)
            {
                result.Write(buf, 0, n);
                if (result.Length > 2_000_000) throw new IOException("Git 출력이 너무 큽니다. 터미널에서 확인하세요.");
            }
            await p.WaitForExitAsync();
            var err = (await errors).Trim();
            if (p.ExitCode != 0)
                throw new IOException(err.Contains("not a git repository") ? "Git 저장소가 아닙니다." :
                    err.Length > 0 ? err : result.Length > 0 ? Encoding.UTF8.GetString(result.ToArray()) : $"Git 종료 코드 {p.ExitCode}");
            return result.ToArray();
        }
        finally
        {
            if (!p.HasExited) p.Kill(true);
        }
    }

    public static async Task<string> CreateBranch(string folder, string name, bool separate)
    {
        if (name.Length == 0 || name.StartsWith('-') || name.Contains("@{") || name == "HEAD")
            throw new ArgumentException("유효한 새 브랜치 이름을 입력하세요.");
        await Git(folder, "check-ref-format", "refs/heads/" + name);
        if (!separate)
        {
            await Git(folder, "switch", "-c", name);
            return folder;
        }
        var repo = new DirectoryInfo((await Git(folder, "rev-parse", "--show-toplevel")).TrimEnd('\r', '\n'));
        if (repo.Name.Length == 0 || repo.Parent == null) throw new IOException("저장소 경로를 확인하세요.");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var target = Path.Combine(home, ".codex", "worktrees", $"collivon-{Guid.NewGuid():N}"[..17], repo.Name);
        await Git(folder, "worktree", "add", "-b", name, target, "HEAD");
        return target;
    }

    public static async Task<string> CurrentBranch(string folder)
    {
        var branch = (await Git(folder, "branch", "--show-current")).TrimEnd();
        return branch.Length == 0 ? "HEAD 분리됨" : branch;
    }

    public static async Task Stage(string folder, string path, bool staged)
    {
        if (staged) await Git(folder, "add", "--", path);
        else await Git(folder, "reset", "-q", "--", path);
    }

    public static async Task<List<Change>> Changes(string folder)
    {
        var status = await Git(folder, "status", "--porcelain=v1", "-z", "--no-renames", "-uall", "--", ".");
        var prefix = (await Git(folder, "rev-parse", "--show-prefix")).TrimEnd('\n', '\r');
        return status.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Where(row => row[3..].StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(row => new Change(row[..2], row[(3 + prefix.Length)..])).ToList();
    }

    internal record Comparison(string Before, string After, bool Staged);

    public static async Task<List<Comparison>> Diff(string folder, Change change)
    {
        var (code, path) = change;
        if (code.Contains('U') || code is "AA" or "DD")
            throw new IOException("병합 충돌은 터미널에서 git diff로 확인하세요.");
        async Task<string> Blob(string source) =>
            TextFile.Decode(await GitBytes(folder, "cat-file", "blob", $"{source}:./{path}"));
        var index = code == "??" || code[0] == 'D' || code[1] == 'A' ? "" : await Blob("");
        List<Comparison> result = [];
        if (code[0] is not (' ' or '?'))
            result.Add(new(code[0] == 'A' ? "" : await Blob("HEAD"), index, true));
        if (code[1] != ' ')
            result.Add(new(index, code[1] == 'D' ? "" : new TextFile(folder, Path.Combine(folder, path)).Text, false));
        if (result.Any(pair => TooLarge(pair.Before) || TooLarge(pair.After)))
            throw new IOException("비교할 내용이 너무 큽니다. 터미널에서 git diff로 확인하세요.");
        return result;

        static bool TooLarge(string text) => text.Length > 150_000 || text.Count(c => c == '\n') > 3000
            || text.Split('\n').Any(line => line.Length > 4000);
    }
}
