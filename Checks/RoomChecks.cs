using System.IO;
using System.Windows;
using System.Windows.Controls;
using Collivon;
using Collivon.Collaboration;
using Microsoft.AspNetCore.SignalR.Client;

// Message edits, links, typing, room settings, cross-room lists and the suggestion queue in the real window.
internal static class RoomChecks
{
    static void Expect(bool ok, string name) { if (!ok) throw new Exception("Rooms: " + name); }
    static void Click(Button button)
    {
        Expect(button.IsEnabled, button.Name + " disabled");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
    static void Shot(Window window, string name) => Program.Render(window, Path.Combine(AppContext.BaseDirectory, name));
    static IEnumerable<T> Inside<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var next in Inside<T>(child)) yield return next;
        }
    }

    public static async Task Run(TeamWindow lead, TeamWindow second, TeamWindow third, Func<TeamWindow, string, Task> select, Func<Func<bool>, Task> until)
    {
        const string room = "점검";
        // A modal window blocks the click that opened it, so its steps run beside it.
        async Task Dialog(string title, Action open, Func<Window, Task> steps)
        {
            Exception? error = null;
            async Task Follow()
            {
                Window? window = null;
                await until(() => (window = Application.Current.Windows.Cast<Window>().FirstOrDefault(w => w.IsVisible && w.Title.StartsWith(title))) != null);
                try { await steps(window!); }
                catch (Exception e) { error = e; }
                finally { if (window!.IsVisible) window.Close(); }
            }
            var follow = Follow();
            open();
            await follow;
            if (error != null) throw error;
        }
        Button Named(Window window, string text) => Inside<Button>(window).Single(b => b.Content as string == text);
        Post[] Shown(TeamWindow w) => w.Chat.Items.Cast<Post>().ToArray();

        lead.SelectPublicChannel(room);
        await until(() => lead.InSpace(room) && second.Channels.Items.Contains(room));
        await select(second, room);

        await second.ConnectionHub.InvokeAsync("Typing");
        await until(() => lead.TypingLine.Text.Contains(second.ChatName));
        Expect(third.TypingLine.Text == "", "typing leaked");

        lead.Message.Text = "일정은 12월 24일입니다.";
        Click(lead.SendChat);
        await until(() => Shown(second).Length == 1);
        var first = Shown(second)[0];
        await lead.ConnectionHub.InvokeAsync("EditMessage", first.Id, "일정은 12월 26일입니다.");
        await until(() => Shown(second)[0] is { Body: "일정은 12월 26일입니다." } p && p.Stamp.Contains("수정됨"));
        await second.ConnectionHub.InvokeAsync("PostMessage", "확인했습니다.", room, first.Id);
        await lead.ConnectionHub.InvokeAsync("PostMessage", "잘못 보낸 글", room, null);
        await until(() => Shown(second).Length == 3);
        await lead.ConnectionHub.InvokeAsync("EditMessage", Shown(second)[2].Id, null);
        await until(() => Shown(second).Length == 2);
        await lead.ConnectionHub.InvokeAsync("PostMessage", new TeamLink(lead.RoomKey!, false, first.Id!).ToString(), "general", null);
        await until(() => Shown(third).Any(p => p.HasLink));
        third.UpdateLayout();
        Shot(third, "link");
        var follow = Inside<Button>(third.Chat).Single(b => b.Content as string == "링크 열기" && b.IsVisible);
        Click(follow);
        await until(() => third.InSpace(room) && Shown(third).Any(p => p.Id == first.Id));
        await lead.ConnectionHub.InvokeAsync("EditMessage", first.Id, null);
        await until(() => Shown(third)[0] is { Deleted: true, Body: "삭제된 메시지입니다." } && Shown(third).Length == 2);
        await Task.Delay(1400);
        Shot(third, "message-actions");
        Console.WriteLine("PASS: typing, edit, delete and message link");

        await lead.ConnectionHub.InvokeAsync("SetRoom", room, "pin", true);
        await lead.ConnectionHub.InvokeAsync("SetRoom", room, "mute", true);
        await until(() => (string)lead.RoomList.Items[0]! == room);
        Shot(lead, "room-pinned");
        Expect((string)second.RoomList.Items[0]! != room, "pin leaked");
        await lead.ConnectionHub.InvokeAsync("SetRoom", room, "pin", false);
        await lead.ConnectionHub.InvokeAsync("SetRoom", room, "mute", false);
        await second.ConnectionHub.InvokeAsync("SetRoom", room, "archive", true);
        await until(() => second.ArchivedRooms.IsVisible && lead.ArchivedRooms.IsVisible);
        Expect(second.RoomList.Items.Contains(room), "open archived room hidden");
        await select(second, "general");
        Expect(!second.RoomList.Items.Contains(room) && second.Channels.Items.Contains(room), "archived room visible");
        Click(second.ArchivedRooms);
        Expect(second.RoomList.Items.Contains(room), "archived rooms toggle");
        Click(second.ArchivedRooms);
        await lead.ConnectionHub.InvokeAsync("PostMessage", "다시 시작합니다.", room, null);
        await until(() => second.RoomList.Items.Contains(room) && !second.ArchivedRooms.IsVisible);
        Console.WriteLine("PASS: pin, mute, archive and automatic return");

        lead.Message.Text = "나중에 보낼 글";
        await select(lead, "general");
        Expect(lead.Message.Text == "", "draft moved to another room");
        await select(lead, room);
        Expect(lead.Message.Text == "나중에 보낼 글", "draft lost");
        await until(() => lead.DraftSaved(room, "나중에 보낼 글"));
        lead.Message.Clear();

        await lead.AddPage("점검표.md", "- 항목");
        await select(third, "general");
        await Dialog("파일", () => third.ShowFiles(third, new()), async w =>
        {
            var list = Inside<ListBox>(w).Single();
            await until(() => list.Items.Count > 0);
            Inside<TextBox>(w).First(b => !b.IsReadOnly).Text = "점검표";
            Expect(list.Items.Count == 1, "file search");
            Shot(w, "files");
            Click(Named(w, "방에서 열기"));
        });
        await until(() => third.InSpace(room) && third.Documents.SelectedItem as string == "점검표.md");
        if (third.DocumentsPanel.IsVisible) Click(third.DocumentsButton);
        await Dialog("AI 작업", () => lead.ShowTasks(lead, new()), async w =>
        {
            await until(() => Named(w, "새로 고침").IsEnabled);
            Shot(w, "tasks");
        });
        Console.WriteLine("PASS: drafts, files and AI task lists");

        await select(second, room);
        var run = new RunInfo(Guid.NewGuid().ToString("N"), lead.ChatName, "보고서 양식을 정리해 줘", "[13:00:00] 작업 중", "실행 중", Agent: "Centaur · Codex", CanSteer: true,
            Usage: new(12345, 10240, 678, 13023), Effort: "high");
        Suggestion[] queue = [new(2, second.ChatName, "표 제목을 굵게 해 주세요.", DateTimeOffset.Now), new(1, third.ChatName, "글꼴을 바꿔 주세요.", DateTimeOffset.Now, "거절", lead.ChatName, "다음에 반영하겠습니다.")];
        foreach (var w in new[] { lead, second })
        {
            Click(w.DocumentsButton);
            w.ShowQueue(queue);
            w.ShowRun(run);
        }
        Expect(second.Run.IsEnabled && (string)second.Run.Content == "제안" && (string)lead.Run.Content == "추가 지시", "suggest button");
        Expect((string)lead.SuggestionButton.Content == "제안 1건" && lead.JobStatus.Text.Contains("10,240"), "queue or usage");
        lead.Runner.ItemsSource = new[] { "Shell", "Centaur · Codex" };
        lead.Runner.SelectedIndex = 1;
        Expect(lead.EffortLevel.IsVisible && lead.EffortLevel.Items.Count == 6, "effort choices");
        lead.UpdateLayout();
        Shot(lead, "suggestion-driver");
        Shot(second, "suggestion-peer");
        App.ApplyTheme(true);
        await Task.Delay(150);
        Shot(lead, "suggestion-dark");
        App.ApplyTheme(false);
        await Dialog("AI 작업 제안", () => Click(lead.SuggestionButton), w =>
        {
            Expect(Named(w, "AI에 보내기").IsVisible, "driver actions");
            Shot(w, "suggestions");
            return Task.CompletedTask;
        });
        await Dialog("AI 작업 제안", () => Click(second.SuggestionButton), w =>
        {
            Expect(!Inside<Button>(w).Any(b => b.IsVisible), "peer actions");
            return Task.CompletedTask;
        });
        foreach (var w in new[] { lead, second }) Click(w.DocumentsButton);
        await select(lead, "general");
        await select(third, "general");
        await select(lead, room);
        await until(() => lead.DeleteRoom.IsVisible);
        await lead.ConnectionHub.InvokeAsync("DeleteSpace", room);
        await until(() => new[] { lead, second, third }.All(w => w.InSpace("general") && !w.Channels.Items.Contains(room)));
        await lead.ConnectionHub.InvokeAsync("EditMessage", Shown(lead).Last(p => p.HasLink).Id, null);
        await until(() => third.Chat.Items.Count == 0);
        Console.WriteLine("PASS: suggestion queue, usage and effort in the window");
    }
}
