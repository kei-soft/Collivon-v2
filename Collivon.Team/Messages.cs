using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Npgsql;

namespace Collivon.Collaboration;

// Message edits, drafts, typing, room list settings and the lists that span rooms, as in Atrium's chat and sidebar.
internal sealed partial class Room
{
    string[] Names(string id) => accounts.Local ? [Person(id).Name] : accounts.PreviousNames(AccountId(id)).Append(Person(id).Name).ToArray();

    Post FindPost(string id)
    {
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT data FROM chat WHERE (data::json->>'Id')=@id";
        cmd.Parameters.AddWithValue("id",id ?? "");
        return cmd.ExecuteScalar() is string data ? JsonSerializer.Deserialize<Post>(data)! : throw new HubException("메시지를 찾을 수 없습니다.");
    }

    // A null text deletes the message. Its row stays, so replies and read positions keep working.
    public async Task<bool> EditMessage(string id,string message,string? text)
    {
        var post=FindPost(message);
        var recipients=Audience(id,post.Channel);
        if(post.Deleted) throw new HubException("이미 삭제된 메시지입니다.");
        if(post.Via!=null || !Names(id).Contains(post.Author)) throw new HubException("내가 쓴 메시지만 수정하거나 삭제할 수 있습니다.");
        if(text==null) post=post with {Text="",File=null,Marks=null,Here=null,Deleted=true};
        else
        {
            if(post.File!=null) throw new HubException("첨부 메시지는 삭제만 할 수 있습니다.");
            if(string.IsNullOrWhiteSpace(text) || text.Length>2000) throw new HubException("메시지는 1~2000자까지 입력하세요.");
            text=text.Trim().Replace('\0',' ');
            if(text==post.Text) return true;
            post=post with {Text=text,Edited=DateTimeOffset.UtcNow};
        }
        using var cmd=db.CreateCommand();
        cmd.CommandText="UPDATE chat SET data=@data WHERE (data::json->>'Id')=@id";
        cmd.Parameters.AddWithValue("data",JsonSerializer.Serialize(post));
        cmd.Parameters.AddWithValue("id",message);
        cmd.ExecuteNonQuery();
        await hub.Clients.Clients(recipients.Where(k=>active.GetValueOrDefault(k)?.channel==post.Channel).ToArray()).SendAsync("Marked",post);
        RefreshContext(post.Channel);
        return true;
    }

    public async Task<bool> Typing(string id)
    {
        var name=Person(id).Name;
        await hub.Clients.Clients(Participants().Where(k=>!Same(k,id)).ToArray()).SendAsync("Typing",name);
        return true;
    }

    void RequireRoom(string id,string name)
    {
        Person(id);
        if(string.IsNullOrEmpty(name)) throw new HubException("대화방을 선택하세요.");
        if(name.StartsWith("🔒",StringComparison.Ordinal)) Audience(id,name);
        else if(name!="general" && !PublicChannels().Contains(name)) throw new HubException("대화방을 찾을 수 없습니다.");
    }

    public Task<bool> SaveDraft(string id,string name,string text)
    {
        if(accounts.Local) return Task.FromResult(false);
        RequireRoom(id,name);
        if(text is not {Length:<=2000} || text.Contains('\0')) throw new HubException("메시지는 2000자까지 입력하세요.");
        using var cmd=db.CreateCommand();
        cmd.CommandText=string.IsNullOrWhiteSpace(text) ? "DELETE FROM message_drafts WHERE principal=@who AND channel=@room" :
            "INSERT INTO message_drafts VALUES(@who,@room,@text) ON CONFLICT(principal,channel) DO UPDATE SET body=excluded.body";
        cmd.Parameters.AddWithValue("who",Principal(id));
        cmd.Parameters.AddWithValue("room",name);
        cmd.Parameters.AddWithValue("text",text);
        cmd.ExecuteNonQuery();
        return Task.FromResult(true);
    }

    Dictionary<string,string> Drafts(string id)
    {
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT channel,body FROM message_drafts WHERE principal=@who AND (channel NOT LIKE '🔒%' OR channel=ANY(@allowed))";
        cmd.Parameters.AddWithValue("who",Principal(id));
        cmd.Parameters.AddWithValue("allowed",PrivateChannels(id));
        using var rows=cmd.ExecuteReader();
        Dictionary<string,string> result=[];
        while(rows.Read()) result[rows.GetString(0)]=rows.GetString(1);
        return result;
    }

    RoomPrefs Rooms(string id)
    {
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT 1,channel FROM room_prefs WHERE principal=@who AND muted=1
            UNION ALL SELECT 2,channel FROM room_prefs WHERE principal=@who AND pinned=1
            UNION ALL SELECT 3,channel FROM archived_rooms WHERE channel NOT LIKE '🔒%' OR channel=ANY(@allowed)
            """;
        cmd.Parameters.AddWithValue("who",Principal(id));
        cmd.Parameters.AddWithValue("allowed",PrivateChannels(id));
        using var rows=cmd.ExecuteReader();
        List<(int Kind,string Name)> found=[];
        while(rows.Read()) found.Add((rows.GetInt32(0),rows.GetString(1)));
        string[] Of(int kind)=>found.Where(f=>f.Kind==kind).Select(f=>f.Name).ToArray();
        return new(Of(1),Of(2),Of(3));
    }

    async Task SendRooms(IEnumerable<string> recipients)
    {
        foreach(var k in recipients) await hub.Clients.Client(k).SendAsync("Rooms",Rooms(k));
    }

    // A new message brings an archived room back, as in Atrium.
    bool Unarchive(string name)
    {
        if(accounts.Local) return false;
        using var cmd=db.CreateCommand();
        cmd.CommandText="DELETE FROM archived_rooms WHERE channel=@name";
        cmd.Parameters.AddWithValue("name",name);
        return cmd.ExecuteNonQuery()!=0;
    }

    // Pins and mutes are personal. Archiving applies to everyone in the room.
    public async Task<bool> SetRoom(string id,string name,string setting,bool on)
    {
        if(accounts.Local) throw new HubException("계정으로 로그인한 팀에서 사용할 수 있습니다.");
        RequireRoom(id,name);
        using var cmd=db.CreateCommand();
        cmd.Parameters.AddWithValue("name",name);
        if(setting=="archive")
        {
            Editor(id);
            if(name=="general") throw new HubException("전체 대화는 보관할 수 없습니다.");
            cmd.CommandText=on ? "INSERT INTO archived_rooms VALUES(@name) ON CONFLICT DO NOTHING" : "DELETE FROM archived_rooms WHERE channel=@name";
            if(cmd.ExecuteNonQuery()!=0) accounts.Log(AccountId(id),on ? "방 보관" : "방 보관 해제",name);
            await SendRooms(Audience(id,name));
            return true;
        }
        if(setting is not ("mute" or "pin")) throw new HubException("잘못된 요청입니다.");
        var column=setting=="mute" ? "muted" : "pinned";
        cmd.CommandText=$"INSERT INTO room_prefs(principal,channel,{column}) VALUES(@who,@name,@on) ON CONFLICT(principal,channel) DO UPDATE SET {column}=excluded.{column}; DELETE FROM room_prefs WHERE principal=@who AND muted=0 AND pinned=0";
        cmd.Parameters.AddWithValue("who",Principal(id));
        cmd.Parameters.AddWithValue("on",on ? 1 : 0);
        cmd.ExecuteNonQuery();
        await SendRooms(Devices(id));
        return true;
    }

    // The 200 most recently used rooms this person can open, including the shared one.
    public (string Channel,string Schema)[] ReachableRooms(string id)
    {
        Person(id);
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT s.id,s.channel FROM spaces s WHERE s.channel NOT LIKE '🔒%' OR s.channel=ANY(@allowed)
            ORDER BY (SELECT max(c.id) FROM chat c WHERE (c.data::json->>'Channel')=s.channel) DESC NULLS LAST LIMIT 199
            """;
        cmd.Parameters.AddWithValue("allowed",PrivateChannels(id));
        using var rows=cmd.ExecuteReader();
        List<(string,string)> result=[("general",Postgres.RoomSchema(null))];
        while(rows.Read()) result.Add((rows.GetString(1),Postgres.RoomSchema(rows.GetInt64(0))));
        return result.ToArray();
    }

    // These queries read many rooms, so they use their own connection and do not hold up the team.
    static List<T> Across<T>((string Channel,string Schema)[] rooms,string table,Func<string,string> select,string? target,Func<string,NpgsqlDataReader,T> read)
    {
        try
        {
            using var db=Postgres.Open("team.db");
            var ready=Postgres.SchemasWith(db,table);
            rooms=rooms.Where(r=>ready.Contains(r.Schema)).ToArray();
            List<T> found=[];
            if(rooms.Length==0) return found;
            using var cmd=db.CreateCommand();
            // Schema names come from our own room numbers, never from user text.
            cmd.CommandText=string.Join(" UNION ALL ",rooms.Select((r,i)=>$"(SELECT {i} AS room,{select(r.Schema)})"));
            if(target!=null) cmd.Parameters.AddWithValue("target",target);
            using var rows=cmd.ExecuteReader();
            while(rows.Read()) found.Add(read(rooms[rows.GetInt32(0)].Channel,rows));
            return found;
        }
        catch(PostgresException e) when(e.SqlState is "42P01" or "3F000") { throw new HubException("방 목록이 바뀌었습니다. 다시 시도하세요."); }
        catch(NpgsqlException) { throw Postgres.Unavailable(); }
    }

    static DateTimeOffset Utc(string? time) => DateTimeOffset.TryParse(time,System.Globalization.CultureInfo.InvariantCulture,
        System.Globalization.DateTimeStyles.AssumeUniversal,out var value) ? value : default;

    public AgentTask[] LiveTasks(string id)
    {
        var allowed=PrivateChannels(id);
        var actor=AccountId(id);
        List<AgentTask> live=[];
        foreach(var space in spaces.Values.Prepend(this).Where(s=>!s.channel.StartsWith("🔒") || allowed.Contains(s.channel)))
        {
            if(space.run is {Agent:not null,Status:"실행 중"} work && space.cancellation!=null)
                live.Add(new(work.Id,space.channel,work.Author,work.Agent,work.Command,work.Pending!=null ? "응답 대기" : work.Status,DateTimeOffset.UtcNow,
                    work.Pending!=null && (space.Drives(id) || space.jobOwner==actor),work.Usage));
            foreach(var pair in space.conversations)
                live.Add(new(pair.Value.Job,space.channel,members.TryGetValue(pair.Key.Client,out var m) ? m.Name : "","Centaur · "+pair.Key.Provider,"질문 답변","실행 중",DateTimeOffset.UtcNow));
        }
        return live.ToArray();
    }

    public static AgentTask[] AgentTasks((string Channel,string Schema)[] rooms,AgentTask[] live)
    {
        var stored=Across(rooms,"runs",schema=>$"""
            data::json->>'Id',data::json->>'Author',data::json->>'Agent',left(data::json->>'Command',2000),data::json->>'Status',time,data::json->>'Usage'
            FROM {schema}.runs WHERE data::json->>'Agent' IS NOT NULL ORDER BY rowid DESC LIMIT 10
            """,null,(channel,r)=>new AgentTask(r.GetString(1),channel,r.GetString(2),r.GetString(3),r.GetString(4),r.GetString(5),Utc(r.GetString(6)),
                Usage:r.IsDBNull(7) ? null : JsonSerializer.Deserialize<TokenUsage>(r.GetString(7))));
        return live.Concat(stored.Where(s=>live.All(l=>l.Id!=s.Id)).OrderByDescending(s=>s.Time)).Take(500).ToArray();
    }

    public TeamFile[] Attachments(string id)
    {
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT data FROM chat WHERE strpos(data,'"File":{')>0 AND (data::json->>'Channel' NOT LIKE '🔒%' OR data::json->>'Channel'=ANY(@allowed))
            ORDER BY id DESC LIMIT 500
            """;
        cmd.Parameters.AddWithValue("allowed",PrivateChannels(id));
        using var rows=cmd.ExecuteReader();
        List<TeamFile> files=[];
        while(rows.Read())
            if(JsonSerializer.Deserialize<Post>(rows.GetString(0)) is {File:{} file} post) files.Add(new(post.Channel,file.Name,post.Author,post.Time,file.Size,post.Id));
        return files.ToArray();
    }

    public static TeamFile[] TeamFiles((string Channel,string Schema)[] rooms,TeamFile[] attached) =>
        attached.Concat(Across(rooms,"file_reviews",schema=>$"""
            p.name,coalesce(v.author,''),coalesce(v.time,''),octet_length(p.body),p.revision
            FROM {schema}.pages p LEFT JOIN {schema}.versions v ON v.name=p.name AND v.rev=p.revision
            WHERE NOT(p.name='notes.md' AND p.body='') AND NOT EXISTS(SELECT 1 FROM {schema}.file_reviews f WHERE f.name=p.name AND f.trash=1)
            """,null,(channel,r)=>new TeamFile(channel,r.GetString(1),r.GetString(2),Utc(r.GetString(3)),r.GetInt32(4),Revision:r.GetInt32(5))))
        .OrderByDescending(f=>f.Time).Take(2000).ToArray();

    const string Unknown="링크의 대상이 없거나 볼 권한이 없습니다.";

    public Task<Place> LocateMessage(string id,string message)
    {
        Person(id);
        try
        {
            var post=FindPost(message);
            Audience(id,post.Channel);
            if(!post.Deleted) return Task.FromResult(new Place(post.Channel,post.Id,post.Parent));
        }
        catch(HubException) { }
        throw new HubException(Unknown);
    }

    public static Place LocateRun((string Channel,string Schema)[] rooms,string job) =>
        Across(rooms,"runs",schema=>$"id FROM {schema}.runs WHERE id=@target",job ?? "",(channel,_)=>new Place(channel,Run:job)).FirstOrDefault()
            ?? throw new HubException(Unknown);
}
