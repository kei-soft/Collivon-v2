using System.Diagnostics;
using System.Formats.Tar;
using System.Text;
using System.Text.RegularExpressions;

namespace Collivon.Collaboration;

internal static class Sandbox
{
    const string Script = """
        tar -xf - || exit 125
        timeout -s KILL 30 /bin/sh .collivon-command </dev/null >&2 || exit $?
        if [ -f "$1" ] && [ ! -L "$1" ]; then printf 'OK\n'; cat "$1"; fi
        """;

    internal static string[] Resources(JobLimit limits,bool large)
    {
        var cpu=limits.CpuMilli==0?1000:Math.Clamp(limits.CpuMilli,100,1000);
        var maximum=large?1024:256;
        var memory=limits.MemoryMiB==0?maximum:Math.Clamp(limits.MemoryMiB,64,maximum);
        return [FormattableString.Invariant($"--cpus={cpu/1000m}"),$"--memory={memory}m",$"--memory-swap={memory}m"];
    }

    internal static ProcessStartInfo Docker(params string[] args)
    {
        var start = new ProcessStartInfo("docker")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        start.Environment.Remove("COLLIVON_CENTAUR_WSL");
        start.Environment.Remove("COLLIVON_CENTAUR_API_KEY");
        start.Environment.Remove("COLLIVON_TEAM_KEY");
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return start;
    }

    internal static Process Launch(params string[] args) => Process.Start(Docker(args)) ?? throw new IOException("Docker CLI를 실행할 수 없습니다.");

    internal static byte[] Pack(Page[] pages, string command)
    {
        using var buffer = new MemoryStream();
        using (var tar = new TarWriter(buffer, TarEntryFormat.Pax, true))
        {
            void Add(string name, string text)
            {
                using var data = new MemoryStream(Encoding.UTF8.GetBytes(text));
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name)
                {
                    DataStream = data, Uid = 65534, Gid = 65534,
                    Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                });
            }
            foreach (var page in pages) Add(page.Name, page.Text);
            Add(".collivon-command", command.Replace("\r\n", "\n"));
        }
        return buffer.ToArray();
    }

    internal static async Task<string> Read(StreamReader reader, int limit, Func<string, Task>? update, CancellationToken token)
    {
        var result = new StringBuilder();
        var buffer = new char[2048];
        var timer = Stopwatch.StartNew();
        while (await reader.ReadAsync(buffer, token) is var count && count > 0)
        {
            if (result.Length + count > limit) throw new IOException("출력 크기 한도를 초과했습니다.");
            result.Append(buffer, 0, count);
            if (update != null && (result.Length == count || timer.ElapsedMilliseconds >= 180))
            {
                await update(result.ToString());
                timer.Restart();
            }
        }
        if (update != null && result.Length != 0) await update(result.ToString());
        return result.ToString();
    }

    internal static void Remove(string name)
    {
        using var cleanup = Launch("rm", "-f", name);
        if (!cleanup.WaitForExit(5000)) { cleanup.Kill(true); throw new IOException($"컨테이너 정리 시간 초과 {name}"); }
        if (cleanup.ExitCode != 0 && !cleanup.StandardError.ReadToEnd().Contains("No such container"))
            throw new IOException($"컨테이너 정리 상태를 확인하세요. {name}");
    }

    public static async Task<(string Status, Page? Proposal)> Execute(string image, string id, string command,
        Page[] pages, Page file, Func<string, Task> update, CancellationToken stop, bool verification,JobLimit limits)
    {
        if (!Regex.IsMatch(image, @"\A[a-zA-Z0-9][a-zA-Z0-9_.:/@-]*\z")) throw new IOException("이미지 이름을 확인하세요.");
        var name = "collivon-job-" + id;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(verification ? 130 : 35));
        var token = timeout.Token;
        var script = verification ? "tar -xf - || exit 125\ntimeout -s KILL 120 /bin/sh .collivon-command </dev/null >&2" : Script;
        using var process = Launch(["run", "--rm", "--pull=never", "--name", name, "--network=none",
            "--read-only", "--cap-drop=ALL", "--security-opt=no-new-privileges", "--user=65534:65534",
            ..Resources(limits,verification), "--pids-limit=64", "--log-driver=none",
            verification && image=="collivon-languages:1" ? "--tmpfs=/work:rw,exec,nosuid,nodev,size=256m,mode=1777" :
            verification ? "--tmpfs=/work:rw,nosuid,nodev,size=256m,mode=1777" : "--tmpfs=/work:rw,nosuid,nodev,size=32m,mode=1777",
            verification ? "--tmpfs=/tmp:rw,nosuid,nodev,size=128m,mode=1777" : "--tmpfs=/tmp:rw,nosuid,nodev,size=16m,mode=1777",
            "--workdir=/work", "--env=HOME=/tmp", "-i", "--entrypoint=/bin/sh", image, "-c", script.ReplaceLineEndings("\n"), "collivon", file.Name]);
        var output = Read(process.StandardError, 32768, update, token);
        var contents = Read(process.StandardOutput, 65539, null, token);
        var exit = process.WaitForExitAsync(token);
        var completed = false;
        try
        {
            await process.StandardInput.BaseStream.WriteAsync(Pack(pages, command), token);
            process.StandardInput.Close();
            var pending = new List<Task> { output, contents, exit };
            while (pending.Count != 0)
            {
                var task = await Task.WhenAny(pending);
                pending.Remove(task);
                await task;
            }
            completed = true;
            if (process.ExitCode != 0) return ($"종료 코드 {process.ExitCode}", null);
            if (verification) return ("완료", null);
            var result = await contents;
            var text = result.StartsWith("OK\n", StringComparison.Ordinal) ? result[3..] : null;
            if (text != null && text != file.Text)
            {
                if (text.Contains('\0') || text.Contains('\uFFFD')) return ("완료 · 텍스트 변환 불가", null);
                return ("완료", file with { Text = text });
            }
            return ("완료", null);
        }
        catch (OperationCanceledException) { return (stop.IsCancellationRequested ? "중지됨" : "시간 초과", null); }
        finally
        {
            if (!completed)
            {
                await timeout.CancelAsync();
                if (!process.HasExited) process.Kill(true);
                Remove(name);
            }
        }
    }
}
