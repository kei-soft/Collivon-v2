using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Collivon.Collaboration;

internal sealed class PodCleanup(ILogger<PodCleanup> logger) : BackgroundService
{
    // Local execution receipts are intentionally excluded from portable team backups.
    public static void Remember(string thread,string execution)
    {
        if(!Centaur.Local || !Regex.IsMatch(thread,@"\Asurface:wpf-[0-9a-fA-F]{32}\z") ||
            !Regex.IsMatch(execution,@"\Aexe_[0-9a-fA-F]{32}\z")) return;
        using var db=Postgres.Open("team.db");
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            INSERT INTO pod_receipts(thread,execution) VALUES(@thread,@execution)
            ON CONFLICT(thread) DO UPDATE SET execution=excluded.execution,started=now()
            """;
        cmd.Parameters.AddWithValue("thread",thread);
        cmd.Parameters.AddWithValue("execution",execution);
        cmd.ExecuteNonQuery();
    }

    public static string Status {get;private set;}="검사 대기";
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer=new PeriodicTimer(TimeSpan.FromMinutes(10));
        do
        {
            try
            {
                var owned=new Dictionary<string,string>();
                using(var db=Postgres.Open("team.db"))
                using(var cmd=db.CreateCommand())
                {
                    cmd.CommandText="""
                        DELETE FROM pod_receipts WHERE started<now()-interval '7 days';
                        SELECT thread,execution FROM pod_receipts WHERE started<now()-interval '30 minutes'
                        """;
                    using var rows=cmd.ExecuteReader();
                    while(rows.Read()) owned.Add(rows.GetString(0),rows.GetString(1));
                }
                var count=0;
                if(owned.Count>0)
                {
                    using var timeout=CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    timeout.CancelAfter(TimeSpan.FromSeconds(60));
                    count=await Sweep(owned,args=>Kubectl(args,timeout.Token));
                }
                Status=$"{DateTime.Now:HH:mm} · 회수 요청 {count}건";
            }
            catch(Exception e) when(!stoppingToken.IsCancellationRequested)
            {
                Status=$"{DateTime.Now:HH:mm} · 검사 실패";
                logger.LogWarning("Centaur Pod cleanup failed ({Error})",e.GetType().Name);
            }
        } while(await timer.WaitForNextTickAsync(stoppingToken));
    }

    static async Task<string> Kubectl(string[] args,CancellationToken token)
    {
        var start=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"wsl.exe"))
        {
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,
            ArgumentList={"-d","Ubuntu","--exec","k3s","kubectl","-n","centaur","--request-timeout=5s"}
        };
        start.Environment.Remove("COLLIVON_CENTAUR_WSL");
        foreach(var arg in args) start.ArgumentList.Add(arg);
        token.ThrowIfCancellationRequested();
        using var p=Process.Start(start)!;
        p.BeginErrorReadLine();
        var output=p.StandardOutput.ReadToEndAsync();
        try {await p.WaitForExitAsync(token);}
        catch(OperationCanceledException) {if(!p.HasExited) p.Kill(true);throw;}
        if(p.ExitCode!=0) throw new IOException("K3s 조회 또는 회수 실패");
        return await output;
    }

    static async Task<int> Sweep(Dictionary<string,string> owned,Func<string[],Task<string>> run)
    {
        static IEnumerable<string[]> Rows(string text)=>text.Split('\n',StringSplitOptions.RemoveEmptyEntries)
            .Select(line=>line.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries));
        // Snapshot owners first so a concurrent resume invalidates the resourceVersion precondition.
        var owners=Rows(await run(["get","sandboxes.agents.x-k8s.io","--no-headers","-o",
            "custom-columns=N:.metadata.name,U:.metadata.uid,V:.metadata.resourceVersion,R:.spec.replicas,D:.metadata.deletionTimestamp"]))
            .Where(r=>r is [_,_,_,"1","<none>"]).ToDictionary(r=>r[0]);
        var pods=await run(["get","pods","--no-headers","-o",
            @"custom-columns=N:.metadata.name,P:.status.phase,K:.metadata.ownerReferences[0].kind,U:.metadata.ownerReferences[0].uid,C:.metadata.ownerReferences[0].controller,T:.metadata.annotations.centaur\.ai/thread-key,E:.metadata.annotations.centaur\.ai/execution-id,D:.metadata.deletionTimestamp"]);
        var count=0;
        foreach(var r in Rows(pods))
        {
            if(r is not [var name,"Failed" or "Succeeded","Sandbox",var uid,"true",var thread,var job,"<none>"] ||
                !Regex.IsMatch(name,@"\Aasbx-\d+-\d+\z") || !owned.TryGetValue(thread,out var expected) || expected!=job ||
                !owners.TryGetValue(name,out var owner) || owner[1]!=uid || !Guid.TryParse(uid,out _) || !long.TryParse(owner[2],out _)) continue;
            // Same pause operation as Centaur. Its controller owns Pod removal and persistent storage.
            var patch=JsonSerializer.Serialize(new {
                metadata=new { uid,resourceVersion=owner[2],annotations=new Dictionary<string,string>{{"centaur.ai/paused-at",DateTime.UtcNow.ToString("O")}} },
                spec=new { replicas=0 }
            });
            await run(["patch","sandboxes.agents.x-k8s.io",name,"--type=merge","-p",patch]);
            count++;
        }
        return count;
    }

    internal static async Task Check()
    {
        var uid=Guid.NewGuid().ToString();
        var owners=string.Join("\n",Enumerable.Range(1,6).Select(i=>$"asbx-123-{i} {uid} 78 1 <none>"));
        var pods=$"""
            asbx-123-1 Running Sandbox {uid} true mine abc <none>
            asbx-123-2 Failed Sandbox {uid} true foreign abc <none>
            asbx-123-3 Failed Sandbox {uid} true mine old <none>
            asbx-123-4 Failed Sandbox {Guid.NewGuid()} true mine abc <none>
            asbx-123-5 Failed Sandbox {uid} true mine abc <none>
            asbx-123-6 Failed Sandbox {uid} true mine abc deleting
            """;
        var count=await Sweep(new(){{"mine","abc"}},args=>
        {
            if(args[0]=="get") return Task.FromResult(args[1]=="pods"?pods:owners);
            using var patch=JsonDocument.Parse(args[^1]);
            if(args[2]!="asbx-123-5" || patch.RootElement.GetProperty("spec").GetProperty("replicas").GetInt32()!=0 ||
                patch.RootElement.GetProperty("metadata").GetProperty("resourceVersion").GetString()!="78") throw new Exception("unsafe pause");
            return Task.FromResult("");
        });
        if(count!=1) throw new Exception("cleanup guard");
        Console.WriteLine("PASS Centaur terminal Pod ownership, execution and pause guards");
    }
}
