using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Collivon.Collaboration;
using Microsoft.AspNetCore.SignalR.Client;
using Forms=System.Windows.Forms;

namespace Collivon;

public sealed class UnreadCount : IMultiValueConverter
{
    public object Convert(object[] values,Type targetType,object parameter,CultureInfo culture)
    {
        if(values[0] is string name && values[1] is Dictionary<string,int> counts && !(values[2] is RoomPrefs {Muted:{} muted} && muted.Contains(name)) && counts.TryGetValue(name,out var count))
            return count>99 ? "99+" : count.ToString(culture);
        return "";
    }
    public object[] ConvertBack(object value,Type[] types,object parameter,CultureInfo culture)=>throw new NotSupportedException();
}

public partial class TeamWindow
{
    Forms.NotifyIcon? notifications;
    string? acknowledged;
    void ToggleAlerts(object sender,RoutedEventArgs e)
    {
        if(MessengerSession==null) return;
        MessengerSession.Settings.Notifications=DesktopAlerts.IsChecked==true;
        if(DesktopAlerts.IsChecked!=true) { notifications?.Dispose(); notifications=null; }
    }

    void Alert()
    {
        if(IsActive || DesktopAlerts.IsChecked!=true || closed) return;
        try
        {
            notifications??=new Forms.NotifyIcon {Text="Collivon",Icon=System.Drawing.SystemIcons.Application,Visible=true};
            notifications.ShowBalloonTip(5000,"Collivon","새 비공개 대화 또는 멘션이 도착했습니다.",Forms.ToolTipIcon.Info);
        }
        catch(System.ComponentModel.Win32Exception) {Notice.Text="Windows 알림 설정을 확인하세요.";}
    }

    void SetUnread(string name,int count)
    {
        if(RoomList.Tag is not Dictionary<string,int> current || current.GetValueOrDefault(name)==count) return;
        var next=new Dictionary<string,int>(current);
        if(count>0) next[name]=count; else next.Remove(name);
        RoomList.Tag=next;
        CountHidden();
    }

    void Incoming(string name)
    {
        if(RoomList.Tag is Dictionary<string,int> current) SetUnread(name,current.GetValueOrDefault(name)+1);
    }

    async void ReadVisible()
    {
        if(RoomList.Tag==null || !IsActive || !Online || connecting || switching || closed || deleted ||
           ConversationTabs.SelectedIndex!=0 || thread!=null || FindChat.Text.Length>0 || spaceId==null ||
           posts.LastOrDefault() is not {Id:string id} last || last.Channel!=activeChannel || acknowledged==id) return;
        acknowledged=id;
        var origin=spaceId;
        try
        {
            if(await ConnectionHub.InvokeAsync<bool>("ReadThrough",origin,id) && origin==spaceId && posts.LastOrDefault()?.Id==id)
            {
                SetUnread(last.Channel,0);
                if(AttentionButton.Tag is >0) RefreshAttention();
            }
            else if(acknowledged==id) acknowledged=null;
        }
        catch(Exception) { if(acknowledged==id) acknowledged=null; }
    }

    async void SearchAll(object sender,RoutedEventArgs e)
    {
        CloseMenus();
        if(!Online || spaceId is not string origin) return;
        var channel=activeChannel;
        var query=new TextBox {Text=FindChat.Text,MaxLength=100};
        System.Windows.Automation.AutomationProperties.SetName(query,"현재 방 통합 검색어");
        var find=new Button {Content="검색",IsDefault=true,Style=(Style)FindResource("Accent")};
        var heading=new DockPanel {Margin=new(0,0,0,8)};
        DockPanel.SetDock(find,Dock.Right);
        heading.Children.Add(find);
        heading.Children.Add(query);
        var list=new ListBox {DisplayMemberPath="Label",Height=230};
        var detail=new TextBox {IsReadOnly=true,TextWrapping=TextWrapping.Wrap,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
        var status=new TextBlock {Text="대화 · 첨부 파일명 · 공동 파일 · 작업 보드 · 실행 기록",Margin=new(0,6,0,6)};
        var open=new Button {Content="파일 열기",Style=(Style)FindResource("Outline"),Visibility=Visibility.Collapsed};
        var save=new Button {Content="첨부 저장",Style=(Style)FindResource("Outline"),Visibility=Visibility.Collapsed};
        var preview=new Button {Content="미리보기",Style=(Style)FindResource("Outline"),Visibility=Visibility.Collapsed};
        var actions=new WrapPanel {Children={open,preview,save}};
        DockPanel.SetDock(actions,Dock.Bottom);
        foreach(var element in new UIElement[]{heading,list,status}) DockPanel.SetDock(element,Dock.Top);
        var dialog=new Window {Owner=this,Title="통합 검색 · "+RoomLabel.Text,Width=730,Height=610,
            Background = Background, Foreground = Foreground, FontFamily = FontFamily,WindowStartupLocation=WindowStartupLocation.CenterOwner,
            Content=new DockPanel {Margin=new(16),Children={heading,list,status,actions,detail}}};
        SearchHit[] hits=[];
        SearchHit? Selected()=>list.SelectedIndex>=0 && list.SelectedIndex<hits.Length?hits[list.SelectedIndex]:null;
        list.SelectionChanged+=(_,_)=>{
            var hit=Selected();
            detail.Text=hit?.Message?.Text??hit?.Detail??"";
            open.Visibility=hit?.Kind=="파일"?Visibility.Visible:Visibility.Collapsed;
            save.DataContext=preview.DataContext=hit?.Message;
            save.Visibility=hit?.Message?.File!=null?Visibility.Visible:Visibility.Collapsed;
            preview.Visibility=hit?.Message?.File?.Preview==true?Visibility.Visible:Visibility.Collapsed;
        };
        save.Click+=SaveAttachment;
        preview.Click+=PreviewAttachment;
        open.Click+=(_,_)=>{if(Selected() is {Kind:"파일"} hit && origin==spaceId && InSpace(channel)){
            dialog.Close();
            ShowStage("docs");
            Documents.SelectedItem=hit.Title;
        }};
        async Task Search()
        {
            if(!find.IsEnabled || query.Text.Trim()=="" || origin!=spaceId || !InSpace(channel)) return;
            find.IsEnabled=false;
            try
            {
                var results=await ConnectionHub.InvokeAsync<SearchHit[]>("SearchRoom",origin,query.Text.Trim());
                if(origin!=spaceId || !InSpace(channel)) return;
                list.ItemsSource=null;
                hits=results;
                list.ItemsSource=hits.Select(h=>new {Label=$"[{h.Kind}] {h.Title}   {TeamAssistant.Clip(h.Detail.ReplaceLineEndings(" "),80)}"}).ToArray();
                status.Text=$"결과 {results.Length}건 · 최근 대화 최대 100건, 전체 최대 500건";
                if(results.Length!=0) list.SelectedIndex=0;
            }
            catch(Exception ex){status.Text=ex.GetBaseException().Message;}
            finally {find.IsEnabled=true;}
        }
        find.Click+=async (_,_)=>await Search();
        dialog.Loaded+=async (_,_)=>{query.Focus();await Search();};
        dialog.ShowDialog();
    }
}
