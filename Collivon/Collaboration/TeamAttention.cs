using System.Windows;
using System.Windows.Controls;
using Collivon.Collaboration;
using Microsoft.AspNetCore.SignalR.Client;

namespace Collivon;

public partial class TeamWindow
{
    int attentionRequest;

    // Counts what needs a response. Ordinary unread messages stay in the room list.
    async void RefreshAttention()
    {
        if(AttentionButton.Visibility!=Visibility.Visible || !Online) return;
        var request=++attentionRequest;
        await Task.Delay(400);
        if(request!=attentionRequest || !Online || closed) return;
        try { CountAttention(await ConnectionHub.InvokeAsync<ActivityItem[]>("Attention")); }
        catch(Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
    }

    void CountAttention(ActivityItem[] items)
    {
        var count=items.Count(i=>i.Attention);
        AttentionButton.Tag=count;
        AttentionButton.Content=count==0 ? "확인할 일" : $"확인할 일  {count}";
        AttentionButton.FontWeight=count==0 ? FontWeights.Normal : FontWeights.Bold;
    }

    async void ShowAttention(object sender,RoutedEventArgs e)
    {
        if(!Online) return;
        var filter=new ComboBox {Width=130,ItemsSource=new[]{"받은 항목","안 읽음","완료","전체"},SelectedIndex=0};
        System.Windows.Automation.AutomationProperties.SetName(filter,"확인할 일 필터");
        var read=new Button {Content="모두 읽음",Style=(Style)FindResource("Outline")};
        var heading=new DockPanel {Margin=new(0,0,0,8),LastChildFill=false};
        DockPanel.SetDock(read,Dock.Right);
        heading.Children.Add(read);
        heading.Children.Add(filter);
        var open=new Button {Content="방 열기",IsDefault=true,Style=(Style)FindResource("Accent"),HorizontalAlignment=HorizontalAlignment.Right,Margin=new(0,8,0,0)};
        var status=new TextBlock {Margin=new(0,6,0,6),TextWrapping=TextWrapping.Wrap};
        var detail=new TextBox {IsReadOnly=true,TextWrapping=TextWrapping.Wrap,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,Height=120};
        var list=new ListBox {DisplayMemberPath="Label"};
        System.Windows.Automation.AutomationProperties.SetName(list,"확인할 일");
        DockPanel.SetDock(heading,Dock.Top);
        foreach(var element in new UIElement[]{open,detail,status}) DockPanel.SetDock(element,Dock.Bottom);
        var dialog=new Window {Owner=this,Title="확인할 일",Width=700,Height=570,
            Background = Background, Foreground = Foreground, FontFamily = FontFamily,WindowStartupLocation=WindowStartupLocation.CenterOwner,
            Content=new DockPanel {Margin=new(16),Children={heading,open,detail,status,list}}};
        ActivityItem[] items=[],shown=[];
        ActivityItem? Selected()=>list.SelectedIndex>=0 && list.SelectedIndex<shown.Length ? shown[list.SelectedIndex] : null;
        void Show()
        {
            // Items that need a response stay on top, whatever the filter.
            shown=items.Where(i=>i.Attention || filter.SelectedIndex switch
                {0=>i.Kind!="작업 완료",1=>i.Unread,2=>i.Kind=="작업 완료",_=>true}).OrderByDescending(i=>i.Attention).ToArray();
            list.ItemsSource=shown.Select(i=>new {Label=(i.Attention?"❗ ":i.Unread?"● ":"    ")+
                $"[{i.Kind}] {(i.Channel=="general"?"전체 대화":i.Channel)} · {i.Author} · {i.Time.ToLocalTime():MM-dd HH:mm}   {TeamAssistant.Clip(i.Text.ReplaceLineEndings(" "),70)}"}).ToArray();
            status.Text=shown.Length==0 ? "표시할 항목이 없습니다." : $"응답 필요 {items.Count(i=>i.Attention)}건 · 안 읽음 {items.Count(i=>i.Unread)}건 · 최근 100건까지 표시";
            if(shown.Length>0) list.SelectedIndex=0;
        }
        async Task Load()
        {
            try { items=await ConnectionHub.InvokeAsync<ActivityItem[]>("Attention"); CountAttention(items); Show(); }
            catch(Exception ex) { status.Text=ex.GetBaseException().Message; }
        }
        list.SelectionChanged+=(_,_)=>{detail.Text=Selected()?.Text ?? "";open.IsEnabled=Selected()!=null;};
        filter.SelectionChanged+=(_,_)=>Show();
        open.Click+=(_,_)=>{
            if(Selected() is not {} item) return;
            dialog.Close();
            Channels.SelectedItem=item.Channel;
        };
        list.MouseDoubleClick+=(_,_)=>{ if(Selected()!=null) open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); };
        read.Click+=async (_,_)=>{
            read.IsEnabled=false;
            if(await Request("ReadAll"))
            {
                if(RoomList.Tag!=null) RoomList.Tag=new Dictionary<string,int>();
                await Load();
            }
            read.IsEnabled=true;
        };
        dialog.Loaded+=async (_,_)=>await Load();
        dialog.ShowDialog();
    }
}
