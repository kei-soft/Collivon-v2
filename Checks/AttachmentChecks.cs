using System.IO;
using System.Text;
using Collivon;
using Collivon.Collaboration;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Windows.Data.Pdf;

internal static class AttachmentChecks
{
    static byte[] SamplePdf()
    {
        string[] parts=["<< /Type /Catalog /Pages 2 0 R >>","<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 400] /Resources << >> >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 300] /Resources << >> >>"];
        var doc="%PDF-1.4\n";
        var table="xref\n0 5\n0000000000 65535 f \n";
        for(int i=0;i<parts.Length;i++)
        {
            table+=$"{doc.Length:D10} 00000 n \n";
            doc+=$"{i+1} 0 obj\n{parts[i]}\nendobj\n";
        }
        return Encoding.ASCII.GetBytes(doc+table+$"trailer\n<< /Size 5 /Root 1 0 R >>\nstartxref\n{doc.Length}\n%%EOF\n");
    }

    public static async Task Run()
    {
        using var source=new MemoryStream(SamplePdf()).AsRandomAccessStream();
        var pdf=await PdfDocument.LoadFromStreamAsync(source);
        var portrait=await TeamWindow.PdfPreview(pdf,0);
        var landscape=await TeamWindow.PdfPreview(pdf,1);
        Console.WriteLine($"PDF {portrait.PixelWidth}×{portrait.PixelHeight}, {landscape.PixelWidth}×{landscape.PixelHeight}");
        if(pdf.PageCount!=2 || portrait.PixelHeight is <1000 or >1800 || landscape.PixelWidth is <1000 or >1800 ||
            portrait.PixelWidth>=portrait.PixelHeight || landscape.PixelHeight>=landscape.PixelWidth) throw new Exception("PDF render");
        Console.WriteLine("PASS two-page Windows PDF and image decoding");
        var dir=Directory.CreateTempSubdirectory("Collivon-attachments");
        var (server,url,key)=await TeamConnection.Host(dir.FullName,accounts:true);
        try
        {
            async Task<HubConnection> Login(string name,string? invite)
            {
                var token=await TeamConnection.Login(url,new(name,"test-password-123",invite));
                var client=TeamConnection.Create(url,token);
                await client.StartAsync();
                return client;
            }
            await using var a=await Login("보낸사람",key);
            await a.InvokeAsync<Welcome>("Join","보낸사람");
            await using var b=await Login("받는사람",await a.InvokeAsync<string>("Invite","editor"));
            await using var c=await Login("다른사람",await a.InvokeAsync<string>("Invite","viewer"));
            var guest=await b.InvokeAsync<Welcome>("Join","받는사람");
            var other=await c.InvokeAsync<Welcome>("Join","다른사람");
            await Reject(c.InvokeAsync("UploadFile",other.SpaceId,"abc.txt",new byte[]{1},(string?)null));
            var dm=await a.InvokeAsync<string>("PrivateChat","첨부",new[]{guest.Self});
            var opened=new TaskCompletionSource<Welcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            a.On<Welcome>("Space",s=>opened.TrySetResult(s));
            await a.InvokeAsync("OpenSpace",dm);
            await b.InvokeAsync("OpenSpace",dm);
            var scope=(await opened.Task.WaitAsync(TimeSpan.FromSeconds(6))).SpaceId!;
            async Task Reject(Task task)
            {
                try {await task;throw new Exception("unexpected access");}catch(HubException){}
            }
            foreach(var bad in new[]{"../bad","C:bad","CON.txt","bad\u202Eexe"})
                await Reject(a.InvokeAsync("UploadFile",scope,bad,new byte[]{1},(string?)null));
            await Reject(a.InvokeAsync("UploadFile",scope,"empty",Array.Empty<byte>(),(string?)null));
            await Reject(a.InvokeAsync("UploadFile",scope,"huge",new byte[SharedFile.Limit+1],(string?)null));
            var received=new TaskCompletionSource<Post>(TaskCreationOptions.RunContinuationsAsynchronously);
            b.On<Post>("Chat",p=>received.TrySetResult(p));
            string? parent=null;
            foreach(var name in new[]{"문서.docx","표.xlsx","sample.pdf","최대 크기.bin"})
            {
                var data=name.EndsWith(".pdf")?SamplePdf():name.EndsWith(".bin")?new byte[SharedFile.Limit]:
                    Office.Write("안녕하세요",name.EndsWith(".xlsx"));
                received=new(TaskCreationOptions.RunContinuationsAsynchronously);
                await a.InvokeAsync("UploadFile",scope,name,data,parent);
                var msg=await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
                if(msg.File?.Name!=name || msg.Parent!=parent) throw new Exception("metadata");
                var copy=await b.InvokeAsync<byte[]>("DownloadFile",scope,msg.Id);
                if(!copy.SequenceEqual(data)) throw new Exception("content");
                if(name.EndsWith(".docx") || name.EndsWith(".xlsx"))
                    if(Office.Read(new MemoryStream(copy),name.EndsWith(".xlsx"))!="안녕하세요") throw new Exception("office preview");
                await Reject(c.InvokeAsync<byte[]>("DownloadFile",scope,msg.Id));
                await Reject(c.InvokeAsync<byte[]>("DownloadFile",other.SpaceId,msg.Id));
                parent??=msg.Id;
            }
            var found=await b.InvokeAsync<SearchHit[]>("SearchRoom",scope,"문서");
            if(found.Single().Kind!="첨부") throw new Exception("attachment search");
            await Reject(c.InvokeAsync<SearchHit[]>("SearchRoom",scope,"문서"));
            if((await c.InvokeAsync<SearchHit[]>("SearchRoom",other.SpaceId,"문서")).Length!=0) throw new Exception("search leak");
            await b.InvokeAsync("OpenSpace","general");
            await Reject(b.InvokeAsync<byte[]>("DownloadFile",scope,parent));
            await b.InvokeAsync("OpenSpace",dm);
            if((await b.InvokeAsync<Post[]>("Earlier",(string?)null)).Count(p=>p.File!=null)!=4)
                throw new Exception("history missing");
            await b.DisposeAsync();
            await using(var again=await Login("받는사람",null))
            {
                var state=await again.InvokeAsync<Welcome>("Join","받는사람");
                if(state.Unread?.GetValueOrDefault(dm)!=4 || other.Unread?.ContainsKey(dm)==true) throw new Exception("unread count");
                await again.InvokeAsync("OpenSpace",dm);
                var messages=await again.InvokeAsync<Post[]>("Earlier",(string?)null);
                if(!await again.InvokeAsync<bool>("ReadThrough",scope,messages.Last().Id)) throw new Exception("read");
                await again.InvokeAsync<bool>("ReadThrough",scope,messages.First().Id);
            }
            await using(var fresh=await Login("받는사람",null))
            {
                var state=await fresh.InvokeAsync<Welcome>("Join","받는사람");
                if(state.Unread!.ContainsKey(dm)) throw new Exception("read position not saved");
            }
            var admin=new AdminWindow(a) { ShowInTaskbar=false,WindowStartupLocation=System.Windows.WindowStartupLocation.Manual,Left=-20000,Top=-20000 };
            admin.Show();
            admin.ClusterTab.IsSelected=true;
            admin.ReadCluster.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            for(var i=0;i<400 && (!admin.ReadCluster.IsEnabled || admin.LimitUser.Items.Count==0);i++) await Task.Delay(50);
            if(admin.LimitUser.Items.Count!=3 || !admin.ReadCluster.IsEnabled) throw new Exception("admin limits or cluster");
            var stats=admin.ClusterInfo.Text;
            if(stats.Contains("Filesystem") && !stats.Contains("파일 시스템")) throw new Exception("K3s encoding");
            Program.Render(admin,"cluster");
            admin.Close();
            Console.WriteLine("K3s metrics present: "+(stats.Contains("CPU(cores)") && stats.Contains("Filesystem")));
            var backup=Path.Combine(dir.FullName,"backups",await a.InvokeAsync<string>("Backup"));
            var blobs=Directory.GetFiles(Path.Combine(backup,"objects"));
            if(blobs.Length!=4) throw new Exception("backup blobs");
            var destination=Path.Combine(dir.FullName,"restored");
            var tool=new System.Diagnostics.ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"Server","Collivon.Team.exe"))
            {
                UseShellExecute=false,CreateNoWindow=true,ArgumentList={"--restore",backup,destination}
            };
            var bytes=File.ReadAllBytes(blobs[0]);
            foreach(var corrupt in new[]{true,false})
            {
                bytes[0]^=1;
                File.WriteAllBytes(blobs[0],bytes);
                using var process=System.Diagnostics.Process.Start(tool)!;
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                if((process.ExitCode==0)==corrupt || Directory.Exists(destination)==corrupt) throw new Exception("restore integrity");
            }
            Console.WriteLine("PASS MinIO backup, tamper rejection and restore");
            Console.WriteLine("PASS private room search and persistent unread count");
            Console.WriteLine("PASS MinIO attachments, Office previews, 5 MiB boundary, history, threads, cross-room and outsider guards");
        }
        finally {await TeamConnection.Stop(server);TestHome.Delete(dir);}
    }
}
