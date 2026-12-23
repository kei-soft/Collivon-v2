using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.SignalR;
using Npgsql;

namespace Collivon.Collaboration;

internal sealed partial class Room : IDisposable
{
    readonly NpgsqlConnection db;
    readonly IHubContext<TeamHub> hub;
    readonly SemaphoreSlim gate = new(1);
    readonly Dictionary<string, Page> pages = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, Member> members = [];
    readonly Dictionary<string, SessionFeed> feeds = [];
    readonly string? configuredImage;
    bool enabled;
    string? image => enabled ? configuredImage : null;
    static readonly string[] ConfiguredAgents = [..RemoteAgents.Available, ..Centaur.Agents];
    string[] Agents => enabled ? ConfiguredAgents : [];
    readonly Room directory;
    readonly CancellationToken shutdown;
    string? driver;
    RunInfo? run;
    CancellationTokenSource? cancellation;
    Task<RunInfo>? execution;
    Task job => execution ?? Task.CompletedTask;

    readonly Accounts accounts;
    readonly Dictionary<string, HubCallerContext> connections = [];
    readonly string home;
    readonly string roomId;

    public Room(string home, Accounts accounts, string? image, IHubContext<TeamHub> hub, CancellationToken shutdown)
        : this(home, accounts, image, hub, shutdown, null, "general", "team.db") { }

    Room(string home, Accounts accounts, string? image, IHubContext<TeamHub> hub, CancellationToken shutdown,
        Room? root, string channel, string file)
    {
        this.channel = channel;
        directory = root ?? this;
        if (root != null)
        {
            gate = root.gate;
            members = root.members;
            connections = root.connections;
            active = root.active;
        }
        this.home = home;
        this.accounts = accounts;
        this.hub = hub;
        this.shutdown = shutdown;
        configuredImage = image;
        db = Postgres.Open(file);
        if(root==null)
        {
            using var policy=db.CreateCommand();
            policy.CommandText="SELECT data FROM agent_policy WHERE id=1";
            if(policy.ExecuteScalar() is string data) Centaur.Policy=JsonSerializer.Deserialize<AgentPolicy>(data)??new();
        }
        using var init = db.CreateCommand();
        init.CommandText = """
            SELECT name,revision,body FROM pages WHERE name NOT IN (SELECT name FROM file_reviews WHERE trash=1);
            SELECT data FROM last_run WHERE id=1;
            SELECT uid FROM identity WHERE id=1;
            SELECT enabled FROM sandbox WHERE id=1;
            """;
        using var reader = init.ExecuteReader();
        while (reader.Read()) pages.Add(reader.GetString(0), new(reader.GetString(0), reader.GetInt32(1), reader.GetString(2)));
        reader.NextResult();
        if (reader.Read()) run = JsonSerializer.Deserialize<RunInfo>(reader.GetString(0));
        reader.NextResult();
        reader.Read();
        roomId = reader.GetString(0);
        if (!Guid.TryParseExact(roomId, "N", out _)) throw new IOException("팀 저장소 식별자가 잘못되었습니다.");
        reader.NextResult();
        enabled = !reader.Read() || reader.GetInt32(0) != 0;
    }

    public async Task<T> Locked<T>(Func<Task<T>> action)
    {
        await gate.WaitAsync();
        try
        {
            foreach (var room in directory.spaces.Values.Prepend(directory)) if (!Postgres.Revive(room.db)) break;
            return await action();
        }
        catch (Exception e) when (directory.spaces.Values.Prepend(directory).Any(room => Postgres.Lost(e, room.db)))
        {
            Console.Error.WriteLine($"PostgreSQL 연결 끊김 · {e.GetType().Name}");
            throw Postgres.Unavailable();
        }
        finally { gate.Release(); }
    }

    IClientProxy Everyone => hub.Clients.Group("joined");
    IClientProxy Team => hub.Clients.Clients(Participants().ToArray());
    string AccountId(string id) => accounts.Local ? Person(id).Name : connections[id].User!.Identity!.Name!;
    Member Person(string id) => members.TryGetValue(id, out var m) ? m : throw new HubException("먼저 참여하세요.");
    void RequireDriver(string id)
    {
        if (!Drives(Editor(id).Id)) throw new HubException("실행 제어권이 필요합니다.");
    }

    public async Task<Welcome> Join(HubCallerContext context, string name, string channel = "general", string? expectedTeam = null)
    {
        var id = context.ConnectionId;
        var (role, display) = accounts.Identity(context.User, name?.Trim() ?? "");
        name = display;
        if (name.Length is 0 or > 32 || name.Any(char.IsControl)) throw new HubException("표시 이름을 확인하세요.");
        var login = accounts.Local ? null : context.User?.Identity?.Name;
        var devices = login == null ? [] : members.Keys.Where(k => AccountId(k) == login).ToArray();
        if (devices.Length >= DeviceLimit) throw new HubException($"같은 계정은 {DeviceLimit}곳까지 접속할 수 있습니다. 다른 기기의 연결을 끊고 잠시 후 다시 시도하세요.");
        if (devices.Length == 0 && members.Keys.Select(Key).Distinct().Count() >= 24 || members.ContainsKey(id)) throw new HubException("참여 인원 한도 또는 중복 연결입니다.");
        if (members.Values.Any(p => !devices.Contains(p.Id) && p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new HubException("이미 사용 중인 이름입니다.");
        await hub.Groups.AddToGroupAsync(id, "joined");
        connections[id] = context;
        members.Add(id, new(id, name, role));
        try
        {
            var target = expectedTeam == roomId && !Removed(channel) ? Space(id, channel) : this;
            target.Attach(id);
            await AnnouncePresence();
            return target.Snapshot(id, this);
        }
        catch
        {
            await Leave(id);
            throw;
        }
    }

    public async Task<bool> Leave(string id)
    {
        directory.light.Remove(id);
        if (!members.ContainsKey(id)) return false;
        if (active.Remove(id, out var space)) space.ReleaseDriver(id);
        members.Remove(id);
        connections.Remove(id);
        foreach (var item in spaces.Values.Prepend(this))
        {
            foreach (var pair in item.conversations.Where(p => p.Key.Client == id)) pair.Value.Cancel.Cancel();
            foreach (var key in new[] { id, "activity:" + id })
                if (item.feeds.Remove(key)) await item.Team.SendAsync("EndFeed", key);
        }
        await AnnouncePresence();
        return true;
    }

    public Task<bool> RequestControl(string id)
    {
        var who = Editor(id);
        if (driver == null || Drives(id)) throw new HubException("현재 제어권을 확인하세요.");
        if (!controlRequests.Add(Key(id))) throw new HubException("이미 요청했습니다.");
        return SendRequest();
        async Task<bool> SendRequest()
        {
            await hub.Clients.Clients(Participants().Where(Drives).ToArray()).SendAsync("ControlRequest", who with { Id = Face(id) });
            return true;
        }
    }
    readonly HashSet<string> controlRequests = [];
    public Task<bool> Decline(string id,string requester)
    {
        RequireDriver(id);
        if (members.ContainsKey(requester)) controlRequests.Remove(Key(requester));
        return Task.FromResult(true);
    }

    public async Task<bool> Transfer(string id, string? target)
    {
        Editor(id);
        if (driver == null && (target == null || !members.ContainsKey(target) || !Same(target, id))) throw new HubException("먼저 제어권을 가져오세요.");
        if (driver != null) RequireDriver(id);
        if (target != null)
        {
            if (Current(target) != this) throw new HubException("같은 방에 있는 팀원을 선택하세요.");
            Editor(target);
        }
        accounts.Log(AccountId(id), "제어권 인계", target == null ? "반납" : AccountId(target));
        controlRequests.Clear();
        driver = target;
        await SendRoster();
        return true;
    }

    public async Task<bool> Chat(string id, string text, string channel = "general", string? parent = null, string? provider = null,SharedFile? file=null)
    {
        var author = Person(id).Name;
        if (provider != null)
        {
            Editor(id);
            if (provider is not ("Codex" or "Claude")) throw new HubException("지원하지 않는 에이전트입니다.");
        }
        if (string.IsNullOrWhiteSpace(text) || text.Length > 2000) throw new HubException("메시지는 1~2000자까지 입력하세요.");
        if (channel == null || (!channel.StartsWith("🔒", StringComparison.Ordinal) && !Regex.IsMatch(channel, @"\A[\p{L}\p{N}_-]{1,32}\z")) ||
            (parent != null && !ParentExists(channel, parent)))
            throw new HubException("채널 또는 스레드를 확인하세요.");
        if (Removed(channel)) throw new HubException("삭제된 방입니다.");
        RequireChannel(id, channel);
        var recipients = Audience(id, channel);
        bool direct = channel.StartsWith("🔒", StringComparison.Ordinal);
        var everyone = !direct && provider == null && Mentions.Special(text, "channel");
        var here = !direct && provider == null && Mentions.Special(text, "here") ? recipients.Where(k => !Same(k, id)).Select(k => Person(k).Name).Distinct().ToArray() : null;
        var post = new Post(provider ?? author, text.Trim(), DateTimeOffset.UtcNow, channel, Guid.NewGuid().ToString("N"), parent,
            provider == null ? null : author,File:file,Here:here is { Length: > 0 } ? here : null);
        StorePost(post);
        if (provider == null) ClearDraft(id, channel, post.Text);
        if (Unarchive(channel)) await SendRooms(recipients);
        await hub.Clients.Clients(recipients.Where(k => active.GetValueOrDefault(k)?.channel == channel).ToArray()).SendAsync("Chat", post);
        await NotifyUnread(channel,recipients,id);
        if (!direct && channel != "general") await Everyone.SendAsync("PublicChannel", channel);
        var notify = recipients.Where(k => !Same(k, id) && active.GetValueOrDefault(k)?.channel != channel &&
            (direct || everyone || here != null || text.Contains("@" + Person(k).Name, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (notify.Length != 0) await hub.Clients.Clients(notify).SendAsync("RoomNotice", channel);
        return true;
    }

    public Task<string> CheckUpload(string id,string space,string? parent)
    {
        Editor(id);
        var current=Current(id);
        if(current.roomId!=space || parent!=null && !ParentExists(current.channel,parent))
            throw new HubException("첨부할 방과 답글 대상을 확인하세요.");
        Audience(id,current.channel);
        return Task.FromResult(current.channel);
    }

    public Task<SharedFile> FindAttachment(string id,string space,string message)
    {
        Person(id);
        var current=Current(id);
        if(current.roomId!=space || !Guid.TryParseExact(message,"N",out _)) throw new HubException("현재 방의 첨부만 열 수 있습니다.");
        Audience(id,current.channel);
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT data FROM chat WHERE (data::json->>'Id')=@id AND (data::json->>'Channel')=@channel";
        cmd.Parameters.AddWithValue("id",message);
        cmd.Parameters.AddWithValue("channel",current.channel);
        if(cmd.ExecuteScalar() is string data && JsonSerializer.Deserialize<Post>(data)?.File is { } file &&
            file.Size is >0 and <=SharedFile.Limit && SharedFile.ValidName(file.Name) && Regex.IsMatch(file.Hash,@"\A[a-f0-9]{64}\z"))
            return Task.FromResult(file);
        throw new HubException("이 방에서 첨부를 찾지 못했습니다.");
    }

    void StorePost(Post post)
    {
        // PostgreSQL cannot read back JSON text that contains U+0000.
        if (post.Text.Contains('\0')) post = post with { Text = post.Text.Replace('\0', ' ') };
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO chat(data) VALUES(@post);
            DELETE FROM chat WHERE id IN (SELECT id FROM chat WHERE (data::json->>'Channel')=@channel
                ORDER BY id DESC OFFSET 2000);
            """;
        cmd.Parameters.AddWithValue("@channel", post.Channel);
        cmd.Parameters.AddWithValue("@post", JsonSerializer.Serialize(post));
        cmd.ExecuteNonQuery();
        RefreshContext(post.Channel);
    }

    // The sender's draft becomes the message, even if the window closes before it reports the empty box.
    void ClearDraft(string id, string name, string text)
    {
        if (accounts.Local) return;
        using var cmd = db.CreateCommand();
        cmd.CommandText = "DELETE FROM message_drafts WHERE principal=@who AND channel=@room AND btrim(body,E' \\r\\n\\t')=@text";
        cmd.Parameters.AddWithValue("who", Principal(id));
        cmd.Parameters.AddWithValue("room", name);
        cmd.Parameters.AddWithValue("text", text);
        cmd.ExecuteNonQuery();
    }

    bool ParentExists(string channel, string parent)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM chat WHERE (data::json->>'Id')=@id AND (data::json->>'Channel')=@channel AND (data::json->>'Parent') IS NULL LIMIT 1";
        cmd.Parameters.AddWithValue("@id", parent);
        cmd.Parameters.AddWithValue("@channel", channel);
        return cmd.ExecuteScalar() != null;
    }

    public Post[] Older(string id, string? before)
    {
        Person(id);
        if (before != null && !Guid.TryParseExact(before, "N", out _)) throw new HubException("잘못된 메시지 ID입니다.");
        return Posts(Current(id).channel, before);
    }

    Post[] Posts(string name, string? before)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT data FROM (SELECT id,data FROM chat WHERE (@before::text IS NULL OR id < (SELECT id FROM chat WHERE (data::json->>'Id')=@before))
              AND (data::json->>'Channel')=@channel
            ORDER BY id DESC LIMIT 100) recent ORDER BY id
            """;
        cmd.Parameters.AddWithValue("@before",(object?)before ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@channel", name);
        using var reader = cmd.ExecuteReader();
        List<Post> earlier = [];
        while (reader.Read()) earlier.Add(JsonSerializer.Deserialize<Post>(reader.GetString(0))!);
        return earlier.ToArray();
    }

    public async Task<WriteResult> Save(string id, Page page)
    {
        Editor(id);
        Validate(page);
        if (pages.TryGetValue(page.Name, out var old) && old.Revision != page.Revision) return new(false, old);
        return new(true, (await Sync(id, [page], autosave: page.Revision > 0)).Single());
    }

    public async Task<bool> Feed(string id, string agent, string? text, bool activity = false, string? state = null, bool pair = false)
    {
        var person = Editor(id);
        if (activity) id = "activity:" + id;
        if (text == null)
        {
            feeds.Remove(id);
            await Team.SendAsync("EndFeed", id);
            return true;
        }
        if ((agent is not ("Codex" or "Claude Code") && !(activity && agent == "Claude")) || text.Length > (activity ? 2000 : 16000)) throw new HubException("공유할 응답을 확인하세요.");
        feeds[id] = new(id, person.Name, agent, text, state, pair);
        await Team.SendAsync("Feed", feeds[id]);
        return true;
    }

    public async Task<bool> CentaurRun(string id, string expectedRoom, string agent, string command, Dictionary<string,int> versions, string? parent, string? permit = null)
    {
        CheckSnapshot(id,expectedRoom,versions);
        if (!Centaur.Agents.Contains(agent)) throw new HubException("Centaur 설정을 확인하세요.");
        if (!enabled || cancellation != null || string.IsNullOrWhiteSpace(command) || command.Length > 2000 || command.Contains('\0'))
            throw new HubException("샌드박스 상태와 요청 내용을 확인하세요. 최대 2,000자입니다.");
        if(IsPair(command) && permit!=null) throw new HubException("공동코딩은 두 에이전트의 서버 인증을 사용합니다.");
        if (pages.Values.Sum(p => p.Text.Length) > 120000) throw new HubException("Centaur 프로젝트 전송 한도는 12만 자입니다.");
        accounts.CheckBudget();
        var provider = agent == Centaur.Agents[0] ? "Codex" : "Claude";
        Centaur.CheckAccess(provider,permit!=null);
        if(IsPair(command)) Centaur.CheckAccess(provider=="Codex"?"Claude":"Codex",false);
        await directory.Chat(id, command, channel, parent);
        await directory.SetChatAgent(id, channel, provider, true);
        if (IsPair(command)) await directory.SetChatAgent(id,channel,provider=="Claude"?"Codex":"Claude",true);
        var focus = pages.Values.First();
        return await Start(id, command, focus.Name, focus.Revision, agent, centaur: true, parent: parent, permit:permit);
    }

    public async Task<bool> Start(string id, string command, string filename, int revision, string? agent = null, WorkCard? trial = null, bool centaur = false, string? parent = null, Verification? check = null, string? permit = null)
    {
        RequireDriver(id);
        if (!enabled) throw new HubException("관리자가 샌드박스를 껐습니다.");
        if (agent != null && !centaur) accounts.CheckBudget();
        if (!centaur && agent != null && !RemoteAgents.Available.Contains(agent)) throw new HubException("에이전트가 설정되지 않았습니다.");
        if (agent == null && image == null) throw new HubException("서버에서 샌드박스를 활성화하세요.");
        if (cancellation != null) throw new HubException("이미 작업을 실행 중입니다.");
        if (string.IsNullOrWhiteSpace(command) || command.Length > 4000 || command.Contains('\0')) throw new HubException("명령을 확인하세요.");
        if (!pages.TryGetValue(filename, out var file) || file.Revision != revision) throw new HubException("파일이 바뀌었습니다. 동기화 후 다시 실행하세요.");
        var snapshot = check?.Files ?? pages.Values.ToArray();
        if (trial != null)
        {
            var edits = Changes(id, trial.Id, trial.Version);
            snapshot = ValidateChanges(edits).Values.ToArray();
            file = edits[0];
        }
        var actor = AccountId(id);
        var limits = directory.CheckJobs(actor);
        var session = centaur && permit==null ? AgentSession(accounts.Local?id:actor,agent!) : null;
        threadOwner = accounts.Local?id:actor;
        startedAt = DateTimeOffset.UtcNow;
        lock (turns) turns.Clear();
        var peer = centaur && IsPair(command) ? AgentSession(accounts.Local?id:actor,Partner(agent!)) : null;
        run = new(Guid.NewGuid().ToString("N"), Person(id).Name, command, "", "실행 중", Agent: agent, CardId: trial?.Id ?? 0, ShellImage: agent == null ? check?.Image ?? image : null);
        run=run with {CanSteer=centaur && session!=null && peer==null, Effort=centaur ? EffortOf(threadOwner,agent!) : null};
        SaveRun(run with { Status = "서버 재시작으로 중단됨", CanSteer=false });
        accounts.Log(actor, "실행", agent ?? "Shell");
        activeAgent = agent == null || centaur ? null : new(agent);
        var context = centaur ? TeamContext(startedAt) : "";
        jobOwner = actor;
        cancellation = CancellationTokenSource.CreateLinkedTokenSource(shutdown, check?.Stop ?? default);
        execution = Execute(actor, run, snapshot, file, cancellation.Token, centaur, parent, check != null, permit,session,context,peer,limits);
        await Team.SendAsync("Run", run);
        return true;
    }

    public Task<bool> Cancel(string id)
    {
        RequireDriver(id);
        if (activeTurn != null) activeTurn.Interrupt = true;
        cancellation?.Cancel();
        return Task.FromResult(true);
    }

    async Task<RunInfo> Execute(string actor, RunInfo info, Page[] snapshot, Page file, CancellationToken stop, bool centaur, string? parent, bool verification, string? permit,string? session,string context,string? peer,JobLimit limits)
    {
        var seconds=limits.Seconds;
        using var deadline=seconds>0 ? CancellationTokenSource.CreateLinkedTokenSource(stop) : null;
        deadline?.CancelAfter(TimeSpan.FromSeconds(seconds));
        var token=deadline?.Token??stop;
        Centaur.Result? resultFromAgent = null;
        WorkCard? kept = null;
        var announced = false;
        async Task Report(RunInfo current,string? message=null) => await Locked(async () =>
        {
            if (centaur) current=current with {Usage=Spent()};
            if (centaur && current.Status=="실행 중")
            {
                current=current with {Pending=run!.Pending,CanSteer=run!.CanSteer,QueuedInstruction=run.QueuedInstruction};
                // A brief database outage must not stop the remote agent.
                try { SaveRun(current with {Status="서버 재시작으로 중단됨",CanSteer=false,QueuedInstruction=null,Pending=null},message); }
                catch (Exception e) when (Postgres.Lost(e,db)) { }
            }
            if (centaur && current.Status!="실행 중")
            {
                if(followUp!=null) current=current with {Output=current.Output+"\n후속 지시 취소 · "+followUp.Name};
                current=current with {CanSteer=false,QueuedInstruction=null};
                followUp=null;
            }
            run = current;
            if (run.Status != "실행 중")
            {
                if (centaur)
                {
                    if (token.IsCancellationRequested) run = run with { Status = "중지됨" };
                    else if (resultFromAgent is { Edits.Length: > 0 } result)
                    {
                        try
                        {
                            kept ??= await KeepResult(actor, new(0,0, run.Command[..Math.Min(run.Command.Length,160)],run.Agent!,
                                "검토", Detail: result.Summary), result.Edits, snapshot);
                            if (kept == null) run = run with { Status = run.Status + " · 팀 파일과 같은 내용" };
                            else run = run with { CardId = kept.Id };
                            if(session!=null && kept!=null)
                            {
                                using var remember=db.CreateCommand();
                                remember.CommandText="UPDATE agent_threads SET card=@card WHERE session=@session";
                                remember.Parameters.AddWithValue("card",kept.Id);
                                remember.Parameters.AddWithValue("session",session);
                                remember.ExecuteNonQuery();
                            }
                        }
                        catch (HubException e) { run = run with { Status = "변경안 거절", Output = run.Output + "\n" + e.Message }; }
                    }
                    if(!token.IsCancellationRequested && resultFromAgent is {Deletes.Length:>0} proposal &&
                        run.Status!="변경안 거절")
                    {
                        var count=await RequestRemoval(run.Id,snapshot,proposal);
                        if(count>0) run=run with {Status=run.Status+$" · 삭제 검토 {count}건"};
                    }
                    var note = run.Status + (run.CardId > 0 ? $" · 작업 보드 #{run.CardId}" : "");
                    var detail = run.Status == "변경안 거절" || resultFromAgent == null
                        ? run.Output.TrimEnd().Split('\n').Last() : kept?.Detail ?? resultFromAgent.Summary;
                    var post = new Post(run.Agent!, note + "\n" + detail[..Math.Min(1800, detail.Length)], DateTimeOffset.UtcNow,
                        channel, Guid.NewGuid().ToString("N"), parent, run.Author);
                    if (!announced)
                    {
                        directory.StorePost(post);
                        announced = true;
                        await Team.SendAsync("Chat", post);
                    }
                    var recipients=channel.StartsWith("🔒") ? members.Keys.Where(k=>directory.PrivateChannels(k).Contains(channel)) : members.Keys.AsEnumerable();
                    await directory.NotifyUnread(channel,recipients,null);
                    await NotifyAttention(actor);
                }
                if (activeAgent?.Session is { } usage && (usage.Tokens > 0 || usage.Cost > 0)) run = run with { Usage = new(0, 0, 0, usage.Tokens, usage.Cost) };
                activeAgent = null;
                activeTurn = null;
                await EndFeeds();
                cancellation?.Dispose();
                cancellation = null;
                jobOwner = null;
                try
                {
                    SaveRun(run,centaur ? run.Status : null);
                    accounts.Meter(actor, run.Usage?.Total ?? 0, run.Usage?.Cost ?? 0);
                    accounts.Log(actor, run.Status, run.Agent ?? "Shell");
                }
                catch (Exception e) { Console.Error.WriteLine($"실행 기록 저장 실패 · {run.Id} · {e}"); }
            }
            await Team.SendAsync("Run", run);
            return true;
        });
        try
        {
            if (centaur)
            {
                using var messages = new SemaphoreSlim(1);
                async Task Log(string message)
                {
                    await messages.WaitAsync(token);
                    try
                    {
                        if(info.Status!="실행 중") return;
                        message=Centaur.FilterLog(message);
                        var output = info.Output + $"[{DateTime.Now:HH:mm:ss}] " + message + "\n";
                        info = info with { Output = output.Length > 28000 ? output[^28000..] : output };
                        await Report(info,message);
                    }
                    finally { messages.Release(); }
                }
                resultFromAgent = await Collaborate(actor,info,snapshot,permit,session,context,peer,Log,token,limits);
                resultFromAgent = resultFromAgent with { Summary = resultFromAgent.Summary.Replace('\0',' ') };
                var summary = resultFromAgent.Summary;
                info = info with { Status = resultFromAgent.Status, Output = info.Output + summary[..Math.Min(summary.Length,3000)] };
            }
            else if (activeAgent != null)
                info = await activeAgent.Run(info, snapshot, file, current => Report(info = current), token,limits);
            else
            {
                var result = await Sandbox.Execute(info.ShellImage!, info.Id, info.Command, snapshot, file,
                    async output => { info = info with { Output = output }; await Report(info); }, token, verification,limits);
                info = info with { Status = result.Status, Proposal = !verification && info.CardId == 0 ? result.Proposal : null };
            }
        }
        catch (OperationCanceledException) when (centaur) { info = info with { Status = token.IsCancellationRequested ? "중지됨" : "시간 초과" }; }
        catch (Exception ex) { info = info with { Status = "실행 실패", Pending = null, CanSteer = false, Output = info.Output + "\n" + ex.Message }; }
        if(token.IsCancellationRequested && !stop.IsCancellationRequested)
            info=info with { Output=info.Output+$"\n계정 작업 제한 {seconds}초 경과" };
        // Every path below must clear the active job, or the room can never run another one.
        for (int attempt = 1; ; attempt++)
        {
            try { await Report(info); return info; }
            catch (Exception e)
            {
                Console.Error.WriteLine($"실행 마무리 실패 · {info.Id} · {attempt}회 · {e}");
                if (attempt > 5 || !Postgres.Outage(e) || shutdown.IsCancellationRequested) break;
            }
            try { await Task.Delay(TimeSpan.FromSeconds(2 * attempt), shutdown); }
            catch (OperationCanceledException) { break; }
        }
        return await Locked(async () =>
        {
            run = info with { Status = "결과 저장 실패", Pending = null, CanSteer = false, QueuedInstruction = null, CardId = kept?.Id ?? info.CardId,
                Output = info.Output + "\n작업 결과를 저장하지 못했습니다. 서버 로그를 확인하세요." };
            activeAgent = null;
            activeTurn = null;
            await EndFeeds();
            followUp = null;
            cancellation?.Dispose();
            cancellation = null;
            jobOwner = null;
            try { SaveRun(run); }
            catch (Exception e) { Console.Error.WriteLine($"실행 기록 저장 실패 · {run.Id} · {e.GetType().Name}"); }
            await Team.SendAsync("Run", run);
            return run;
        });
    }

    public async Task StopAsync()
    {
        var pending = await Locked(() => Task.FromResult(spaces.Values.Prepend(this)
            .SelectMany(r => r.conversations.Values.Select(c => c.Done).Append(r.job)).ToArray()));
        await Task.WhenAll(pending);
    }

    public void Dispose()
    {
        foreach (var item in spaces.Values) item.db.Dispose();
        db.Dispose();
        gate.Dispose();
    }
}

internal sealed class TeamHub(Room room) : Hub
{
    string Id => Context.ConnectionId;
    Room Current => room.Current(Id);
    public Task<bool> DeleteSpace(string channel) => room.Locked(() => room.DeleteSpace(Id, channel));
    public Task<bool> CreateChannel(string channel) => room.Locked(() => room.OpenSpace(Id, channel, true));
    public Task<bool> OpenSpace(string channel) => room.Locked(() => room.OpenSpace(Id, channel));
    public Task<string> CreateAgentRoom(string title, string[] others, string[] agents) =>
        room.Locked(() => room.PrivateChat(Id, title, others, agents));
    public Task<bool> SetChatAgent(string channel, string agent, bool add) =>
        room.Locked(() => room.SetChatAgent(Id, channel, agent, add));
    public Task<bool> ChatActivity(string channel, string agent, string text, string state, bool pair) =>
        room.Locked(() => room.ChatActivity(Id, channel, agent, text, state, pair));
    public Task<bool> RoomActivity(string channel, string agent, string text) =>
        room.Locked(() => room.Space(Id, channel).Feed(Id, agent, text, true));
    public Task<WorkCard> RoomProposal(string channel, WorkCard card, Page[] edits) =>
        room.Locked(() => room.Space(Id, channel).SaveCard(Id, card, edits));
    public Task<bool> VerifyProject(string space,Dictionary<string,int> versions,string file) =>
        room.Locked(()=>Current.VerifyProject(Id,space,versions,file));
    public async IAsyncEnumerable<RunInfo> Verify(string channel, Dictionary<string,int> versions, Page[] edits, string? runtime,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken stop)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop,Context.ConnectionAborted);
        var pending = await room.Locked(() => Current.Verify(Id,channel,versions,edits,runtime,linked.Token));
        yield return await pending;
    }

    public Task<WorkCard> CheckedProposal(string channel, Dictionary<string,int> versions, WorkCard card, Page[] edits) =>
        room.Locked(() => Current.CheckedProposal(Id,channel,versions,card,edits));

    public Task<bool> RoomTest(string channel, int card, int version, string command) =>
        room.Locked(() => room.Space(Id, channel).TryCard(Id, card, version, command));
    public Task<Welcome> ResumeSpace(string name, string channel, string team) =>
        room.Locked(() => room.Join(Context, name, channel, team));
    public Task<Welcome> JoinWeb(string? channel, string? team) => room.Locked(() => room.JoinWeb(Context, channel, team));
    public Task<Dictionary<string,int>> Versions(string channel) => room.Locked(() => Current.Versions(Id, channel));
    public Task<Welcome> Join(string name) => room.Locked(() => room.Join(Context, name));
    public Task<bool> SetSandbox(bool enabled) => room.Locked(() => room.SetSandbox(Id, enabled));
    public Task<bool> Activity(string agent, string text) => room.Locked(() => Current.Feed(Id, agent, text, true));
    public Task<AgentSettings> AgentConfiguration() => room.Locked(()=>room.ConfigureAgents(Id,null));
    public Task<AgentSettings> SaveAgentConfiguration(AgentPolicy policy) => room.Locked(()=>room.ConfigureAgents(Id,policy));
    public async Task<string> Diagnostics()
    {
        await room.Locked(()=>room.AuthorizeDiagnostics(Id));
        return await Centaur.Diagnostics(Context.ConnectionAborted);
    }

    public Task<bool> ReviewFile(string space,FileReview review,string action) =>
        room.Locked(()=>Current.ReviewFile(Id,space,review,action));
    public Task<JobLimit[]> JobLimits(JobLimit? change) => room.Locked(()=>room.JobLimits(Id,change));
    public async Task<string> ClusterStatus()
    {
        await room.Locked(()=>room.AuthorizeDiagnostics(Id));
        return await Cluster.Read(Context.ConnectionAborted);
    }
    public Task<ActiveJob[]> ActiveJobs() => room.Locked(()=>room.ActiveJobs(Id));
    public Task<bool> StopJob(string job) => room.Locked(()=>room.StopJob(Id,job));
    public Task<Report> Dashboard() => room.Locked(() => room.Dashboard(Id));
    public Task<string> Invite(string role) => room.Locked(() => room.Invite(Id, role));
    public Task<bool> UpdateProfile(string? target, string display, string current, string password) =>
        room.Locked(() => room.UpdateProfile(Id, target, display, current, password));
    public Task<bool> ChangeRole(string name, string role) => room.Locked(() => room.ChangeRole(Id, name, role));
    public Task<string> Checkpoint() => room.Locked(() => room.Checkpoint(Id));
    public Task<string> Backup() => room.Backup(Id,Context.ConnectionAborted);
    public Task<bool> ReadThrough(string space,string post) => room.Locked(()=>room.ReadThrough(Id,space,post));
    public Task<ActivityItem[]> Attention() => room.Locked(()=>room.Attention(Id));
    public Task<bool> ReadAll() => room.Locked(()=>room.ReadAll(Id));
    public Task<SearchHit[]> SearchRoom(string space,string query) => room.Locked(()=>room.SearchRoom(Id,space,query));
    public async Task<bool> UploadFile(string space,string name,byte[] bytes,string? parent)
    {
        if(!SharedFile.ValidName(name) || bytes is not {Length:>0 and <=SharedFile.Limit})
            throw new HubException("파일 이름을 확인하세요. 파일당 1바이트~5MiB까지 가능합니다.");
        var file=new SharedFile(name,bytes.Length,SharedFile.Digest(bytes));
        await room.Locked(()=>room.CheckUpload(Id,space,parent));
        await NodeSync.Attachment(space,file,bytes,Context.ConnectionAborted);
        return await room.Locked(async ()=>{
            var channel=await room.CheckUpload(Id,space,parent);
            return await room.Chat(Id,$"📎 {name}  ·  {file.Size:N0} B",channel,parent,file:file);
        });
    }

    public async Task<byte[]> DownloadFile(string space,string message)
    {
        var file=await room.Locked(()=>room.FindAttachment(Id,space,message));
        var bytes=await NodeSync.Attachment(space,file,null,Context.ConnectionAborted);
        if(await room.Locked(()=>room.FindAttachment(Id,space,message))!=file) throw new HubException("첨부가 변경됐습니다.");
        return bytes;
    }

    public Task<bool> PostMessage(string text, string channel, string? parent) => room.Locked(() => room.Chat(Id, text, channel, parent));
    public Task<bool> AgentPost(string provider, string text, string channel, string? parent) => room.Locked(() => room.Chat(Id, text, channel, parent, provider));
    public Task<string> PrivateChat(string title, string[] others) => room.Locked(() => room.PrivateChat(Id, title, others));
    public Task<bool> EditMessage(string post, string? text) => room.Locked(() => room.EditMessage(Id, post, text));
    public Task<bool> Typing() => room.Locked(() => Current.Typing(Id));
    public Task<bool> SaveDraft(string channel, string text) => room.Locked(() => room.SaveDraft(Id, channel, text));
    public Task<bool> SetRoom(string channel, string setting, bool on) => room.Locked(() => room.SetRoom(Id, channel, setting, on));
    public Task<bool> SetEffort(string agent, string effort) => room.Locked(() => Current.SetEffort(Id, agent, effort));
    public Task<bool> Suggest(string text) => room.Locked(() => Current.Suggest(Id, text));
    public Task<bool> ResolveSuggestion(int number, bool send, string? text, string? note, Dictionary<string,int>? versions) =>
        room.Locked(() => Current.ResolveSuggestion(Id, number, send, text, note, versions));
    public async Task<AgentTask[]> AgentTasks()
    {
        var (rooms, live) = await room.Locked(() => Task.FromResult((room.ReachableRooms(Id), room.LiveTasks(Id))));
        return Room.AgentTasks(rooms, live);
    }
    public async Task<TeamFile[]> TeamFiles()
    {
        var (rooms, attached) = await room.Locked(() => Task.FromResult((room.ReachableRooms(Id), room.Attachments(Id))));
        return Room.TeamFiles(rooms, attached);
    }
    public async Task<Place> Locate(bool run, string target)
    {
        if (!run) return await room.Locked(() => room.LocateMessage(Id, target));
        var rooms = await room.Locked(() => Task.FromResult(room.ReachableRooms(Id)));
        return Room.LocateRun(rooms, target);
    }
    public Task<bool> Mark(string post, string mark) => room.Locked(() => room.Mark(Id, post, mark));
    public Task<string[]> RunEvents(string job) => room.Locked(() => Task.FromResult(Current.RunEvents(Id,job)));
    public Task<RunInfo[]> Runs() => room.Locked(() => Task.FromResult(Current.Runs(Id)));
    public Task<Post[]> Earlier(string before) => room.Locked(() => Task.FromResult(room.Older(Id,before)));
    public Task<WorkCard> SaveCard(WorkCard card, Page[]? edits) => room.Locked(() => Current.SaveCard(Id, card, edits));
    public Task<Page[]> Changes(int card, int version) => room.Locked(() => Task.FromResult(Current.Changes(Id, card, version)));
    public Task<Page[]> DecideCard(int card, int version, bool accept) => room.Locked(() => Current.DecideCard(Id, card, version, accept));
    public Task<bool> TryCard(int card, int version, string command) => room.Locked(() => Current.TryCard(Id, card, version, command));
    public Task<bool> Cursor(string name, int revision, int offset) => room.Locked(() => Current.Cursor(Id, name, revision, offset));
    public Task<VersionInfo[]> History(string name) => room.Locked(() => Current.History(Id, name));
    public Task<Page> ReadVersion(string name, int revision) => room.Locked(() => Current.ReadVersion(Id, name, revision));
    public Task<Page[]> Sync(Page[] files) => room.Locked(() => Current.Sync(Id, files));
    public Task<bool> Chat(string text) => room.Locked(() => room.Chat(Id, text));
    public Task<WriteResult> Save(Page page) => room.Locked(() => Current.Save(Id, page));
    public Task<bool> RequestControl() => room.Locked(() => Current.RequestControl(Id));
    public Task<bool> DeclineControl(string requester) => room.Locked(() => Current.Decline(Id,requester));
    public Task<bool> Transfer(string? target) => room.Locked(() => Current.Transfer(Id, target));
    public Task<bool> Feed(string agent, string? text) => room.Locked(() => Current.Feed(Id, agent, text));
    public Task<bool> Start(string command, string filename, int revision) => room.Locked(() => Current.Start(Id, command, filename, revision));
    public Task<System.Threading.Channels.ChannelReader<CentaurReply>> AskCentaur(string channel,string provider,string prompt,string? permit,CancellationToken stop) =>
        room.Locked(() => Current.AskCentaur(Id,channel,provider,prompt,permit,stop,Context.ConnectionAborted));

    public Task<bool> CentaurRunWithLogin(string channel, string agent, string command, Dictionary<string,int> versions, string? parent, string permit) =>
        room.Locked(() => Current.CentaurRun(Id, channel, agent, command, versions, parent,permit));
    public Task<bool> CentaurRun(string channel, string agent, string command, Dictionary<string,int> versions, string? parent) =>
        room.Locked(() => Current.CentaurRun(Id, channel, agent, command, versions, parent));
    public Task<bool> AgentRun(string agent, string command, string filename, int revision) => room.Locked(() => Current.Start(Id, command, filename, revision, agent));
    public Task<bool> Answer(string request, string? text) => room.Locked(() => Current.Answer(Id, request, text));
    public Task<bool> Direct(string job, string text) => room.Locked(() => Current.Direct(Id, job, text));
    public Task<bool> Cancel() => room.Locked(() => Current.Cancel(Id));
    public override Task OnDisconnectedAsync(Exception? exception) => room.Locked(() => room.Leave(Id));
}
