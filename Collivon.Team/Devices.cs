using Microsoft.AspNetCore.SignalR;

namespace Collivon.Collaboration;

// One account may be connected from several devices, such as a PC and a phone. The team sees one person,
// and each device sees itself in the member list, so permissions follow the account and not the connection.
internal sealed partial class Room
{
    const int DeviceLimit = 6;

    // Local display names have no credentials, so every local connection stays separate.
    string Key(string id) => accounts.Local ? id : AccountId(id);
    bool Same(string a, string b) => a == b || !accounts.Local && AccountId(a) == AccountId(b);
    bool Drives(string id) => driver != null && Same(driver, id);
    string[] Devices(string id) => members.Keys.Where(k => Same(k, id)).ToArray();

    // The device that stands for a person in lists sent to other people.
    string Face(string id) => Participants().FirstOrDefault(k => Same(k, id)) ?? id;

    Roster List(string viewer)
    {
        Member[] People(IEnumerable<string> ids) => ids.GroupBy(Key).Select(g => Person(g.Contains(viewer) ? viewer : g.First())).ToArray();
        return new(People(Participants()), driver == null ? null : Same(driver, viewer) ? viewer : Face(driver), People(members.Keys));
    }

    async Task SendRoster()
    {
        foreach (var k in Participants().ToArray()) await hub.Clients.Client(k).SendAsync("Roster", List(k));
    }

    // Reading on one device clears the badge on the others.
    async Task SyncUnread(string id)
    {
        var others = Devices(id).Where(k => k != id).ToArray();
        if (others.Length != 0) await hub.Clients.Clients(others).SendAsync("Unread", Unread(id));
    }

    // The phone page shows chat and agent work, so it does not download the shared files.
    readonly HashSet<string> light = [];

    public async Task<Welcome> JoinWeb(HubCallerContext context, string? channel, string? team)
    {
        if (accounts.Local) throw new HubException("계정으로 로그인한 팀에서 사용할 수 있습니다.");
        directory.light.Add(context.ConnectionId);
        try { return await Join(context, "", channel ?? "general", team); }
        catch { directory.light.Remove(context.ConnectionId); throw; }
    }

    // What an agent run would receive now. The caller confirms this list and sends it back.
    public Task<Dictionary<string, int>> Versions(string id, string expected)
    {
        Editor(id);
        if (channel != expected) throw new HubException("대화방이 변경됐습니다. 다시 시도하세요.");
        return Task.FromResult(pages.Values.ToDictionary(p => p.Name, p => p.Revision));
    }
}
