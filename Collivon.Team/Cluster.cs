using System.Diagnostics;

namespace Collivon.Collaboration;

internal static class Cluster
{
    public static async Task<string> Read(CancellationToken stop)
    {
        if(!Centaur.Local) return "서버가 로컬 WSL Centaur에 연결되어 있지 않습니다.";
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        var start=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"wsl.exe"))
        {
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,
            StandardOutputEncoding=System.Text.Encoding.UTF8,
            ArgumentList={"-d","Ubuntu","--exec","sh","-c","""
                echo 'Centaur Pods'
                k3s kubectl -n centaur --request-timeout=4s get pods || echo 'Pod 상태 조회 실패'
                echo
                k3s kubectl -n centaur --request-timeout=4s top pod || echo 'CPU 및 메모리 지표 미제공'
                echo
                echo 'WSL · K3s 파일 시스템'
                df -h /var/lib/rancher/k3s || echo '디스크 조회 실패'
                """}
        };
        start.Environment.Remove("COLLIVON_CENTAUR_WSL");
        using var process=Process.Start(start)!;
        var output=process.StandardOutput.ReadToEndAsync();
        process.BeginErrorReadLine();
        try
        {
            await process.WaitForExitAsync(limit.Token);
            var text=await output;
            if(process.ExitCode!=0 || text.Length==0) return "WSL Ubuntu 연결 실패";
            text="Collivon 종료 Pod 자동 정리 · "+PodCleanup.Status+"\n\n"+text;
            return text.Length>60000 ? text[..60000]+"\n표시 범위 초과" : text;
        }
        catch(OperationCanceledException)
        {
            if(!process.HasExited) process.Kill(true);
            return "K3s 조회 시간 초과";
        }
    }
}
