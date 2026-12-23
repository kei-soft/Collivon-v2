using System.Windows;

namespace Collivon;

public partial class SessionDialog : Window
{
    private readonly Session session;
    internal bool Deleted { get; private set; }

    internal SessionDialog(Session s)
    {
        InitializeComponent();
        session = s;
        Provider.Text = s.Agent;
        SessionName.Text = s.Title;
        Pinned.IsChecked = s.Pinned;
        Saved.Visibility = Remove.Visibility = s.Configurable ? Visibility.Collapsed : Visibility.Visible;
        Remove.IsEnabled = !s.Running;
        Options.IsEnabled = s.Configurable;
        Model.ItemsSource = Agent.Models(s.Agent);
        Model.Text = s.Model;
        Effort.ItemsSource = Agent.Efforts.Select(x => x == "" ? "CLI 기본값" : x);
        Effort.SelectedIndex = Array.IndexOf(Agent.Efforts, s.Effort);
        Hint.Text = s.Configurable ? "모델과 권한은 첫 요청을 보낸 뒤 고정됩니다." : "모델과 추론 강도를 변경하려면 새 세션을 시작하세요.";
    }

    private void Save(object sender, RoutedEventArgs e)
    {
        if (session.Configurable)
        {
            session.Model = Model.Text.Trim();
            session.Effort = Agent.Efforts[Math.Max(0, Effort.SelectedIndex)];
        }
        else if (string.IsNullOrWhiteSpace(SessionName.Text)) { SessionName.Focus(); return; }
        DialogResult = true;
    }

    private void Delete(object sender, RoutedEventArgs e)
    {
        if (session.Running || MessageBox.Show(this, "이 세션의 로컬 대화 기록을 삭제할까요? CLI 자체 기록과 프로젝트 파일은 유지됩니다.",
            "세션 삭제", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        Deleted = true;
        DialogResult = true;
    }
}
