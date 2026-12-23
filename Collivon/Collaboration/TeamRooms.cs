using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media.Animation;
using Collivon.Collaboration;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;

namespace Collivon;

public sealed class RoomMark : IMultiValueConverter
{
    public object Convert(object[] values,Type targetType,object parameter,CultureInfo culture) =>
        values[0] is string name && values[1] is RoomPrefs rooms ? (rooms.Pinned.Contains(name) ? "\uE718 " : "") +
            (rooms.Muted.Contains(name) ? "\uE74F " : "") + (rooms.Archived.Contains(name) ? "\uE7B8" : "") : "";
    public object[] ConvertBack(object value,Type[] types,object parameter,CultureInfo culture)=>throw new NotSupportedException();
}

// Room list settings, drafts, typing, message edits and links.
public partial class TeamWindow
{
    RoomPrefs? rooms;
    bool arranging, showArchived;
    bool Muted(string name) => rooms?.Muted.Contains(name) == true;
    bool IsMine(Post post) => post.Via == null && (post.Author == ChatName || previousNames.Contains(post.Author));

    void ShowRooms(RoomPrefs? next)
    {
        rooms = next;
        RoomList.DataContext = next;
        ArrangeRooms();
    }

    // Pinned rooms come first. Archived rooms stay hidden until asked for, except the open one.
    void ArrangeRooms()
    {
        var names = Channels.Items.Cast<string>().ToArray();
        bool Archived(string name) => rooms?.Archived.Contains(name) == true;
        var hidden = names.Count(Archived);
        ArchivedRooms.Visibility = hidden == 0 ? Visibility.Collapsed : Visibility.Visible;
        ArchivedRooms.Content = showArchived ? "보관한 방 숨기기" : $"보관한 방 {hidden}개 보기";
        var order = names.Where(n => !Archived(n) || showArchived || n == Channels.SelectedItem as string)
            .OrderBy(n => Archived(n) ? 2 : rooms?.Pinned.Contains(n) == true ? 0 : 1).ToArray();
        if (RoomList.ItemsSource is string[] shown && shown.SequenceEqual(order)) return;
        arranging = true;
        RoomList.ItemsSource = order;
        RoomList.SelectedItem = Channels.SelectedItem;
        arranging = false;
        CountHidden();
    }

    void ToggleArchived(object sender, RoutedEventArgs e) { showArchived = !showArchived; ArrangeRooms(); }

    string? menuRoom;
    void PickRoom(object sender, MouseButtonEventArgs e)
    {
        // A right click opens the menu without entering the room.
        menuRoom = (ItemsControl.ContainerFromElement(RoomList, e.OriginalSource as DependencyObject) as ListBoxItem)?.Content as string;
        e.Handled = true;
    }

    void RoomMenu(object sender, RoutedEventArgs e)
    {
        var menu = (ContextMenu)sender;
        FillRoomMenu(menu, menuRoom ?? RoomList.SelectedItem as string);
        menuRoom = null;
        if (menu.Items.Count == 0) menu.IsOpen = false;
    }

    void OpenRoomMenu(object sender, RoutedEventArgs e)
    {
        RoomOptions.Children.Clear();
        foreach (var (label, run) in RoomChoices(activeChannel))
        {
            var button = new Button { Content = label, Style = (Style)FindResource("MenuRow") };
            button.Click += (_, _) => { RoomPopup.IsOpen = false; run(); };
            RoomOptions.Children.Add(button);
        }
        RoomPopup.IsOpen = true;
    }

    void FillRoomMenu(ContextMenu menu, string? name)
    {
        menu.Items.Clear();
        foreach (var (label, run) in RoomChoices(name))
        {
            var item = new MenuItem { Header = label };
            item.Click += (_, _) => run();
            menu.Items.Add(item);
        }
    }

    IEnumerable<(string Label, Action Run)> RoomChoices(string? name)
    {
        if (name == null || rooms == null) yield break;
        Action Set(string setting, bool on) => async () => await Request("SetRoom", name, setting, on);
        var pinned = rooms.Pinned.Contains(name);
        var archived = rooms.Archived.Contains(name);
        yield return (pinned ? "고정 해제" : "앞에 고정", Set("pin", !pinned));
        yield return (Muted(name) ? "알림 켜기" : "알림 끄기", Set("mute", !Muted(name)));
        if (name != "general" && role != "viewer") yield return (archived ? "보관 해제 · 모든 멤버" : "방 보관 · 모든 멤버", Set("archive", !archived));
    }

    // Drafts follow the account, so they return after a restart or on another PC.
    readonly Dictionary<string, string> savedDrafts = [];
    DateTime draftChanged;
    bool savingDraft;

    void RememberDrafts(Dictionary<string, string>? drafts)
    {
        savedDrafts.Clear();
        if (drafts == null) return;
        foreach (var (name, text) in drafts)
        {
            savedDrafts[name] = text;
            // Text typed while offline is newer than the server copy.
            channelDrafts.TryAdd(name, text);
        }
    }

    internal bool DraftSaved(string name, string text) => savedDrafts.GetValueOrDefault(name) == text;
    internal string? RoomKey => roomId;

    (string Name, string Text)[] PendingDrafts()
    {
        if (rooms == null) return [];
        if (!switching && Channels.SelectedItem as string == activeChannel) channelDrafts[activeChannel] = Message.Text;
        return channelDrafts.Where(d => d.Value != savedDrafts.GetValueOrDefault(d.Key, "") && Channels.Items.Contains(d.Key))
            .Select(d => (d.Key, d.Value)).ToArray();
    }

    async void SaveDrafts()
    {
        if (savingDraft || !Online || deleted) return;
        var typing = DateTime.UtcNow - draftChanged < TimeSpan.FromSeconds(1);
        var next = PendingDrafts().Where(d => !typing || d.Name != activeChannel).ToArray();
        if (next.Length == 0) return;
        savingDraft = true;
        try { await SendDraft(next[0].Name, next[0].Text, default); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
        finally { savingDraft = false; }
    }

    async Task SendDraft(string name, string text, CancellationToken stop)
    {
        try { await ConnectionHub.InvokeAsync("SaveDraft", name, text, stop); }
        catch (HubException) { }
        savedDrafts[name] = text;
    }

    async Task FinishDrafts()
    {
        if (!Online || deleted) return;
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            foreach (var (name, text) in PendingDrafts()) await SendDraft(name, text, limit.Token);
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
    }

    readonly Dictionary<string, DateTime> typists = [];
    DateTime typingSent;

    async void TellTyping()
    {
        if (efforts == null || Message.Document.TextLength == 0 || !Message.IsKeyboardFocusWithin || !InSpace(activeChannel) ||
            Channels.SelectedItem as string != activeChannel || DateTime.UtcNow - typingSent < TimeSpan.FromSeconds(2.5)) return;
        typingSent = DateTime.UtcNow;
        try { await ConnectionHub.InvokeAsync("Typing"); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
    }

    void ShowTypists()
    {
        foreach (var name in typists.Where(t => t.Value < DateTime.UtcNow).Select(t => t.Key).ToArray()) typists.Remove(name);
        var names = typists.Keys.ToArray();
        TypingLine.Text = names.Length switch { 0 => "", 1 or 2 => string.Join(", ", names) + "님이 입력 중…", _ => "여러 명이 입력 중…" };
    }

    void MessageMenu(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Post { Id: { } id } post } button) return;
        var menu = new ContextMenu { PlacementTarget = button };
        void Add(string label, Action run)
        {
            var item = new MenuItem { Header = label };
            item.Click += (_, _) => run();
            menu.Items.Add(item);
        }
        if (efforts != null) Add("링크 복사", () => CopyLink(false, id));
        Add("내용 복사", () => MainWindow.CopyText(post.Text));
        if (efforts != null && IsMine(post))
        {
            if (post.File == null) Add("수정", () => EditMessage(post));
            Add("삭제", async () =>
            {
                if (Confirm("이 메시지를 삭제할까요? 모든 참여자의 화면에서 사라지며 되돌릴 수 없습니다.\n\n" + TeamAssistant.Clip(post.Text, 200)))
                    await Request("EditMessage", id, null);
            });
        }
        menu.IsOpen = true;
    }

    async void EditMessage(Post post)
    {
        var text = new TextBox { Text = post.Text, MaxLength = MessageLimit, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 90, MaxHeight = 300,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        System.Windows.Automation.AutomationProperties.SetName(text, "수정할 내용");
        var save = new Button { Content = "저장", Style = (Style)FindResource("Accent"), Margin = new Thickness(0, 12, 0, 0) };
        var dialog = new Window { Owner = this, Title = "메시지 수정", Width = 460, SizeToContent = SizeToContent.Height, Background = Background, Foreground = Foreground, FontFamily = FontFamily,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = new StackPanel { Margin = new Thickness(18), Children = { text, save } } };
        save.Click += (_, _) => { if (!string.IsNullOrWhiteSpace(text.Text)) dialog.DialogResult = true; };
        dialog.Loaded += (_, _) => { text.Focus(); text.CaretIndex = text.Text.Length; };
        if (dialog.ShowDialog() == true && text.Text.Trim() != post.Text) await Request("EditMessage", post.Id, text.Text.Trim().ReplaceLineEndings("\n"));
    }

    void CopyLink(bool run, string id)
    {
        if (roomId == null) return;
        MainWindow.CopyText(new TeamLink(roomId, run, id).ToString());
        Notice.Text = "링크를 복사했습니다. 채팅에 붙여 넣으면 팀원이 ‘링크 열기’로 이동할 수 있습니다.";
    }

    async void FollowLink(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Post post } || TeamLink.Find(post.Text) is not { } link || !Online) return;
        if (!link.Team.Equals(roomId, StringComparison.OrdinalIgnoreCase)) { Notice.Text = "다른 팀의 링크입니다."; return; }
        try { await GoTo(await ConnectionHub.InvokeAsync<Place>("Locate", link.Run, link.Id)); }
        catch (Exception ex) { Notice.Text = ex.GetBaseException().Message; }
    }

    async Task<bool> GoTo(Place place)
    {
        if (activeChannel != place.Channel)
        {
            AddPrivate(place.Channel);
            Channels.SelectedItem = place.Channel;
            for (var i = 0; i < 200 && !InSpace(place.Channel); i++)
            {
                await Task.Delay(50);
                if (closed || !Online || !switching && activeChannel != place.Channel) return false;
            }
            if (!InSpace(place.Channel)) return false;
        }
        if (place.Run != null) ShowRuns(null, place.Run);
        if (place.Message == null) return true;
        ConversationTabs.SelectedIndex = 0;
        // The server keeps at most 2,000 messages in a room.
        for (var i = 0; i < 20 && posts.All(p => p.Id != place.Message) && posts.FirstOrDefault()?.Id is { } first; i++)
            if (await LoadEarlier(first) is null or 0 || !InSpace(place.Channel)) break;
        if (!InSpace(place.Channel) || posts.FirstOrDefault(p => p.Id == place.Message) is not { } post) { Notice.Text = "메시지를 찾을 수 없습니다."; return false; }
        thread = null;
        FindChat.Clear();
        FilterPosts();
        await Dispatcher.InvokeAsync(() =>
        {
            if (Chat.ItemContainerGenerator.ContainerFromItem(post) is not FrameworkElement row) return;
            row.BringIntoView();
            row.BeginAnimation(OpacityProperty, new DoubleAnimation(0.25, 1, TimeSpan.FromSeconds(1.2)));
        }, System.Windows.Threading.DispatcherPriority.ContextIdle);
        return true;
    }
}
