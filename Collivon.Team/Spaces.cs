using System.Text.RegularExpressions;
using Microsoft.AspNetCore.SignalR;

namespace Collivon.Collaboration;

internal sealed partial class Room
{
    readonly string channel;
    readonly Dictionary<string, Room> active = [];
    readonly Dictionary<string, Room> spaces = [];

    public Room Current(string id) => active.TryGetValue(id, out var space) ? space : throw new HubException("먼저 참여하세요.");
    IEnumerable<string> Participants() => active.Where(pair => pair.Value == this).Select(pair => pair.Key);

    void Attach(string id)
    {
        active[id] = this;
        if (driver == null && Person(id).Role != "viewer" && Participants().Where(k => Person(k).Role != "viewer").Select(Key).Distinct().Count() == 1)
            driver = id;
    }

    void ReleaseDriver(string id)
    {
        // Another device of the same person keeps the seat.
        var still = Participants().Where(k => k != id && Same(k, id)).ToArray();
        if (still.Length == 0) controlRequests.Remove(Key(id));
        if (driver != id) return;
        if (still.Length == 0) controlRequests.Clear();
        driver = still.FirstOrDefault() ?? Participants().FirstOrDefault(k => k != id && Person(k).Role != "viewer");
    }

    async Task AnnouncePresence()
    {
        foreach (var space in active.Values.Distinct())
            await space.SendRoster();
    }

    // Walk the channel index once per name instead of reading every message.
    const string ChatChannels = """
        WITH RECURSIVE used(channel) AS (
          SELECT min(data::json->>'Channel') FROM chat
          UNION ALL SELECT (SELECT min(data::json->>'Channel') FROM chat WHERE (data::json->>'Channel')>used.channel) FROM used WHERE channel IS NOT NULL)

        """;

    string[] PublicChannels()
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = ChatChannels + """
            SELECT channel FROM spaces WHERE channel NOT LIKE '🔒%'
            UNION SELECT channel FROM used WHERE channel NOT LIKE '🔒%'
            """;
        using var reader = cmd.ExecuteReader();
        List<string> names = [];
        while (reader.Read()) names.Add(reader.GetString(0));
        return names.ToArray();
    }

    Welcome Snapshot(string id, Room directory, bool joining = true) => new(id, List(id), directory.light.Contains(id) ? pages.Values.Select(p => p with { Text = "" }).ToArray() : pages.Values.ToArray(),
        directory.Older(id, null), run, feeds.Values.ToArray(), image, accounts.Workspace, Agents,
        Board(), directory.roomId, joining ? directory.PrivateChannels(id) : null, channel, joining ? directory.PublicChannels() : null,
        directory.CanDelete(id, channel), directory.ChatAgents(channel),
        joining && !accounts.Local ? accounts.PreviousNames(AccountId(id)) : null,roomId,Reviews(),joining && !accounts.Local ? directory.Unread(id) : null,
        joining && !accounts.Local ? directory.Rooms(id) : null, joining && !accounts.Local ? directory.Drafts(id) : null, Suggestions(), Efforts(accounts.Local ? id : AccountId(id)));

    bool CanDelete(string id, string name)
    {
        if (name == "general") return false;
        if (Person(id).Role == "admin") return true;
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT principal FROM space_owners WHERE channel=@name";
        cmd.Parameters.AddWithValue("@name", name);
        return cmd.ExecuteScalar() as string == Principal(id);
    }

    bool Removed(string name)
    {
        if (name == "general") return false;
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT 1 FROM removed_spaces WHERE channel=@name
            AND NOT EXISTS (SELECT 1 FROM spaces WHERE channel=@name) LIMIT 1
            """;
        cmd.Parameters.AddWithValue("@name", name);
        return cmd.ExecuteScalar() != null;
    }

    public async Task<bool> DeleteSpace(string id, string name)
    {
        var target = Current(id);
        if (target.channel != name || !CanDelete(id, name))
            throw new HubException("선택한 방의 개설자 또는 관리자만 삭제할 수 있습니다.");
        if (!target.job.IsCompleted || target.conversations.Count != 0) throw new HubException("샌드박스 작업을 먼저 중지하세요.");
        var recipients = Audience(id, name);

        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO removed_spaces SELECT id,channel FROM spaces WHERE channel=@name;
            DELETE FROM spaces WHERE channel=@name;
            DELETE FROM read_positions WHERE channel=@name;
            DELETE FROM room_prefs WHERE channel=@name;
            DELETE FROM archived_rooms WHERE channel=@name;
            DELETE FROM message_drafts WHERE channel=@name;
            DELETE FROM chat WHERE (data::json->>'Channel')=@name;
            DELETE FROM audience WHERE channel=@name;
            DELETE FROM chat_agents WHERE channel=@name;
            DELETE FROM space_owners WHERE channel=@name;
            """;
        cmd.Parameters.AddWithValue("@name", name);
        cmd.ExecuteNonQuery();
        Postgres.DropRoom(db, target.db);
        tx.Commit();
        // Wait for each client to open its next room before accepting new workspace writes.
        foreach (var participant in target.Participants().ToArray()) active.Remove(participant);
        spaces.Remove(name);
        target.db.Dispose();
        await hub.Clients.Clients(recipients).SendAsync("SpaceDeleted", name);
        accounts.Log(AccountId(id), "방 삭제", name);
        return true;
    }

    // Every public channel owns a database schema. Viewers may only use the ones that exist.
    void RequireChannel(string id, string name)
    {
        if (name == "general" || name.StartsWith("🔒", StringComparison.Ordinal) || Person(id).Role != "viewer") return;
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM spaces WHERE channel=@name UNION ALL SELECT 1 FROM chat WHERE (data::json->>'Channel')=@name LIMIT 1";
        cmd.Parameters.AddWithValue("name", name);
        if (cmd.ExecuteScalar() == null) throw new HubException("새 채널은 편집자와 관리자만 만들 수 있습니다.");
    }

    public Room Space(string id, string name, bool create = false)
    {
        Person(id);
        if (name == "general") return this;
        if (string.IsNullOrEmpty(name)) throw new HubException("대화방을 선택하세요.");
        if (name.StartsWith("🔒", StringComparison.Ordinal)) Audience(id, name);
        else if (!Regex.IsMatch(name, @"\A[\p{L}\p{N}_-]{1,32}\z")) throw new HubException("채널 이름을 확인하세요.");
        if (spaces.TryGetValue(name, out var room)) return room;
        if (!create && Removed(name)) throw new HubException("삭제된 방입니다.");
        RequireChannel(id, name);

        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT id FROM spaces WHERE channel=@name";
        cmd.Parameters.AddWithValue("@name", name);
        if (cmd.ExecuteScalar() is not long number)
        {
            using var tx = db.BeginTransaction();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO spaces(id,channel)
                SELECT 1+greatest(coalesce((SELECT max(id) FROM spaces),0),coalesce((SELECT max(id) FROM removed_spaces),0)), @name
                WHERE (SELECT COUNT(*) FROM spaces)<2048 RETURNING id
                """;
            number = cmd.ExecuteScalar() as long? ?? throw new HubException("작업 공간 한도에 도달했습니다.");
            Postgres.CreateRoom(db, number);
            if (create)
            {
                cmd.CommandText = """
                    INSERT INTO space_owners SELECT @name,@owner
                    WHERE NOT EXISTS (SELECT 1 FROM chat WHERE (data::json->>'Channel')=@name) ON CONFLICT DO NOTHING
                    """;
                cmd.Parameters.AddWithValue("@owner", Principal(id));
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        foreach (var idle in spaces.Values.Where(r => !active.ContainsValue(r) && r.job.IsCompleted && r.conversations.Count == 0 && r.feeds.Count == 0).ToArray())
        {
            spaces.Remove(idle.channel);
            idle.db.Dispose();
        }
        room = new Room(home, accounts, configuredImage, hub, shutdown, this, name, $"space-{roomId}-{number}.db");
        room.enabled = enabled;
        spaces.Add(name, room);
        return room;
    }

    public async Task<bool> OpenSpace(string id, string name, bool create = false)
    {
        if (create && (string.IsNullOrEmpty(name) || name.StartsWith("🔒", StringComparison.Ordinal)))
            throw new HubException("공개 채널 이름을 확인하세요.");
        var before = active.GetValueOrDefault(id);
        var next = Space(id, name, create);
        if (before != next)
        {
            next.Attach(id);
            if (before != null)
            {
                before.ReleaseDriver(id);
                if (before.feeds.Remove(id)) await before.Team.SendAsync("EndFeed", id);
                await before.SendRoster();
            }
            await next.SendRoster();
        }
        await hub.Clients.Client(id).SendAsync("Space", next.Snapshot(id, this, false));
        if (name != "general" && !name.StartsWith("🔒", StringComparison.Ordinal))
            await Everyone.SendAsync("PublicChannel", name);
        return true;
    }
}
