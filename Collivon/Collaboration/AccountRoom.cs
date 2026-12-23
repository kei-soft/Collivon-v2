using System.Windows;
using System.Windows.Controls;
using Collivon.Collaboration;

namespace Collivon;

internal static class AccountRoom
{
    internal static async Task Run(string home, Store settings)
    {
        var (server, address, key) = await TeamConnection.Host(home, accounts:true);
        var windows = new List<TeamWindow>();
        try
        {
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var area = SystemParameters.WorkArea;
            for (int i = 0; i < 3; i++)
            {
                var w = new TeamWindow { AccountStore = settings, Title = $"회원 {i+1}  |  Collivon 팀",
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Width = Math.Min(area.Width,1260), Height = Math.Min(area.Height,900) };
                windows.Add(w);
                w.Left = area.Left + (area.Width-w.Width)/2;
                w.Top = area.Top + (area.Height-w.Height)/2;
                w.Endpoint.Text = address;
                w.Endpoint.IsReadOnly = true;
                w.Nickname.Clear();
                w.LoginNameLabel.Text = "아이디";
                w.RegistrationName.Visibility = Visibility.Visible;
                w.Workspace.Visibility = Visibility.Collapsed;
                w.AccountIntro.Visibility = Visibility.Visible;
                w.SandboxPanel.Visibility = Visibility.Collapsed;
                w.WorkSummary.Visibility = Visibility.Visible;
                w.WorkTitle.Text = "팀 업무 현황";
                w.HostButton.Visibility = w.OtherButton.Visibility = w.ServerOptions.Visibility = Visibility.Collapsed;
                w.RegisterButton.Visibility = w.AccountHelp.Visibility = w.PracticeBar.Visibility = Visibility.Visible;
                w.JoinButton.Content = "로그인";
                w.Notice.Text = "계정과 팀 자료는 이 PC에 저장됩니다. 세 창을 모두 닫으면 서버가 종료됩니다.";
                w.Connection.Text = $"회원 {i+1}  ·  계정으로 참여";
                w.FirstKey = i == 0 ? key : "";
                if (w.FirstKey != "")
                {
                    w.Secret.IsEnabled = false;
                    w.RegisterButton.Content = "관리자 가입";
                    w.AccountHelp.Text = "첫 관리자 등록  ·  아이디와 새 암호(4~128자)를 입력하고 관리자 가입을 누르세요. 가입 코드는 필요 없습니다.";
                }
                else w.AccountHelp.Text = "처음이면 아이디와 암호(4~128자), 관리자가 발급한 개인별 가입 코드로 회원가입하세요. 기존 회원은 코드 없이 로그인하세요.";
                w.Closed += (_,_) => { windows.Remove(w); if (windows.Count == 0) finished.TrySetResult(); };
            }
            foreach (var w in windows)
            {
                foreach (var target in windows)
                {
                    var button = new Button { Content = target.Title.Split('|')[0].Trim(), Margin = new Thickness(0,0,8,0),
                        Style = (Style)w.FindResource(w == target ? "Accent" : "Outline") };
                    button.Click += (_,_) =>
                    {
                        if (target.WindowState == WindowState.Minimized) target.WindowState = WindowState.Normal;
                        target.Activate();
                    };
                    target.Closed += (_,_) => button.IsEnabled = false;
                    target.AccountLabel += label => button.Content = label;
                    w.PracticeBar.Children.Add(button);
                }
            }
            foreach (var w in windows.AsEnumerable().Reverse()) w.Show();
            windows[0].Activate();
            windows[0].Nickname.Focus();
            await finished.Task;
        }
        finally { await TeamConnection.Stop(server); }
    }
}

public partial class TeamWindow
{
    internal Store? AccountStore { get; init; }
    internal string FirstKey = "";
    internal event Action<string>? AccountLabel;

    async void Register(object sender, RoutedEventArgs e)
    {
        var code = FirstKey != "" ? FirstKey : Secret.Password.Trim();
        var name = Nickname.Text.Trim();
        if (code.Length == 0 || Password.Password.Length < Credentials.LocalMinimum ||
            !System.Text.RegularExpressions.Regex.IsMatch(name, @"\A[\p{L}\p{N}_.-]{1,32}\z"))
        { AccountHelp.Text = "아이디(공백 없이 1~32자), 암호(4~128자), 가입 코드를 확인하세요. 첫 관리자는 코드가 필요 없습니다."; return; }
        Login.IsEnabled = false;
        try
        {
            await TeamConnection.Login(Endpoint.Text, new(name,Password.Password,code,SignupName.Text.Trim()));
            FirstKey = "";
            Secret.Clear();
            Secret.IsEnabled = true;
            RegisterButton.Content = "회원가입";
            Password.Clear();
            AccountHelp.Text = $"{name} 가입 완료  ·  암호를 다시 입력하고 로그인을 누르세요. 가입 코드는 비워 둡니다.";
        }
        catch (Exception ex) { AccountHelp.Text = ex.GetBaseException().Message; }
        finally { Login.IsEnabled = true; Password.Focus(); }
    }

    void AccountConnected()
    {
        AccountIntro.Visibility = Visibility.Collapsed;
        Workspace.Visibility = Visibility.Visible;
        var label = ChatName;
        Title = $"{label}  |  Collivon 팀";
        AccountLabel?.Invoke(label);
        Notice.Text = role == "admin" ? "오른쪽 위 관리자 → 계정과 초대에서 editor를 선택하고, 회원마다 새 초대 코드를 발급하세요." :
            "접속한 팀원은 방 만들기로 초대할 수 있습니다. 초대받은 방은 채팅 위에서 여세요.";
    }
}
