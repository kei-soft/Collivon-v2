using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Collivon.Collaboration;

namespace Collivon;

internal static class WindowsPreview
{
    internal static string Prepare(string parent,Page[] files,string entry)
    {
        var web=entry.EndsWith(".html",StringComparison.OrdinalIgnoreCase);
        if(!files.Any(p=>p.Name==entry) || !web && !entry.EndsWith(".csproj",StringComparison.OrdinalIgnoreCase))
            throw new IOException("실행할 .csproj 또는 .html 파일을 선택하세요.");
        var sdk=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"dotnet");
        var kit=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"CollivonDb","web-kit-1");
        var aspnet=!web && files.Single(p=>p.Name==entry).Text.Contains("Microsoft.NET.Sdk.Web",StringComparison.OrdinalIgnoreCase);
        var vite=web && File.Exists(Path.Combine(kit,"packages.tar"));
        if(web && !vite && files.Any(p=>Path.GetExtension(p.Name) is ".jsx" or ".tsx" or ".vue" or ".ts"))
            throw new IOException("React·Vue 미리보기에는 Prepare-WebPreview.ps1 실행이 필요합니다.");
        if(!web && !File.Exists(Path.Combine(sdk,"dotnet.exe"))) throw new IOException(".NET SDK가 필요합니다.");
        foreach(var file in files)
            foreach(var part in file.Name.Split('/'))
                if(!Regex.IsMatch(part,@"\A[\p{L}\p{N}_][\p{L}\p{N}_. -]*\z") || part.EndsWith('.') || part.EndsWith(' ') ||
                    Regex.IsMatch(part,@"^(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³]) *(\.|$)",RegexOptions.IgnoreCase))
                    throw new IOException("Windows에서 사용할 수 없는 파일 이름입니다.");
        var root=Directory.CreateDirectory(Path.Combine(parent,"Collivon-"+Guid.NewGuid().ToString("N")));
        var input=root.CreateSubdirectory("input");
        var src=input.CreateSubdirectory("src");
        foreach(var file in files)
        {
            var path=Path.Combine(src.FullName,file.Name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var writer=new StreamWriter(File.Open(path,FileMode.CreateNew,FileAccess.Write));
            writer.Write(file.Text);
        }
        File.WriteAllText(Path.Combine(input.FullName,"entry.txt"),entry);
        static XElement Map(string from,string to)=>new("MappedFolder",new XElement("HostFolder",from),
            new XElement("SandboxFolder",to),new XElement("ReadOnly","true"));
        const string start=@"powershell.exe -NoProfile -NoExit -Command ""$ErrorActionPreference='Stop'; Copy-Item -LiteralPath C:\Input\src -Destination C:\Work -Recurse; Set-Location C:\Work; $entry=Get-Content -LiteralPath C:\Input\entry.txt -Raw -Encoding UTF8; ";
        if(vite) File.WriteAllText(Path.Combine(input.FullName,"serve.mjs"),"""
            import { createServer } from 'vite'
            import vue from '@vitejs/plugin-vue'
            import react from '@vitejs/plugin-react'
            import { readFileSync } from 'node:fs'
            import { spawn } from 'node:child_process'
            const server=await createServer({configFile:false,plugins:[vue(),react()],server:{host:'127.0.0.1',port:5173,strictPort:true}})
            await server.listen()
            const url='http://127.0.0.1:5173/'+encodeURI(readFileSync('C:/Input/entry.txt','utf8'))
            console.log(url)
            spawn('explorer.exe',[url])
            """);
        var command=start+(vite ? @"tar.exe -xf C:\WebKit\packages.tar; if($LASTEXITCODE){throw 'Web kit extraction failed'}; Copy-Item C:\Input\serve.mjs C:\Work\.collivon.mjs; C:\WebKit\node.exe C:\Work\.collivon.mjs" :
            web ? @"Start-Process -FilePath (Join-Path C:\Work $entry)" :
            @"$env:DOTNET_ROOT='C:\Sdk'; $env:PATH='C:\Sdk;'+$env:PATH; $env:DOTNET_CLI_TELEMETRY_OPTOUT='1'; $env:DOTNET_GENERATE_ASPNET_CERTIFICATE='false'; C:\Sdk\dotnet.exe build $entry -p:NuGetAudit=false; if($LASTEXITCODE -eq 0){ "+(aspnet ?
                @"$env:ASPNETCORE_URLS='http://127.0.0.1:5180'; Start-Job {for($i=0;$i -lt 60;$i++){try{$c=New-Object Net.Sockets.TcpClient('127.0.0.1',5180); $c.Close(); Start-Process 'http://127.0.0.1:5180';break}catch{Start-Sleep -Seconds 1}}} | Out-Null; " : "")+
                @"C:\Sdk\dotnet.exe run --no-build --no-restore --no-launch-profile --project $entry }")+'"';
        var config=new XElement("Configuration",new XElement("Networking","Disable"),new XElement("VGpu","Disable"),
            new XElement("ClipboardRedirection","Disable"),new XElement("AudioInput","Disable"),new XElement("VideoInput","Disable"),
            new XElement("MappedFolders",Map(input.FullName,@"C:\Input"),web?(vite?Map(kit,@"C:\WebKit"):null):Map(sdk,@"C:\Sdk")),
            new XElement("LogonCommand",new XElement("Command",command)));
        var pathWsb=Path.Combine(root.FullName,"Collivon.wsb");
        config.Save(pathWsb);
        return pathWsb;
    }

    internal static void Open(string path)
    {
        var exe=Path.Combine(Environment.SystemDirectory,"WindowsSandbox.exe");
        if(!File.Exists(exe)) throw new IOException("이 PC에서 Windows Sandbox 기능을 먼저 활성화하세요.");
        using var app=Process.Start(new ProcessStartInfo(exe){UseShellExecute=false,ArgumentList={path}});
    }
}
