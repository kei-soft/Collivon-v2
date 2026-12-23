using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Collivon.Collaboration;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Data.Sqlite;

namespace Collivon;

internal sealed class TeamPractice(HubConnection bot, CancellationToken stop, Action<ProcessStartInfo>? configure)
{
    internal const string FileName = "delivery.sh";
    internal const string DraftQuestion = "@Codex 3만 원 주문에 배송비가 붙어요. 어느 줄을 어떻게 고치면 될까요?";
    internal const string Sample = """
        # 배송 정책  ·  30,000원 이상 무료, 미만 3,000원
        fee() {
            if [ "$1" -gt 30000 ]; then echo 0; else echo 3000; fi
        }

        check() {
            actual=$(fee "$1")
            if [ "$actual" = "$2" ]; then
                echo "PASS  $1 원   배송비 $actual 원"
            else
                echo "FAIL  $1 원   배송비 $actual 원 (예상 $2 원)"
                failed=1
            fi
        }

        failed=0
        check 29999 3000
        check 30000 0
        check 30001 0
        exit "$failed"
        """;

    internal record Scenario(string Key, string Name, string File, string Input, string Request, string Plan, string Risk, string Report);
    internal static readonly Scenario[] Scenarios =
    [
        new("dev","개발팀",FileName,Sample.ReplaceLineEndings("\n"), DraftQuestion,"","",""),
        new("planning","기획팀","신제품-기획.md",
            "# 신제품 출시 기획\n제품: 휴대용 커피 드리퍼\n목표: 4주 안에 예약 주문 300건\n홍보 예산: 300만 원\n대상: 캠핑 고객",
            "@Codex /병렬 출시 일정과 예산을 포함한 기획안을 작성해 줘.",
            "지훈이 1주 차에 시제품을 준비하고 2주 차에 체험단을 모집합니다. 서연은 3주 차에 예약 판매를 시작합니다.",
            "민서가 매주 광고비와 주문 수를 대조합니다. 예산 300만 원을 전부 쓰면 주문 300건 기준 건당 1만 원입니다.",
            "# 휴대용 커피 드리퍼 출시 기획안\n\n목표 · 4주간 예약 300건\n\n## 일정\n1주 · 지훈 — 시제품 검수\n2주 · 지훈 — 캠핑 체험단 모집\n3주 · 서연 — 예약 판매 시작\n4주 · 민서 — 주문 수와 비용 검증\n\n## 예산 제안\n체험단 100만 원 + 광고 200만 원 = 300만 원\n목표 주문당 1만 원. 매주 비용을 점검하고 초과 시 집행을 보류합니다."),
        new("office","사무팀","회의-메모.md",
            "# 고객 지원 회의\n문의 120건 중 배송 문의 48건\n목표: 다음 달 배송 문의 30건 이하\n지훈: 자주 묻는 질문 정리\n민서: 상담 통계 집계\n확정되지 않은 사항: 알림 발송일",
            "@Codex /병렬 회의록을 정리하고 후속 업무와 확인할 내용을 작성해 줘.",
            "지훈은 배송 안내 초안을, 민서는 주간 문의 통계를 준비합니다. 서연은 알림 발송 일정을 확정합니다.",
            "배송 문의 비율은 40%입니다. 목표 달성에 필요한 감소폭은 최소 18건입니다. 발송일은 미정입니다.",
            "# 고객 지원 회의록\n\n## 결정 사항\n다음 달 배송 문의를 48건에서 30건 이하로 줄입니다.\n\n## 후속 업무\n- 지훈 · 배송 FAQ 초안 작성\n- 민서 · 매주 배송 문의 건수 집계\n- 서연 · 안내 발송일 확정\n\n## 확인 사항\n현재 배송 문의 비율은 48/120 = 40%입니다. 최소 18건 감소가 필요합니다. 정확한 발송일은 미정입니다.")
    ];

    internal static async Task Run(Action<ProcessStartInfo>? configure = null, string scenario = "dev", Store? settings = null)
    {
        var demo = Scenarios.Single(x => x.Key == scenario);
        var home = Directory.CreateTempSubdirectory("CollivonPractice-");
        try
        {
            var checkpoint = Path.Combine(Compatibility.DataHome, "Practice", scenario == "dev" ? "team.db" : scenario + ".db");
            var path = Path.Combine(home.FullName, "team.db");
            if (configure == null && File.Exists(checkpoint) && MessageBox.Show(
                "저장한 시연방을 이어서 열까요? 아니요를 누르면 새 시연을 시작합니다.", "팀 시연", MessageBoxButton.YesNo,
                MessageBoxImage.Question) == MessageBoxResult.Yes) File.Copy(checkpoint, path);
            var (server, address, key) = await TeamConnection.Host(home.FullName);
            try
            {
                using var life = new CancellationTokenSource();
                await using var agent = TeamConnection.Create(address, key);
                var practice = new TeamPractice(agent, life.Token, configure) { Demo = demo, ThemeStore = settings };
                await practice.Open(address, key, path, checkpoint);
                life.Cancel();
                await Task.WhenAll(practice.running.ToArray());
            }
            finally { await TeamConnection.Stop(server); }
        }
        finally { home.Delete(true); }
    }

    internal Store? ThemeStore { get; init; }
    internal required Scenario Demo { get; init; }
    internal Action<ProcessStartInfo>? Configure => configure;
    internal CancellationToken Stop => stop;
    internal readonly HashSet<Task> running = [];

    internal static void SaveCheckpoint(string source, string destination)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = source, Pooling = false, Mode = SqliteOpenMode.ReadOnly }.ToString());
        using var copy = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = destination, Pooling = false }.ToString());
        db.Open();
        copy.Open();
        db.BackupDatabase(copy);
    }

    private async Task Open(string address, string key, string path, string checkpoint)
    {
        var area = SystemParameters.WorkArea;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var windows = new List<TeamWindow>();
        var development = Demo.Key == "dev";
        foreach (var (name, role) in new[] { ("서연", "팀장"), ("지훈", development ? "개발" : "작성"), ("민서", development ? "QA" : "검토") })
        {
            var w = new TeamWindow { Title = $"{name} · {role}  |  Collivon {Demo.Name} 시연", Practice = this,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Width = Math.Min(1260, area.Width), Height = Math.Min(900, area.Height) };
            w.Left = area.Left + (area.Width - w.Width) / 2;
            w.Top = area.Top + (area.Height - w.Height) / 2;
            w.Nickname.Text = name;
            w.Endpoint.Text = address;
            w.Secret.Password = key;
            await w.Connect(false);
            if (!w.Workspace.IsEnabled) throw new IOException(w.Notice.Text);
            if (windows.Count == 0 && !w.Documents.Items.Contains(Demo.File)) await w.AddPage(Demo.File, Demo.Input);
            w.Documents.SelectedItem = Demo.File;
            w.Command.Text = development ? "sh delivery.sh" : "";
            if (!development)
            {
                w.WorkTitle.Text = Demo.Name + "  /  담당 업무와 검토 현황";
                w.WorkSummary.Visibility = Visibility.Visible;
                w.SandboxPanel.Visibility = Visibility.Collapsed;
                w.Code.WordWrap = true;
                w.Code.ShowLineNumbers = false;
                w.Code.FontFamily = w.FontFamily;
                if (windows.Count == 0 && w.cards.Count == 0)
                {
                    var planning = Demo.Key == "planning";
                    var today = DateOnly.FromDateTime(DateTime.Today);
                    foreach (var card in new[] {
                        new WorkCard(0,0,planning ? "체험단 모집안 작성" : "배송 FAQ 초안 작성", "지훈", "진행", Due:today.AddDays(2)),
                        new WorkCard(0,0,planning ? "홍보 예산과 주문 목표 검증" : "주간 문의 통계 확인", "민서", "대기", Due:today.AddDays(4)) })
                        await w.ConnectionHub.InvokeAsync("SaveCard",card,(Collivon.Collaboration.Page[]?)null);
                }
                w.Notice.Text = "이 시연의 자료와 AI 답변은 예시입니다. 팀 문서는 세 창에서 함께 편집할 수 있습니다.";
            }
            var guide = !development ? role switch
            {
                "팀장" => "팀 채팅 전송 → 두 분석 확인 → 민서에게 검토 요청",
                "검토" => "작업 보드 → 검토 카드 → 비교 후 반영",
                _ => "반영된 협업보고서 선택 → 공동 편집 → 업무 문서에서 내보내기"
            } : role switch
            {
                "팀장" => "실행 → 팀 채팅 전송 → 민서 선택 → 제어권 인계",
                "QA" => "작업 보드 → 검토 카드 → 변경안 테스트 → 팀 창에서 로그 확인",
                _ => "QA 통과 후 작업 보드 → 검토 카드 → 비교 후 반영"
            };
            w.Connection.Text = $"시연  ·  {name} ({role})     /     {guide}";
            w.CopyKey.Visibility = Visibility.Collapsed;
            if (development) w.Notice.Text = "팀 채팅에서 @Codex 로 질문하세요. 질문, 수정안 작성, 두 AI의 협업 중 선택할 수 있습니다.";
            w.PracticeBar.Visibility = Visibility.Visible;
            w.Closed += (_, _) => { windows.Remove(w); if (windows.Count == 0) done.TrySetResult(); };
            windows.Add(w);
        }
        await bot.StartAsync(stop);
        await bot.InvokeAsync<Welcome>("Join", "Codex", stop);
        foreach (var w in windows)
        {
            foreach (var target in windows)
            {
                var button = new Button { Content = target.Title.Split('|')[0].Trim(), Margin = new Thickness(0,0,6,0),
                    Style = (Style)w.FindResource(w == target ? "Accent" : "Outline") };
                button.Click += (_, _) =>
                {
                    if (target.WindowState == WindowState.Minimized) target.WindowState = WindowState.Normal;
                    target.Activate();
                    target.Message.Focus();
                };
                target.Closed += (_, _) => button.IsEnabled = false;
                w.PracticeBar.Children.Add(button);
            }
            var save = new Button { Content = "시연 저장", Style = (Style)w.FindResource("Outline") };
            save.Click += async (_,_) =>
            {
                if (windows.Any(x => !x.Sync.Text.StartsWith("공유됨")))
                { w.Notice.Text = "세 창의 파일 동기화가 끝나면 저장하세요."; return; }
                if (MessageBox.Show(w, "현재 팀 파일과 이력, 대화, 작업 보드, 최근 실행 로그를 암호화 없이 이 PC에 저장할까요? 이전 시연 저장본을 교체합니다.",
                    "시연 저장", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                try { SaveCheckpoint(Path.Combine(Path.GetDirectoryName(path)!, await w.ConnectionHub.InvokeAsync<string>("Checkpoint")), checkpoint); w.Notice.Text = "시연을 저장했습니다. 다음 실행에서 이어서 열 수 있습니다."; }
                catch (Exception ex) { w.Notice.Text = ex.Message; }
            };
            w.PracticeBar.Children.Add(save);
            if (w == windows[0])
            {
                foreach (var option in Scenarios.Where(x => x.Key != Demo.Key))
                {
                    var other = new Button { Content = option.Name + " 열기", Style = (Style)w.FindResource("Outline"),
                        Margin = new Thickness(6,0,0,0), ToolTip = "현재 시연을 유지하고 별도 창 3개를 엽니다." };
                    other.Click += (_,_) =>
                    {
                        try
                        {
                            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
                            if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                                start.ArgumentList.Add(typeof(App).Assembly.Location);
                            start.ArgumentList.Add("--team-practice");
                            start.ArgumentList.Add(option.Key);
                            Process.Start(start)?.Dispose();
                        }
                        catch (Exception ex) { w.Notice.Text = ex.Message; }
                    };
                    w.PracticeBar.Children.Add(other);
                }
                w.Notice.Text = "실제 AI 요청은 전송 전에 자료 범위와 호출 횟수를 확인하세요.";
            }
        }
        windows[0].Message.Text = Demo.Request;
        foreach (var w in windows.AsEnumerable().Reverse()) w.Show();
        windows[0].Activate();
        await done.Task;
    }

}

public partial class TeamWindow
{
    internal async void SamplePair(object sender, RoutedEventArgs e)
    {
        if (Practice is not { } practice || question != null || !CanEdit) return;
        var sample = practice.Demo;
        var title = sample.Key == "dev" ? "[모의] 3만 원부터 무료 배송이 되도록 delivery.sh를 고쳐 주세요." : "[모의] " + sample.Request.Replace("@Codex /병렬 ", "");
        if (cards.Values.Any(c => c.Title == title && c.Files > 0))
        { Notice.Text = "작업 보드의 검토 열에 모의 변경안이 있습니다."; return; }
        if (current == null || current.Dirty || current.Base.Name != sample.File ||
            current.Base.Text != sample.Input)
        { Notice.Text = $"모의 협업은 처음 제공한 {sample.File}에서만 가능합니다. 원본을 선택하거나 새 시연방을 여세요."; return; }
        var file = current.Base;
        async Task<string> Reply(string provider, string prompt)
        {
            await Task.Delay(1200, question?.Token ?? practice.Stop);
            if (sample.Key != "dev") return prompt.StartsWith("두 분석") ? sample.Report + "\n\n모의 협업 시연 자료" :
                "[모의] " + (provider == "Claude" ? sample.Risk : sample.Plan);
            if (provider == "Claude") return "[모의] 3만 원도 무료 배송에 포함됩니다. 세 테스트는 그대로예요. 사본에서 먼저 확인해 주세요.";
            return JsonSerializer.Serialize(new { summary = "[모의] 3만 원 초과(-gt)를 3만 원 이상(-ge)으로 바꿨습니다.",
                files = new[] { new { name = file.Name, text = file.Text.Replace("-gt 30000", "-ge 30000") } } });
        }
        if (Channels.SelectedItem is string channel && channel.StartsWith("🔒", StringComparison.Ordinal)) { Notice.Text = "공개 채널에서 시연하세요."; return; }
        if (Message.Text == sample.Request) Message.Clear();
        ConversationTabs.SelectedIndex = 0;
        var button = (Button)sender;
        button.IsEnabled = false;
        var task = AskTeam(new("Codex", title, Channels.SelectedItem as string ?? "general", thread, [file], "", sample.Key == "dev" ? 2 : 3, null), Reply);
        practice.running.Add(task);
        try { await task; }
        finally { practice.running.Remove(task); button.IsEnabled = true; }
    }
}
