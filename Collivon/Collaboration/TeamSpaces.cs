using System.Windows;
using Collivon.Collaboration;
using Microsoft.AspNetCore.SignalR.Client;

namespace Collivon;

public partial class TeamWindow
{
    string activeChannel = "general";
    bool switching, deleted;
    string? creatingChannel;
    async void DeleteCurrentRoom(object sender, RoutedEventArgs e)
    {
        CloseMenus();
        var name = activeChannel;
        if (!InSpace(name) || name == "general") return;
        if (board != null || drafts.Values.Any(d => d.Dirty) || question != null || job?.Status == "실행 중")
        {
            Notice.Text = "보드를 닫고 문서 저장과 AI·샌드박스 작업을 마친 뒤 삭제하세요.";
            return;
        }
        if (!Confirm($"‘{RoomLabel.Text}’ 방을 삭제할까요?\n\n모든 멤버의 대화, 공동 문서, 작업 보드와 실행 기록이 삭제됩니다. 앱에서 되돌릴 수 없습니다.") || !InSpace(name)) return;
        DeleteRoom.IsEnabled = false;
        try { await Request("DeleteSpace", name); }
        finally { DeleteRoom.IsEnabled = true; }
    }

    void SpaceDeleted(string name)
    {
        if (questions.Remove(name, out var pending)) pending.Cancel();
        if (RoomInvite.Tag as string == name)
        {
            RoomInvite.Visibility = Visibility.Collapsed;
            RoomInvite.Tag = null;
        }
        if (activeChannel == name)
        {
            deleted = true;
            DeleteRoom.Visibility = Visibility.Collapsed;
            board?.Close();
            shared = null;
            Code.IsReadOnly = true;
            if (drafts.Values.Any(d => d.Dirty))
            {
                Notice.Text = "삭제된 방입니다. 미전송 수정은 사본 저장 후 다른 방으로 이동하세요.";
                return;
            }
            Channels.SelectedItem = "general";
        }
        if (activeChannel != name) ForgetRoom(name);
    }

    void ForgetRoom(string name)
    {
        SetUnread(name,0);
        Channels.Items.Remove(name);
        channelDrafts.Remove(name);
        savedDrafts.Remove(name);
    }
    Member[] onlineMembers = [];
    internal bool InSpace(string name) => !deleted && !switching && activeChannel == name && Online;

    async Task ChangeSpace(string name)
    {
        if (deleted && drafts.Values.Any(d => d.Dirty) && !Confirm("삭제된 방의 미전송 수정 내용을 버리고 이동할까요?"))
        {
            Channels.SelectedItem = activeChannel;
            return;
        }
        if (switching || !Online || (!deleted && drafts.Values.Any(d => d.Dirty)) || board != null)
        {
            Channels.SelectedItem = activeChannel;
            Notice.Text = board != null ? "작업 보드를 닫은 뒤 방을 이동하세요." :
                !Online ? "연결을 복구한 뒤 방을 이동하세요." : "문서 동기화를 마친 뒤 방을 이동하세요.";
            Flush();
            return;
        }
        switching = true;
        Workspace.IsEnabled = BoardButton.IsEnabled = false;
        Notice.Text = "방의 문서와 작업을 불러오는 중…";
        var client = ConnectionHub;
        var create = creatingChannel == name;
        try { await client.InvokeAsync(create ? "CreateChannel" : "OpenSpace", name); }
        catch (Exception ex)
        {
            if (client != hub || closed) return;
            switching = false;
            Channels.SelectedItem = activeChannel;
            Workspace.IsEnabled = BoardButton.IsEnabled = true;
            if (create) ForgetRoom(name);
            Notice.Text = ex.GetBaseException().Message;
        }
    }

    void EnterSpace(Welcome snapshot)
    {
        if (snapshot.Channel == null) return;
        var previous = activeChannel;
        var removed = deleted;
        deleted = false;
        activeChannel = snapshot.Channel;
        if (removed) ForgetRoom(previous);
        Code.IsReadOnly = role == "viewer";
        current = null;
        Documents.Items.Clear();
        drafts.Clear();
        failed.Clear();
        linked = null;
        shared = null;
        lastAnswer = null;
        Share.Content = "현재 세션 응답 공유";
        Command.Text = "ls -la";
        Command.IsUndoEnabled = false;
        Command.IsUndoEnabled = true;
        LoadSpace(snapshot, null);
        switching = false;
        Workspace.IsEnabled = BoardButton.IsEnabled = true;
        Notice.Text = activeChannel.StartsWith("🔒", StringComparison.Ordinal)
            ? "초대된 멤버만 이 방의 대화와 작업을 볼 수 있습니다."
            : "공개 채널입니다. 팀원 누구나 이 방에 들어올 수 있습니다.";
        if (removed) Notice.Text = "방이 삭제되어 다른 방으로 이동했습니다.";
        Message.Focus();
        ReadVisible();
    }

    string? spaceId;
    void LoadSpace(Welcome snapshot, string? document)
    {
        spaceId=snapshot.SpaceId;
        agentRooms = snapshot.ChatAgents != null;
        chatAgents = snapshot.ChatAgents ?? [];
        AskPanel.Tag = null;
        stagedRun = null;
        ShowStage(snapshot.Run?.Status is "실행 중" or "응답 대기" || snapshot.Run?.CardId is > 0 and var id && snapshot.Board?.Any(c => c.Id == id && c.Files > 0) == true ? "work" : "chat");
        AgentMenu.Visibility = agentRooms && role != "viewer" ? Visibility.Visible : Visibility.Collapsed;
        DeleteRoom.Visibility = snapshot.CanDeleteSpace ? Visibility.Visible : Visibility.Collapsed;
        StopQuestion.Visibility = question == null ? Visibility.Collapsed : Visibility.Visible;
        LiveSummary.Text = LiveStatus.Text = "";
        posts.Clear();
        posts.AddRange(snapshot.Posts);
        typists.Clear();
        ShowTypists();
        efforts = snapshot.Efforts;
        ShowQueue(snapshot.Suggestions);
        Older.Visibility = posts.Count == 100 ? Visibility.Visible : Visibility.Collapsed;
        FilterPosts();
        image = snapshot.Image;
        Runner.ItemsSource = new[] { "Shell" }.Concat(snapshot.Agents).ToArray();
        Runner.SelectedIndex = 0;
        pointers.Clear();
        lastCursor = null;
        Members(snapshot.Roster);
        cards.Clear();
        foreach (var card in snapshot.Board ?? []) cards.Add(card.Id, card);
        foreach (var page in snapshot.Pages) Receive(page);
        ShowReviews(snapshot.Reviews??[]);
        if (document != null && Documents.Items.Contains(document)) Documents.SelectedItem = document;
        if (Documents.SelectedIndex < 0) Documents.SelectedIndex = 0;
        streams.Clear();
        foreach (var feed in snapshot.Feeds) streams[feed.Id] = feed;
        ShowRun(snapshot.Run);
        ShowStreams();
        Code.Document.UndoStack.ClearAll();
        BoardButton.IsEnabled = true;
    }
}
