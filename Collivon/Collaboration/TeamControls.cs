using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Collivon.Collaboration;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Rendering;
using System.Windows.Media;
using Microsoft.AspNetCore.SignalR.Client;


namespace Collivon;

public partial class TeamWindow
{
    readonly List<Post> posts = [];
    string? thread;
    readonly Dictionary<string, Pointer> pointers = [];
    (string Name, int Revision, int Offset)? lastCursor;

    private void ShowAdmin(object sender, RoutedEventArgs e) => new AdminWindow(ConnectionHub) { Owner = this }.ShowDialog();

    private void AddPost(Post post)
    {
        if (!Channels.Items.Contains(post.Channel)) Channels.Items.Add(post.Channel);
        posts.Add(post);
        var mentioned=post.Text.Contains("@"+ChatName,StringComparison.OrdinalIgnoreCase) || Mentions.All(post,ChatName);
        if(typists.Remove(post.Author)) ShowTypists();
        if(post.Author!=ChatName && post.Channel==activeChannel)
        {
            Incoming(post.Channel);
            if((post.Channel.StartsWith("🔒") || mentioned) && !Muted(post.Channel)) Alert();
        }
        if (posts.Count > 2000) posts.RemoveAt(0);
        var direct = post.Channel.StartsWith("🔒", StringComparison.Ordinal) && (string?)Channels.SelectedItem != post.Channel;
        if (Login.Visibility == Visibility.Collapsed && post.Author != ChatName && !Muted(post.Channel) &&
            (direct || mentioned))
        {
            Notice.Text = direct ? $"비공개 대화 도착  ·  {post.Author}  ·  채널 목록에서 확인하세요." : $"멘션  ·  #{post.Channel}  ·  {post.Author}";
            if (Owner is MainWindow main) main.MentionAlert();
        }
        FilterPosts();
    }

    async void Earlier(object sender, RoutedEventArgs e)
    {
        if (!Online || posts.FirstOrDefault()?.Id is not string first) return;
        Older.IsEnabled = false;
        try
        {
            if (await LoadEarlier(first) is not { } count) return;
            FilterPosts();
            ChatScroll.ScrollToTop();
            Notice.Text = $"이전 대화 {count}건을 불러왔습니다.";
        }
        catch (Exception ex) { Notice.Text = ex.GetBaseException().Message; }
        finally { Older.IsEnabled = true; }
    }

    async Task<int?> LoadEarlier(string first)
    {
        var batch = await ConnectionHub.InvokeAsync<Post[]>("Earlier", first);
        if (posts.FirstOrDefault()?.Id != first) return null;
        posts.InsertRange(0, batch);
        foreach (var p in batch) if (!Channels.Items.Contains(p.Channel)) Channels.Items.Add(p.Channel);
        if (batch.Length < 100) Older.Visibility = Visibility.Collapsed;
        return batch.Length;
    }

    private void FilterPosts(bool keepPosition = false)
    {
        if (Chat == null) return;
        var parents = posts.Where(p => p.Parent != null).Select(p => p.Parent).ToHashSet();
        var visible = posts.Where(p => p.Channel == Channels.SelectedItem as string &&
            (thread == null || p.Id == thread || p.Parent == thread) &&
            // A deleted message stays only as the head of its replies.
            (!p.Deleted || FindChat.Text.Length == 0 && parents.Contains(p.Id)) &&
            (p.Text.Contains(FindChat.Text, StringComparison.OrdinalIgnoreCase) || p.Author.Contains(FindChat.Text, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (MessengerSession != null)
            foreach (var post in visible) post.Mine = IsMine(post);
        Chat.ItemsSource = visible;
        Back.Visibility = thread == null ? Visibility.Collapsed : Visibility.Visible;
        if (!keepPosition) ChatScroll.ScrollToEnd();
        ReadVisible();
    }

    private void AddChannel(object sender, RoutedEventArgs e)
    {
        var channel = Microsoft.VisualBasic.Interaction.InputBox("이름을 입력하면 팀원이 들어올 수 있는 공개 작업 공간이 만들어집니다.", "새 채널").Trim();
        if (!System.Text.RegularExpressions.Regex.IsMatch(channel, @"\A[\p{L}\p{N}_-]{1,32}\z")) return;
        SelectPublicChannel(channel);
    }

    internal void SelectPublicChannel(string channel)
    {
        if (!Channels.Items.Contains(channel))
        {
            creatingChannel = channel;
            Channels.Items.Add(channel);
        }
        Channels.SelectedItem = channel;
        creatingChannel = null;
        Message.Focus();
    }

    private void Mention(object sender, RoutedEventArgs e)
    {
        if (People.SelectedItem is not Member person) return;
        InsertMention(person.Name, Message.SelectionStart, Message.SelectionLength);
    }

    sealed record MentionChoice(string Name, bool Agent, string? Group = null)
    {
        public string Kind => Group ?? (Agent ? "AI 에이전트" : "사용자");
    }

    int mentionStart;
    void HideMentions(object sender, KeyboardFocusChangedEventArgs e) => MentionMenu.Visibility = Visibility.Collapsed;

    const int MessageLimit = 2000;
    bool FitsMessage(int added)
    {
        if (Message.Document.TextLength - Message.SelectionLength + added <= MessageLimit) return true;
        Notice.Text = "메시지는 2,000자까지 입력할 수 있습니다.";
        return false;
    }

    internal void InsertChatLine()
    {
        if (!FitsMessage(1)) return;
        var start = Message.SelectionStart;
        Message.SelectedText = "\n";
        Message.Select(start + 1, 0);
        Message.TextArea.Caret.BringCaretToView();
    }

    sealed class MentionColors(TeamWindow room) : DocumentColorizingTransformer
    {
        protected override void ColorizeLine(ICSharpCode.AvalonEdit.Document.DocumentLine line)
        {
            var text = CurrentContext.Document.GetText(line);
            if (!text.Contains('@')) return;
            var names = room.People.Items.Cast<Member>().Select(p => p.Name).Concat(providers).Concat(["channel", "here"])
                .OrderByDescending(n => n.Length).ToArray();
            var blue = (Brush)room.FindResource("MentionBlue");
            for (var i = 0; i < text.Length; i++)
            {
                if (text[i] != '@' || i > 0 && !char.IsWhiteSpace(text[i - 1])) continue;
                foreach (var name in names)
                {
                    var end = i + 1 + name.Length;
                    if (!text.AsSpan(i + 1).StartsWith(name, StringComparison.OrdinalIgnoreCase) ||
                        end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] is '_' or '-')) continue;
                    ChangeLinePart(line.Offset + i, line.Offset + end, part => part.TextRunProperties.SetForegroundBrush(blue));
                    i = end - 1;
                    break;
                }
            }
        }
    }

    void UpdateMentions()
    {
        if (MentionMenu == null) return;
        MentionMenu.Visibility = Visibility.Collapsed;
        if (!Message.IsKeyboardFocusWithin || Message.SelectionLength != 0 || !InSpace(activeChannel)) return;
        var before = Message.Text[..Math.Min(Message.CaretOffset, Message.Text.Length)];
        var at = before.LastIndexOf('@');
        if (at < 0 || before.Length - at > 33 || at > 0 && !char.IsWhiteSpace(before[at - 1])) return;
        var filter = before[(at + 1)..];
        var choices = People.Items.Cast<Member>().Where(m => m.Id != self && !(Practice != null && m.Name == "Codex"))
            .Select(m => new MentionChoice(m.Name, false)).ToList();
        if (AiTools.Visibility == Visibility.Visible && role != "viewer")
        {
            choices.Add(new("Codex", true));
            choices.Add(new("Claude", true));
        }
        if (!activeChannel.StartsWith("🔒", StringComparison.Ordinal))
        {
            choices.Add(new("channel", false, "팀 전체"));
            choices.Add(new("here", false, "접속 중인 팀원"));
        }
        var matches = choices.Where(c => c.Name.StartsWith(filter, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 0) return;
        mentionStart = at;
        MentionList.ItemsSource = matches;
        MentionList.SelectedIndex = 0;
        MentionMenu.Visibility = Visibility.Visible;
        MentionList.ScrollIntoView(matches[0]);
    }

    void MentionKey(object sender, KeyEventArgs e)
    {
        if (!MentionMenu.IsVisible || Keyboard.Modifiers != ModifierKeys.None) return;
        switch (e.Key)
        {
            case Key.Escape:
                MentionMenu.Visibility = Visibility.Collapsed;
                break;
            case Key.Up:
            case Key.Down:
                var count = MentionList.Items.Count;
                MentionList.SelectedIndex = (MentionList.SelectedIndex + count + (e.Key == Key.Up ? -1 : 1)) % count;
                MentionList.ScrollIntoView(MentionList.SelectedItem);
                break;
            case Key.Tab:
            case Key.Enter:
                if (MentionList.SelectedItem is MentionChoice choice) CompleteMention(choice);
                break;
            default: return;
        }
        e.Handled = true;
    }

    void PickMention(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(MentionList, e.OriginalSource as DependencyObject)
            is not ListBoxItem { Content: MentionChoice choice }) return;
        e.Handled = true;
        CompleteMention(choice);
    }

    void CompleteMention(MentionChoice choice)
    {
        var length = Message.CaretOffset - mentionStart;
        if (choice.Agent)
            SetAgent("@" + choice.Name + " ", Message.Text.Remove(mentionStart, length).TrimEnd());
        else
            InsertMention(choice.Name, mentionStart, length);
        MentionMenu.Visibility = Visibility.Collapsed;
    }

    void InsertMention(string name, int start, int length)
    {
        var text = "@" + name;
        if (start > 0 && !char.IsWhiteSpace(Message.Text[start - 1])) text = " " + text;
        // A user named Codex or Claude must not trigger a provider call.
        if (Message.Text[..start].Trim().Length == 0 && TeamAssistant.Provider(text + " ") != null) text += ",";
        if (start + length == Message.Text.Length || !char.IsWhiteSpace(Message.Text[start + length])) text += " ";
        if (Message.Text.Length - length + text.Length > MessageLimit) { Notice.Text = "메시지 길이를 줄여 주세요."; return; }
        Message.Select(start, length);
        Message.SelectedText = text;
        Message.Select(start + text.Length, 0);
        Message.TextArea.Caret.BringCaretToView();
        Message.Focus();
        MentionMenu.Visibility = Visibility.Collapsed;
    }

    readonly Dictionary<string,string> channelDrafts = [];
    private void ChannelChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Message == null) return;
        MentionMenu.Visibility = Visibility.Collapsed;
        if (e.RemovedItems.Count > 0 && e.RemovedItems[0] is string old)
            channelDrafts[old] = Message.Text;
        var name = Channels.SelectedItem as string ?? "";
        if (RoomInvite.Tag as string == name) RoomInvite.Visibility = Visibility.Collapsed;
        RoomLabel.Visibility = Visibility.Visible;
        RoomLabel.ToolTip = name == "general" ? "모든 팀원이 참여하는 기본 공개방입니다. 이 방의 메시지만 표시됩니다." : name;
        var suffix = name.LastIndexOf(" · ", StringComparison.Ordinal);
        RoomLabel.Text = name.StartsWith("🔒", StringComparison.Ordinal) && suffix > 0
            ? name[..suffix]
            : name == "general" ? "전체 대화" : "# " + name;
        ArrangeRooms();
        RoomList.SelectedItem = Channels.SelectedItem;
        Message.Text = channelDrafts.GetValueOrDefault(name, "");
        Message.Document.UndoStack.ClearAll();
        if (name != "" && name != activeChannel && !connecting) _ = ChangeSpace(name);
        CloseThread(sender, e);
    }
    private void SearchChat(object sender, TextChangedEventArgs e) => FilterPosts();
    private void CloseThread(object sender, RoutedEventArgs e) { thread = null; FindChat.Clear(); FilterPosts(); }
    private void Thread(object sender, RoutedEventArgs e)
    {
        var post = (Post)((Button)sender).DataContext;
        thread = post.Parent ?? post.Id;
        FindChat.Clear();
        FilterPosts();
        Message.Focus();
    }

    private async void SendCursor()
    {
        if (!Online || switching || current == null || current.Dirty) return;
        var point = (current.Base.Name, current.Base.Revision, Code.CaretOffset);
        if (lastCursor == point) return;
        lastCursor = point;
        await Request("Cursor", point.Name, point.Revision, point.CaretOffset);
    }

    private sealed class Carets(TeamWindow window) : IBackgroundRenderer
    {
        public KnownLayer Layer => KnownLayer.Selection;
        public void Draw(TextView view, DrawingContext context)
        {
            if (!view.VisualLinesValid || window.current is not { Dirty: false } draft) return;
            foreach (var pointer in window.pointers.Values)
            {
                if (pointer.File != draft.Base.Name || pointer.Revision != draft.Base.Revision ||
                    pointer.Offset < 0 || pointer.Offset > view.Document.TextLength) continue;
                var location = view.Document.GetLocation(pointer.Offset);
                if (view.GetVisualLine(location.Line) == null) continue;
                var point = view.GetVisualPosition(new TextViewPosition(location), VisualYPosition.LineTop) - view.ScrollOffset;
                context.DrawRectangle(Brushes.MediumSeaGreen, null, new Rect(point.X, point.Y, 2, view.DefaultLineHeight));
            }
        }
    }

    private void DrawCursors()
    {
        Code.TextArea.TextView.InvalidateLayer(KnownLayer.Selection);
        var lines = new List<string>();
        foreach (Member person in People.Items)
            if (pointers.TryGetValue(person.Id, out var p) && p.File == current?.Base.Name && p.Revision == current.Base.Revision)
                lines.Add($"{person.Name}   {p.Line}행 {p.Column}열");
        Locations.Text = string.Join("     ·     ", lines);
        Locations.ToolTip = Locations.Text;
        Locations.Visibility = lines.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RunnerChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Runner.SelectedIndex > 0 && Command.Text == "ls -la") Command.Clear();
        ShowEffort();
        RefreshStatus();
    }

    private async void AnswerAgent(object sender, RoutedEventArgs e)
    {
        if (job?.Pending is not { } pending) return;
        var content = new TextBox { Text = pending.Detail, TextWrapping = TextWrapping.Wrap, IsReadOnly = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 320 };
        var input = new TextBox { Visibility = pending.Question ? Visibility.Visible : Visibility.Collapsed, MaxLength = 4000 };
        var ok = new Button { Content = pending.Question ? "응답" : "한 번 허용", Style = (Style)FindResource("Accent") };
        var deny = new Button { Content = "거절", Style = (Style)FindResource("Outline") };
        var panel = new StackPanel { Margin = new Thickness(16), Children = { content, input, deny, ok } };
        var dialog = new Window { Owner = this, Title = pending.Title, Background=Background,Foreground=Foreground, Width = 620, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = panel };
        ok.Click += (_, _) => { if (!pending.Question || !string.IsNullOrWhiteSpace(input.Text)) dialog.DialogResult = true; };
        deny.Click += (_, _) => dialog.DialogResult = false;
        await Request("Answer", pending.Id, dialog.ShowDialog() == true ? input.Text : null);
    }
}
