using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Collivon;

internal static class Agent
{
    public static string? Find(string name)
    {
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';')
            .Select(x => x.Trim().Trim('"')).Where(Path.IsPathFullyQualified);
        foreach (var dir in dirs)
        {
            var exe = Path.Combine(dir, name + ".exe");
            if (File.Exists(exe)) return exe;
            if (name == "claude") exe = Path.Combine(dir, @"node_modules\@anthropic-ai\claude-code\bin\claude.exe");
            if (name == "codex") exe = Path.Combine(dir,
                @"node_modules\@openai\codex\node_modules\@openai\codex-win32-x64\vendor\x86_64-pc-windows-msvc\bin\codex.exe");
            if (File.Exists(exe)) return exe;
        }
        return null;
    }

    public static ProcessStartInfo StartInfo(Session s)
    {
        var codex = s.Agent == "Codex";
        var name = codex ? "codex" : "claude";
        var exe = Find(name) ?? throw new FileNotFoundException($"{s.Agent} CLI를 찾을 수 없습니다. 설치와 PATH를 확인한 뒤 Collivon을 다시 시작하세요.");
        var utf8 = new UTF8Encoding(false);
        var info = new ProcessStartInfo(exe)
        {
            WorkingDirectory = s.Project.Folder, CreateNoWindow = true, UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = utf8, StandardOutputEncoding = utf8, StandardErrorEncoding = utf8
        };
        Arguments(info, s);
        return info;
    }

    internal static void Arguments(ProcessStartInfo info, Session s)
    {
        var codex = s.Agent == "Codex";
        if (s.Thread != null && !Guid.TryParse(s.Thread, out _))
            throw new InvalidDataException("세션 ID가 잘못되었습니다. 새 세션을 시작하세요.");
        if (s.Model.Length > 120 || s.Model.StartsWith('-') || s.Model.Any(char.IsWhiteSpace))
            throw new InvalidDataException("모델 ID는 공백 없이 입력하세요.");
        if (!Efforts.Contains(s.Effort)) throw new InvalidDataException("추론 강도를 확인하세요.");
        List<string> args;
        if (codex) args = ["app-server", "--stdio"];
        else
        {
            args = ["-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose",
                    "--include-partial-messages", "--strict-mcp-config", "--permission-prompt-tool", "stdio"];
            if (s.Edit) args.AddRange(["--permission-mode", "manual"]);
            else args.AddRange(["--permission-mode", "dontAsk", "--tools", "Read,Grep,Glob", "--allowedTools", "Read,Grep,Glob"]);
            if (s.Model != "") args.AddRange(["--model", s.Model]);
            if (s.Effort != "") args.AddRange(["--effort", s.Effort]);
            if (s.Thread != null) args.AddRange(["--resume", s.Thread]);
        }
        foreach (var arg in args) info.ArgumentList.Add(arg);
    }

    public static readonly string[] Efforts = ["", "low", "medium", "high", "xhigh", "max"];

    public static string[] Models(string provider)
    {
        if (provider != "Codex") return ["sonnet", "opus", "haiku"];
        var home = Environment.GetEnvironmentVariable("CODEX_HOME")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        try
        {
            using var cache = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(home, "models_cache.json")));
            return cache.RootElement.GetProperty("models").EnumerateArray()
                .Where(m => m.TryGetProperty("visibility", out var v) && v.GetString() == "list")
                .Select(m => m.GetProperty("slug").ToString()).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return [];
        }
    }

    public static async Task Run(ProcessStartInfo info, Session s, string prompt, Action<string, string, string> append, CancellationToken token,
        IReadOnlyList<Attachment>? files = null)
    {
        using var process = Process.Start(info) ?? throw new IOException("CLI 시작 실패");
        void Kill()
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
        }
        using var cancel = token.Register(Kill);
        using var disconnected = CancellationTokenSource.CreateLinkedTokenSource(token);
        process.EnableRaisingEvents = true;
        void Disconnect(object? sender, EventArgs args)
        {
            try { disconnected.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        process.Exited += Disconnect;
        var transcript = new Transcript(s, append, process.StandardInput, disconnected.Token);
        try
        {
            var errors = process.StandardError.ReadToEndAsync();
            await transcript.Start(prompt, files ?? []);
            while (!transcript.Completed && await process.StandardOutput.ReadLineAsync(token) is { } line)
            {
                token.ThrowIfCancellationRequested();
                if (line.Length != 0) await transcript.Receive(line);
            }
            s.Steer = null;
            process.StandardInput.Close();
            var drain = process.StandardOutput.ReadToEndAsync();
            try { await process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (TimeoutException) { Kill(); await process.WaitForExitAsync(token); }
            await drain;
            token.ThrowIfCancellationRequested();
            var detail = (await errors).Trim();
            if (!transcript.Completed || process.ExitCode != 0)
                throw new IOException($"CLI 종료 코드 {process.ExitCode}\n{detail[Math.Max(0, detail.Length - 1800)..]}");
        }
        finally
        {
            process.Exited -= Disconnect;
            s.Steer = null;
            transcript.FinishSteer();
            Kill();
        }
    }
}
