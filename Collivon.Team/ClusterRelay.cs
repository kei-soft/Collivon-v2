using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Collivon.Collaboration;

// HTTP via the child process pipes keeps the Windows listener on loopback.
// The relay accepts only the node-sync protocol, never arbitrary destinations.
internal static class ClusterRelay
{
    const string Script = """
        import sys,json,base64,http.server,threading,os
        def shutdown():
            while True:
                line=sys.stdin.readline()
                if not line: os._exit(0)
                replies.put(line)
        class Handler(http.server.BaseHTTPRequestHandler):
            def setup(self):
                super().setup()
                self.connection.settimeout(10)
            def log_message(self,*args): pass
            def do_GET(self):
                if not self.path.startswith('/api/internal/sessions/'):
                    self.send_error(404)
                    return
                if self.headers.get('Transfer-Encoding'):
                    self.send_error(413)
                    return
                n=int(self.headers.get('Content-Length','0'))
                if not 0<=n<=262144:
                    self.send_error(413)
                    return
                headers={k:self.headers[k] for k in ('x-api-key','x-artifact-base-seq','x-artifact-delete') if k in self.headers}
                data=base64.b64encode(self.rfile.read(n)).decode()
                with exchange:
                    print(json.dumps([self.command,self.path,headers,data]),flush=True)
                    reply=replies.get()
                code,headers,data=json.loads(reply)
                self.send_response(code)
                for k,v in headers.items(): self.send_header(k,v)
                self.end_headers()
                self.wfile.write(base64.b64decode(data))
            do_POST=do_GET
        import queue
        replies=queue.Queue()
        exchange=threading.Lock()
        server=http.server.ThreadingHTTPServer(('10.42.0.1',53001),Handler)
        threading.Thread(target=shutdown,daemon=True).start()
        print('READY',flush=True)
        server.serve_forever()
        """;

    static Process? child;
    public static bool Running => child is {HasExited:false};

    public static async Task Start(string address,CancellationToken stop)
    {
        var proc=Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"wsl.exe")) {
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,
            RedirectStandardError=true, StandardInputEncoding=new UTF8Encoding(false),
            ArgumentList={"-d","Ubuntu","--exec","python3","-u","-c",Script}
        })!;
        proc.BeginErrorReadLine();
        try
        {
            if(await proc.StandardOutput.ReadLineAsync(stop)!="READY")
                throw new IOException("Centaur · K3s 동기화 중계기 시작 실패");
            child=proc;
            _=Pump(proc,address);
        }
        catch { proc.StandardInput.Close(); proc.Dispose(); throw; }
    }

    static async Task Pump(Process proc,string address)
    {
        using var http=new HttpClient(new SocketsHttpHandler {UseProxy=false,AllowAutoRedirect=false,UseCookies=false})
            {Timeout=TimeSpan.FromSeconds(15)};
        try
        {
            while(await proc.StandardOutput.ReadLineAsync() is string line)
            {
                object[] reply;
                // Any pod can reach this port. One bad request must not end the relay for the others.
                try { reply=await Forward(line); }
                catch(Exception ex)
                {
                    Console.Error.WriteLine($"K3s 중계 요청 거부 · {ex.GetType().Name}");
                    reply=[502,new Dictionary<string,string>(),Array.Empty<byte>()];
                }
                await proc.StandardInput.WriteLineAsync(JsonSerializer.Serialize(reply));
            }
        }
        catch(IOException) { }
        finally
        {
            if(child==proc) child=null;
            try { proc.StandardInput.Close(); } catch(IOException) { }
            proc.Dispose();
        }
        for(int attempt=1; attempt<=5 && !Running && NodeSync.Busy; attempt++)
        {
            await Task.Delay(TimeSpan.FromSeconds(attempt));
            if(Running || !NodeSync.Busy) return;
            try
            {
                using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await Start(address,limit.Token);
                Console.WriteLine("K3s 중계기 다시 시작");
            }
            catch(Exception ex) { Console.Error.WriteLine($"K3s 중계기 재시작 실패 · {ex.GetType().Name}"); }
        }

        async Task<object[]> Forward(string line)
        {
            using var doc=JsonDocument.Parse(line);
            var parts=doc.RootElement;
            var path=parts[1].GetString()!;
            if(!path.StartsWith("/api/internal/sessions/",StringComparison.Ordinal)) throw new FormatException();
            using var req=new HttpRequestMessage(new HttpMethod(parts[0].GetString()!),address+path);
            foreach(var header in parts[2].EnumerateObject()) req.Headers.Add(header.Name,header.Value.GetString());
            if(req.Method==HttpMethod.Post) req.Content=new ByteArrayContent(parts[3].GetBytesFromBase64());
            using var res=await http.SendAsync(req);
            var headers=res.Headers.Where(h=>h.Key.StartsWith("x-atrium-",StringComparison.OrdinalIgnoreCase))
                .ToDictionary(h=>h.Key,h=>h.Value.First());
            headers["Content-Type"]=res.Content.Headers.ContentType?.ToString()??"application/octet-stream";
            return [(int)res.StatusCode,headers,await res.Content.ReadAsByteArrayAsync()];
        }
    }
}
