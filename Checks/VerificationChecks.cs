using System.IO;
using Collivon;
using Collivon.Collaboration;
using Microsoft.AspNetCore.SignalR.Client;

internal static class VerificationChecks
{
    internal static Page[] Wpf(bool broken) =>
    [
        new("LogViewer/LogViewer.csproj",0,"""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>WinExe</OutputType><TargetFramework>net10.0-windows</TargetFramework><UseWPF>true</UseWPF></PropertyGroup></Project>"""),
        new("LogViewer/App.xaml",0,"""<Application x:Class="LogViewer.App" xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" StartupUri="Window.xaml"/>"""),
        new("LogViewer/Window.xaml",0,broken ? "<Window>" : """<Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"><TextBlock Text="LogViewer"/></Window>"""),
        new("LogViewer/Filter.cs",0,"public static class Filter { public static bool Error(string s) => s.Contains(\"ERR\"); }"),
        new("Tests/SmokeTests.csproj",0,"""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><Compile Include="../LogViewer/Filter.cs"/></ItemGroup></Project>"""),
        new("Tests/Program.cs",0,"if (!Filter.Error(\"ERR\") || Filter.Error(\"ok\")) return 1; System.Console.WriteLine(\"FILTER PASS\"); return 0;")
    ];

    static async Task Repair(string address, string key, bool live, System.Net.HttpListener api)
    {
        var window = new TeamWindow { ShowInTaskbar = false, WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        window.Show();
        try
        {
            window.Endpoint.Text = address;
            window.Secret.Password = key;
            window.Nickname.Text = "Developer";
            await window.Connect(false);
            if (!window.Workspace.IsEnabled) throw new Exception(window.Notice.Text);
            if (live)
            {
                await window.AskTeam(new("Codex","@Codex /수정 간단한 WPF LogViewer를 만들어줘. XAML에 로그 입력창과 오류만 보기 버튼을 넣고 오류 필터 로직을 테스트해줘.","general",null,
                    [new("notes.md",1,"")],"",1,null,Auto:true,Permit:Environment.GetEnvironmentVariable("COLLIVON_CHECK_PERSONAL_CODEX") == "1" ? TeamConnection.CentaurPermit(address) : null));
                var generated = window.cards.Values.SingleOrDefault();
                Console.WriteLine($"Generated: {generated?.Detail} / {window.Notice.Text}");
                if (generated == null || !generated.Detail.Split('\n')[0].EndsWith("검증 · 통과") ||
                    (await window.ConnectionHub.InvokeAsync<RunInfo[]>("Runs")).FirstOrDefault()?.Status != "완료") throw new Exception("generation failed");
                var files = await window.ConnectionHub.InvokeAsync<Page[]>("Changes",generated.Id,generated.Version);
                if (!files.Any(p => p.Name.EndsWith(".xaml")) || !files.Any(p => p.Name.EndsWith("SmokeTests.csproj")))
                    throw new Exception("missing WPF or tests");
                Console.WriteLine("PASS generated WPF project from empty room");
                return;
            }
            var threads = new HashSet<string>();
            var pending = window.AskTeam(new("Codex","@Codex /수정 WPF LogViewer 빌드 오류를 수정하세요. 기존 필터 테스트는 유지하세요.","general",null,
                [new("notes.md",1,"")],"",1,null,Auto:true));
            await CentaurChecks.Serve(api,threads,false,"SmokeTests.csproj",System.Text.Json.JsonSerializer.Serialize(new { summary="WPF sample",runtime="dotnet",files=Wpf(true) }));
            await CentaurChecks.Serve(api,threads,false,"MC3000",System.Text.Json.JsonSerializer.Serialize(new {summary="XAML fix",files=new[]{Wpf(false)[2]}}));
            await pending;
            var runs = await window.ConnectionHub.InvokeAsync<RunInfo[]>("Runs");
            var card = window.cards.Values.SingleOrDefault();
            Console.WriteLine($"Repair calls {threads.Count-1}, {card?.Detail} / {window.Notice.Text}");
            if (threads.Count != 2 || runs.FirstOrDefault()?.Output.Contains("FILTER PASS") != true ||
                card?.Files != 6 || !card.Detail.Contains("통과")) throw new Exception("repair failed");
            Console.WriteLine("PASS fixture repair");
        }
        finally { window.Close(); }
    }

    internal static async Task Run(bool live)
    {
        using var api = new System.Net.HttpListener();
        if (!live) CentaurChecks.Setup(api);
        var home = Directory.CreateTempSubdirectory();
        var (server,address,key) = await TeamConnection.Host(home.FullName);
        try
        {
            if (live)
            {
                await Repair(address,key,true,api);
                return;
            }
            var preview=WindowsPreview.Prepare(home.FullName,Wpf(false),"LogViewer/LogViewer.csproj");
            var config=System.Xml.Linq.XElement.Load(preview);
            if(config.Element("Networking")?.Value!="Disable" || config.Element("ClipboardRedirection")?.Value!="Disable" ||
                config.Descendants("ReadOnly").Count(e=>e.Value=="true")!=2 ||
                !File.Exists(Path.Combine(Path.GetDirectoryName(preview)!,"input/src/LogViewer/Window.xaml"))) throw new Exception("preview isolation");
            try {WindowsPreview.Prepare(home.FullName,[new("../bad.html",1,"")],"../bad.html");throw new Exception("unsafe path");} catch(IOException){}
            Console.WriteLine("PASS Windows Sandbox project layout, mapping and path validation");
            await Repair(address,key,false,api);
            await using var hub = TeamConnection.Create(address,key);
            await hub.StartAsync();
            var welcome = await hub.InvokeAsync<Welcome>("Join","QA");
            var versions = welcome.Pages.ToDictionary(p => p.Name,p => p.Revision);
            async Task Verify(Page[] files, bool expected, string marker)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                await foreach (var r in hub.StreamAsync<RunInfo>("Verify","general",versions,files,"auto",timeout.Token))
                {
                    Console.WriteLine($"{r.ShellImage} {r.Status} {r.Output}");
                    if ((r.Status == "완료") != expected || !r.Output.Contains(marker)) throw new Exception("unexpected verification result");
                    return;
                }
                throw new Exception("no result");
            }
            await Verify([new("SmokeTests.java",0,"public class SmokeTests { public static void main(String[] args){ assert 2+3==5; System.out.println(\"JAVA PASS\"); } }")],true,"JAVA PASS");
            await Verify([new("sum_test.go",0,"package demo\nimport \"testing\"\nfunc TestSum(t *testing.T) { if 2+3!=5 { t.Fatal() } }")],true,"--- PASS:");
            await Verify([new("lib.rs",0,"#[test] fn sum(){assert_eq!(2+3,5);}")],true,"1 passed");
            await Verify([new("SmokeTests.cpp",0,"#include <cassert>\n#include <iostream>\nint main(){assert(2+3==5);std::cout<<\"CPP PASS\";}")],true,"CPP PASS");
            await Verify([new("sum.test.ts",0,"const sum:number=2+3; if(sum!==5) throw Error();")],true,"# pass 1");
            await Verify([new("lib.rs",0,"fn main(){}")],false,"0 passed");
            await Verify([new("requirements.txt",0,"packaging==25.0"),new("test_pkg.py",0,"import unittest, packaging\nclass T(unittest.TestCase):\n def test_version(self): self.assertEqual(packaging.__version__,'25.0')")],true,"Ran 1 test");
            await Verify([new("package.json",0,"{\"dependencies\":{\"dayjs\":\"1.11.13\"}}"),new("date.test.js",0,"require('node:test')('date',()=>require('assert').equal(require('dayjs')('2020-01-01').year(),2020))")],true,"# pass 1");
            await Verify([new("SmokeTests.csproj",0,"<Project Sdk='Microsoft.NET.Sdk'><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup><ItemGroup><PackageReference Include='Newtonsoft.Json' Version='13.0.3'/></ItemGroup></Project>"),
                new("Program.cs",0,"System.Console.WriteLine(Newtonsoft.Json.JsonConvert.SerializeObject(new[]{1,2}));")],true,"[1,2]");
            Console.WriteLine("PASS offline pip npm NuGet");
            await Verify(Wpf(true),false,"error");
            await Verify(Wpf(false),true,"FILTER PASS");
            await Verify([new("test_empty.py",0,"")],false,"Ran 0 tests");
            await Verify([new("test_sum.py",0,"import unittest\nclass Test(unittest.TestCase):\n def test_sum(self): self.assertEqual(2+3,5)")],true,"Ran 1 test");
            await Verify([new("sum.test.js",0,"require('node:test')('sum',()=>require('assert').equal(2+3,5))")],true,"# pass 1");
            try
            {
                await foreach (var _ in hub.StreamAsync<RunInfo>("Verify","other",versions,Wpf(false),"dotnet")) { }
                throw new Exception("wrong channel accepted");
            }
            catch (Microsoft.AspNetCore.SignalR.HubException) { }
            await hub.InvokeAsync<Page[]>("Sync",(object)new Page[]{new("notes.md",1,"concurrent change")});
            var moved = await hub.InvokeAsync<WorkCard>("CheckedProposal","general",versions,new WorkCard(0,0,"stale","QA","검토"),Wpf(false));
            if (moved.Files == 0 || !moved.Detail.Contains("다시 검증")) throw new Exception("moved snapshot must keep the proposal with a warning");
            var done=new TaskCompletionSource<RunInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            hub.On<RunInfo>("Run",r=>{if(r.Status!="실행 중") done.TrySetResult(r);});
            await hub.InvokeAsync<Page[]>("Sync",(object)new Page[]{new("test_demo.py",0,"import unittest\nclass Test(unittest.TestCase):\n def test_ok(self): self.assertTrue(True)")});
            var current=new Dictionary<string,int>{{"notes.md",2},{"test_demo.py",1}};
            try {await hub.InvokeAsync("VerifyProject","wrong",current,"test_demo.py");throw new Exception("wrong room");}
            catch(Microsoft.AspNetCore.SignalR.HubException){}
            await hub.InvokeAsync("VerifyProject",welcome.SpaceId,current,"notes.md");
            if((await done.Task.WaitAsync(TimeSpan.FromSeconds(20))).Status!="완료") throw new Exception("project verification");
            Console.WriteLine("PASS project auto detection without AI");
            Console.WriteLine("PASS channel and revision guards");
            Console.WriteLine("PASS actual WPF XAML build, portable smoke tests, Python and Node");
        }
        finally { await TeamConnection.Stop(server); TestHome.Delete(home); }
    }
}
