using System.Net;
using System.Text.RegularExpressions;

namespace Collivon.Collaboration;

// Serves the phone page from the team server itself, so it needs no separate host or cross-origin access.
internal static class PhonePage
{
    static readonly Dictionary<string, (string Type, byte[] Bytes)> files = new[]
    {
        ("/", "index.html", "text/html; charset=utf-8"), ("/app.js", "app.js", "text/javascript; charset=utf-8"),
        ("/app.css", "app.css", "text/css; charset=utf-8"), ("/icon.svg", "icon.svg", "image/svg+xml"), ("/icon.png", "icon.png", "image/png"),
        ("/manifest.webmanifest", "manifest.webmanifest", "application/manifest+json; charset=utf-8")
    }.ToDictionary(f => f.Item1, f => (f.Item3, Read(f.Item2)));

    static byte[] Read(string name)
    {
        using var source = typeof(PhonePage).Assembly.GetManifestResourceStream("web/" + name)!;
        using var copy = new MemoryStream();
        source.CopyTo(copy);
        return copy.ToArray();
    }

    public static async Task<bool> Serve(HttpContext context)
    {
        if (!HttpMethods.IsGet(context.Request.Method) || !files.TryGetValue(context.Request.Path.Value ?? "", out var file)) return false;
        var headers = context.Response.Headers;
        // Older Safari does not count wss: as 'self'.
        var host = context.Request.Host.Value ?? "";
        var socket = Regex.IsMatch(host, @"\A[A-Za-z0-9.-]+(:\d+)?\z") ? " wss://" + host : "";
        headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self'; manifest-src 'self'; " +
            $"connect-src 'self'{socket}; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
        headers["Referrer-Policy"] = "no-referrer";
        headers.XFrameOptions = "DENY";
        context.Response.ContentType = file.Type;
        await context.Response.Body.WriteAsync(file.Bytes, context.RequestAborted);
        return true;
    }

    // Browsers send Origin with every WebSocket. Accept only the page this server served.
    public static bool SameOrigin(HttpContext context)
    {
        var request = context.Request;
        if (!request.Headers.TryGetValue("Origin", out var value)) return true;
        if (!Uri.TryCreate(value.ToString(), UriKind.Absolute, out var origin)) return false;
        var local = context.Connection.RemoteIpAddress is { } ip && IPAddress.IsLoopback(ip);
        var host = request.Host;
        if (local && request.Headers["X-Forwarded-Host"].ToString() is { Length: > 0 } forwarded) host = new(forwarded.Split(',')[^1].Trim());
        if (!origin.Host.Equals(host.Host, StringComparison.OrdinalIgnoreCase) || (host.Port is { } port ? port != origin.Port : !origin.IsDefaultPort)) return false;
        // Plain HTTP is only for a browser on this PC. The name check stops other sites that resolve to this address.
        return origin.Scheme == Uri.UriSchemeHttps || origin.Scheme == Uri.UriSchemeHttp && local && origin.IsLoopback &&
            !request.Headers.ContainsKey("X-Forwarded-For");
    }
}
