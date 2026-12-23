using System.Windows;

namespace Collivon;

public partial class ProfileWindow : Window
{
    readonly TeamWindow team;
    readonly string? target;

    internal ProfileWindow(TeamWindow team, string? target, string name)
    {
        InitializeComponent();
        this.team = team;
        this.target = target;
        LoginId.Text = "아이디  ·  " + (target ?? team.Nickname.Text.Trim());
        ProfileName.Text = name;
        Hint.Text = "이름만 바꾸려면 새 비밀번호 두 칸을 비워 두세요.";
        if (target != null)
        {
            Title = "회원 정보 변경";
            CurrentLabel.Text = "관리자 본인의 현재 비밀번호";
            Hint.Text += " 비밀번호를 바꾸면 해당 회원의 연결이 종료됩니다.";
        }
        Closing += (_, e) => e.Cancel = !Form.IsEnabled;
    }

    async void Submit(object sender, RoutedEventArgs e)
    {
        if (!Form.IsEnabled) return;
        if (Next.Password != Confirm.Password) { Error.Text = "새 비밀번호가 일치하지 않습니다."; return; }
        if (Current.Password.Length == 0) { Error.Text = "현재 비밀번호를 입력하세요."; return; }
        Form.IsEnabled = false;
        try
        {
            await team.UpdateProfile(target, ProfileName.Text.Trim(), Current.Password, Next.Password);
            Form.IsEnabled = true;
            DialogResult = true;
        }
        catch (Exception ex) { Error.Text = ex.GetBaseException().Message; }
        finally { Form.IsEnabled = true; Current.Clear(); }
    }
}
