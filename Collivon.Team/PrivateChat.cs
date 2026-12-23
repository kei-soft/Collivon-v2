using System.Text.Json;
using Microsoft.AspNetCore.SignalR;

namespace Collivon.Collaboration;

internal sealed partial class Room
{
    // Local display names have no credentials. A new connection must not inherit another person's DMs.
    string Principal(string id) => accounts.Local ? "connection:" + Person(id).Id : "account:" + AccountId(id);

    public string[] PrivateChannels(string id)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT channel FROM audience WHERE principal=@p ORDER BY rowid";
        cmd.Parameters.AddWithValue("@p", Principal(id));
        using var r = cmd.ExecuteReader();
        List<string> result = [];
        while (r.Read()) result.Add(r.GetString(0));
        return result.ToArray();
    }

    string[] Audience(string id, string channel)
    {
        if (!channel.StartsWith("🔒", StringComparison.Ordinal)) return members.Keys.ToArray();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT principal FROM audience WHERE channel=@c";
        cmd.Parameters.AddWithValue("@c", channel);
        using var r = cmd.ExecuteReader();
        HashSet<string> allowed = [];
        while (r.Read()) allowed.Add(r.GetString(0));
        if (!allowed.Contains(Principal(id))) throw new HubException("비공개 대화에 참여할 수 없습니다.");
        return members.Keys.Where(k => allowed.Contains(Principal(k))).ToArray();
    }

    public string[] ChatAgents(string channel)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT agent FROM chat_agents WHERE channel=@c ORDER BY rowid";
        cmd.Parameters.AddWithValue("@c", channel);
        using var rows = cmd.ExecuteReader();
        List<string> agents = [];
        while (rows.Read()) agents.Add(rows.GetString(0));
        return agents.ToArray();
    }

    public async Task<bool> SetChatAgent(string id, string name, string agent, bool add)
    {
        Editor(id);
        var space = Current(id);
        if (space.channel != name || agent is not ("Codex" or "Claude")) throw new HubException("현재 방과 AI를 확인하세요.");
        if (!add && (space.conversations.Keys.Any(k => k.Provider == agent) || space.run?.Status == "실행 중" && space.run.Agent == $"Centaur · {agent}" ||
            space.feeds.Values.Any(f => f.State == "작업 중" && (f.Pair || f.Agent == agent))))
            throw new HubException("진행 중인 AI 요청을 먼저 마치세요.");
        using var cmd = db.CreateCommand();
        cmd.CommandText = add ? "INSERT INTO chat_agents(channel,agent) VALUES(@c,@a) ON CONFLICT DO NOTHING" :
            "DELETE FROM chat_agents WHERE channel=@c AND agent=@a";
        cmd.Parameters.AddWithValue("@c", name);
        cmd.Parameters.AddWithValue("@a", agent);
        if (cmd.ExecuteNonQuery() != 0) await space.Team.SendAsync("ChatAgents", ChatAgents(name));
        return true;
    }

    public async Task<bool> ChatActivity(string id, string name, string agent, string text, string state, bool pair)
    {
        Editor(id);
        if (state is not ("작업 중" or "완료" or "중지" or "실패") || agent is not ("Codex" or "Claude") ||
            string.IsNullOrEmpty(text) || text.Length > 2000) throw new HubException("AI 작업 상태를 확인하세요.");
        var space = Space(id, name);
        if (state == "작업 중" && Current(id) == space)
        {
            await SetChatAgent(id, name, agent, true);
            if (pair) await SetChatAgent(id, name, agent == "Codex" ? "Claude" : "Codex", true);
        }
        return await space.Feed(id, agent, text, true, state, pair);
    }

    public async Task<string> PrivateChat(string id, string title, string[] others, string[]? agents = null)
    {
        agents ??= [];
        if (agents.Length != 0) Editor(id);
        if (agents.Length > 2 || agents.Any(a => a is not ("Codex" or "Claude")) ||
            others is not { Length: < 24 } || others.Any(k => k == null || !members.ContainsKey(k)) ||
            title == null || title.Length > 32 || title.Any(char.IsControl)) throw new HubException("참여자와 이름을 확인하세요.");
        var group = others.Append(id).DistinctBy(Principal).OrderBy(Principal).ToArray();
        if (group.Length < 2 && agents.Length == 0) throw new HubException("팀원 또는 AI를 선택하세요.");
        var people = string.Join(", ", group.Select(k => Person(k).Name));
        var prefix = agents.Length > 0 ? "🔒 AI " + (string.IsNullOrWhiteSpace(title) ? "AI 대화" : title.Trim()) + " · " :
            group.Length == 2 ? "🔒 DM " : "🔒 그룹 " + title.Trim() + " · ";
        var name = prefix + people + " · ";
        var keys = group.Select(Principal).ToHashSet();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT channel, principal FROM audience WHERE channel IN (SELECT channel FROM audience WHERE principal=@p)";
        cmd.Parameters.AddWithValue("@p", Principal(id));
        using (var r = cmd.ExecuteReader())
        {
            var rooms = new Dictionary<string, HashSet<string>>();
            while (r.Read())
            {
                var channel = r.GetString(0);
                if (!rooms.ContainsKey(channel)) rooms[channel] = [];
                rooms[channel].Add(r.GetString(1));
            }
            foreach (var entry in rooms)
                if (agents.Length == 0 && entry.Key.StartsWith(prefix, StringComparison.Ordinal) && keys.SetEquals(entry.Value)) return entry.Key;
            if (rooms.Count >= 100) throw new HubException("개인별 비공개 대화 한도입니다.");
        }
        name += Guid.NewGuid().ToString("N")[..8];
        using var tx = db.BeginTransaction();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO audience(channel,principal) VALUES(@c,@p)";
        cmd.Parameters.AddWithValue("@c",name);
        foreach (var key in keys)
        {
            cmd.Parameters["@p"].Value = key;
            cmd.ExecuteNonQuery();
        }
        cmd.CommandText = "INSERT INTO space_owners(channel,principal) VALUES(@c,@p)";
        cmd.Parameters["@p"].Value = Principal(id);
        cmd.ExecuteNonQuery();
        cmd.CommandText = "INSERT INTO chat_agents(channel,agent) VALUES(@c,@p) ON CONFLICT DO NOTHING";
        foreach (var agent in agents)
        {
            cmd.Parameters["@p"].Value = agent;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        await hub.Clients.Clients(members.Keys.Where(k => keys.Contains(Principal(k))).ToArray()).SendAsync("PrivateChannel", name);
        return name;
    }

    public async Task<bool> Mark(string id, string post, string mark)
    {
        if (mark is not ("읽음" or "👍" or "❤️" or "✅")) throw new HubException("지원하지 않는 반응입니다.");
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT data FROM chat WHERE (data::json->>'Id')=@id";
        cmd.Parameters.AddWithValue("@id",post);
        if (cmd.ExecuteScalar() is not string data) throw new HubException("메시지를 찾을 수 없습니다.");
        var message = JsonSerializer.Deserialize<Post>(data)!;
        if (message.Deleted) throw new HubException("삭제된 메시지입니다.");
        var target = Audience(id, message.Channel).Where(k => active.GetValueOrDefault(k)?.channel == message.Channel).ToArray();
        var name = Person(id).Name;
        var marks = message.Marks ?? [];
        if (marks.GetValueOrDefault(name) == mark) marks.Remove(name);
        else if (marks.Count < 100 || marks.ContainsKey(name)) marks[name] = mark;
        else throw new HubException("반응 한도입니다.");
        message = message with { Marks = marks };
        cmd.CommandText = "UPDATE chat SET data=@data WHERE (data::json->>'Id')=@id";
        cmd.Parameters.AddWithValue("@data", JsonSerializer.Serialize(message));
        cmd.ExecuteNonQuery();
        await hub.Clients.Clients(target).SendAsync("Marked",message);
        return true;
    }
}
