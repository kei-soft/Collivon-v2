using System.IO;
using System.Text.Json;

namespace Collivon;

internal sealed class Transcript(Session session, Action<string, string, string> append, StreamWriter writer, CancellationToken token)
{
    private object[] input = [];
    private string turn = "";
    private string? pendingSteer;
    private readonly Dictionary<string,string> patches = [];
    private bool answered;
    private readonly SemaphoreSlim sending = new(1);
    public bool Completed { get; private set; }

    private static JsonElement Get(JsonElement node, string key) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(key, out var value) ? value : default;
    private static string Field(JsonElement node, string key) => Get(node, key).ToString();

    private async Task Send(object message)
    {
        await sending.WaitAsync(token);
        try
        {
            await writer.WriteLineAsync(JsonSerializer.Serialize(message));
            await writer.FlushAsync();
        }
        finally { sending.Release(); }
    }

    private Task Rpc(int id, string method, object parameters) => Send(new { id, method, @params = parameters });
    public Task Start(string text, IReadOnlyList<Attachment> files)
    {
        input = Attachment.Input(text, files, session.Agent == "Codex");
        return session.Agent == "Codex"
            ? Rpc(1, "initialize", new { clientInfo = new { name = "collivon_wpf", version = "1.0" } })
            : Send(new { type = "user", message = new { role = "user", content = input } });
    }

    private async Task Steer(string text)
    {
        if (pendingSteer != null) throw new InvalidOperationException("이전 추가 지시의 수신을 확인하고 있습니다.");
        pendingSteer = text;
        try { await Rpc(4, "turn/steer", new { threadId = session.Thread, expectedTurnId = turn, input = Attachment.Input(text, [], true) }); }
        catch { pendingSteer = null; throw; }
    }

    public void FinishSteer()
    {
        if (pendingSteer == null) return;
        session.Draft = (pendingSteer + "\n" + session.Draft).TrimEnd();
        pendingSteer = null;
    }

    private void Answer(string text)
    {
        if (text.Length == 0) text = session.Live;
        session.Live = "";
        if (string.IsNullOrWhiteSpace(text)) return;
        answered = true;
        append("answer", session.Agent, text);
    }

    public async Task Receive(string line)
    {
        using var doc = JsonDocument.Parse(line);
        var data = doc.RootElement;
        if (session.Agent != "Codex") { await Claude(data); return; }
        var method = Field(data, "method");
        var p = Get(data, "params");
        if (method == "") { await Result(data); return; }
        if (data.TryGetProperty("id", out var id)) { await Request(id, method, p); return; }
        if (session.Thread == null || Field(p, "threadId") != session.Thread) return;
        if (Field(p, "turnId") is { Length: > 0 } tid && tid != turn) return;
        switch (method)
        {
            case "item/agentMessage/delta": session.Live += Field(p, "delta"); break;
            case "item/started":
            case "item/completed":
                Item(Get(p, "item"), method == "item/completed");
                break;
            case "turn/plan/updated":
                var steps = p.GetProperty("plan").EnumerateArray().Select(step =>
                    (Field(step, "status") switch { "completed" => "✓ ", "inProgress" => "▶ ", _ => "○ " }) + Field(step, "step"));
                append("tool", "작업 계획", string.Join("\n", steps));
                break;
            case "thread/tokenUsage/updated":
                var total = Get(Get(p, "tokenUsage"), "total");
                if (Get(total, "totalTokens").ValueKind == JsonValueKind.Number)
                {
                    session.Tokens = total.GetProperty("totalTokens").GetInt64();
                    session.Usage = $"세션 누적 {session.Tokens:N0} 토큰";
                }
                break;
            case "error":
                if (Get(p, "willRetry").ValueKind == JsonValueKind.True)
                    append("tool", "다시 연결 중", Field(Get(p, "error"), "message"));
                break;
            case "turn/completed":
                var result = Get(p, "turn");
                if (Field(result, "id") != turn) return;
                if (Field(result, "status") != "completed")
                    throw new IOException("Codex 작업 종료 · " + (Field(Get(result, "error"), "message") is { Length: > 0 } error ? error : Field(result, "status")));
                Completed = true;
                break;
        }
    }

    private async Task Result(JsonElement message)
    {
        var id = Field(message, "id");
        var result = Get(message, "result");
        if (message.TryGetProperty("error", out var error))
        {
            var text = Field(error, "message");
            if (id != "4") throw new IOException(text);
            FinishSteer();
            append("tool", "추가 지시 미전송", text);
            return;
        }
        switch (id)
        {
            case "1":
                await Send(new { method = "initialized", @params = new { } });
                var args = new Dictionary<string,object>
                {
                    ["cwd"] = session.Project.Folder, ["approvalPolicy"] = session.Edit ? "on-request" : "never",
                    ["sandbox"] = session.Edit ? "workspace-write" : "read-only", ["approvalsReviewer"] = "user"
                };
                if (session.Model.Length > 0) args["model"] = session.Model;
                if (session.Thread != null) args["threadId"] = session.Thread;
                await Rpc(2, session.Thread == null ? "thread/start" : "thread/resume", args);
                break;
            case "2":
                var threadId = Field(Get(result, "thread"), "id");
                if (!Guid.TryParse(threadId, out _) || (session.Thread != null && session.Thread != threadId))
                    throw new InvalidDataException("Codex 세션 ID를 확인할 수 없습니다.");
                session.Thread = threadId;
                var start = new Dictionary<string,object> { ["threadId"] = threadId, ["input"] = input };
                if (session.Effort.Length > 0) start["effort"] = session.Effort;
                await Rpc(3, "turn/start", start);
                break;
            case "3":
                turn = Field(Get(result, "turn"), "id");
                session.Steer = Steer;
                break;
            case "4":
                if (pendingSteer != null)
                {
                    append("user", "추가 지시", pendingSteer);
                    pendingSteer = null;
                }
                break;
        }
    }

    private void Item(JsonElement item, bool done)
    {
        switch (Field(item, "type"), done)
        {
            case ("agentMessage", true): Answer(Field(item, "text")); break;
            case ("plan", true): append("tool", "작업 계획", Field(item, "text")); break;
            case ("commandExecution", false): append("tool", "명령 실행", Field(item, "command")); break;
            case ("commandExecution", true):
                var output = Field(item, "aggregatedOutput").Trim();
                if (output.Length > 0) append("tool", "명령 결과", output.Length > 1200 ? output[..1200] + " …" : output);
                break;
            case ("fileChange", false):
                patches[Field(item, "id")] = string.Join("\n", item.GetProperty("changes").EnumerateArray()
                    .Select(change => Field(change, "path") + " · " + Field(change, "kind") + "\n" + Field(change, "diff")));
                break;
            case ("fileChange", true):
                patches.Remove(Field(item, "id"));
                append("tool", "파일 변경 · " + Field(item, "status"), string.Join("\n",
                    item.GetProperty("changes").EnumerateArray().Select(c => Field(c, "path"))));
                break;
            case ("mcpToolCall", false): append("tool", "도구 호출", Field(item, "tool")); break;
        }
    }

    private async Task<bool> Approve(string title, string detail)
    {
        if (!session.Edit || string.IsNullOrWhiteSpace(detail)) return false;
        var approved = await session.Ask(new(title, detail, false), token) != null;
        append("tool", approved ? "한 번 허용" : "요청 거절", title);
        return approved;
    }

    private async Task<Dictionary<string,string>> Questions(JsonElement questions)
    {
        var answers = new Dictionary<string,string>();
        foreach (var q in questions.EnumerateArray())
        {
            if (Get(q, "isSecret").ValueKind == JsonValueKind.True) continue;
            var text = Field(q, "question");
            var options = Get(q, "options");
            var choices = options.ValueKind == JsonValueKind.Array ? string.Join("\n",
                options.EnumerateArray().Select(o => Field(o, "label") + "  " + Field(o, "description"))) : "";
            var reply = await session.Ask(new("에이전트 질문", (text + "\n" + choices).Trim(), true), token);
            if (reply == null) continue;
            answers[session.Agent == "Codex" ? Field(q, "id") : text] = reply;
            append("user", "질문 응답", text + "\n" + reply);
        }
        return answers;
    }

    private async Task Request(JsonElement id, string method, JsonElement p)
    {
        if (session.Thread != null && Field(p, "threadId") == session.Thread && Field(p, "turnId") == turn)
        {
            switch (method)
            {
                case "item/commandExecution/requestApproval":
                case "item/fileChange/requestApproval":
                    var command = method.Contains("commandExecution");
                    var detail = command ? Field(p, "command") : patches.GetValueOrDefault(Field(p, "itemId"));
                    var allow = detail != null && detail.Length > 0 && await Approve(command ? "명령 실행 승인" : "파일 변경 승인",
                        $"{Field(p, "cwd")}\n{detail}\n{Field(p, "reason")}\n{Field(p, "grantRoot")}\n{Field(p, "networkApprovalContext")}".Trim());
                    await Send(new { id, result = new { decision = allow ? "accept" : "decline" } });
                    return;
                case "item/tool/requestUserInput":
                    var replies = await Questions(p.GetProperty("questions"));
                    await Send(new { id, result = new { answers = replies.ToDictionary(k => k.Key, k => new { answers = new[] { k.Value } }) } });
                    return;
            }
        }
        await Send(new { id, error = new { code = -32601, message = "Unsupported request" } });
    }

    private async Task Claude(JsonElement data)
    {
        if (Guid.TryParse(Field(data, "session_id"), out var id)) session.Thread ??= id.ToString();
        switch (Field(data, "type"))
        {
            case "stream_event":
                var delta = Get(Get(data, "event"), "delta");
                if (Field(delta, "type") == "text_delta") session.Live += Field(delta, "text");
                break;
            case "assistant":
                foreach (var block in data.GetProperty("message").GetProperty("content").EnumerateArray())
                {
                    if (Field(block, "type") == "text") Answer(Field(block, "text"));
                    if (Field(block, "type") == "tool_use")
                    {
                        var input = Get(block, "input");
                        append("tool", Field(block, "name"), (Field(input, "file_path") + " " + Field(input, "command")).Trim());
                    }
                }
                break;
            case "control_request":
                var request = data.GetProperty("request");
                var tool = Field(request, "tool_name");
                var args = Get(request, "input");
                object response = new { behavior = "deny", message = "Declined" };
                if (Field(request, "subtype") == "can_use_tool")
                {
                    if (tool == "AskUserQuestion")
                    {
                        var questions = args.GetProperty("questions");
                        var answers = await Questions(questions);
                        if (answers.Count > 0) response = new { behavior = "allow", updatedInput = new { questions, answers } };
                    }
                    else if (await Approve("도구 실행 승인 · " + tool, args.ToString()))
                        response = new { behavior = "allow", updatedInput = args };
                }
                await Send(new { type = "control_response", response = new { subtype = "success", request_id = Field(data, "request_id"), response } });
                break;
            case "result":
                var result = Field(data, "result");
                if (Get(data, "is_error").ValueKind == JsonValueKind.True)
                    throw new IOException(result.Length > 0 ? result : Field(data, "errors"));
                if (!answered) Answer(result);
                var usage = Get(data, "usage");
                if (Get(usage, "input_tokens").ValueKind == JsonValueKind.Number)
                    session.Usage = $"이번 요청 입력 {Field(usage, "input_tokens")} · 출력 {Field(usage, "output_tokens")} 토큰";
                foreach (var field in new[] { "input_tokens", "output_tokens" })
                    if (Get(usage, field) is { ValueKind: JsonValueKind.Number } value) session.Tokens += value.GetInt64();
                if (Get(data, "total_cost_usd") is { ValueKind: JsonValueKind.Number } cost)
                {
                    session.Cost = cost.GetDecimal();
                    session.Usage += $" · CLI 누적 추정 비용 ${session.Cost:0.######}";
                }
                Completed = true;
                break;
        }
    }
}
