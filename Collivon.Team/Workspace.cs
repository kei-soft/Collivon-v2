using System.Text.RegularExpressions;
using Microsoft.AspNetCore.SignalR;

namespace Collivon.Collaboration;

internal sealed partial class Room
{
    Member Editor(string id) => Person(id).Role == "viewer" ? throw new HubException("편집 권한이 필요합니다.") : Person(id);
    string Admin(string id) => Person(id).Role == "admin" ? AccountId(id) : throw new HubException("관리자만 사용할 수 있습니다.");

    public Task<bool> AuthorizeDiagnostics(string id)
    {
        Admin(id);
        return Task.FromResult(true);
    }

    IEnumerable<(ActiveJob Job,CancellationTokenSource Stop)> Running()
    {
        foreach(var room in spaces.Values.Prepend(this))
        {
            var name=room.channel.StartsWith("🔒") ? "비공개 방 · "+room.roomId[..8] : room.channel;
            if(room.cancellation!=null && room.run is {Status:"실행 중"} r)
                yield return (new(r.Id,name,r.Agent??"Shell"),room.cancellation);
            foreach(var pair in room.conversations)
                yield return (new(pair.Value.Job,name,pair.Key.Provider+" 대화"),pair.Value.Cancel);
        }
    }

    string? jobOwner;

    JobLimit CheckJobs(string actor)
    {
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT parallelism,seconds,cpu_milli,memory_mib FROM job_limits WHERE login=@actor";
        cmd.Parameters.AddWithValue("actor",actor);
        using var row=cmd.ExecuteReader();
        if(!row.Read()) return new(actor,0,0);
        var max=row.GetInt32(0);
        if(max>0 && spaces.Values.Prepend(this).Sum(r=>(r.jobOwner==actor?1:0)+
            r.conversations.Values.Count(c=>c.Owner==actor))>=max)
            throw new HubException("계정의 동시 작업 한도에 도달했습니다. 다른 방의 실행 상태를 확인하세요.");
        return new(actor,max,row.GetInt32(1),row.GetInt32(2),row.GetInt32(3));
    }

    public Task<JobLimit[]> JobLimits(string id,JobLimit? change)
    {
        var actor=Admin(id);
        var users=accounts.Dashboard(0,0).Accounts;
        using var cmd=db.CreateCommand();
        if(change!=null)
        {
            if(change.Concurrent is <0 or >64 || change.Seconds is <0 or >3600 ||
                change.CpuMilli is not (0 or >=100 and <=1000) || change.MemoryMiB is not (0 or >=64 and <=1024) ||
                !users.Any(u=>u.Name==change.Login)) throw new HubException("계정과 제한 범위를 확인하세요.");
            cmd.CommandText="INSERT INTO job_limits(login,parallelism,seconds,cpu_milli,memory_mib) VALUES(@login,@jobs,@seconds,@cpu,@memory) ON CONFLICT(login) DO UPDATE SET parallelism=excluded.parallelism,seconds=excluded.seconds,cpu_milli=excluded.cpu_milli,memory_mib=excluded.memory_mib";
            cmd.Parameters.AddWithValue("login",change.Login);
            cmd.Parameters.AddWithValue("jobs",change.Concurrent);
            cmd.Parameters.AddWithValue("seconds",change.Seconds);
            cmd.Parameters.AddWithValue("cpu",change.CpuMilli);
            cmd.Parameters.AddWithValue("memory",change.MemoryMiB);
            cmd.ExecuteNonQuery();
            accounts.Log(actor,"작업 제한 변경",$"{change.Login} · 동시 {change.Concurrent} · {change.Seconds}초 · Docker {change.CpuMilli}m / {change.MemoryMiB}MiB");
        }
        cmd.CommandText="SELECT login,parallelism,seconds,cpu_milli,memory_mib FROM job_limits";
        using var reader=cmd.ExecuteReader();
        var limits=users.ToDictionary(u=>u.Name,u=>new JobLimit(u.Name,0,0));
        while(reader.Read()) limits[reader.GetString(0)]=new(reader.GetString(0),reader.GetInt32(1),reader.GetInt32(2),reader.GetInt32(3),reader.GetInt32(4));
        return Task.FromResult(limits.Values.OrderBy(l=>l.Login).ToArray());
    }

    public Task<ActiveJob[]> ActiveJobs(string id)
    {
        Admin(id);
        return Task.FromResult(Running().Select(x=>x.Job).ToArray());
    }

    public Task<bool> StopJob(string id,string job)
    {
        var actor=Admin(id);
        var target=Running().FirstOrDefault(x=>x.Job.Id==job);
        if(target.Stop==null || target.Stop.IsCancellationRequested) throw new HubException("이미 종료되었거나 중지 중입니다.");
        target.Stop.Cancel();
        accounts.Log(actor,"관리자 작업 중지",job);
        return Task.FromResult(true);
    }

    public Task<Report> Dashboard(string id)
    {
        Admin(id);
        return Task.FromResult(accounts.Dashboard(Current(id).pages.Count, members.Keys.Select(Key).Distinct().Count()) with
            { Sandbox = new(enabled, configuredImage, ConfiguredAgents) });
    }

    public async Task<bool> SetSandbox(string id, bool value)
    {
        var actor = Admin(id);
        if (value && configuredImage == null && ConfiguredAgents.Length == 0)
            throw new HubException("서버에 실행 이미지가 설정되지 않았습니다.");
        if (enabled == value) return true;
        using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO sandbox VALUES(1,@enabled) ON CONFLICT(id) DO UPDATE SET enabled=excluded.enabled";
        cmd.Parameters.AddWithValue("@enabled", value ? 1 : 0);
        cmd.ExecuteNonQuery();
        enabled = value;
        foreach (var space in spaces.Values.Prepend(this))
        {
            space.enabled = value;
            if (!value)
            {
                space.cancellation?.Cancel();
                foreach (var pending in space.conversations.Values) pending.Cancel.Cancel();
            }
        }
        accounts.Log(actor, "샌드박스", value ? "활성화" : "비활성화");
        await Everyone.SendAsync("Sandbox", new SandboxState(enabled, image, Agents));
        return true;
    }

    public Task<string> Invite(string id, string role) => Task.FromResult(accounts.Invite(Admin(id), role));

    public async Task<bool> UpdateProfile(string id, string? target, string display, string current, string password)
    {
        Person(id);
        var actor = AccountId(id);
        var login = target ?? actor;
        if (login != actor) Admin(id);
        var devices = members.Values.Where(m => AccountId(m.Id).Equals(login, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (members.Values.Any(m => !devices.Contains(m) && m.Name.Equals(display, StringComparison.OrdinalIgnoreCase)))
            throw new HubException("이미 사용 중인 이름입니다.");
        accounts.UpdateProfile(actor, login, display, current, password);
        foreach (var member in devices)
        {
            if (member.Id != id && password.Length != 0)
            {
                connections[member.Id].Abort();
                await Leave(member.Id);
            }
            else if (member.Name != display) members[member.Id] = member with { Name = display };
        }
        if (devices.Any(m => m.Name != display)) await AnnouncePresence();
        return true;
    }

    public async Task<bool> ChangeRole(string id, string name, string role)
    {
        accounts.Change(Admin(id), name, role);
        foreach (var member in members.Values.Where(m => AccountId(m.Id).Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            connections[member.Id].Abort();
            await Leave(member.Id);
        }
        return true;
    }

    public Task<string> Checkpoint(string id)
    {
        Person(id);
        if (!accounts.Local) throw new HubException("시연 전용 기능입니다.");
        var file = $"checkpoint-{Guid.NewGuid():N}.db";
        Postgres.Export(db, Path.Combine(home, file), false);
        return Task.FromResult(file);
    }

    int backingUp;
    public async Task<string> Backup(string id,CancellationToken stop)
    {
        var actor=await Locked(()=>Task.FromResult(Admin(id)));
        if(Interlocked.Exchange(ref backingUp,1)!=0) throw new HubException("이미 백업 중입니다.");
        var name=DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff");
        var target=Path.Combine(home,"backups",name);
        var temp=target+".partial-"+Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(temp);
            await Locked(()=>
            {
                Admin(id);
                Postgres.Export(db,Path.Combine(temp,"team.db"),false);
                foreach(var file in Postgres.RoomFiles(db))
                {
                    using var source=Postgres.Open(file);
                    Postgres.Export(source,Path.Combine(temp,file),false);
                }
                accounts.Backup(temp);
                return Task.FromResult(true);
            });
            var missing=await Restore.Objects(temp,temp,false,stop);
            if(missing>0)
            {
                // Older clients show only the folder name, so it carries the warning too.
                name+="-missing-"+missing;
                target=Path.Combine(home,"backups",name);
            }
            Directory.Move(temp,target);
            accounts.Log(actor,"통합 백업",missing==0 ? name : $"{name} · 첨부 {missing}개 누락");
            return name;
        }
        finally
        {
            Interlocked.Exchange(ref backingUp,0);
            if(Directory.Exists(temp)) Directory.Delete(temp,true);
        }
    }

    internal static void Validate(Page page)
    {
        if (page?.Name is not { Length: > 0 and <= 200 } || page.Name.Split('/').Any(part =>
            !Regex.IsMatch(part, @"\A[\p{L}\p{N}_][\p{L}\p{N}_. -]*\z") || part.EndsWith('.') || part.EndsWith(' ')) ||
            page.Text is not { Length: <= 65536 } || page.Text.Contains('\0'))
            throw new HubException("상대 경로와 파일 내용을 확인하세요. 파일당 최대 65,536자입니다.");
    }

    FileReview[] Reviews()
    {
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT name,rev,job,trash FROM file_reviews ORDER BY name";
        using var rows=cmd.ExecuteReader();
        List<FileReview> result=[];
        while(rows.Read()) result.Add(new(rows.GetString(0),rows.GetInt32(1),rows.GetString(2),rows.GetInt32(3)==1));
        return result.ToArray();
    }

    async Task<int> RequestRemoval(string job,Page[] snapshot,Centaur.Result result)
    {
        int count=0;
        foreach(var page in snapshot.Where(p=>result.Deletes!.Contains(p.Name)).Take(20))
        {
            if(pages.GetValueOrDefault(page.Name)!=page || page.Name=="notes.md" ||
                result.Edits.Any(f=>pages.Comparer.Equals(f.Name,page.Name))) continue;
            using var cmd=db.CreateCommand();
            cmd.CommandText="INSERT INTO file_reviews VALUES(@name,@rev,@job,0) ON CONFLICT(name) DO UPDATE SET job=@job,rev=@rev";
            cmd.Parameters.AddWithValue("name",page.Name);
            cmd.Parameters.AddWithValue("rev",page.Revision);
            cmd.Parameters.AddWithValue("job",job);
            count+=cmd.ExecuteNonQuery();
        }
        if(count>0) await Team.SendAsync("Reviews",Reviews());
        return count;
    }

    public async Task<bool> ReviewFile(string id,string space,FileReview review,string action)
    {
        RequireDriver(id);
        if(space!=roomId || review==null || !Reviews().Contains(review) || cancellation!=null)
            throw new HubException("실행 종료 후 현재 방의 최신 요청을 확인하세요.");
        if(action=="restore" && review.Trash)
        {
            using var read=db.CreateCommand();
            read.CommandText="SELECT body FROM pages WHERE name=@name AND revision=@rev";
            read.Parameters.AddWithValue("name",review.Name);
            read.Parameters.AddWithValue("rev",review.Revision);
            if(read.ExecuteScalar() is not string text) throw new HubException("복원할 버전을 찾지 못했습니다.");
            var restored=await Sync(id,[new(review.Name,review.Revision,text)],restore:review);
            await hub.Clients.Client(id).SendAsync("Page",restored.Single());
        }
        else
        {
            if(review.Trash || action is not ("approve" or "reject")) throw new HubException("잘못된 요청입니다.");
            var approve=action=="approve";
            if(approve && (pages.Count<=1 || pages.GetValueOrDefault(review.Name)?.Revision!=review.Revision))
                throw new HubException("파일이 변경되어 삭제할 수 없습니다.");
            using var cmd=db.CreateCommand();
            cmd.CommandText=approve?"UPDATE file_reviews SET trash=1 WHERE name=@name":"DELETE FROM file_reviews WHERE name=@name";
            cmd.Parameters.AddWithValue("name",review.Name);
            cmd.ExecuteNonQuery();
            if(approve) pages.Remove(review.Name);
        }
        accounts.Log(AccountId(id),"파일 검토 "+action,review.Job);
        await Team.SendAsync("Reviews",Reviews());
        return true;
    }

    Dictionary<string,Page> ValidateChanges(Page[] files,FileReview? restore=null)
    {
        if (files is not { Length: > 0 and <= 256 }) throw new HubException("1~256개 파일을 선택하세요.");
        var proposed = new Dictionary<string, Page>(pages, pages.Comparer);
        var trash=Reviews().Where(r=>r.Trash && r!=restore).ToArray();
        if(restore!=null) proposed.Add(restore.Name,new(restore.Name,restore.Revision,""));
        var names = new HashSet<string>(pages.Comparer);
        foreach (var page in files)
        {
            Validate(page);
            if(trash.Any(t=>pages.Comparer.Equals(page.Name,t.Name) ||
                page.Name.StartsWith(t.Name+"/",StringComparison.OrdinalIgnoreCase) ||
                t.Name.StartsWith(page.Name+"/",StringComparison.OrdinalIgnoreCase)))
                throw new HubException("휴지통의 파일을 먼저 복원하세요.");
            if (!names.Add(page.Name)) throw new HubException("중복 파일입니다.");
            proposed.TryGetValue(page.Name, out var old);
            if ((old?.Revision ?? 0) != page.Revision) throw new HubException("동시에 바뀐 파일이 있어 동기화를 취소했습니다. " + page.Name);
            var next = new Page(old?.Name ?? page.Name, checked(page.Revision + 1), page.Text);
            proposed[next.Name] = next;
        }
        if (proposed.Count > 256 || proposed.Values.Sum(p => p.Text.Length) > 1048576)
            throw new HubException("전체 파일 256개, 1,048,576자까지 가능합니다.");
        foreach (var key in proposed.Keys)
        {
            for (int i = key.IndexOf('/'); i >= 0; i = key.IndexOf('/', i + 1))
                if (proposed.ContainsKey(key[..i])) throw new HubException("파일과 폴더 경로가 겹칩니다.");
        }
        return proposed;
    }

    // The editor saves while someone types. Merge those saves into one history entry a minute.
    readonly Dictionary<string,(int Revision,DateTime Kept,string Authors)> autosaves=new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<(string Actor,string File),DateTime> logged=[];

    static int Removed(string before,string after)
    {
        int i=0,j=0;
        while(i<before.Length && i<after.Length && before[i]==after[i]) i++;
        while(j<before.Length-i && j<after.Length-i && before[^(j+1)]==after[^(j+1)]) j++;
        return before.Length-i-j;
    }

    public async Task<Page[]> Sync(string id, Page[] files, WorkCard? resolved = null,FileReview? restore=null,bool autosave=false)
    {
        var who = Editor(id).Name;
        var proposed = ValidateChanges(files,restore);
        var changes = files.Select(f => proposed[f.Name]).ToList();
        var last = autosave ? autosaves.GetValueOrDefault(changes[0].Name) : default;
        // Always keep the version before a large deletion or replacement, whoever made it.
        var merge = autosave && last.Revision == changes[0].Revision - 1 && last.Revision > 0 && DateTime.UtcNow - last.Kept < TimeSpan.FromMinutes(1) &&
            Removed(pages[changes[0].Name].Text, changes[0].Text) <= 100;
        if (merge) who = string.Join(", ", last.Authors.Split(", ").Append(who).Distinct());
        using var tx = db.BeginTransaction();
        if(restore!=null)
        {
            using var clear=db.CreateCommand();
            clear.CommandText="DELETE FROM file_reviews WHERE name=@name";
            clear.Parameters.AddWithValue("name",restore.Name);
            clear.ExecuteNonQuery();
        }
        if (resolved != null) WriteCard(resolved, null, tx);
        foreach (var next in changes)
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO versions SELECT name,revision,'기존 파일',to_char(now() at time zone 'UTC','YYYY-MM-DD HH24:MI:SS'),body FROM pages WHERE name=@name ON CONFLICT DO NOTHING;
                INSERT INTO versions VALUES(@name,@rev,@who,to_char(now() at time zone 'UTC','YYYY-MM-DD HH24:MI:SS'),@body);
                DELETE FROM versions WHERE name=@name AND rev=@merged;
                DELETE FROM versions WHERE name=@name AND rev NOT IN (SELECT rev FROM versions WHERE name=@name ORDER BY rev DESC LIMIT 50);
                INSERT INTO pages VALUES(@name,@rev,@body) ON CONFLICT(name) DO UPDATE SET revision=excluded.revision,body=excluded.body;
                """;
            if(NodeSync.Configured)
            {
                cmd.CommandText += """
                    CREATE TABLE IF NOT EXISTS object_versions(name text, rev bigint, sha text NOT NULL, PRIMARY KEY(name,rev));
                    INSERT INTO object_versions VALUES(@name,@rev,@sha);
                    DELETE FROM object_versions WHERE name=@name AND rev <= @rev-50;
                    """;
                cmd.Parameters.AddWithValue("@sha",NodeSync.Hash(next.Text));
            }
            cmd.Parameters.AddWithValue("@name", next.Name);
            cmd.Parameters.AddWithValue("@rev", next.Revision);
            cmd.Parameters.AddWithValue("@merged", merge ? next.Revision - 1 : -1);
            cmd.Parameters.AddWithValue("@who", who);
            cmd.Parameters.AddWithValue("@body", next.Text);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        foreach (var next in changes)
        {
            pages[next.Name] = next;
            if (autosave) autosaves[next.Name] = (next.Revision, merge ? last.Kept : DateTime.UtcNow, who);
            else autosaves.Remove(next.Name);
        }
        if(NodeSync.Configured) foreach (var next in changes) NodeSync.Mirror(roomId,next);
        // Keystroke saves would push sign-in and permission records out of the audit log.
        var entry = (AccountId(id), changes[0].Name);
        if (!autosave || !logged.TryGetValue(entry, out var at) || DateTime.UtcNow - at > TimeSpan.FromMinutes(10))
        {
            accounts.Log(entry.Item1, "저장", changes.Count == 1 ? changes[0].Name : $"{changes.Count}개 파일");
            if (logged.Count > 2000) logged.Clear();
            logged[entry] = DateTime.UtcNow;
        }
        foreach (var next in changes) await hub.Clients.Clients(Participants().Where(other => other != id).ToArray()).SendAsync("Page", next);
        if (resolved != null) await Team.SendAsync("Card", resolved);
        return changes.ToArray();
    }

    public Task<VersionInfo[]> History(string id, string name)
    {
        Person(id);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT rev,author,time FROM versions WHERE name=@name ORDER BY rev DESC";
        cmd.Parameters.AddWithValue("@name", name);
        using var r = cmd.ExecuteReader();
        List<VersionInfo> list = [];
        while (r.Read()) list.Add(new(r.GetInt32(0), r.GetString(1), r.GetString(2)));
        return Task.FromResult(list.ToArray());
    }

    public Task<Page> ReadVersion(string id, string name, int revision)
    {
        Person(id);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT body FROM versions WHERE name=@name AND rev=@rev";
        cmd.Parameters.AddWithValue("@name", name);
        cmd.Parameters.AddWithValue("@rev", revision);
        return Task.FromResult(cmd.ExecuteScalar() is string text ? new Page(name, revision, text) : throw new HubException("버전이 만료되었습니다."));
    }

    public async Task<bool> Cursor(string id, string name, int revision, int offset)
    {
        Person(id);
        if (!pages.TryGetValue(name, out var page) || page.Revision != revision || offset < 0 || offset > page.Text.Length) return false;
        var before = page.Text[..offset];
        await hub.Clients.Clients(Participants().Where(other => !Same(other, id)).ToArray()).SendAsync("Pointer",
            new Pointer(Face(id), name, revision, offset, before.Count(c => c == '\n') + 1, offset - before.LastIndexOf('\n')));
        return true;
    }
}
