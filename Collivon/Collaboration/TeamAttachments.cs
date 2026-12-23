using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Collivon.Collaboration;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Win32;
using Windows.Data.Pdf;
using Windows.Storage.Streams;

namespace Collivon;

public partial class TeamWindow
{
    bool attaching;

    async void PickAttachments(object sender,RoutedEventArgs e)
    {
        var origin=spaceId;
        var parent=thread;
        var picker=new OpenFileDialog {Title="첨부할 파일 선택",Multiselect=true};
        if(picker.ShowDialog(this)==true) await SendFiles(picker.FileNames,origin,parent);
    }

    void FileDrag(object sender,DragEventArgs e)
    {
        if(!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Effects=CanEdit && !attaching ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled=true;
    }

    async void FileDrop(object sender,DragEventArgs e)
    {
        if(e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
        e.Handled=true;
        await SendFiles(files,spaceId,thread);
    }

    async Task SendFiles(string[] files,string? origin,string? parent)
    {
        if(attaching || origin==null || !CanEdit || origin!=spaceId) return;
        attaching=true;
        RefreshStatus();
        int sent=0;
        try
        {
            if(files.Length is <1 or >10) throw new IOException("한 번에 1~10개 파일을 선택하세요.");
            var selected=files.Select(f=>new FileInfo(f)).ToArray();
            foreach(var file in selected)
                if(!file.Exists || file.Length is <=0 or >SharedFile.Limit || !SharedFile.ValidName(file.Name) ||
                    file.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException($"파일 이름, 링크 또는 크기를 확인하세요 · {file.Name} (최대 5 MiB)");
            if(!Confirm($"{RoomLabel.Text}{(parent==null?"":" 답글")}에 다음 파일을 전송할까요?\n\n"+
                string.Join("\n",selected.Select(f=>$"{f.Name}   ({f.Length:N0} B)"))+"\n\n이 방 참여자가 열고 저장할 수 있습니다.")) return;
            foreach(var file in selected)
            {
                if(origin!=spaceId || !CanEdit || thread!=parent) throw new IOException("대화 대상이 변경되었습니다.");
                Notice.Text=$"첨부 중 {sent+1}/{files.Length} · {file.Name}";
                await using var stream=new FileStream(file.FullName,FileMode.Open,FileAccess.Read,FileShare.Read,81920,true);
                if(stream.Length!=file.Length) throw new IOException("파일 크기가 변경되었습니다.");
                var data=new byte[checked((int)file.Length)];
                await stream.ReadExactlyAsync(data);
                if(origin!=spaceId || !CanEdit || thread!=parent) throw new IOException("대화 대상이 변경되었습니다.");
                await ConnectionHub.InvokeAsync("UploadFile",origin,file.Name,data,parent);
                sent++;
            }
            Notice.Text=$"{sent}개 파일을 전송했습니다.";
        }
        catch(Exception ex){Notice.Text=$"{sent}개 전송 후 중단 · {ex.GetBaseException().Message}";}
        finally {attaching=false;RefreshStatus();}
    }

    async Task<byte[]> Fetch(Post post,string origin)
    {
        if(post.Channel!=activeChannel || post.File is not { } file || !SharedFile.ValidName(file.Name) ||
           file.Size is <=0 or >SharedFile.Limit) throw new IOException("첨부 정보를 확인하세요.");
        Notice.Text="첨부 불러오는 중 · "+file.Name;
        var bytes=await ConnectionHub.InvokeAsync<byte[]>("DownloadFile",origin,post.Id);
        if(spaceId!=origin || !InSpace(post.Channel) || bytes.Length!=file.Size || SharedFile.Digest(bytes)!=file.Hash)
            throw new IOException("방 또는 파일 정보가 달라졌습니다.");
        Notice.Text="";
        return bytes;
    }

    async void SaveAttachment(object sender,RoutedEventArgs e)
    {
        if(sender is not Button {DataContext:Post {File:{ } file} post} || spaceId is not string origin) return;
        try
        {
            var bytes=await Fetch(post,origin);
            var save=new SaveFileDialog {FileName=file.Name,Title="새 파일로 저장",OverwritePrompt=false};
            if(save.ShowDialog(Window.GetWindow((Button)sender)??this)!=true || origin!=spaceId) return;
            if(!SharedFile.ValidName(Path.GetFileName(save.FileName)) || save.FileName.IndexOf(':',2)>=0)
                throw new IOException("올바른 저장 경로를 선택하세요.");
            await using(var output=File.Open(save.FileName,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                await output.WriteAsync(bytes);
            try
            {
                await File.WriteAllTextAsync(save.FileName+":Zone.Identifier","[ZoneTransfer]\r\nZoneId=3\r\n");
                Notice.Text="저장했습니다 · "+save.FileName;
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or NotSupportedException)
            { Notice.Text="파일은 저장했지만 출처 표시를 지원하지 않는 위치입니다. 열기 전에 확인하세요."; }
        }
        catch(Exception ex){Notice.Text="저장 실패 · "+ex.GetBaseException().Message;}
    }

    internal static BitmapSource DecodePreview(Stream stream)
    {
        var frame=BitmapDecoder.Create(stream,BitmapCreateOptions.DelayCreation,BitmapCacheOption.None).Frames[0];
        if((long)frame.PixelWidth*frame.PixelHeight>40_000_000) throw new IOException("이미지 해상도가 너무 큽니다.");
        stream.Position=0;
        var image=new BitmapImage();
        image.BeginInit();
        image.CacheOption=BitmapCacheOption.OnLoad;
        image.StreamSource=stream;
        if(frame.PixelWidth>=frame.PixelHeight) image.DecodePixelWidth=Math.Min(frame.PixelWidth,1800);
        else image.DecodePixelHeight=Math.Min(frame.PixelHeight,1800);
        image.EndInit();
        image.Freeze();
        return image;
    }

    internal static async Task<BitmapSource> PdfPreview(PdfDocument pdf,uint index)
    {
        using var page=pdf.GetPage(index);
        using var output=new InMemoryRandomAccessStream();
        var scale=1600/Math.Max(page.Size.Width,page.Size.Height);
        await page.RenderToStreamAsync(output,new PdfPageRenderOptions {
            DestinationWidth=(uint)Math.Max(1,page.Size.Width*scale),DestinationHeight=(uint)Math.Max(1,page.Size.Height*scale)});
        output.Seek(0);
        using var stream=output.AsStreamForRead();
        return DecodePreview(stream);
    }

    async void PreviewAttachment(object sender,RoutedEventArgs e)
    {
        if(sender is not Button {DataContext:Post {File:{Preview:true} file} post} || spaceId is not string origin) return;
        try
        {
            var bytes=await Fetch(post,origin);
            var panel=new DockPanel {Margin=new Thickness(18),Background=Background};
            var header=new DockPanel {Margin=new Thickness(0,0,0,14)};
            var save=new Button {Content="파일 저장",Style=(Style)FindResource("Outline"),DataContext=post};
            save.Click+=SaveAttachment;
            DockPanel.SetDock(save,Dock.Right);
            header.Children.Add(save);
            var type=Path.GetExtension(file.Name).ToLowerInvariant() switch
            {
                ".docx"=>"Word 본문", ".xlsx"=>"Excel 첫 시트", ".pdf"=>"PDF",
                _=>Path.GetExtension(file.Name).TrimStart('.').ToUpperInvariant()
            };
            header.Children.Add(new StackPanel {Children={
                new TextBlock {Text=file.Name,FontSize=18,FontWeight=FontWeights.SemiBold,TextTrimming=TextTrimming.CharacterEllipsis},
                new TextBlock {Text=$"{type}  ·  {file.Size:N0} B  ·  {post.Author}",Style=(Style)FindResource("Caption")}}});
            DockPanel.SetDock(header,Dock.Top);
            panel.Children.Add(header);
            var dialog=new Window {Owner=Window.GetWindow((Button)sender)??this,Title="미리보기 · "+file.Name,Content=panel,Width=850,Height=680,
                Background = Background, Foreground = Foreground, FontFamily = FontFamily,WindowStartupLocation=WindowStartupLocation.CenterOwner};
            using var input=new MemoryStream(bytes,false);
            var ext=Path.GetExtension(file.Name).ToLowerInvariant();
            if(ext is ".docx" or ".xlsx" or ".txt" or ".md" or ".csv" or ".log")
            {
                var text=await Task.Run(()=>ext is ".docx" or ".xlsx" ? Office.Read(input,ext==".xlsx") : TextFile.Decode(bytes));
                dialog.Title+=(ext==".xlsx"?" · 첫 시트":ext==".docx"?" · 본문":"");
                panel.Children.Add(new TextBox {IsReadOnly=true,Text=TeamAssistant.Clip(text,200000),FontSize=15,Padding=new Thickness(16),
                    VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Auto,
                    TextWrapping=ext==".docx"?TextWrapping.Wrap:TextWrapping.NoWrap});
            }
            else
            {
                var image=new Image {Stretch=Stretch.Uniform};
                if(ext==".pdf")
                {
                    using var source=input.AsRandomAccessStream();
                    var pdf=await PdfDocument.LoadFromStreamAsync(source);
                    var previous=new Button {Content="이전",Style=(Style)FindResource("Outline")};
                    var next=new Button {Content="다음",Style=(Style)FindResource("Outline")};
                    var count=new TextBlock {VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(12,0,12,0)};
                    var bar=new StackPanel {Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Center,
                        Children={previous,count,next}};
                    DockPanel.SetDock(bar,Dock.Bottom);
                    panel.Children.Add(bar);
                    uint index=0;
                    async Task Move(uint to)
                    {
                        previous.IsEnabled=next.IsEnabled=false;
                        try {image.Source=await PdfPreview(pdf,to);index=to;count.Text=$"{index+1} / {pdf.PageCount}";}
                        catch(Exception){count.Text="페이지를 표시할 수 없습니다.";}
                        finally {previous.IsEnabled=index>0;next.IsEnabled=index+1<pdf.PageCount;}
                    }
                    previous.Click+=async (_,_)=>await Move(index-1);
                    next.Click+=async (_,_)=>await Move(index+1);
                    panel.Children.Add(image);
                    await Move(0);
                    if(origin==spaceId && InSpace(post.Channel)){Notice.Text=""; dialog.ShowDialog();}
                    return;
                }
                image.Source=await Task.Run(()=>DecodePreview(input));
                panel.Children.Add(image);
            }
            if(origin==spaceId && InSpace(post.Channel)){Notice.Text=""; dialog.ShowDialog();}
        }
        catch(Exception ex){Notice.Text="미리보기 실패 · "+ex.GetBaseException().Message;}
    }
}
