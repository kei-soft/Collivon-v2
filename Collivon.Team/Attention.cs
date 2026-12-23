using System.Text.Json;
using Microsoft.AspNetCore.SignalR;

namespace Collivon.Collaboration;

// Atrium's Attention list, built from stored messages and each room's existing read position.
internal sealed partial class Room
{
    DateTimeOffset askedAt;

    Task NotifyAttention(string? owner) => accounts.Local ? Task.CompletedTask :
        hub.Clients.Clients(members.Keys.Where(k=>Drives(k) || AccountId(k)==owner).ToArray()).SendAsync("Attention",true);

    static bool Failed(Post post)
    {
        var text=post.Text;
        return post.Author.StartsWith("Centaur · ",StringComparison.Ordinal)
            ? text.StartsWith("실행 실패") || text.StartsWith("변경안 거절") || text.StartsWith("시간 초과")
            : text.StartsWith("요청 실패") || text.StartsWith("Centaur · ") || text.StartsWith("Centaur 모델 인증 실패") || text.StartsWith("Centaur 실행 실패");
    }

    public Task<ActivityItem[]> Attention(string id)
    {
        var me=Person(id);
        if(accounts.Local) return Task.FromResult<ActivityItem[]>([]);
        var actor=AccountId(id);
        var names=accounts.PreviousNames(actor).Append(me.Name).ToArray();
        static string Stored(string name) => JsonSerializer.Serialize(name)[1..^1];
        var allowed=PrivateChannels(id);
        List<ActivityItem> items=[];
        foreach(var space in spaces.Values.Prepend(this))
            if(space.run is {Status:"실행 중",Pending:{} ask} work && (space.Drives(id) || space.jobOwner==actor) &&
                (!space.channel.StartsWith("🔒") || allowed.Contains(space.channel)))
                items.Add(new("AI 질문",space.channel,work.Agent ?? "",ask.Detail,space.askedAt,true,true));
        using var cmd=db.CreateCommand();
        // Compare the stored JSON text first, so only likely messages are parsed.
        cmd.CommandText="""
            WITH mine AS MATERIALIZED (
              SELECT coalesce(data::json->>'Parent',data::json->>'Id') AS root,min(id) AS first FROM chat
              WHERE strpos(data,ANY_AUTHOR)>0 GROUP BY 1),
            found AS (
              (SELECT 1 AS kind,id,data FROM chat WHERE strpos(data,ANY_VIA)>0 AND
                 (data::json->>'Author' LIKE 'Centaur · %' OR data::json->>'Text' LIKE '요청 실패%' OR data::json->>'Text' LIKE 'Centaur %')
                 ORDER BY id DESC LIMIT 100)
              UNION ALL
              (SELECT 2,id,data FROM chat WHERE strpos(data,'@')>0 AND
                 (strpos(lower(data),@mention)>0 OR strpos(lower(data),'@channel')>0 OR strpos(data,'"Here":["')>0) AND data::json->>'Via' IS NULL AND
                 (strpos(lower(data),@mention)>0 AND strpos(lower(data::json->>'Text'),lower('@' || @name))>0 OR
                  strpos(lower(data),'@channel')>0 AND data::json->>'Channel' NOT LIKE '🔒%' AND data::json->>'Text' ~* '(^|[\s(\["''{<`])@channel(?![a-z0-9_-])' OR
                  strpos(data,'"Here":["')>0 AND EXISTS(SELECT 1 FROM json_array_elements_text(data::json->'Here') AS present(name) WHERE present.name=ANY(@names))) AND NOT(data::json->>'Author'=ANY(@names)) ORDER BY id DESC LIMIT 100)
              UNION ALL
              (SELECT 3,id,data FROM chat WHERE (data::json->>'Channel')=ANY(@allowed) AND data::json->>'Parent' IS NULL AND
                 data::json->>'Via' IS NULL AND NOT(data::json->>'Author'=ANY(@names)) ORDER BY id DESC LIMIT 100)
              UNION ALL
              (SELECT 4,c.id,c.data FROM chat c JOIN mine ON c.data::json->>'Parent'=mine.root AND c.id>mine.first
                 WHERE strpos(c.data,'"Parent":"')>0 AND c.data::json->>'Via' IS NULL AND NOT(c.data::json->>'Author'=ANY(@names))
                 ORDER BY c.id DESC LIMIT 100))
            SELECT f.kind,f.data,f.id>coalesce(r.last_id,0) FROM
              (SELECT DISTINCT ON (id) kind,id,data FROM found ORDER BY id,kind) f
              LEFT JOIN read_positions r ON r.principal=@who AND r.channel=f.data::json->>'Channel'
            WHERE (f.data::json->>'Channel' NOT LIKE '🔒%' OR f.data::json->>'Channel'=ANY(@allowed)) AND coalesce(f.data::json->>'Deleted','')<>'true'
            ORDER BY f.id DESC LIMIT 100
            """.Replace("strpos(data,ANY_AUTHOR)>0",string.Join(" OR ",names.Select((_,i)=>$"strpos(data,@author{i})>0")))
               .Replace("strpos(data,ANY_VIA)>0","("+string.Join(" OR ",names.Select((_,i)=>$"strpos(data,@via{i})>0"))+")");
        for(int i=0;i<names.Length;i++)
        {
            cmd.Parameters.AddWithValue("author"+i,$"\"Author\":\"{Stored(names[i])}\"");
            cmd.Parameters.AddWithValue("via"+i,$"\"Via\":\"{Stored(names[i])}\"");
        }
        cmd.Parameters.AddWithValue("mention","@"+Stored(me.Name).ToLowerInvariant());
        cmd.Parameters.AddWithValue("name",me.Name);
        cmd.Parameters.AddWithValue("names",names);
        cmd.Parameters.AddWithValue("allowed",allowed);
        cmd.Parameters.AddWithValue("who",Principal(id));
        using var rows=cmd.ExecuteReader();
        while(rows.Read())
        {
            var post=JsonSerializer.Deserialize<Post>(rows.GetString(1))!;
            var kind=rows.GetInt32(0);
            var unread=rows.GetBoolean(2);
            var failed=kind==1 && Failed(post);
            if(kind==1 && !failed && (post.Text.StartsWith("중지됨") || !post.Author.StartsWith("Centaur · "))) continue;
            items.Add(new(kind switch {1=>failed?"작업 실패":"작업 완료",2=>"멘션",3=>"비공개 대화",_=>"답글"},post.Channel,post.Author,
                post.Text.Length>0 ? post.Text[..Math.Min(post.Text.Length,400)] : post.File?.Name ?? "",post.Time,unread,failed && unread));
        }
        return Task.FromResult(items.ToArray());
    }

    public async Task<bool> ReadAll(string id)
    {
        Person(id);
        if(accounts.Local) return false;
        using var cmd=db.CreateCommand();
        cmd.CommandText=ChatChannels+"""
            INSERT INTO read_positions(principal,channel,last_id)
              SELECT @who,used.channel,(SELECT max(id) FROM chat WHERE (data::json->>'Channel')=used.channel) FROM used
              WHERE used.channel IS NOT NULL AND (used.channel NOT LIKE '🔒%' OR used.channel=ANY(@allowed))
            ON CONFLICT(principal,channel) DO UPDATE SET last_id=greatest(excluded.last_id,read_positions.last_id)
            """;
        cmd.Parameters.AddWithValue("who",Principal(id));
        cmd.Parameters.AddWithValue("allowed",PrivateChannels(id));
        cmd.ExecuteNonQuery();
        await SyncUnread(id);
        return true;
    }
}
