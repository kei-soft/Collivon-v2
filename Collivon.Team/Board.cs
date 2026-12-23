using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Npgsql;

namespace Collivon.Collaboration;

internal sealed partial class Room
{
    void SaveRun(RunInfo info,string? message=null)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO last_run VALUES(1,@data) ON CONFLICT(id) DO UPDATE SET data=excluded.data;
            DELETE FROM runs WHERE id=@id; INSERT INTO runs(id,data,time) VALUES(@id,@data,to_char(now() at time zone 'UTC','YYYY-MM-DD HH24:MI:SS'));
            DELETE FROM runs WHERE rowid NOT IN (SELECT rowid FROM runs ORDER BY rowid DESC LIMIT 30);
            """;
        if(message!=null)
        {
            cmd.CommandText+="""
                INSERT INTO agent_events SELECT @id,coalesce(max(step),0)+1,@msg FROM agent_events WHERE job=@id;
                DELETE FROM agent_events WHERE job=@id AND step <= (SELECT max(step)-300 FROM agent_events WHERE job=@id);
                """;
            cmd.Parameters.AddWithValue("msg",$"{DateTime.UtcNow:HH:mm:ss} UTC · "+message[..Math.Min(message.Length,3000)]);
        }
        if(info.Status!="서버 재시작으로 중단됨")
            cmd.CommandText+="DELETE FROM agent_events WHERE job NOT IN (SELECT id FROM runs);";
        cmd.Parameters.AddWithValue("@id",info.Id);
        cmd.Parameters.AddWithValue("@data", JsonSerializer.Serialize(info));
        cmd.ExecuteNonQuery();
    }

    public string[] RunEvents(string id,string job)
    {
        Person(id);
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT message FROM agent_events WHERE job=@job ORDER BY step";
        cmd.Parameters.AddWithValue("job",job);
        using var rows=cmd.ExecuteReader();
        List<string> events=[];
        while(rows.Read()) events.Add(rows.GetString(0));
        return events.ToArray();
    }

    public RunInfo[] Runs(string id)
    {
        Person(id);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT data,time FROM runs ORDER BY rowid DESC";
        using var r = cmd.ExecuteReader();
        List<RunInfo> result = [];
        while (r.Read())
        {
            var entry = JsonSerializer.Deserialize<RunInfo>(r.GetString(0))!;
            if (run?.Id == entry.Id) entry = run;
            result.Add(entry with { Proposal = null, Pending = null, Recorded = r.GetString(1) + " UTC" });
        }
        return result.ToArray();
    }

    WorkCard[] Board()
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT data FROM board ORDER BY id DESC";
        using var reader = cmd.ExecuteReader();
        List<WorkCard> result = [];
        while (reader.Read()) result.Add(JsonSerializer.Deserialize<WorkCard>(reader.GetString(0))!);
        return result.ToArray();
    }

    (WorkCard Card, Page[]? Edits) ReadCard(int number, int version)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT data,edits FROM board WHERE id=@id";
        cmd.Parameters.AddWithValue("@id", number);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) throw new HubException("작업이 없습니다.");
        var card = JsonSerializer.Deserialize<WorkCard>(reader.GetString(0))!;
        if (card.Version != version) throw new HubException("다른 팀원이 작업을 변경했습니다. 다시 선택하세요.");
        return (card, reader.IsDBNull(1) ? null : JsonSerializer.Deserialize<Page[]>(reader.GetString(1)));
    }

    void WriteCard(WorkCard card, Page[]? edits, NpgsqlTransaction? tx = null)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO board(id,data,edits) VALUES(@id,@data,@edits) ON CONFLICT(id) DO UPDATE SET data=excluded.data, edits=excluded.edits";
        cmd.Parameters.AddWithValue("@id", card.Id);
        cmd.Parameters.AddWithValue("@data", JsonSerializer.Serialize(card));
        cmd.Parameters.AddWithValue("@edits", edits == null ? DBNull.Value : JsonSerializer.Serialize(edits));
        cmd.ExecuteNonQuery();
    }

    public async Task<WorkCard> SaveCard(string id, WorkCard input, Page[]? edits)
    {
        Editor(id);
        if (input != null && edits is { Length: > 0 } && edits.All(p => p?.Name != null) &&
            edits.Any(p => (pages.GetValueOrDefault(p.Name)?.Revision ?? 0) != p.Revision))
            return await KeepResult(AccountId(id), input, edits, null) ?? throw new HubException("팀 파일과 내용이 같아 제출할 변경이 없습니다.");
        return await StoreCard(AccountId(id), input!, edits);
    }

    // Team files may move on while an agent works. Keep its result for review instead of discarding it.
    async Task<WorkCard?> KeepResult(string actor, WorkCard input, Page[] edits, Page[]? snapshot)
    {
        List<Page> result = [];
        List<string> merged = [], conflicts = [], notes = [];
        FileReview[]? trash = null;
        foreach (var edit in edits)
        {
            Validate(edit);
            var now = pages.GetValueOrDefault(edit.Name);
            if (now?.Text == edit.Text) continue;
            var before = snapshot == null ? Earlier(edit.Name, edit.Revision)
                : snapshot.FirstOrDefault(p => pages.Comparer.Equals(p.Name, edit.Name));
            var untouched = snapshot == null ? (now?.Revision ?? 0) == edit.Revision : now == before;
            var next = edit with { Name = now?.Name ?? edit.Name, Revision = now?.Revision ?? 0 };
            if (!untouched)
            {
                if (now != null && before != null && MergeLines(before.Text, now.Text, edit.Text) is { Length: <= 65536 } text)
                {
                    if (text == now.Text) continue;
                    next = next with { Text = text };
                    merged.Add(next.Name);
                }
                else
                {
                    conflicts.Add(next.Name);
                    // A restored file gets the revision after the one in the trash.
                    if (now == null && (trash ??= Reviews()).FirstOrDefault(r => r.Trash && pages.Comparer.Equals(r.Name, edit.Name)) is { } removed)
                        next = next with { Revision = removed.Revision + 1 };
                }
            }
            result.Add(next);
        }
        if (result.Count == 0) return null;
        static string Names(List<string> names) => string.Join(", ", names.Take(5)) + (names.Count > 5 ? $" 외 {names.Count - 5}개" : "");
        if (conflicts.Count > 0) notes.Add($"⚠ 작업 중 팀이 수정한 파일 · {Names(conflicts)} · 반영하면 팀 수정본이 AI 변경안으로 교체됩니다. 비교 후 결정하세요.");
        if (merged.Count > 0) notes.Add($"팀 수정과 자동 병합 · {Names(merged)}");
        var changes = result.ToArray();
        try { ValidateChanges(changes); }
        catch (HubException e) { notes.Add("현재 상태로는 반영할 수 없습니다 · " + e.Message); }
        var detail = string.Join("\n", notes.Append(input.Detail ?? ""));
        var title = conflicts.Count > 0 ? $"충돌 {conflicts.Count}개 · {input.Title}" : input.Title ?? "";
        return await StoreCard(actor, input with { Title = title[..Math.Min(title.Length, 180)], Detail = detail[..Math.Min(detail.Length, 2000)] }, changes, true);
    }

    // History merges frequent saves, so remember the files each AI request started from.
    readonly List<(DateTime At, Page[] Pages)> bases = [];
    void RememberBase()
    {
        bases.RemoveAll(b => DateTime.UtcNow - b.At > TimeSpan.FromMinutes(30));
        if (bases.Count >= 16) bases.RemoveAt(0);
        bases.Add((DateTime.UtcNow, pages.Values.ToArray()));
    }

    Page? Earlier(string name, int revision)
    {
        foreach (var (_, files) in bases)
            if (files.FirstOrDefault(p => p.Revision == revision && pages.Comparer.Equals(p.Name, name)) is { } known) return known;
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT body FROM versions WHERE name=@name AND rev=@rev";
        cmd.Parameters.AddWithValue("name", pages.GetValueOrDefault(name)?.Name ?? name);
        cmd.Parameters.AddWithValue("rev", revision);
        return cmd.ExecuteScalar() is string body ? new(name, revision, body) : null;
    }

    // Combine two edits of one baseline only when at least one unchanged line separates them.
    internal static string? MergeLines(string baseline, string theirs, string mine)
    {
        var before = baseline.Split('\n');
        (int Start, int End, string[] Value) Change(string text)
        {
            var after = text.Split('\n');
            int i = 0, j = 0;
            while (i < before.Length && i < after.Length && before[i] == after[i]) i++;
            while (j < before.Length - i && j < after.Length - i && before[^(j + 1)] == after[^(j + 1)]) j++;
            return (i, before.Length - j, after[i..^j]);
        }
        var (a, b) = (Change(theirs), Change(mine));
        if (b.Start < a.Start) (a, b) = (b, a);
        if (a.End >= b.Start) return null;
        return string.Join('\n', [..before[..a.Start], ..a.Value, ..before[a.End..b.Start], ..b.Value, ..before[b.End..]]);
    }

    async Task<WorkCard> StoreCard(string actor, WorkCard input, Page[]? edits, bool keep = false)
    {
        if (input?.Due is { Year: < 1900 or > 9998 }) throw new HubException("마감일을 확인하세요.");
        if (input == null || input.Title is not {Length: > 0 and <= 180} || string.IsNullOrWhiteSpace(input.Title)
            || input.Owner is not {Length: <= 32} || input.Owner.Any(char.IsControl) || input.Detail is not {Length: <= 2000}
            || input.Stage is not ("대기" or "진행" or "검토" or "완료"))
            throw new HubException("작업 제목, 담당자, 단계, 설명을 확인하세요.");
        int number = input.Id;
        if (number == 0)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT COALESCE(MAX(id),0)+1 FROM board";
            number = Convert.ToInt32(cmd.ExecuteScalar());
            if (number > 500 || input.Version != 0) throw new HubException("팀 작업 한도는 500개입니다.");
        }
        else
        {
            var prior = ReadCard(number, input.Version);
            if (prior.Edits != null)
            {
                if (edits != null || input.Stage != "검토") throw new HubException("기존 변경안을 먼저 반영하거나 반려하세요.");
                edits = prior.Edits;
            }
        }
        if (edits != null)
        {
            if (!keep) ValidateChanges(edits);
            else if (edits.DistinctBy(p => p.Name, pages.Comparer).Count() != edits.Length) throw new HubException("중복 파일입니다.");
            if (edits.Length > 20 || edits.Sum(p => p.Text.Length) > 120000)
                throw new HubException("변경안은 20개 파일, 합계 12만 자까지 가능합니다.");
        }
        var card = input with { Id = number, Version = checked(input.Version + 1), Title = input.Title.Trim(),
            Stage = edits != null ? "검토" : input.Stage, Files = edits?.Length ?? 0 };
        WriteCard(card, edits);
        accounts.Log(actor, "작업 " + card.Stage, $"#{card.Id} {card.Owner}");
        await Team.SendAsync("Card", card);
        return card;
    }

    public Page[] Changes(string id, int number, int version)
    {
        Person(id);
        return ReadCard(number, version).Edits ?? throw new HubException("검토할 변경안이 없습니다.");
    }

    public Task<bool> TryCard(string id, int number, int version, string command)
    {
        RequireDriver(id);
        var card = ReadCard(number, version).Card;
        var first = pages.Values.First();
        return Start(id, command, first.Name, first.Revision, trial: card);
    }

    public async Task<Page[]> DecideCard(string id, int number, int version, bool accept)
    {
        Editor(id);
        var (card, edits) = ReadCard(number, version);
        if (edits == null) throw new HubException("변경안이 없습니다.");
        var next = card with { Version = version + 1, Files = 0, Stage = accept ? "완료" : "진행" };
        if (accept) return await Sync(id, edits, next);
        WriteCard(next, null);
        accounts.Log(AccountId(id), "변경안 반려", $"#{number}");
        await Team.SendAsync("Card", next);
        return [];
    }
}
