using System.Text.Json;
using Microsoft.AspNetCore.SignalR;

namespace Collivon.Collaboration;

internal sealed partial class Room
{
    Task NotifyUnread(string name,IEnumerable<string> recipients,string? sender)
    {
        if(accounts.Local) return Task.CompletedTask;
        var other=recipients.Where(k=>(sender==null || !Same(k,sender)) && active.GetValueOrDefault(k)?.channel!=name).ToArray();
        return other.Length==0 ? Task.CompletedTask : hub.Clients.Clients(other).SendAsync("Incoming",name);
    }

    Dictionary<string,int> Unread(string id)
    {
        using var cmd=db.CreateCommand();
        cmd.CommandText=ChatChannels+"""
            SELECT used.channel,unread.total FROM used
              CROSS JOIN LATERAL (SELECT count(*) AS total FROM chat
                WHERE (data::json->>'Channel')=used.channel AND NOT((data::json->>'Author')=ANY(@names)) AND
                  coalesce(data::json->>'Deleted','')<>'true' AND
                  id>coalesce((SELECT last_id FROM read_positions WHERE principal=@who AND channel=used.channel),0)) unread
            WHERE used.channel IS NOT NULL AND (used.channel NOT LIKE '🔒%' OR used.channel=ANY(@allowed)) AND unread.total>0
            """;
        cmd.Parameters.AddWithValue("who",Principal(id));
        cmd.Parameters.AddWithValue("allowed",PrivateChannels(id));
        cmd.Parameters.AddWithValue("names",accounts.PreviousNames(AccountId(id)).Append(Person(id).Name).ToArray());
        Dictionary<string,int> counts=[];
        using var rows=cmd.ExecuteReader();
        while(rows.Read()) counts[rows.GetString(0)]=rows.GetInt32(1);
        return counts;
    }

    public async Task<bool> ReadThrough(string id,string space,string post)
    {
        var current=Current(id);
        if(accounts.Local || current.roomId!=space || !Guid.TryParseExact(post,"N",out _)) return false;
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            INSERT INTO read_positions(principal,channel,last_id)
              SELECT @who,@room,id FROM chat WHERE data::json->>'Channel'=@room AND data::json->>'Id'=@post
            ON CONFLICT(principal,channel) DO UPDATE SET last_id=greatest(excluded.last_id,read_positions.last_id)
            """;
        cmd.Parameters.AddWithValue("who",Principal(id));
        cmd.Parameters.AddWithValue("room",current.channel);
        cmd.Parameters.AddWithValue("post",post);
        if(cmd.ExecuteNonQuery()!=1) return false;
        await SyncUnread(id);
        return true;
    }

    public Task<SearchHit[]> SearchRoom(string id,string space,string query)
    {
        var current=Current(id);
        if(current.roomId!=space || string.IsNullOrWhiteSpace(query) || query.Length>100 || query.Contains('\0'))
            throw new HubException("방을 확인하고 검색어를 1~100자로 입력하세요.");
        Audience(id,current.channel);
        query=query.Trim();
        var hits=new List<SearchHit>();
        bool Match(string s)=>s.Contains(query,StringComparison.OrdinalIgnoreCase);
        void Add(string kind,string title,string text,Post? post=null)
        {
            var i=text.IndexOf(query,StringComparison.OrdinalIgnoreCase);
            if(i<0 && !Match(title)) return;
            var start=Math.Max(0,i-150);
            var end=Math.Min(text.Length,start+500);
            if(start>0 && char.IsLowSurrogate(text[start])) start--;
            if(end<text.Length && char.IsLowSurrogate(text[end])) end++;
            hits.Add(new(kind,title,text[start..end],post));
        }
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT data FROM chat WHERE data::json->>'Channel'=@room AND coalesce(data::json->>'Deleted','')<>'true' AND
              (strpos(lower(data::json->>'Text'),lower(@q))>0 OR strpos(lower(data::json->>'Author'),lower(@q))>0)
            ORDER BY id DESC LIMIT 100
            """;
        cmd.Parameters.AddWithValue("room",current.channel);
        cmd.Parameters.AddWithValue("q",query);
        using(var rows=cmd.ExecuteReader())
            while(rows.Read())
            {
                var post=JsonSerializer.Deserialize<Post>(rows.GetString(0))!;
                Add(post.File==null?"대화":"첨부",post.Author+" · "+post.Time.ToLocalTime().ToString("MM-dd HH:mm"),post.Text,post);
            }
        foreach(var page in current.pages.Values) Add("파일",page.Name,page.Text);
        foreach(var card in current.Board()) Add("작업",$"#{card.Id} {card.Title}",card.Detail);
        foreach(var run in current.Runs(id)) Add("실행",run.Author+" · "+run.Status,run.Command+"\n"+run.Output);
        return Task.FromResult(hits.Take(500).ToArray());
    }
}
