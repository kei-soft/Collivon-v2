using System.IO;
using System.Text;
using System.Text.Json;
using Collivon.Collaboration;

namespace Collivon;

internal static class TeamAssistant
{
    internal static bool StartsWithToken(string text, string token) =>
        text.Length > token.Length && char.IsWhiteSpace(text[token.Length]) &&
        text.StartsWith(token, StringComparison.OrdinalIgnoreCase);

    internal static string? Provider(string text) =>
        StartsWithToken(text, "@Codex") ? "Codex" :
        StartsWithToken(text, "@Claude") ? "Claude" : null;

    public static string Clip(string value, int length) => value.Length <= length ? value :
        value[..(char.IsHighSurrogate(value[length-2]) ? length-2 : length-1)] + "…";

    public static string History(IEnumerable<Post> messages, string channel, string? thread) =>
        string.Join("\n", messages.Where(p => !p.Deleted && p.Channel == channel && (thread == null || p.Id == thread || p.Parent == thread))
            .TakeLast(12).Select(p => $"{p.Label}: {Clip(p.Text, 900)}"));

    public static List<List<Page>> Batches(Page[] pages)
    {
        List<List<Page>> batches = [[]];
        int size = 0;
        foreach (var page in pages)
        {
            if (size + page.Text.Length > 80000) { batches.Add([]); size = 0; }
            batches[^1].Add(page);
            size += page.Text.Length;
        }
        return batches;
    }

    public record Plan(string Summary, Page[] Files, string? Runtime = null);

    public static Plan Parse(string raw, Page[] snapshot)
    {
        raw = raw.Trim();
        var first = raw.IndexOf('\n');
        if (raw.StartsWith("```") && raw.EndsWith("```") && first > 0 && first < raw.Length - 4)
            raw = raw[(first+1)..^3];
        var plan = JsonSerializer.Deserialize<Plan>(raw, JsonSerializerOptions.Web);
        if (plan is not { Files.Length: <= 20 } || string.IsNullOrWhiteSpace(plan.Summary))
            throw new IOException("변경안 형식이 올바르지 않습니다.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var complete = Batches(snapshot)[0];
        var changes = new List<Page>();
        foreach (var file in plan.Files)
        {
            if (file == null || string.IsNullOrWhiteSpace(file.Name) || !names.Add(file.Name) ||
                file.Text == null || file.Text.Length > 65536 || file.Text.Contains('\0'))
                throw new IOException("파일명 또는 변경 내용을 확인하세요.");
            var source = snapshot.FirstOrDefault(p => p.Name.Equals(file.Name, StringComparison.OrdinalIgnoreCase));
            if (source != null && !complete.Contains(source))
                throw new IOException($"{file.Name}은 요약으로 전달됐습니다. 파일을 직접 선택하고 다시 요청하세요.");
            // Use only the revision actually sent to the model. Unknown paths can only be created.
            if (source?.Text != file.Text) changes.Add(new(source?.Name ?? file.Name, source?.Revision ?? 0, file.Text));
        }
        if (changes.Sum(f => f.Text.Length) > 120000) throw new IOException("변경안은 총 12만 자까지 가능합니다.");
        return new(Clip(plan.Summary, 1600), changes.ToArray(), plan.Runtime?.Trim().ToLowerInvariant());
    }

    public static async Task<string> Context(string provider, string request, string history, Page[] snapshot,
        Func<string, string, Task<string>> answer)
    {
        var text = new StringBuilder($"요청: {request}\n이전 대화:\n{history}\n선택 파일: {snapshot[0].Name}\n");
        var batches = Batches(snapshot);
        foreach (var batch in batches)
        {
            var body = string.Join("\n", batch.Select(p => $"--- {p.Name} v{p.Revision}\n{p.Text}"));
            if (batch == batches[0]) text.AppendLine(body);
            else
            {
                var summary = await answer(provider, $"다음 파일 묶음의 경로와 의존 관계, 요청과 관련된 구현을 1500자 안에 요약하세요.\n{request}\n{body}");
                text.AppendLine(Clip(summary, 1800));
            }
        }
        return text.ToString();
    }
}
