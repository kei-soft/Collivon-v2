using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace Collivon;

public partial class TerminalWindow : Window
{
    private readonly DispatcherTimer monitor = new() { Interval = TimeSpan.FromSeconds(1) };
    private int waiting;

    internal TerminalWindow(Project project)
    {
        InitializeComponent();
        Title = $"PowerShell  ·  {project.Name}";
        Folder.Text = Shell.WorkingDirectory = project.Folder;
        var exe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        if (!File.Exists(exe) || !Directory.Exists(project.Folder))
            throw new IOException("PowerShell 또는 프로젝트 폴더를 찾을 수 없습니다.");
        Shell.StartupCommandLine = $"\"{exe}\" -NoLogo -NoProfile";
        State.Text = "연결 중…";
        Loaded += (_, _) => { Shell.Terminal.Focus(); monitor.Start(); };
        monitor.Tick += (_, _) =>
        {
            if (Shell.ConPTYTerm.Process == null && ++waiting < 8) return;
            State.Text = Shell.ConPTYTerm.Process == null ? "연결 실패" : Running ? "PowerShell" : "세션 종료됨";
            if (Shell.ConPTYTerm.Process == null || !Running) monitor.Stop();
        };
    }

    internal bool Running => Shell.ConPTYTerm?.Process?.HasExited != true;

    private bool ConfirmStop() => !Running || MessageBox.Show(this,
        "이 터미널에서 실행 중인 작업이 종료될 수 있습니다. 계속할까요?", Title,
        MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    private async void Restart(object sender, RoutedEventArgs e)
    {
        if (!Directory.Exists(Folder.Text)) { MessageBox.Show(this, "폴더를 찾을 수 없습니다.", Title); return; }
        if (!ConfirmStop()) return;
        waiting = 0;
        State.Text = "연결 중…";
        await Shell.RestartTerm();
        monitor.Start();
        Shell.Terminal.Focus();
    }

    private void CheckClose(object? sender, CancelEventArgs e) => e.Cancel = !ConfirmStop();

    private void Stop(object? sender, EventArgs e)
    {
        monitor.Stop();
        var term = Shell.DisconnectConPTYTerm();
        if (term == null) return;
        if (term.Process is { HasExited: false } process)
        {
            try { process.Kill(true); }
            catch (InvalidOperationException) when (process.HasExited) { }
        }
    }
}
