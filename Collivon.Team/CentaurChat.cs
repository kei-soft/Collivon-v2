using Microsoft.AspNetCore.SignalR;
using System.Threading.Channels;

namespace Collivon.Collaboration;

internal sealed partial class Room
{
    public Task<AgentSettings> ConfigureAgents(string id,AgentPolicy? change)
    {
        var actor=Admin(id);
        if(change!=null)
        {
            if(change.Model is null || change.Model!="" && !Centaur.ValidModel(change.Model))
                throw new HubException("모델 이름을 확인하세요.");
            using var cmd=db.CreateCommand();
            cmd.CommandText="INSERT INTO agent_policy VALUES(1,@data) ON CONFLICT(id) DO UPDATE SET data=excluded.data";
            cmd.Parameters.AddWithValue("data",System.Text.Json.JsonSerializer.Serialize(change));
            cmd.ExecuteNonQuery();
            Centaur.Policy=change;
            accounts.Log(actor,"AI 설정 변경",$"Codex {change.Codex}, Claude {change.Claude}, 개인 로그인 {change.Personal}, 모델 {change.Model}");
        }
        return Task.FromResult(new AgentSettings(Centaur.Policy,Centaur.Models(),Centaur.ModelOverride,Centaur.Local));
    }

    string AgentSession(string actor,string agent)
    {
        PrepareThreads();
        using var cmd=db.CreateCommand();
        cmd.CommandText="INSERT INTO agent_threads(actor,agent,session) VALUES(@actor,@agent,@session) ON CONFLICT(actor,agent) DO UPDATE SET actor=excluded.actor RETURNING session";
        cmd.Parameters.AddWithValue("actor",actor);
        cmd.Parameters.AddWithValue("agent",agent);
        cmd.Parameters.AddWithValue("session",Guid.NewGuid().ToString("N"));
        return (string)cmd.ExecuteScalar()!;
    }

    bool prepared;
    void PrepareThreads()
    {
        if(prepared) return;
        using var cmd=db.CreateCommand();
        cmd.CommandText="CREATE TABLE IF NOT EXISTS agent_threads(actor text, agent text, session text NOT NULL, PRIMARY KEY(actor,agent)); ALTER TABLE agent_threads ADD COLUMN IF NOT EXISTS card integer; ALTER TABLE agent_threads ADD COLUMN IF NOT EXISTS effort text";
        cmd.ExecuteNonQuery();
        prepared=true;
    }

    Dictionary<string,string> Efforts(string actor)
    {
        PrepareThreads();
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT agent,effort FROM agent_threads WHERE actor=@actor AND effort<>''";
        cmd.Parameters.AddWithValue("actor",actor);
        using var rows=cmd.ExecuteReader();
        Dictionary<string,string> result=[];
        while(rows.Read()) if(Effort.Levels(rows.GetString(0)).Contains(rows.GetString(1))) result[rows.GetString(0)]=rows.GetString(1);
        return result;
    }

    string? EffortOf(string actor,string agent) => Efforts(actor).GetValueOrDefault(agent);

    public Task<bool> SetEffort(string id,string agent,string effort)
    {
        Editor(id);
        if(!Agents.Contains(agent) || effort==null || effort!="" && !Effort.Levels(agent).Contains(effort)) throw new HubException("추론 강도를 확인하세요.");
        var actor=accounts.Local?id:AccountId(id);
        AgentSession(actor,agent);
        using var cmd=db.CreateCommand();
        cmd.CommandText="UPDATE agent_threads SET effort=@effort WHERE actor=@actor AND agent=@agent";
        cmd.Parameters.AddWithValue("effort",effort);
        cmd.Parameters.AddWithValue("actor",actor);
        cmd.Parameters.AddWithValue("agent",agent);
        cmd.ExecuteNonQuery();
        return Task.FromResult(true);
    }

    string? PreviousCard(string session)
    {
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT b.data FROM agent_threads t JOIN board b ON b.id=t.card WHERE t.session=@session";
        cmd.Parameters.AddWithValue("session",session);
        if(cmd.ExecuteScalar() is not string data) return null;
        var card=System.Text.Json.JsonSerializer.Deserialize<WorkCard>(data)!;
        return System.Text.Json.JsonSerializer.Serialize(new {card.Id,card.Title,card.Detail});
    }

    // The last 12 messages when the work started, and everything said since then.
    string TeamContext(DateTimeOffset since)
    {
        var posts=directory.Posts(channel,null).Where(p=>!p.Deleted).ToArray();
        var before=posts.Count(p=>p.Time<since);
        return $"# {channel}\n참여자 · {string.Join(", ",Participants().Select(k=>Person(k).Name).Distinct())}\n" +
            string.Join("\n",posts.Skip(Math.Max(0,before-12)).Select(p=>$"{p.Author}: {p.Text}"));
    }

    // Atrium keeps ~/context current while an agent works. Node Sync picks this up within a few seconds.
    void RefreshContext(string name)
    {
        var space=spaces.Values.Prepend(this).FirstOrDefault(r=>r.channel==name);
        if(space?.cancellation==null) return;
        Action<string>[] targets;
        lock(space.turns) targets=space.turns.Select(t=>t.Context).OfType<Action<string>>().ToArray();
        if(targets.Length==0) return;
        var text=space.TeamContext(space.startedAt);
        foreach(var update in targets) update(text);
    }

    readonly List<Centaur.Turn> turns=[];
    DateTimeOffset startedAt;
    string threadOwner="";

    TokenUsage? Spent()
    {
        lock(turns) return turns.Select(t=>t.Usage).OfType<TokenUsage>().Aggregate((TokenUsage?)null,(sum,next)=>sum==null ? next : sum+next);
    }

    readonly Dictionary<(string Client,string Provider),(CancellationTokenSource Cancel,Task Done,string Job,string Owner)> conversations = [];

    public Task<ChannelReader<CentaurReply>> AskCentaur(string id, string expected, string provider, string prompt,
        string? permit, CancellationToken stop, CancellationToken disconnected)
    {
        var author = Editor(id).Name;
        var agent = $"Centaur · {provider}";
        if (expected != channel || !Agents.Contains(agent)) throw new HubException("현재 방과 Centaur 활성화 상태를 확인하세요.");
        if (string.IsNullOrWhiteSpace(prompt) || prompt.Length > 1000000) throw new HubException("Centaur 요청 크기를 확인하세요.");
        Centaur.CheckAccess(provider,permit!=null);
        accounts.CheckBudget();
        var key = (id,provider);
        if (conversations.ContainsKey(key)) throw new HubException("이 방에서 같은 AI 요청이 진행 중입니다.");
        var actor = AccountId(id);
        var seconds = directory.CheckJobs(actor).Seconds;
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop, disconnected, shutdown);
        if(seconds>0) cancel.CancelAfter(TimeSpan.FromSeconds(seconds));
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestId=Guid.NewGuid().ToString("N");
        conversations.Add(key,(cancel,done.Task,requestId,actor));
        RememberBase();
        var updates = Channel.CreateUnbounded<CentaurReply>();
        var info = new RunInfo(requestId,author,"","","실행 중",Agent:agent,Effort:EffortOf(accounts.Local?id:actor,agent));
        var turn = new Centaur.Turn { Stream=Live("ask:"+requestId,author,agent,()=>conversations.ContainsKey(key)) };
        _ = Run();
        return Task.FromResult(updates.Reader);

        async Task Run()
        {
            Exception? error = null;
            try
            {
                var result = await Centaur.Execute(roomId,info,[], message =>
                {
                    if (message.StartsWith("Centaur · ")) updates.Writer.TryWrite(new(Progress:message));
                    return Task.CompletedTask;
                },cancel.Token,prompt,permit,turn:turn);
                cancel.Token.ThrowIfCancellationRequested();
                if(turn.Usage is {} used) updates.Writer.TryWrite(new(Progress:"Centaur · "+used.Label));
                updates.Writer.TryWrite(new(Answer:result.Summary));
            }
            catch (OperationCanceledException) { error = new HubException("Centaur 작업이 중지되었거나 제한 시간을 초과했습니다."); }
            catch (Exception e)
            {
                error = new HubException(e is IOException && e.Message.StartsWith("Centaur") ? e.Message :
                    "Centaur 연결 또는 인증 실패 · K3s, 서버 주소와 모델 인증을 확인하세요.");
            }
            finally
            {
                await Locked(async () =>
                {
                    conversations.Remove(key);
                    cancel.Dispose();
                    updates.Writer.TryComplete(error);
                    done.TrySetResult();
                    if(feeds.Remove("ask:"+requestId)) await Team.SendAsync("EndFeed","ask:"+requestId);
                    accounts.Log(actor,error == null ? "AI 완료" : "AI 중단",agent);
                    accounts.Meter(actor,turn.Usage?.Total ?? 0,0);
                    return true;
                });
            }
        }
    }
}
