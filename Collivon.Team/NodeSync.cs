using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.AspNetCore.SignalR;

namespace Collivon.Collaboration;

// Separate listener. No team hub, account endpoint or public object URL is exposed here.
internal static class NodeSync
{
    static readonly ConcurrentDictionary<string, Work> active = new();
    internal static bool Busy => !active.IsEmpty;
    static readonly SemaphoreSlim gate = new(1);
    static WebApplication? server;
    static bool testing;
    internal static bool Relay => Environment.GetEnvironmentVariable("COLLIVON_CLUSTER_RELAY")=="1" ||
        File.Exists(Path.Combine(Path.GetDirectoryName(Config)!,"cluster-relay.enabled"));
    static AmazonS3Client? storage;
    const string Bucket = "collivon-projects";
    static readonly UTF8Encoding Utf8 = new(false,true);
    internal static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Utf8.GetBytes(text)));

    public sealed class Work(string session, string room, string name, string context, Page[] files, Func<string,Task> progress) : IAsyncDisposable
    {
        readonly SemaphoreSlim writes = new(1);
        readonly ConcurrentDictionary<string,Page> current = new(files.ToDictionary(p=>p.Name),StringComparer.OrdinalIgnoreCase);
        public string Folder { get; } = "collivon-"+Guid.NewGuid().ToString("N");
        readonly string prefix = "shared/channels/" + room;
        public readonly ConcurrentDictionary<string,bool> DeleteRequests=new(StringComparer.OrdinalIgnoreCase);
        long cursor = 1;
        // The node keeps its last position between runs of one session, so this must always increase.
        static long issued;
        static long Next()
        {
            while(true)
            {
                var last=Interlocked.Read(ref issued);
                var next=Math.Max(last+1,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                if(Interlocked.CompareExchange(ref issued,next,last)==last) return next;
            }
        }
        volatile Tuple<string,long> talk = new(context,Next());
        public void Update(string text)
        {
            if(talk.Item1!=text) talk=new(text,Next());
        }
        bool closed;
        public async ValueTask DisposeAsync()
        {
            active.TryRemove(session,out _);
            await writes.WaitAsync();
            closed=true;
            writes.Release();
        }
        public Page[] Changes() => current.Values.Where(p => !files.Any(f => f.Name==p.Name && f.Text==p.Text))
            .Select(p=>p with { Revision=files.FirstOrDefault(f=>f.Name==p.Name)?.Revision ?? 0 }).ToArray();

        public async Task<IResult> Handle(HttpRequest request,string route)
        {
            var version = Interlocked.Read(ref cursor);
            var all = current.Values.ToArray();
            var since = request.Query["since"].ToString();
            if (request.Method=="GET")
            {
                if (route=="hydration-scope") return Results.Json(new { sessionId=session,activePrefix=prefix,
                    paths=all.Select(p=>new {path=prefix+"/"+p.Name, latestSeq=p.Revision, kind="file", sha=Hash(p.Text)}) });
                if (route=="artifacts/changes") return Results.Json(new { activePrefix=prefix,next_cursor=$"{version}.0",
                    rows=all.Where(_=>since!=$"{version}.0").Select(p=>new {path=prefix+"/"+p.Name,seq=p.Revision,sha=Hash(p.Text),status="normal"}) });
                if (route=="atrium/channels") return Results.Json(new[]{new {id=room,name,kind="private",active=true,last_event_id=talk.Item2}});
                if (route=="atrium/changes") return Results.Json(new {rows=Array.Empty<object>(),next_cursor="1.0"});
                if (route.StartsWith($"atrium/channels/{room}/",StringComparison.Ordinal))
                {
                    var (current,position)=talk;
                    var headers = request.HttpContext.Response.Headers;
                    headers["x-atrium-epoch"]=Hash(current);
                    headers["x-atrium-delta"]="full";
                    headers["x-atrium-next-event-id"]=position.ToString();
                    return route.Split('/').Last().StartsWith("sessions") ? Results.Json(Array.Empty<object>()) : Results.Text(current);
                }
                if (route=="profile-bundles") return Results.Json(new {bundles=Array.Empty<object>()});
                if (route=="cache/hydration") return Results.Json(new {entries=Array.Empty<object>()});
                if (route=="git-identity") return Results.NoContent();
            }
            var path = request.Query["path"].ToString();
            var shared=path.StartsWith(prefix+"/",StringComparison.Ordinal);
            var relative=shared ? path[(prefix.Length+1)..] : path;
            var copy=relative.StartsWith(Folder+"/",StringComparison.Ordinal);
            if(copy) relative=relative[(Folder.Length+1)..];
            if(!shared && !copy && request.Method!="GET") return Results.NotFound();
            if(relative.Split('/').Any(s=>s is "bin" or "obj" or "__pycache__" or "node_modules") ||
                relative.EndsWith(".pyc",StringComparison.OrdinalIgnoreCase)) return Results.BadRequest();
            if (request.Method=="GET" && route=="artifacts/raw" && current.TryGetValue(relative,out var page)
                && request.Query["seq"]==page.Revision.ToString())
            {
                using var obj = await storage!.GetObjectAsync(Bucket,room+"/"+Hash(page.Text),request.HttpContext.RequestAborted);
                using var reader = new StreamReader(obj.ResponseStream,Utf8,false);
                var text = await reader.ReadToEndAsync(request.HttpContext.RequestAborted);
                return text==page.Text ? Results.Bytes(Utf8.GetBytes(text)) : Results.StatusCode(502);
            }
            if (files.Length==0) return Results.StatusCode(403);
            if (request.Method!="POST" || route is not ("artifacts/capture" or "artifacts/capture-stream")) return Results.NotFound();
            if (request.Headers.ContainsKey("x-artifact-delete"))
            {
                if(!current.ContainsKey(relative)) return Results.NotFound();
                if(files.Any(p=>p.Name==relative)) DeleteRequests.TryAdd(relative,true);
                await progress($"Centaur · 삭제 요청 차단 · {relative} · 완료 후 승인 필요");
                return Results.Conflict();
            }
            var token=request.HttpContext.RequestAborted;
            string body;
            try
            {
                using var reader=new StreamReader(request.Body,Utf8,false);
                body=await reader.ReadToEndAsync(token);
                Room.Validate(new(relative,0,body));
            }
            catch(Exception ex) when(ex is DecoderFallbackException or HubException) { return Results.BadRequest(); }
            await writes.WaitAsync(token);
            try
            {
                if(closed) return Results.NotFound();
                current.TryGetValue(relative,out var old);
                if(old?.Text==body) return Results.Json(new {seq=old.Revision});
                var seq = old?.Revision ?? 0;
                var basis=request.Headers["x-artifact-base-seq"].ToString();
                // The first upload from a fresh copy has no node-side sequence yet.
                var initial=copy && basis.Length==0 && files.Any(f=>f==old);
                if (!initial && (basis.Length==0 ? 0 : int.TryParse(basis,out var n) ? n : -1)!=seq) return Results.Conflict();
                if(current.Count >= 256 && old==null || current.Values.Sum(p=>p.Text.Length)-(old?.Text.Length??0)+body.Length>120000)
                    return Results.BadRequest();
                var next=new Page(old?.Name??relative,seq+1,body);
                await Save(room,next,token);
                current[next.Name]=next;
                Interlocked.Increment(ref cursor);
                await progress($"Centaur · 파일 {(old==null?"생성":"수정")} {next.Name} · {body.Length}자");
                return Results.Json(new {seq=next.Revision});
            }
            finally { writes.Release(); }
        }
    }

    static readonly string Config=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"CollivonDb","minio.conf");
    public static bool Configured => File.Exists(Config);

    public static async Task<byte[]> Attachment(string space,SharedFile file,byte[]? upload,CancellationToken stop)
    {
        if(!Configured) throw new HubException("서버에서 MinIO를 먼저 설정하세요.");
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        var key=$"{space}/attachments/{file.Hash}";
        try
        {
            await EnsureStorage(limit.Token);
            if(upload!=null)
            {
                using var data=new MemoryStream(upload,false);
                await storage!.PutObjectAsync(new PutObjectRequest{BucketName=Bucket,Key=key,InputStream=data},limit.Token);
                return upload;
            }
            using var obj=await storage!.GetObjectAsync(Bucket,key,limit.Token);
            if(obj.ContentLength!=file.Size) throw new InvalidDataException();
            var bytes=new byte[file.Size];
            await obj.ResponseStream.ReadExactlyAsync(bytes,limit.Token);
            if(SharedFile.Digest(bytes)!=file.Hash) throw new InvalidDataException();
            return bytes;
        }
        catch(Exception e) when(e is not OperationCanceledException || !stop.IsCancellationRequested)
        { throw new HubException("첨부 파일을 처리하지 못했습니다. MinIO 연결과 파일 상태를 확인하세요.",e); }
    }

    static readonly System.Threading.Channels.Channel<(string Room,Page Page)> mirror=System.Threading.Channels.Channel.CreateBounded<(string,Page)>(
        new System.Threading.Channels.BoundedChannelOptions(500) { FullMode=System.Threading.Channels.BoundedChannelFullMode.DropOldest });
    static int mirroring;
    internal static int MirrorPending => mirror.Reader.Count;

    // PostgreSQL already holds the text, and Attach uploads every file an agent needs. Never make a team save wait for this copy.
    public static void Mirror(string room,Page page)
    {
        mirror.Writer.TryWrite((room,page));
        if(Interlocked.Exchange(ref mirroring,1)==0) _=Task.Run(async ()=>
        {
            var failing=false;
            await foreach(var (target,next) in mirror.Reader.ReadAllAsync())
                while(true)
                {
                    try
                    {
                        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(15));
                        await Save(target,next,limit.Token);
                        if(failing) Console.WriteLine("MinIO 사본 저장 복구");
                        failing=false;
                        break;
                    }
                    catch(EncoderFallbackException) { break; }
                    catch(Exception e)
                    {
                        if(!failing) Console.Error.WriteLine($"MinIO 사본 저장 대기 · {e.GetType().Name}");
                        failing=true;
                        await Task.Delay(5000);
                    }
                }
        });
    }

    public static async Task Save(string room, Page p, CancellationToken stop)
    {
        await EnsureStorage(stop);
        using var data=new MemoryStream(Utf8.GetBytes(p.Text));
        await storage!.PutObjectAsync(new PutObjectRequest {BucketName=Bucket,Key=room+"/"+Hash(p.Text),InputStream=data},stop);
    }

    public static async Task<Work> Attach(string session,string room,string name,string context,Page[] files,Func<string,Task> progress,CancellationToken stop)
    {
        await gate.WaitAsync(stop);
        try
        {
            if(server==null) await Start(stop);
            if(!testing && Relay && !ClusterRelay.Running) await ClusterRelay.Start(server!.Urls.Single(),stop);
        }
        finally {gate.Release();}
        foreach(var p in files) await Save(room,p,stop);
        var work=new Work(session,room,name,context,files,progress);
        if(!active.TryAdd(session,work)) throw new IOException("Centaur · 세션 사용 중");
        return work;
    }

    static readonly SemaphoreSlim storageLock=new(1);
    static async Task EnsureStorage(CancellationToken stop)
    {
        await storageLock.WaitAsync(stop);
        try
        {
        if(storage!=null) return;
        var file=Config;
        if(!File.Exists(file)) throw new IOException("Centaur · Setup-MinIO.ps1을 먼저 실행하세요.");
        var client=new AmazonS3Client("collivon",File.ReadAllText(file).Trim(),new AmazonS3Config {
            ServiceURL="http://127.0.0.1:59000",ForcePathStyle=true,AuthenticationRegion="us-east-1",MaxErrorRetry=1 });
        if((await client.ListBucketsAsync(new ListBucketsRequest(),stop)).Buckets?.Any(b=>b.BucketName==Bucket)!=true)
            await client.PutBucketAsync(new PutBucketRequest {BucketName=Bucket},stop);
        storage=client;
        }
        finally {storageLock.Release();}
    }

    static async Task Start(CancellationToken stop)
    {
        await EnsureStorage(stop);
        var address=IPAddress.Parse("172.27.48.1");
        if(!Relay && !NetworkInterface.GetAllNetworkInterfaces().Any(a=>a.Name.Contains("WSL") && a.GetIPProperties().UnicastAddresses.Any(i=>i.Address.Equals(address))))
            throw new IOException("Centaur · WSL 동기화 주소를 확인하세요.");
        using var proc=Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"wsl.exe")) {
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,
            ArgumentList={"-d","Ubuntu","--exec","k3s","kubectl","-n","centaur","get","secret","centaur-infra-env","-o","jsonpath={.data.ARTIFACT_CAPTURE_API_KEY}"}
        })!;
        var encoded=await proc.StandardOutput.ReadToEndAsync(stop);
        await proc.WaitForExitAsync(stop);
        if(proc.ExitCode!=0 || encoded.Length==0) throw new IOException("Centaur · Node Sync 인증 설정을 확인하세요.");
        var key=Convert.FromBase64String(encoded);
        if(key.Length<16) throw new IOException("Centaur · Node Sync 인증 키가 너무 짧습니다.");
        await Listen(Relay?IPAddress.Loopback:address,Relay?0:3001,key,stop);
    }

    static async Task Listen(IPAddress address,int port,byte[] key,CancellationToken stop)
    {
        var builder=WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k=>{k.Listen(address,port); k.Limits.MaxRequestBodySize=262144;});
        var app=builder.Build();
        app.MapMethods("/api/internal/sessions/{session}/{**route}",["GET","POST"],async (HttpRequest req,string session,string route)=>
        {
            if(!CryptographicOperations.FixedTimeEquals(key,Utf8.GetBytes(req.Headers["x-api-key"].ToString()))) return Results.Unauthorized();
            if(!active.TryGetValue(session,out var work) && !active.TryGetValue("surface:"+session,out work)) return Results.NotFound();
            return await work.Handle(req,route);
        });
        try { await app.StartAsync(stop); }
        catch(Exception ex) when(ex is IOException or System.Net.Sockets.SocketException)
        {
            await app.DisposeAsync();
            throw new IOException("Centaur · WSL 동기화 포트가 사용 중이거나 Windows 예약 범위입니다. Node Sync 설정을 확인하세요.");
        }
        server=app;
    }

    internal static async Task Check(bool relay)
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var key=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        testing=true;
        await Listen(IPAddress.Loopback,0,Utf8.GetBytes(key),timeout.Token);
        try
        {
            var id=Guid.NewGuid().ToString("N");
            var events=new ConcurrentQueue<string>();
            await using var work=await Attach("surface:"+id,id,"demo","test team",[new("notes.md",1,"원본")],
                line=>{events.Enqueue(line);return Task.CompletedTask;},timeout.Token);
            if(relay)
            {
                await ClusterRelay.Start(server!.Urls.Single(),timeout.Token);
                const string probe="""
                    import http.client, json,sys
                    session,key,folder=sys.stdin.readline().split()
                    def request(method,path,body=None):
                        c=http.client.HTTPConnection("10.42.0.1",53001,timeout=8)
                        c.request(method,"/api/internal/sessions/surface:"+session+"/"+path,body,{"x-api-key":key})
                        r=c.getresponse()
                        assert r.status==200,r.status
                        return r.read()
                    assert "notes.md" in request("GET","hydration-scope").decode()
                    assert request("GET","atrium/channels/"+session+"/chat")==b"test team"
                    assert json.loads(request("POST","artifacts/capture?path="+folder+"/relay.py",b"print(42)"))["seq"]==1
                    assert request("GET","artifacts/raw?path=shared/channels/"+session+"/relay.py&seq=1")==b"print(42)"
                    """;
                using var process=Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"wsl.exe")) {
                    UseShellExecute=false, CreateNoWindow=true, RedirectStandardInput=true, StandardInputEncoding=new UTF8Encoding(false),
                    ArgumentList={"-d","Ubuntu","--exec","python3","-c",probe}
                })!;
                await process.StandardInput.WriteLineAsync($"{id} {key} {work.Folder}");
                await process.WaitForExitAsync(timeout.Token);
                if(process.ExitCode!=0 || !work.Changes().Any(p=>p.Name=="relay.py")) throw new Exception("WSL relay");
                Console.WriteLine("PASS WSL relay, context and MinIO writeback");
            }
            using var client=new HttpClient { BaseAddress=new Uri(server!.Urls.Single()+"/api/internal/sessions/surface:"+id+"/") };
            if((await client.GetAsync("hydration-scope")).StatusCode!=HttpStatusCode.Unauthorized) throw new Exception("anonymous");
            client.DefaultRequestHeaders.Add("x-api-key",key);
            if(!(await client.GetStringAsync("hydration-scope")).Contains(Hash("원본"))) throw new Exception("manifest");
            var path="?path=shared/channels/"+id+"/notes.md";
            if(await client.GetStringAsync("artifacts/raw"+path+"&seq=1")!="원본") throw new Exception("raw");
            if(await client.GetStringAsync("atrium/channels/"+id+"/chat")!="test team") throw new Exception("context");
            if((await client.GetAsync("../other/hydration-scope")).StatusCode!=HttpStatusCode.NotFound) throw new Exception("wrong session");
            if((await client.PostAsync("artifacts/capture?path=collivon-other/new.py",new StringContent("bad"))).StatusCode!=HttpStatusCode.NotFound)
                throw new Exception("wrong work directory");
            (await client.PostAsync("artifacts/capture?path="+work.Folder+"/new.py",new StringContent("x=1"))).EnsureSuccessStatusCode();
            client.DefaultRequestHeaders.Add("x-artifact-base-seq","1");
            (await client.PostAsync("artifacts/capture"+path,new StringContent("수정"))).EnsureSuccessStatusCode();
            if((await client.PostAsync("artifacts/capture"+path,new StringContent("충돌"))).StatusCode!=HttpStatusCode.Conflict ||
                work.Changes().Single(p=>p.Name=="notes.md").Revision!=1 || work.Changes().Single(p=>p.Name=="new.py").Revision!=0 || await client.GetStringAsync("artifacts/raw"+path+"&seq=2")!="수정")
                throw new Exception("revision guard");
            client.DefaultRequestHeaders.Add("x-artifact-delete","1");
            if((await client.PostAsync("artifacts/capture"+path,new StringContent(""))).StatusCode!=HttpStatusCode.Conflict ||
                !events.Any(e=>e.Contains("파일 생성 new.py")) || !events.Any(e=>e.Contains("파일 수정 notes.md")) ||
                !events.Any(e=>e.Contains("삭제 요청 차단")) || work.Changes().Single(p=>p.Name=="notes.md").Text!="수정")
                throw new Exception("file event and delete guard");
            Console.WriteLine("PASS Node Sync HTTP, isolation, MinIO byte roundtrip, context, writeback and stale capture rejection");
        }
        finally {await server!.StopAsync();await server.DisposeAsync();}
    }
}
