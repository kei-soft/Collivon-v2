using System.Windows;
using Collivon.Collaboration;
using Microsoft.AspNetCore.SignalR.Client;

namespace Collivon;

public partial class AdminWindow : Window
{
    readonly HubConnection hub;
    internal AdminWindow(HubConnection hub)
    {
        this.hub = hub;
        InitializeComponent();
        Role.ItemsSource = new[] { "viewer", "editor", "admin", "disabled" };
        Role.SelectedIndex = 0;
        Loaded += RefreshClick;
    }

    async Task Refresh()
    {
        var report = await hub.InvokeAsync<Report>("Dashboard");
        Summary.Text = $"온라인 {report.Online}명   ·   방 파일 {report.Files}개   ·   계정 {report.Accounts.Length}개";
        Summary.Text += $"   ·   원격 AI 추정 ${report.Usage.Sum(u => u.Dollars):N2}" +
            (report.Budget is { } max ? $" / ${max:N2}" : "");
        var sandbox = report.Sandbox;
        var available = sandbox != null && (sandbox.Image != null || sandbox.Agents.Length > 0);
        SandboxSwitch.IsEnabled = available;
        SandboxSwitch.Content = sandbox?.Enabled == true && available ? "샌드박스 끄기" : "샌드박스 켜기";
        SandboxSwitch.Tag = sandbox?.Enabled != true;
        SandboxStatus.Text = available
            ? $"{(sandbox!.Enabled ? "켜짐" : "꺼짐")}   ·   {sandbox.Image ?? "원격 에이전트 전용"}"
            : "서버의 실행 이미지 설정과 버전을 확인하세요.";
        Users.ItemsSource = report.Accounts;
        await LoadLimits(null);
        Usage.ItemsSource = report.Usage;
        Events.ItemsSource = report.Events;
        await LoadJobs();
        ShowAgents(await hub.InvokeAsync<AgentSettings>("AgentConfiguration"));
    }

    async Task LoadLimits(JobLimit? change)
    {
        var login=LimitUser.SelectedValue;
        LimitUser.ItemsSource=await hub.InvokeAsync<JobLimit[]>("JobLimits",change);
        LimitUser.SelectedValue=login;
        if(LimitUser.SelectedIndex<0) LimitUser.SelectedIndex=0;
    }

    void SelectLimit(object sender,System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if(LimitUser.SelectedItem is not JobLimit row) return;
        ParallelJobs.Text=row.Concurrent.ToString();
        JobSeconds.Text=row.Seconds.ToString();
        CpuMilli.Text=row.CpuMilli.ToString();
        MemoryMiB.Text=row.MemoryMiB.ToString();
    }

    async void SaveLimit(object sender,RoutedEventArgs e)
    {
        if(LimitUser.SelectedValue is not string login || !int.TryParse(ParallelJobs.Text,out var count) ||
            !int.TryParse(JobSeconds.Text,out var seconds) || !int.TryParse(CpuMilli.Text,out var cpu) ||
            !int.TryParse(MemoryMiB.Text,out var memory)) { Notice.Text="계정과 숫자를 확인하세요."; return; }
        try { await LoadLimits(new(login,count,seconds,cpu,memory)); Notice.Text=login+" 작업 제한을 저장했습니다."; }
        catch(Exception ex) { Notice.Text=ex.GetBaseException().Message; }
    }

    async void ClusterClick(object sender,RoutedEventArgs e)
    {
        ReadCluster.IsEnabled=false;
        ClusterInfo.Text="조회 중…";
        try { ClusterInfo.Text=await hub.InvokeAsync<string>("ClusterStatus"); }
        catch(Exception ex) { ClusterInfo.Text=ex.GetBaseException().Message; }
        finally { ReadCluster.IsEnabled=true; }
    }

    void ShowAgents(AgentSettings settings)
    {
        AllowCodex.IsChecked=settings.Policy.Codex;
        AllowClaude.IsChecked=settings.Policy.Claude;
        PersonalLogin.IsEnabled=settings.Local;
        PersonalLogin.IsChecked=settings.Policy.Personal;
        CodexModel.ItemsSource=settings.Models;
        var fixedModel=!string.IsNullOrWhiteSpace(settings.Override);
        CodexModel.IsEnabled=!fixedModel;
        CodexModel.Text=fixedModel ? settings.Override : settings.Policy.Model;
        CodexModel.Tag=settings.Policy.Model;
        ModelHelp.Text=fixedModel ? "서버 환경 변수로 모델이 지정되어 있습니다." :
            $"서버 PC의 Codex 목록에서 읽은 후보 {settings.Models.Length}개 · 계정별 지원 여부는 실행 시 확인됩니다. 비워 두면 서버 기본 모델을 사용하고 개인 로그인 시 첫 번째 후보를 선택합니다.";
        SavePolicy.IsEnabled=true;
    }

    async void SaveAgents(object sender,RoutedEventArgs e)
    {
        SavePolicy.IsEnabled=false;
        try
        {
            var policy=new AgentPolicy(CodexModel.IsEnabled?CodexModel.Text.Trim():(string)CodexModel.Tag,
                PersonalLogin.IsChecked==true,AllowCodex.IsChecked==true,AllowClaude.IsChecked==true);
            ShowAgents(await hub.InvokeAsync<AgentSettings>("SaveAgentConfiguration",policy));
            Notice.Text="AI 설정을 저장했습니다.";
        }
        catch(Exception ex) { Notice.Text=ex.GetBaseException().Message; }
        finally {SavePolicy.IsEnabled=true;}
    }

    async void Diagnose(object sender, RoutedEventArgs e)
    {
        DiagnoseButton.IsEnabled=false;
        Health.Text="연결 확인 중…";
        try { Health.Text=await hub.InvokeAsync<string>("Diagnostics"); }
        catch(Exception) {Health.Text="서버 버전과 관리자 권한을 확인하세요.";}
        finally {DiagnoseButton.IsEnabled=true;}
    }

    async Task LoadJobs()
    {
        var jobs=await hub.InvokeAsync<ActiveJob[]>("ActiveJobs");
        ActiveJobs.ItemsSource=jobs.Select(j=>new {Label=$"{j.Room} · {j.Kind} · {j.Id[..8]}",j.Id}).ToArray();
        ActiveJobs.DisplayMemberPath="Label";
        ActiveJobs.SelectedValuePath="Id";
        ActiveJobs.SelectedIndex=jobs.Length==1?0:-1;
        ActiveJobs.IsEnabled=jobs.Length>0;
        if(jobs.Length==0) Notice.Text="실행 중인 작업이 없습니다.";
    }

    async void ReloadJobs(object sender,RoutedEventArgs e)
    {
        try {await LoadJobs();} catch(Exception ex){Notice.Text=ex.GetBaseException().Message;}
    }

    async void StopJob(object sender,RoutedEventArgs e)
    {
        if(ActiveJobs.SelectedValue is not string id) {Notice.Text="중지할 작업을 선택하세요.";return;}
        if(MessageBox.Show(this,$"{ActiveJobs.Text} 작업을 중지할까요?","실행 중지",MessageBoxButton.YesNo,
            MessageBoxImage.Warning,MessageBoxResult.No)!=MessageBoxResult.Yes) return;
        try {await hub.InvokeAsync("StopJob",id);await LoadJobs();Notice.Text="중지를 요청했습니다.";}
        catch(Exception ex){Notice.Text=ex.GetBaseException().Message;}
    }

    async void ToggleSandbox(object sender, RoutedEventArgs e)
    {
        var enable = (bool)SandboxSwitch.Tag;
        SandboxSwitch.IsEnabled = false;
        try
        {
            await hub.InvokeAsync("SetSandbox", enable);
            Notice.Text = enable ? "샌드박스를 켰습니다." : "샌드박스를 껐습니다.";
            await Refresh();
        }
        catch (Exception ex) { Notice.Text = ex.Message; SandboxSwitch.IsEnabled = true; }
    }

    async void RefreshClick(object sender, RoutedEventArgs e)
    {
        try { await Refresh(); }
        catch (Exception ex) { Notice.Text = ex.Message; }
    }

    async void Invite(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Role.Text == "disabled") { Notice.Text = "초대할 역할을 선택하세요."; return; }
            var role = Role.Text;
            Clipboard.SetText(await hub.InvokeAsync<string>("Invite", role));
            Notice.Text = $"{role} 초대 코드를 복사했습니다. 24시간 이내 한 번만 사용할 수 있습니다.";
            await Refresh();
        }
        catch (Exception ex) { Notice.Text = ex.Message; }
    }

    async void EditAccount(object sender, RoutedEventArgs e)
    {
        if (Owner is not TeamWindow team || Users.SelectedItem is not Account user)
        { Notice.Text = "변경할 계정을 선택하세요."; return; }
        var self = user.Name.Equals(team.Nickname.Text.Trim(), StringComparison.OrdinalIgnoreCase);
        if (!self && user.Role == "admin") { Notice.Text = "다른 관리자는 본인의 내 계정에서 변경해야 합니다."; return; }
        if (new ProfileWindow(team, self ? null : user.Name, user.DisplayName ?? user.Name) { Owner = this }.ShowDialog() != true) return;
        Notice.Text = "계정 정보를 저장했습니다.";
        try { await Refresh(); }
        catch (Exception ex) { Notice.Text = ex.Message; }
    }

    async void ChangeRole(object sender, RoutedEventArgs e)
    {
        if (Users.SelectedItem is not Account user || MessageBox.Show(this, $"{user.Name}의 역할을 {Role.Text}로 바꾸고 연결을 종료할까요?",
            Title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try { await hub.InvokeAsync("ChangeRole", user.Name, Role.Text); await Refresh(); }
        catch (Exception ex) { Notice.Text = ex.Message; }
    }

    async void Backup(object sender, RoutedEventArgs e)
    {
        Notice.Text="DB와 첨부파일을 백업하는 중입니다…";
        try { var name=await hub.InvokeAsync<string>("Backup"); await Refresh(); Notice.Text=(name.Split("-missing-") is [_,var count] ? $"백업 저장 · 첨부 {count}개 누락, missing.json 확인" : "통합 백업 완료")+"  ·  backups/"+name; }
        catch (Exception ex) { Notice.Text = ex.Message; }
    }
}
