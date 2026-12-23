using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Collivon;

internal sealed record Project(string Folder)
{
    public string Name
    {
        get
        {
            var name = Path.GetFileName(Folder);
            var parent = Path.GetFileName(Path.GetDirectoryName(Folder));
            if (parent is { Length: 17 } && parent.StartsWith("collivon-") || parent is { Length: 15 } && parent.StartsWith("atrium-")) return $"{name} · {parent[^8..]}";
            return name.Length > 0 ? name : Folder;
        }
    }
}

internal sealed record Entry(string Kind, string Sender, string Body, string Time)
{
    public bool HasBody => Body.Length > 0;
}

internal sealed record Interaction(string Title, string Detail, bool Question)
{
    public TaskCompletionSource<string?> Response { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string Answer { get; set; } = "";
}

internal sealed partial class Session(Project project) : ObservableObject
{
    public Project Project { get; } = project;
    public long Id { get; set; }
    public long Tokens { get; set; }
    public decimal Cost { get; set; }
    public long Touched { get; set; }
    [ObservableProperty] public partial string Duration { get; set; } = "";
    public string? Thread { get; set; }
    public ObservableCollection<Entry> Entries { get; } = [];
    public ObservableCollection<Attachment> Attachments { get; } = [];
    public CancellationTokenSource? Stop { get; set; }
    public Func<string, Task>? Steer { get; set; }
    public System.Diagnostics.Stopwatch Clock { get; } = new();

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ModelLabel))] public partial string Model { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ModelLabel))] public partial string Effort { get; set; } = "";
    public string ModelLabel => (Model.Length > 0 ? Model : "기본 모델") + (Effort.Length > 0 ? " · " + Effort : "") + "  ▾";
    public string FollowUpLabel => Agent == "Codex" ? "추가 지시" : "다음 요청 예약";
    [ObservableProperty] public partial bool Pinned { get; set; }
    [ObservableProperty] public partial string Live { get; set; } = "";
    [ObservableProperty] public partial string Usage { get; set; } = "";
    [ObservableProperty] public partial Interaction? Pending { get; set; }
    [ObservableProperty] public partial string Queued { get; set; } = "";
    [ObservableProperty] public partial string Title { get; set; } = "새 세션";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(FollowUpLabel))] public partial string Agent { get; set; } = "Codex";
    [ObservableProperty] public partial bool Edit { get; set; }
    [ObservableProperty] public partial string Draft { get; set; } = "";
    [ObservableProperty] public partial bool Running { get; set; }
    [ObservableProperty] public partial bool Configurable { get; set; } = true;
    [ObservableProperty] public partial string Status { get; set; } = "대기 중";

    partial void OnAgentChanged(string value) { Model = Effort = ""; }

    public async Task<string?> Ask(Interaction request, CancellationToken token)
    {
        Status = request.Question ? "응답 필요" : "승인 필요";
        Pending = request;
        try { return await request.Response.Task.WaitAsync(token); }
        finally { Pending = null; Status = "실행 중"; }
    }

    public static string LastStatus(string kind) => kind switch
    {
        "error" => "오류", "done" => "완료", _ => "중단됨"
    };
}
