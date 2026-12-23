using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Collivon;
using Collivon.Collaboration;
using Microsoft.AspNetCore.SignalR.Client;

internal static class CentaurChecks
{
    internal static async Task Run(bool live, bool chat = false,bool pairLive=false)
    {
        using var api = new HttpListener();
        if (!live)
        {
            Setup(api);
        }
        var temp = Directory.CreateTempSubdirectory();
        var (server,address,key) = await TeamConnection.Host(temp.FullName);
        try
        {
            await using var hub = TeamConnection.Create(address,key);
            var agent = live && Environment.GetEnvironmentVariable("COLLIVON_CHECK_AGENT") == "Claude" ? "Claude" : "Codex";
            var streamed = 0;
            hub.On<SessionFeed>("Feed", f => { streamed++; Console.WriteLine($"실시간 #{streamed} · {f.Agent} · {f.Text.Split('\n').Last(x => x.Trim() != "")}"); });
            await hub.StartAsync();
            var welcome = await hub.InvokeAsync<Welcome>("Join","Tester");
            var threads = new HashSet<string>();
            Task Respond(bool denied) => Serve(api,threads,denied);
            async Task Chat(string channel, string provider)
            {
                var permit = live && provider == "Codex" && Environment.GetEnvironmentVariable("COLLIVON_CHECK_PERSONAL_CODEX") == "1" ? TeamConnection.CentaurPermit(address) : null;
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
                await foreach (var part in hub.StreamAsync<CentaurReply>("AskCentaur",channel,provider,"Return only the text add.py",permit,timeout.Token))
                {
                    if (part.Progress != null) Console.WriteLine(part.Progress);
                    if (part.Answer != null && part.Answer.Contains("add.py")) return;
                }
                throw new Exception("missing Centaur chat response");
            }
            if (chat)
            {
                await Chat("general",agent);
                Console.WriteLine("PASS WSL Centaur response");
                return;
            }
            if (!live)
            {
                try { await Chat("memo","Codex"); throw new Exception("wrong room"); }
                catch (HubException) { }
                var conversation = Chat("general","Claude");
                await Respond(false);
                await conversation;
                var rejected = Chat("general","Codex");
                await Respond(true);
                try { await rejected; throw new Exception("unexpected fallback"); }
                catch (HubException e) when (e.Message.Contains("401")) { }
                Console.WriteLine("PASS Centaur-only chat rejects authentication failure");
            }
            var question=new TaskCompletionSource<Decision>();
            var done = new TaskCompletionSource<RunInfo>();
            RunInfo? latest = null;
            hub.On<RunInfo>("Run", r => {
                latest = r;
                if(r.Pending!=null) question.TrySetResult(r.Pending);
                Console.WriteLine(r.Status + " " + r.Output.Split('\n',StringSplitOptions.RemoveEmptyEntries).LastOrDefault());
                if (r.Status != "실행 중") done.TrySetResult(r);
            });
            Task<bool> Start(string room, int revision = 1) => hub.InvokeAsync<bool>("CentaurRun",room,"Centaur · "+agent,$"@{agent} /centaur Create add.py defining add(a,b), build python3 -m py_compile add.py and test using python3 -c 'from add import add; assert add(2,3)==5' inside the sandbox.",
                new Dictionary<string,int>{{"notes.md",revision}},(string?)null);
            foreach (var invalid in new[] { ("memo",1), ("general",2) })
            {
                try { await Start(invalid.Item1,invalid.Item2); throw new Exception("accepted invalid run"); }
                catch (HubException) { }
            }
            if(pairLive)
            {
                await hub.InvokeAsync<bool>("CentaurRun","general","Centaur · Codex","@Codex /공동코딩 Create add.py defining add(a,b) and test_add.py with unittest coverage for 2+3=5, then run python3 -B -m unittest -v.",
                    new Dictionary<string,int>{{"notes.md",1}},(string?)null);
            }
            else if(live && agent=="Codex" && Environment.GetEnvironmentVariable("COLLIVON_CHECK_PERSONAL_CODEX")=="1")
            {
                var permit=TeamConnection.CentaurPermit(address) ?? throw new Exception("WSL only");
                await hub.InvokeAsync<bool>("CentaurRunWithLogin","general","Centaur · Codex",
                    "@Codex /centaur Write add.py with def add(a,b) and test_add.py with unittest.TestCase for 2+3=5. Run python3 -B -m unittest -v and report the result.",
                    new Dictionary<string,int>{{"notes.md",1}},(string?)null,permit);
            }
            else await Start("general");
            if (!live)
            {
                var job=(await hub.InvokeAsync<RunInfo[]>("Runs")).First();
                if(!job.CanSteer) throw new Exception("follow-up unavailable");
                await using var observer=TeamConnection.Create(address,key);
                await observer.StartAsync();
                var peer=await observer.InvokeAsync<Welcome>("Join","Peer");
                try { await observer.InvokeAsync<bool>("Direct",job.Id,"unauthorized");throw new Exception("steer without control"); }
                catch(HubException) { }
                await hub.InvokeAsync<bool>("Direct",job.Id,"add.py follow-up");
                try { await hub.InvokeAsync<bool>("Direct",job.Id,"duplicate");throw new Exception("duplicate steer"); }
                catch(HubException) { }
                var queued=(await observer.InvokeAsync<RunInfo[]>("Runs")).First();
                if(queued.CanSteer || queued.QueuedInstruction?.Contains("follow-up")!=true) throw new Exception("queue invisible");
                await Serve(api,threads,false,ask:true);
                var pending=await question.Task.WaitAsync(TimeSpan.FromSeconds(5));
                try { await observer.InvokeAsync<bool>("Answer",pending.Id,"A");throw new Exception("observer answered"); }
                catch(HubException) { }
                await hub.InvokeAsync<bool>("Answer",pending.Id,"A");
                var response=await api.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(5));
                using var json=await JsonDocument.ParseAsync(response.Request.InputStream);
                if(!response.Request.Url!.AbsolutePath.EndsWith("/executions/test/answer") ||
                    json.RootElement.GetProperty("answers").GetProperty("choice").GetProperty("answers")[0].GetString()!="A")
                    throw new Exception("invalid question response");
                response.Response.ContentType="application/json";
                response.Response.Close("{\"ok\":true}"u8.ToArray(),false);
                Console.WriteLine("PASS driver-only Centaur question and answer");
                await Serve(api,threads,false,"add.py",JsonSerializer.Serialize(new {summary="continued",files=new[]{new {name="add.py",text="def add(a,b): return a+b # continued"}}}));
            }
            var result = await done.Task.WaitAsync(TimeSpan.FromSeconds(200));
            if (!live && (result.CanSteer || result.QueuedInstruction!=null || !result.Output.Contains("follow-up")))
                throw new Exception("steering lifecycle");
            if (!live && result.Status!="독립 검증 완료") throw new Exception(result.Status);
            if(live && result.Status!="독립 검증 완료") throw new Exception("Live sample did not pass independent verification: "+result.Status);
            if (result.CardId < 1 || !result.Output.Contains("명령 #")) throw new Exception("Centaur command or card missing");
            var edits = await hub.InvokeAsync<Page[]>("Changes",result.CardId,1);
            if (!edits.Any(p => p.Name == "add.py" && p.Text.Contains("def add"))) throw new Exception("missing code");
            if (!live)
            {
                if(!edits.Any(p=>p.Text.Contains("# continued"))) throw new Exception("missing continuation");
                Console.WriteLine("PASS follow-up permission, single reservation, continuation and verification");
                var timeline=await hub.InvokeAsync<string[]>("RunEvents",result.Id);
                if(timeline.Any(x=>x.Contains("secret-token")) || !timeline.Any(x=>x.Contains("독립 검증")) || !timeline.Last().EndsWith(result.Status)) throw new Exception("timeline");
                await hub.InvokeAsync<bool>("CreateChannel","memo");
                if((await hub.InvokeAsync<string[]>("RunEvents",result.Id)).Length!=0) throw new Exception("timeline leak");
                if ((await hub.InvokeAsync<RunInfo[]>("Runs")).Length != 0) throw new Exception("leaked run");
                done = new();
                await Start("memo");
                await Respond(true);
                var failed = await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
                if (failed.CardId != 0 || !failed.Output.Contains("401")) throw new Exception("authentication failure");
                done = new();
                await Start("memo");
                await hub.InvokeAsync<Page[]>("Sync", (object)new Page[]{new("notes.md",1,"edited during run")});
                await Respond(false);
                var stale = await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
                if (threads.Count!=4) throw new Exception("session not reused");
                if (stale.CardId < 1 || !stale.Status.Contains("독립 검증 생략")) throw new Exception("result lost after a team edit");
                if (!(await hub.InvokeAsync<Page[]>("Changes",stale.CardId,1)).Any(p => p.Name == "add.py")) throw new Exception("missing kept code");
                await hub.InvokeAsync<bool>("OpenSpace","general");
                if ((await hub.InvokeAsync<RunInfo[]>("Runs")).Single().Id != result.Id) throw new Exception("wrong room");
            }
            if(!live)
            {
                done=new();
                await hub.InvokeAsync<bool>("CentaurRun","general","Centaur · Codex","@Codex /공동코딩 add.py",
                    new Dictionary<string,int>{{"notes.md",1}},(string?)null);
                async Task<RunInfo> Pair(string mode)
                {
                    var roots=new Dictionary<string,bool>();
                    var stages=new Dictionary<string,int>();
                    var routes=new[]{"","/messages","/execute","/events"};
                    for(int i=0;i<(mode=="repair"?12:8);i++)
                    {
                        var ctx=await api.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(25));
                        var path=ctx.Request.Url!.AbsolutePath;
                        var input=await new StreamReader(ctx.Request.InputStream).ReadToEndAsync();
                        var root=string.Join("/",path.Split('/').Take(4));
                        var suffix=path[root.Length..];
                        var step=stages.GetValueOrDefault(root);
                        if(suffix!=routes[step%4]) throw new Exception("parallel endpoint "+suffix);
                        stages[root]=step+1;
                        if(step==0) roots.Add(root,input.Contains("codex"));
                        var turn=step/4;
                        string body="{\"ok\":true,\"execution_id\":\"test\"}";
                        if(suffix=="/events")
                        {
                            ctx.Response.ContentType="text/event-stream";
                            var impl=roots[root];
                            var code=impl ? (turn==0 ? "def add(a,b): return a-b" : "def add(a,b): return a+b") :
                                "import unittest\nfrom add import add\nclass T(unittest.TestCase):\n def test_add(self): self.assertEqual(add(3,4),7)";
                            var answer=JsonSerializer.Serialize(new {summary="edited",files=new[]{new {name=impl || mode=="conflict"?"add.py":"test_add.py",text=code}}});
                            body="id: 1\nevent: session.execution_completed\ndata: "+JsonSerializer.Serialize(new {execution_id="test",result_text=answer})+"\n\n";
                            if(!impl && mode=="failure") body="id: 1\nevent: session.execution_completed\ndata: "+JsonSerializer.Serialize(new {execution_id="test",result_text="Invalid API key"})+"\n\n";
                        }
                        else ctx.Response.ContentType="application/json";
                        ctx.Response.Close(System.Text.Encoding.UTF8.GetBytes(body),false);
                    }
                    if(roots.Count!=2) throw new Exception("pair sessions");
                    return await done.Task.WaitAsync(TimeSpan.FromSeconds(15));
                }
                var pair=await Pair("repair");
                if(!pair.Output.Contains("이전 작업 보드 요약 복원")) throw new Exception("session recovery");
                if(pair.Status!="독립 검증 완료" || !pair.Output.Contains("독립 검증 2/3") ||
                    (await hub.InvokeAsync<Page[]>("Changes",pair.CardId,1)).Length!=2) throw new Exception("pair merge and repair");
                foreach(var mode in new[]{"conflict","failure"})
                {
                    done=new();
                    await hub.InvokeAsync<bool>("CentaurRun","general","Centaur · Codex","@Codex /공동코딩 add.py",
                        new Dictionary<string,int>{{"notes.md",1}},(string?)null);
                    var review=await Pair(mode);
                    if(review.CardId<1 || !review.Status.Contains(mode=="conflict"?"병렬 변경 충돌":"공동 작업 일부 실패") ||
                        mode=="failure" && !review.Output.Contains("API 키")) throw new Exception("pair "+mode);
                }
                var changes=new TaskCompletionSource<FileReview[]>();
                hub.On<FileReview[]>("Reviews",list=>changes.TrySetResult(list));
                await hub.InvokeAsync<Page[]>("Sync",(object)new Page[]{new("old.py",0,"original"),new("keep.py",0,"keep")});
                done=new();
                await hub.InvokeAsync<bool>("CentaurRun","general","Centaur · Codex","@Codex /centaur add.py",
                    new Dictionary<string,int>{{"notes.md",1},{"old.py",1},{"keep.py",1}},(string?)null);
                await Serve(api,threads,false,"add.py",JsonSerializer.Serialize(new {summary="review",files=Array.Empty<object>(),deletes=new[]{"old.py","keep.py","notes.md","../bad"}}));
                await done.Task.WaitAsync(TimeSpan.FromSeconds(8));
                var requests=await changes.Task.WaitAsync(TimeSpan.FromSeconds(5));
                if(requests.Length!=2) throw new Exception("invalid deletion proposals");
                var old=requests.Single(x=>x.Name=="old.py");
                var keep=requests.Single(x=>x.Name=="keep.py");
                Task<bool> Review(FileReview f,string action)=>hub.InvokeAsync<bool>("ReviewFile",welcome.SpaceId,f,action);
                await hub.InvokeAsync<Page[]>("Sync",(object)new Page[]{new("keep.py",1,"newer")});
                try {await Review(keep,"approve");throw new Exception("stale deletion");} catch(HubException){}
                await Review(keep,"reject");
                await Review(old,"approve");
                try {await hub.InvokeAsync<Page[]>("Sync",(object)new Page[]{new("old.py",0,"replace")});throw new Exception("trash overwritten");}
                catch(HubException){}
                await Review(old with {Trash=true},"restore");
                if((await hub.InvokeAsync<Page>("ReadVersion","old.py",2)).Text!="original") throw new Exception("restore");
                Console.WriteLine("PASS deletion review, stale rejection and restore");
                Console.WriteLine("PASS conflicting proposals and partial model failure");
                Console.WriteLine("PASS concurrent agents, independent Docker failure, repair and successful retest");
            }
            // A personal login accepts neither instructions during a turn nor a stop that keeps the session.
            if (live && !pairLive && (agent=="Claude" || Environment.GetEnvironmentVariable("COLLIVON_CHECK_PERSONAL_CODEX")!="1"))
            {
                async Task Begin(string request)
                {
                    done=new(); latest=null;
                    await hub.InvokeAsync<bool>("CentaurRun","general","Centaur · "+agent,$"@{agent} /centaur {request}",new Dictionary<string,int>{{"notes.md",1}},(string?)null);
                    for (int i=0; i<900 && (latest==null || !latest.Output.Contains("에이전트 작업 중")); i++)
                    {
                        if (done.Task.IsCompleted) throw new Exception("ended early: "+done.Task.Result.Output);
                        await Task.Delay(200);
                    }
                    await Task.Delay(3000);
                }
                await Begin("Run `sleep 15` in the shell first. Then finish with a one-sentence summary. Do not change any file.");
                await hub.InvokeAsync<bool>("Direct",latest!.Id,"Also include the exact word PINEAPPLE in your summary.");
                var steered=await done.Task.WaitAsync(TimeSpan.FromMinutes(5));
                // Codex takes the instruction into the running turn. Claude runs it right after the current response.
                var queued=agent=="Claude";
                if (steered.Output.Contains("추가 지시 전달 · ")==queued || steered.Output.Contains("후속 지시 · ")!=queued || steered.Output.Split("PINEAPPLE").Length<3)
                    throw new Exception("live instruction: "+steered.Output);
                Console.WriteLine("PASS live instruction · "+(queued ? "after the current response" : "inside the running turn"));
                await Begin("Run `sleep 90` in the shell, then summarize. Do not change any file.");
                var clock=System.Diagnostics.Stopwatch.StartNew();
                await hub.InvokeAsync<bool>("Cancel");
                var stopped=await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
                if (stopped.Status!="중지됨") throw new Exception("stop: "+stopped.Status);
                Console.WriteLine($"PASS live stop · {clock.ElapsedMilliseconds}ms");
                await Begin("Without running anything, answer in the summary: which fruit word did I ask you to include earlier? Do not change any file.");
                var resumed=await done.Task.WaitAsync(TimeSpan.FromMinutes(5));
                if (!resumed.Output.Contains("PINEAPPLE",StringComparison.OrdinalIgnoreCase)) throw new Exception("context lost: "+resumed.Output);
                Console.WriteLine("PASS session context kept after stop");
                await hub.InvokeAsync<bool>("SetEffort","Centaur · "+agent,"low");
                await Begin("Run `sleep 25` in the shell first. After it ends, read ~/context/channel/chat.md and report in the summary the word a teammate posted after CODEWORD. Do not change any file.");
                await hub.InvokeAsync<bool>("PostMessage","CODEWORD TANGERINE","general",(string?)null);
                var informed=await done.Task.WaitAsync(TimeSpan.FromMinutes(5));
                if (!informed.Output.Contains("TANGERINE")) throw new Exception("team conversation not refreshed: "+informed.Output);
                Console.WriteLine("PASS team conversation refreshed during the run");
                if (informed.Effort!="low" || !informed.Output.Contains("추론 강도 low") || informed.Usage is not {Output:>0} spent) throw new Exception("usage or effort");
                Console.WriteLine("PASS effort and usage · "+spent.Label);
                if (streamed==0) throw new Exception("no live text");
            }
            Console.WriteLine(live ? "PASS Centaur live" : "PASS Centaur protocol fixture and room isolation");
        }
        finally { await TeamConnection.Stop(server); TestHome.Delete(temp); }
    }
    internal static void Setup(HttpListener api)
    {
        Environment.SetEnvironmentVariable("COLLIVON_CENTAUR_CODEX_AUTH_FILE", null);
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)socket.LocalEndpoint).Port}/";
        socket.Stop();
        api.Prefixes.Add(url);
        api.Start();
        Environment.SetEnvironmentVariable("COLLIVON_CENTAUR_URL", url);
        Environment.SetEnvironmentVariable("COLLIVON_CENTAUR_API_KEY", "fixture");
        Environment.SetEnvironmentVariable("COLLIVON_CENTAUR_CODEX_MODEL", "test-codex");
    }
    internal static async Task Serve(HttpListener api,HashSet<string> threads,bool denied,string marker = "add.py",string? reply = null,bool ask=false)
    {
        string? root = null;
        foreach (var suffix in new[]{"","/messages","/execute","/events"})
        {
            var ctx = await api.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(60));
            var req = ctx.Request;
            root ??= req.Url!.AbsolutePath;
            var input = await new StreamReader(req.InputStream).ReadToEndAsync();
            if (req.Headers["x-api-key"] != "fixture" || req.Url!.AbsolutePath != root + suffix ||
                suffix == "" && !threads.Add(root) && marker!="add.py") throw new Exception("unexpected Centaur route");
            var body = "{\"ok\":true,\"execution_id\":\"test\"}";
            if (suffix == "/execute" && (!input.Contains(marker) || input.Contains("CODEX_AUTH_JSON"))) throw new Exception("missing request");
            if(suffix=="/execute")
            {
                using var execute=JsonDocument.Parse(input);
                var request=execute.RootElement;
                using var turn=JsonDocument.Parse(request.GetProperty("input_lines")[0].GetString()!);
                var codex=request.GetProperty("metadata").GetProperty("harness").GetString()=="codex";
                if(codex!=turn.RootElement.TryGetProperty("model",out var model) || codex && model.GetString()!="test-codex")
                    throw new Exception("provider model selection");
            }
            if (suffix == "/events")
            {
                if (req.QueryString["execution_id"] != "test") throw new Exception("wrong execution");
                ctx.Response.ContentType = "text/event-stream";
                string Event(int id, string type, object data) => $"id: {id}\nevent: session.{type}\ndata: {JsonSerializer.Serialize(data)}\n\n";
                var result = reply ?? JsonSerializer.Serialize(new { summary = "checked", files = new[]{new { name = "add.py", text = "def add(a,b): return a+b" },new {name="test_add.py",text="import unittest\nfrom add import add\nclass Tests(unittest.TestCase):\n def test_add(self): self.assertEqual(add(2,3),5)" }} });
                body = denied
                    ? Event(1,"output.line",new { method = "error", error = "401" }) + Event(2,"execution_failed",new { execution_id = "test" })
                    : Event(1,"output.line",new { method = "item/completed", @params = new { item = new { type = "commandExecution", exitCode = 0, aggregatedOutput = "checked\nAuthorization: Bearer secret-token" } } })
                    + Event(2,"execution_completed",new { execution_id = "test", result_text = result });
                if(ask) body=Event(1,"output.line",new { type="question_requested", question_id="q1",
                    questions=new[]{new {id="choice",question="Choose",options=new[]{new {label="A"}}}} })+body;
            }
            else ctx.Response.ContentType = "application/json";
            ctx.Response.Close(System.Text.Encoding.UTF8.GetBytes(body), false);
        }
    }
}
