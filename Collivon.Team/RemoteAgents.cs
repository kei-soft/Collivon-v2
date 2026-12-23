using System.Text.RegularExpressions;
using Microsoft.AspNetCore.SignalR;

namespace Collivon.Collaboration;

internal sealed class RemoteAgents(string provider)
{
    static readonly string? Image = Environment.GetEnvironmentVariable("COLLIVON_AGENT_IMAGE");
    static readonly string Network = Environment.GetEnvironmentVariable("COLLIVON_AGENT_NETWORK") ?? "none";
    static readonly string? Codex = Environment.GetEnvironmentVariable("COLLIVON_CODEX_URL");
    static readonly string? Claude = Environment.GetEnvironmentVariable("COLLIVON_CLAUDE_URL");
    static bool Endpoint(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" && uri.UserInfo == "" && uri.Query == "" && uri.Fragment == "";
    public static readonly string[] Available = Image == null || !Regex.IsMatch(Image, @"\A[\w][\w./:@-]*\z") ||
        Network is "host" or "default" or "bridge" || !Regex.IsMatch(Network, @"\A[\w][\w.-]*\z") ? [] :
        new[] { "Codex", "Claude Code" }.Where(p => Endpoint(p == "Codex" ? Codex : Claude)).ToArray();

    public readonly Session Session = new(new Project("/work")) { Agent = provider, Edit = true };
    private readonly object sync = new();
    private string log = "";
    private Interaction? pending;
    private Decision? decision;

    void Append(string kind, string sender, string text)
    {
        lock (sync)
        {
            log += $"{sender}  ·  {text}\n";
            if (log.Length > 30000) log = log[^30000..];
        }
    }

    RunInfo Snapshot(RunInfo info)
    {
        lock (sync)
        {
            if (pending != Session.Pending)
            {
                pending = Session.Pending;
                if (pending?.Detail.Length > 32000)
                {
                    pending.Response.TrySetResult(null);
                    Append("tool", "자동 거절", "요청이 너무 큽니다.");
                    pending = null;
                }
                decision = pending == null ? null : new(Guid.NewGuid().ToString("N"), pending.Title, pending.Detail, pending.Question);
            }
            var text = Session.Live;
            return info with { Output = log + (text.Length > 16000 ? text[^16000..] : text), Pending = decision,
                CanSteer = pending == null && (Session.Steer != null || provider == "Claude Code" && Session.Queued == "") };
        }
    }

    public bool Decide(string request, string? answer)
    {
        lock (sync)
        {
            if (decision?.Id != request || pending == null || pending != Session.Pending || answer?.Length > 4000)
                throw new HubException("이미 처리되었거나 만료된 요청입니다.");
            return pending.Response.TrySetResult(answer);
        }
    }

    public async Task<bool> Steer(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 4000 || Session.Pending != null) throw new HubException("지시와 대기 중인 요청을 확인하세요.");
        if (provider == "Claude Code" && Session.Queued == "") Session.Queued = text;
        else if (Session.Steer is { } steer) await steer(text);
        else throw new HubException("현재 추가 지시를 받을 수 없습니다.");
        return true;
    }

    public async Task<RunInfo> Run(RunInfo info, Page[] pages, Page file, Func<RunInfo,Task> update, CancellationToken stop,JobLimit limits)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var token = timeout.Token;
        var name = "collivon-agent-" + info.Id;
        var codex = provider == "Codex";
        var setup = codex ? $"""
            model_provider="gateway"
            [model_providers.gateway]
            name="Team"
            base_url={System.Text.Json.JsonSerializer.Serialize(Codex)}
            wire_api="responses"
            """ : "";
        var command = "tar -xf - && mkdir -p /tmp/codex && mv .collivon-command /tmp/codex/config.toml && echo READY && exec sleep 620";
        using var box = Sandbox.Launch(["run", "--rm", "--name", name, "--network=" + Network, "--pull=never",
            "--user=65534:65534", "--read-only", "--cap-drop=ALL", "--security-opt=no-new-privileges",
            ..Sandbox.Resources(limits,true), "--pids-limit=128", "--log-driver=none",
            "--tmpfs=/work:rw,nosuid,nodev,size=128m,mode=1777", "--tmpfs=/tmp:rw,nosuid,nodev,size=128m,mode=1777",
            "--workdir=/work", "--env=HOME=/tmp", "--env=CODEX_HOME=/tmp/codex", "--env=CLAUDE_CONFIG_DIR=/tmp/claude",
            "--env=CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC=1", "--env=ANTHROPIC_API_KEY=team-gateway",
            "--env=ANTHROPIC_BASE_URL=" + (codex ? "" : Claude), "--entrypoint=/bin/sh", "-i", Image!, "-c", command]);
        try
        {
            var errors = box.StandardError.ReadToEndAsync(token);
            await box.StandardInput.BaseStream.WriteAsync(Sandbox.Pack(pages, setup), token);
            box.StandardInput.Close();
            if (await box.StandardOutput.ReadLineAsync(token) != "READY") throw new IOException(await errors);
            var prompt = info.Command;
            do
            {
                var start = Sandbox.Docker("exec", "-i", name, codex ? "codex" : "claude");
                Agent.Arguments(start, Session);
                var turn = Agent.Run(start, Session, prompt, Append, token);
                while (!turn.IsCompleted)
                {
                    var current = Snapshot(info);
                    if (info != current) await update(info = current);
                    await Task.WhenAny(turn, Task.Delay(180, token));
                    token.ThrowIfCancellationRequested();
                }
                await turn;
                prompt = Session.Queued;
                Session.Queued = "";
                if (prompt != "") Append("user", "추가 지시", prompt);
            } while (prompt != "");
            using var read = Sandbox.Launch("exec", name, "cat", "./" + file.Name);
            var text = await Sandbox.Read(read.StandardOutput, 65536, null, token);
            await read.WaitForExitAsync(token);
            var change = read.ExitCode == 0 && text != file.Text && !text.Contains('\0') && !text.Contains('\uFFFD');
            return Snapshot(info) with { Status = "완료", Proposal = change ? file with { Text = text } : null, CanSteer = false, Pending = null };
        }
        catch (OperationCanceledException) { return info with { Status = stop.IsCancellationRequested ? "중지됨" : "시간 초과", Pending = null, CanSteer = false }; }
        finally
        {
            if (!box.HasExited) box.Kill(true);
            Sandbox.Remove(name);
        }
    }
}

internal sealed partial class Room
{
    RemoteAgents? activeAgent;

    public Task<bool> Answer(string id, string request, string? text)
    {
        RequireDriver(id);
        if(answering!=null && run?.Pending?.Id==request)
        {
            if(text!=null && (string.IsNullOrWhiteSpace(text) || text.Length>4000 || text.Contains('\0')))
                throw new HubException("응답은 1~4,000자로 입력하세요.");
            if(!answering.TrySetResult(text)) throw new HubException("이미 처리한 질문입니다.");
            accounts.Log(AccountId(id),text==null?"질문 거절":"질문 응답",request);
            return Task.FromResult(true);
        }
        if (activeAgent == null || run?.Pending?.Id != request) throw new HubException("만료된 요청입니다.");
        var accepted = activeAgent.Decide(request, text);
        if (accepted) accounts.Log(AccountId(id), text == null ? "거절" : "승인·응답", request);
        return Task.FromResult(accepted);
    }

    public async Task<bool> Direct(string id, string jobId, string text, string? suggestedBy = null)
    {
        RequireDriver(id);
        if (run?.Id == jobId && run.CanSteer && run.Status=="실행 중" && Centaur.Agents.Contains(run.Agent))
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length>2000 || text.Contains('\0'))
                throw new HubException("추가 지시는 1~2,000자로 입력하세요.");
            if (followUp!=null || cancellation?.IsCancellationRequested!=false) throw new HubException("이전 지시를 전달하는 중이거나 작업이 끝나가고 있습니다.");
            var actor=AccountId(id);
            accounts.CheckBudget();
            followUp=new(actor,Person(id).Name+(suggestedBy==null?"":$" ({suggestedBy} 제안)"),text.Trim(),AgentSession(accounts.Local?id:actor,run.Agent!));
            accounts.Log(actor,"추가 지시",jobId);
            run=run with {CanSteer=false,QueuedInstruction=$"{followUp.Name} · {followUp.Text}"};
            await Team.SendAsync("Run",run);
            Deliver();
            return true;
        }
        if (activeAgent == null || run?.Id != jobId || !run.CanSteer) throw new HubException("추가 지시를 받을 수 없습니다.");
        accounts.Log(AccountId(id), "추가 지시", jobId);
        return await activeAgent.Steer(text);
    }
}
