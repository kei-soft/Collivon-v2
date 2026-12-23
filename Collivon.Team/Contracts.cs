namespace Collivon.Collaboration;

public record Member(string Id, string Name, string Role = "editor");
public record Credentials(string Name, string Password, string? Invite, string? DisplayName = null)
{
    public static bool ValidDisplayName(string name) => name.Length is > 0 and <= 32 &&
        System.Text.RegularExpressions.Regex.IsMatch(name, @"\A[\p{L}\p{N}_.-]+(?: [\p{L}\p{N}_.-]+)*\z");

    // AI replies are stored under these names, so a person must not be able to take them.
    public static bool ReservedName(string name) =>
        System.Text.RegularExpressions.Regex.Replace(name.Normalize(System.Text.NormalizationForm.FormKC), "[ _.-]", "").ToLowerInvariant()
            is "codex" or "claude" or "claudecode" or "centaur" or "centaurcodex" or "centaurclaude";

    public const int LocalMinimum = 4;
    public const int ServerMinimum = 12;
}
public record Ticket(string Token);
public record Account(string Name, string Role, string? DisplayName = null);
public record Audit(string Actor, string Action, string Detail, string Time);
public record Spend(string Actor, int Runs, long Tokens, decimal Dollars);
public record AgentPolicy(string Model="", bool Personal=true, bool Codex=true, bool Claude=true);
public record AgentSettings(AgentPolicy Policy,string[] Models,string? Override,bool Local);
public record SandboxState(bool Enabled, string? Image, string[] Agents);
public record FileReview(string Name,int Revision,string Job,bool Trash);
public record JobLimit(string Login,int Concurrent,int Seconds,int CpuMilli=0,int MemoryMiB=0);
public record ActiveJob(string Id,string Room,string Kind);
public record Report(Account[] Accounts, Audit[] Events, Spend[] Usage, int Files, int Online, decimal? Budget = null, SandboxState? Sandbox = null);
public record VersionInfo(int Revision, string Author, string Time);
public record Pointer(string Member, string File, int Revision, int Offset, int Line, int Column);
public record Decision(string Id, string Title, string Detail, bool Question);
public record Page(string Name, int Revision, string Text);
public record SearchHit(string Kind,string Title,string Detail,Post? Message=null);
public record SharedFile(string Name,int Size,string Hash)
{
    public const int Limit=5*1024*1024;
    public static bool ValidName(string name) => name is {Length:>0 and <=150} && !name.EndsWith('.') && !name.EndsWith(' ') &&
        !name.StartsWith('.') && name.IndexOfAny(System.IO.Path.GetInvalidFileNameChars())<0 &&
        !System.Text.RegularExpressions.Regex.IsMatch(name,@"[\p{Cc}\p{Cf}\\/:*?""<>|]|\A(?:CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³]) *(?:\.|$)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase|System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    public static string Digest(byte[] bytes)=>Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
    [System.Text.Json.Serialization.JsonIgnore] public bool Preview=>CanPreview(Name);
    public static bool CanPreview(string name)=>System.IO.Path.GetExtension(name).ToLowerInvariant() is
        ".jpg" or ".jpeg" or ".png" or ".bmp" or ".gif" or ".pdf" or ".docx" or ".xlsx" or ".txt" or ".md" or ".log" or ".csv";
}
public record Post(string Author, string Text, DateTimeOffset Time, string Channel = "general", string? Id = null, string? Parent = null, string? Via = null, Dictionary<string,string>? Marks = null,SharedFile? File=null,DateTimeOffset? Edited=null,bool Deleted=false,string[]? Here=null)
{
    [System.Text.Json.Serialization.JsonIgnore] public bool Mine { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public string Body => Deleted ? "삭제된 메시지입니다." : Text;
    [System.Text.Json.Serialization.JsonIgnore] public string Stamp => Time.LocalDateTime.ToString("HH:mm") + (Edited != null && !Deleted ? " · 수정됨" : "");
    [System.Text.Json.Serialization.JsonIgnore] public bool HasLink => !Deleted && TeamLink.Find(Text) != null;
    public string Feedback => Marks == null ? "" : string.Join("  ", Marks.GroupBy(p => p.Value).Select(g => $"{g.Key} {g.Count()}"));
    public string FeedbackNames => Marks == null ? "" : string.Join("\n", Marks.Select(p => $"{p.Key}  {p.Value}"));
    public string Label => Via == null ? Author : $"{Author} · {Via} 요청";
}
public static class Mentions
{
    // Same boundaries as Atrium's @channel and @here.
    public static bool Special(string text, string name) => System.Text.RegularExpressions.Regex.IsMatch(text,
        @"(?<![^\s(\[""'{<`])@" + name + "(?![A-Za-z0-9_-])", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    // Private rooms already notify every member.
    public static bool All(Post post, string me) => post.Via == null && !post.Channel.StartsWith('\ud83d') &&
        (Special(post.Text, "channel") || post.Here?.Contains(me) == true);
}
public record TeamLink(string Team, bool Run, string Id)
{
    public override string ToString() => $"collivon://{Team}/{(Run ? "run" : "message")}/{Id}";
    public static TeamLink? Find(string text) =>
        System.Text.RegularExpressions.Regex.Match(text, "collivon://([0-9A-Fa-f]{32})/(message|run)/([0-9a-f]{32})") is { Success: true } m
            ? new(m.Groups[1].Value, m.Groups[2].Value == "run", m.Groups[3].Value) : null;
}
public record Place(string Channel, string? Message = null, string? Parent = null, string? Run = null);
public record RoomPrefs(string[] Muted, string[] Pinned, string[] Archived);
public record Suggestion(int Id, string Author, string Text, DateTimeOffset Time, string Status = "대기", string? By = null, string? Note = null, string? Sent = null);
public record AgentTask(string Id, string Channel, string Author, string Agent, string Command, string Status, DateTimeOffset Time, bool Attention = false, TokenUsage? Usage = null);
public record TeamFile(string Channel, string Name, string Author, DateTimeOffset Time, long Size, string? Message = null, int Revision = 0);
public record TokenUsage(long Input, long Cached, long Output, long Total, decimal Cost = 0)
{
    public static TokenUsage operator +(TokenUsage a, TokenUsage b) => new(a.Input + b.Input, a.Cached + b.Cached, a.Output + b.Output, a.Total + b.Total, a.Cost + b.Cost);
    [System.Text.Json.Serialization.JsonIgnore] public string Label => "토큰 " + (Input + Output == 0 ? $"{Total:N0}" :
        $"입력 {Input:N0}" + (Cached > 0 ? $" (캐시 {Cached:N0})" : "") + $" · 출력 {Output:N0}") + (Cost > 0 ? $" · ${Cost:0.00##}" : "");
}
public static class Effort
{
    // Atrium's effort choices for each agent. An empty value keeps the agent's default.
    public static string[] Levels(string? agent) => agent switch
    {
        "Centaur · Codex" => ["minimal", "low", "medium", "high", "xhigh"],
        "Centaur · Claude" => ["low", "medium", "high", "xhigh", "max"],
        _ => []
    };
}
public record Roster(Member[] Members, string? Driver, Member[]? Online = null);
public record CentaurReply(string? Progress = null, string? Answer = null);
public record RunInfo(string Id, string Author, string Command, string Output, string Status, Page? Proposal = null, string? Agent = null, Decision? Pending = null, bool CanSteer = false, int CardId = 0, string? Recorded = null, string? ShellImage = null, string? QueuedInstruction = null, TokenUsage? Usage = null, string? Effort = null);
public record WorkCard(int Id, int Version, string Title, string Owner, string Stage, int Files = 0, string Detail = "", DateOnly? Due = null)
{
    public string Schedule => Due is not { } date ? "" : $"{date:yyyy-MM-dd}" +
        (Stage == "완료" ? "" : date < DateOnly.FromDateTime(DateTime.Today) ? "  ·  기한 지남" : "  마감");
}
public record SessionFeed(string Id, string Author, string Agent, string Text, string? State = null, bool Pair = false);
public record Welcome(string Self, Roster Roster, Page[] Pages, Post[] Posts, RunInfo? Run, SessionFeed[] Feeds, string? Image, string Workspace, string[] Agents, WorkCard[]? Board = null, string? RoomId = null, string[]? PrivateChannels = null, string? Channel = null, string[]? PublicChannels = null, bool CanDeleteSpace = false, string[]? ChatAgents = null, string[]? PreviousNames = null,string? SpaceId=null, FileReview[]? Reviews=null,Dictionary<string,int>? Unread=null,RoomPrefs? Rooms=null,Dictionary<string,string>? Drafts=null,Suggestion[]? Suggestions=null,Dictionary<string,string>? Efforts=null);
public record ActivityItem(string Kind, string Channel, string Author, string Text, DateTimeOffset Time, bool Unread, bool Attention);
public record WriteResult(bool Accepted, Page Current);
