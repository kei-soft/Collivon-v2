using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Windows;

namespace Collivon;

internal record Release(string Version, string Hash, string Signature)
{
    internal bool Verify(string publicKey)
    {
        if (string.IsNullOrEmpty(Signature) || Hash is not {Length:64} || !Hash.All(Uri.IsHexDigit) || !System.Version.TryParse(Version, out _)) return false;
        using var rsa = RSA.Create();
        rsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
        return rsa.KeySize >= 2048 && rsa.VerifyData(Encoding.UTF8.GetBytes($"{Version}|{Hash}"),
            Convert.FromBase64String(Signature), HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
    }

    internal bool Matches(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file)) == Hash;
    }

    internal static async Task<(Release Item, string Path)?> Download(Uri feed, string key, string home, Version current)
    {
        if (!feed.IsAbsoluteUri || feed.Scheme != "https" || feed.UserInfo != "") throw new IOException("HTTPS 배포 주소만 지원합니다.");
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            { MaxResponseContentBufferSize = 16384, Timeout = TimeSpan.FromSeconds(45) };
        var release = await client.GetFromJsonAsync<Release>(feed);
        if (release == null || !release.Verify(key)) throw new InvalidDataException("업데이트 서명을 확인할 수 없습니다.");
        if (System.Version.Parse(release.Version) <= current) return null;
        Directory.CreateDirectory(home);
        var path = System.IO.Path.Combine(home, release.Hash + ".msi");
        if (File.Exists(path) && release.Matches(path)) return (release,path);
        using var response = await client.GetAsync(new Uri(feed,"Collivon-Setup-x64.msi"), HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var partial = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            await using (var stream = await response.Content.ReadAsStreamAsync(timeout.Token))
            await using (var file = File.Open(partial,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                var buffer = new byte[81920];
                while (await stream.ReadAsync(buffer, timeout.Token) is var count && count > 0)
                {
                    if (file.Length + count > 100_000_000) throw new IOException("업데이트 크기를 확인하세요.");
                    await file.WriteAsync(buffer.AsMemory(0,count),timeout.Token);
                }
            }
            if (!release.Matches(partial)) throw new InvalidDataException("업데이트 파일을 확인할 수 없습니다.");
            File.Move(partial,path,true);
            return (release,path);
        }
        finally { File.Delete(partial); }
    }
}

public partial class MainWindow
{
    internal static async void CheckUpdates(object? sender, RoutedEventArgs e)
    {
        if (sender is not Window window) return;
        var key = Environment.GetEnvironmentVariable("COLLIVON_UPDATE_PUBLIC_KEY");
        if (string.IsNullOrWhiteSpace(key) ||
            !Uri.TryCreate(Environment.GetEnvironmentVariable("COLLIVON_UPDATE_FEED"), UriKind.Absolute, out var feed)
            || feed.Scheme != "https" || feed.UserInfo != "") return;
        try
        {
            var home = Path.Combine(Compatibility.DataHome, "Updates");
            if (await Release.Download(feed,key,home,typeof(App).Assembly.GetName().Version!) is not { } update) return;
            var (release, path) = update;
            if (!window.IsVisible || MessageBox.Show(window, $"Collivon {release.Version} 업데이트가 준비되었습니다. 앱을 닫을 때 설치할까요?",
                "Collivon", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            Application.Current.Exit += (_, _) =>
            {
                try
                {
                    if (release.Matches(path)) Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe"))
                        { UseShellExecute = false, ArgumentList = { "/i", path, "/passive", "/norestart" } });
                }
                catch (Exception ex) { MessageBox.Show(ex.Message, "업데이트 실패"); }
            };
        }
        catch (Exception ex) { if (window.IsVisible && window is MainWindow main) main.Alert("업데이트 확인 실패 · " + ex.Message); }
    }
}
