using System.Diagnostics;

namespace Collivon.Collaboration;

// Keep the port open only while this invocation owns the child's stdin.
internal sealed class CentaurTunnel : IAsyncDisposable
{
    Process? forward = Launch();

    static Process Launch()
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "wsl.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "-d", "Ubuntu", "--exec", "sh", "-c",
                "k3s kubectl -n centaur port-forward --address 127.0.0.1 svc/centaur-centaur-api-rs :8080 & pid=$!; read stop; kill $pid 2>/dev/null; wait $pid" }
        };
        start.Environment.Remove("COLLIVON_CENTAUR_WSL");
        var process = Process.Start(start) ?? throw new IOException("WSL 연결 실패");
        process.BeginErrorReadLine();
        return process;
    }

    public async Task<string> Reconnect(HttpClient http, CancellationToken stop)
    {
        await DisposeAsync();
        forward = Launch();
        return await Connect(http, stop);
    }

    public async Task<string> Connect(HttpClient http, CancellationToken stop)
    {
        var forward = this.forward ?? throw new IOException("WSL 연결 실패");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            var line = await forward.StandardOutput.ReadLineAsync(timeout.Token);
            const string prefix = "Forwarding from 127.0.0.1:";
            if (line == null || !line.StartsWith(prefix) || !int.TryParse(line[prefix.Length..].Split(' ')[0],out var port))
                throw new IOException("Centaur 연결 실패 · Ubuntu의 K3s와 centaur 서비스를 확인하세요.");
            _ = forward.StandardOutput.ReadToEndAsync();
            var url = $"http://127.0.0.1:{port}";
            var ready = await http.GetFromJsonAsync<System.Text.Json.Nodes.JsonObject>(url + "/readyz",timeout.Token);
            if (ready?["ready"]?.GetValue<bool>() != true || forward.HasExited) throw new IOException("Centaur 준비 실패");
            return url;
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
            throw new IOException("Centaur 연결 시간 초과 · WSL Ubuntu의 K3s를 확인하세요.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref this.forward, null) is not { } forward) return;
        try
        {
            forward.StandardInput.Close();
            try { await forward.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(4)); }
            catch (TimeoutException) { if (!forward.HasExited) forward.Kill(true); }
        }
        finally { forward.Dispose(); }
    }
}
