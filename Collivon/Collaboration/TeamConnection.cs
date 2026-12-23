using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;

namespace Collivon.Collaboration;

internal static class TeamConnection
{
    static readonly System.Collections.Concurrent.ConcurrentDictionary<Process,(string Address,string Permit)> local = new();
    public static string? CentaurPermit(string address) => local.Values.FirstOrDefault(p => p.Address == address).Permit;

    private static Uri Server(string address)
    {
        if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback)) ||
            uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "" || uri.AbsolutePath != "/")
            throw new IOException("원격 연결에는 HTTPS 주소가 필요합니다. HTTP는 로컬에서만 허용됩니다.");
        return uri;
    }

    public static async Task<string> Probe(string address)
    {
        var server = Server(address);
        if (server.Scheme != "https") throw new IOException("서버 확인은 독립 HTTPS 서버에서 지원합니다.");
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            { Timeout = TimeSpan.FromSeconds(7), MaxResponseContentBufferSize = 4096 };
        var health = await http.GetFromJsonAsync<System.Text.Json.JsonElement>(new Uri(server, "/health"));
        if (health.GetProperty("status").GetString() != "ready") throw new IOException("서버 준비 상태를 확인하세요.");
        return $"연결 확인  ·  {server.Host}  ·  Collivon {health.GetProperty("version").GetString()}";
    }

    public static async Task<string> Login(string address, Credentials credentials)
    {
        if (!string.IsNullOrEmpty(credentials.Invite) && Credentials.ReservedName(string.IsNullOrWhiteSpace(credentials.DisplayName) ? credentials.Name : credentials.DisplayName))
            throw new IOException("AI가 사용하는 이름입니다. 다른 표시 이름을 입력하세요.");
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15) };
        using var response = await http.PostAsJsonAsync(Server(address).AbsoluteUri.TrimEnd('/') + "/account", credentials);
        if ((int)response.StatusCode is 429 or 503) throw new IOException("로그인 시도가 많아 잠시 제한되었습니다. 최대 5분 뒤 다시 시도하세요.");
        if (!response.IsSuccessStatusCode) throw new IOException(string.IsNullOrEmpty(credentials.Invite)
            ? "로그인 실패. 아이디와 비밀번호를 확인하세요."
            : "가입 실패. 아이디나 표시 이름이 중복되지 않는지, 초대 코드와 비밀번호가 올바른지 확인하세요.");
        return (await response.Content.ReadFromJsonAsync<Ticket>())!.Token;
    }

    public static HubConnection Create(string address, string key)
    {
        var uri = Server(address);
        if (key.Length is < 32 or > 4096 || key.Any(c => c <= 32 || c > 126)) throw new IOException("접속 키를 확인하세요.");
        return new HubConnectionBuilder().WithUrl(uri.AbsoluteUri.TrimEnd('/') + "/team", options =>
        {
            options.Transports = HttpTransportType.WebSockets;
            options.SkipNegotiation = true;
            // A full join snapshot contains all team files, feeds and recent posts in one JSON message.
            options.ApplicationMaxBufferSize = 16 * 1024 * 1024;
            options.Headers["Authorization"] = "Bearer " + key;
        }).Build();
    }

    public static async Task<(Process Server, string Address, string Key)> Host(string? home = null, bool accounts = false)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Server", "Collivon.Team.exe");
        if (!File.Exists(path)) throw new IOException("Server 폴더의 Collivon.Team.exe를 확인하세요.");
        var start = new ProcessStartInfo(path, accounts ? "--account-host" : "--local")
        {
            CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(path)!,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        if (home != null) start.Environment["COLLIVON_TEAM_HOME"] = home;
        var permit = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var wsl = !start.Environment.TryGetValue("COLLIVON_CENTAUR_URL", out var url) || string.IsNullOrWhiteSpace(url);
        if (wsl)
            start.Environment["COLLIVON_CENTAUR_WSL"] = permit;
        var server = Process.Start(start)!;
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        try
        {
            server.ErrorDataReceived += (_, _) => { };
            server.BeginErrorReadLine();
            await server.StandardInput.WriteLineAsync(key);
            var first = !accounts;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            while (await server.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
            {
                if (line == "FIRST") first = true;
                if (!line.StartsWith("READY http://127.0.0.1:", StringComparison.Ordinal)) continue;
                _ = server.StandardOutput.ReadToEndAsync();
                if (wsl) local[server] = (line[6..],permit);
                return (server, line[6..], first ? key : "");
            }
            throw new IOException("팀 서버 시작 실패. Docker Desktop과 Collivon PostgreSQL 연결 설정, 다른 로컬 팀 서버가 실행 중인지, ASP.NET Core 10 런타임이 설치되어 있는지 확인하세요.");
        }
        catch { await Stop(server); throw; }
    }

    public static async Task Stop(Process server)
    {
        local.TryRemove(server,out _);
        using (server)
        {
            server.StandardInput.Close();
            try { await server.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(9)); }
            catch (TimeoutException) { server.Kill(true); }
        }
    }
}
