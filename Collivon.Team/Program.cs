using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using Collivon.Collaboration;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;

Collivon.Compatibility.ImportSettings();
if(args is ["--check-cleanup"]) { await PodCleanup.Check(); return; }
if(args is ["--check-sync"] or ["--check-relay"]) { await NodeSync.Check(args[0]=="--check-relay"); return; }
if (args.FirstOrDefault() == "--restore")
{
    if (args.Length != 3) { Console.Error.WriteLine("--restore <백업 경로> <새 작업 공간 경로>"); Environment.ExitCode = 1; return; }
    try { await Restore.Copy(args[1],args[2]); }
    catch (Exception ex) { Console.Error.WriteLine(ex.Message); Environment.ExitCode = 1; }
    return;
}
var local = args.Contains("--local");
var embedded = args is ["--account-host"];
var builder = WebApplication.CreateBuilder(local || embedded ? [] : args);
builder.Logging.SetMinimumLevel(LogLevel.Warning);
if (local || embedded) builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
else if (builder.Configuration["urls"] == null) builder.WebHost.UseUrls("http://127.0.0.1:5078");
var home = Environment.GetEnvironmentVariable("COLLIVON_TEAM_HOME") ?? Path.Combine(
    Collivon.Compatibility.DataHome, local ? "LocalTeam" : "Team");
Directory.CreateDirectory(home);
using var lease = new FileStream(Path.Combine(home, "team.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
Postgres.Initialize(home);
if (args is ["--migrate"]) return;
var key = local || embedded ? await Console.In.ReadLineAsync() : Environment.GetEnvironmentVariable("COLLIVON_TEAM_KEY");
if (!local && string.IsNullOrEmpty(key))
{
    var path = Path.Combine(home, "invite.key");
    if (!File.Exists(path))
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var file = new FileStream(path, options);
        file.Write(Encoding.ASCII.GetBytes(Convert.ToHexString(RandomNumberGenerator.GetBytes(32))));
    }
    key = File.ReadAllText(path).Trim();
    Console.WriteLine($"팀 접속 키 파일  {path}");
}
if (key is not { Length: >= 32 and <= 128 } || key.Any(c => c <= 32 || c > 126))
    throw new InvalidOperationException("팀 접속 키에는 32~128자의 공백 없는 ASCII 문자열이 필요합니다.");
var secret = Encoding.ASCII.GetBytes("Bearer " + key);
using var accounts = new Accounts(local, key, embedded);
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
{
    options.MapInboundClaims = false;
    options.TokenValidationParameters = accounts.Validation;
    // A browser cannot add headers to a WebSocket, so SignalR passes the token in the query of this one path.
    options.Events = new()
    {
        OnMessageReceived = context =>
        {
            if (!embedded && context.Request.Path == "/team" && !context.Request.Headers.ContainsKey("Authorization") &&
                context.Request.Query["access_token"].ToString() is { Length: > 0 } token) context.Token = token;
            return Task.CompletedTask;
        }
    };
});
// Trust X-Forwarded-For only from a proxy on this host, and only the address that proxy appended.
static IPAddress ClientAddress(HttpContext context)
{
    var address = context.Connection.RemoteIpAddress ?? IPAddress.None;
    if (IPAddress.IsLoopback(address) && context.Request.Headers["X-Forwarded-For"].ToString() is { Length: > 0 } forwarded)
        address = IPEndPoint.TryParse(forwarded.Split(',')[^1].Trim(), out var client) ? client.Address : IPAddress.None;
    return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}
static string Network(IPAddress address) => address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
    ? Convert.ToHexString(address.GetAddressBytes().AsSpan(0, 8)) : address.ToString();
builder.Services.AddRateLimiter(policy =>
{
    policy.RejectionStatusCode = 429;
    policy.AddPolicy("login", context => RateLimitPartition.GetFixedWindowLimiter(Network(ClientAddress(context)),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 40, Window = TimeSpan.FromMinutes(1) }));
});
using var failures = PartitionedRateLimiter.Create<string, string>(key => RateLimitPartition.GetFixedWindowLimiter(key,
    _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(5) }));
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 8192);
var image = Environment.GetEnvironmentVariable("COLLIVON_SANDBOX_IMAGE");
if (local || (embedded && string.IsNullOrWhiteSpace(image))) image = "alpine:3.22";
builder.Services.AddSingleton(sp => new Room(home, accounts, string.IsNullOrWhiteSpace(image) ? null : image,
    sp.GetRequiredService<Microsoft.AspNetCore.SignalR.IHubContext<TeamHub>>(), sp.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping));
if(Centaur.Local)
{
    using var db=Postgres.Open("team.db");
    using var receipts=db.CreateCommand();
    receipts.CommandText="CREATE TABLE IF NOT EXISTS pod_receipts(thread text PRIMARY KEY,execution text NOT NULL,started timestamptz NOT NULL DEFAULT now())";
    receipts.ExecuteNonQuery();
    builder.Services.AddHostedService<PodCleanup>();
}
builder.Services.AddSignalR(options =>
{
    options.MaximumReceiveMessageSize = 8 * 1024 * 1024;
    options.MaximumParallelInvocationsPerClient = 1;
    options.ClientTimeoutInterval = TimeSpan.FromSeconds(35);
});
var app = builder.Build();
var releasePath = local ? null : Environment.GetEnvironmentVariable("COLLIVON_RELEASE_DIR");
if (!string.IsNullOrWhiteSpace(releasePath))
{
    if (!Path.IsPathFullyQualified(releasePath)) throw new IOException("업데이트 폴더는 절대 경로여야 합니다.");
    foreach (var name in new[] { "release.json", "Collivon-Setup-x64.msi" })
        if (!File.Exists(Path.Combine(releasePath, name))) throw new IOException("배포 파일 누락 · " + name);
}
app.UseRouting();
app.UseRateLimiter();
if (!local) app.UseAuthentication();
app.Use(async (ctx, next) =>
{
    if (!ctx.Request.IsHttps && (ctx.Connection.RemoteIpAddress is not { } ip || !IPAddress.IsLoopback(ip)))
    {
        ctx.Response.StatusCode = 403;
        return;
    }
    ctx.Response.Headers.CacheControl = "no-store";
    ctx.Response.Headers.XContentTypeOptions = "nosniff";
    // Requests over plain HTTP only reach this point from a proxy on this host.
    if (!local && HttpMethods.IsGet(ctx.Request.Method))
    {
        if (ctx.Request.Path == "/health")
        {
            await ctx.Response.WriteAsJsonAsync(new { status = "ready", version = typeof(Room).Assembly.GetName().Version?.ToString() });
            return;
        }
        if (!string.IsNullOrWhiteSpace(releasePath) &&
            ctx.Request.Path.Value is "/updates/release.json" or "/updates/Collivon-Setup-x64.msi" or "/updates/Atrium-Setup-x64.msi" or "/updates/Moarivyn-Setup-x64.msi")
        {
            var name = Path.GetFileName(ctx.Request.Path.Value);
            if (name != "release.json") name = "Collivon-Setup-x64.msi";
            ctx.Response.ContentType = name == "release.json" ? "application/json" : "application/octet-stream";
            await ctx.Response.SendFileAsync(Path.Combine(releasePath, name), ctx.RequestAborted);
            return;
        }
    }
    var web = !local && !embedded;
    if (web && await PhonePage.Serve(ctx)) return;
    var auth = ctx.Request.Headers.Authorization.ToString();
    if ((web ? !PhonePage.SameOrigin(ctx) : ctx.Request.Headers.ContainsKey("Origin")) ||
        (local ? !CryptographicOperations.FixedTimeEquals(secret, Encoding.UTF8.GetBytes(auth)) :
            ctx.Request.Path != "/account" && ctx.User.Identity?.IsAuthenticated != true))
    {
        ctx.Response.StatusCode = 401;
        return;
    }
    await next();
});
if (!local) app.MapPost("/account", (Credentials credentials, HttpContext context) =>
{
    var client = ClientAddress(context);
    // Limit guesses by address and account together, so nobody can lock out another person's sign-in.
    var guess = IPAddress.IsLoopback(client) || credentials.Name is not { Length: > 0 and <= 32 } name ? null : Network(client) + "|" + name.ToLowerInvariant();
    if (guess != null && !failures.AttemptAcquire(guess, 0).IsAcquired) return Results.StatusCode(429);
    if (accounts.Login(credentials, IPAddress.IsLoopback(client)) is Ticket ticket) return Results.Ok(ticket);
    if (guess != null) failures.AttemptAcquire(guess);
    return Results.Unauthorized();
}).RequireRateLimiting("login");
app.MapHub<TeamHub>("/team", options =>
{
    options.Transports = Microsoft.AspNetCore.Http.Connections.HttpTransportType.WebSockets;
    options.CloseOnAuthenticationExpiration = !local;
    options.ApplicationMaxBufferSize = 9 * 1024 * 1024;
    options.TransportSendTimeout = TimeSpan.FromSeconds(15);
});
var room = app.Services.GetRequiredService<Room>();
await app.StartAsync();
if (embedded && accounts.Dashboard(0,0).Accounts.Length == 0) Console.WriteLine("FIRST");
Console.WriteLine("READY " + app.Urls.First());
if (local || embedded) _ = Task.Run(async () => { await Console.In.ReadLineAsync(); app.Lifetime.StopApplication(); });
await app.WaitForShutdownAsync();
await room.StopAsync();
await app.DisposeAsync();
