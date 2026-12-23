using System.IO;
using System.Windows;
using System.Text.RegularExpressions;
using Collivon.Collaboration;
using Microsoft.AspNetCore.SignalR.Client;

namespace Collivon;

internal sealed class Messenger(Store settings, string endpoint, string key)
{
    public Store Settings => settings;
    public string Endpoint => endpoint;
    public string FirstKey { get; set; } = key;
    readonly TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    int windows;

    internal static async Task Run(string home)
    {
        var name = "Collivon.Messenger." + Path.GetFileName(home);
        using var launches = new Semaphore(0, int.MaxValue, name,
            new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = true }, out var first);
        if (!first)
        {
            launches.Release();
            return;
        }

        using var settings = new Store(Path.Combine(home, "history.db"));
        App.ApplyTheme(settings.Dark);
        var (server, address, key) = await TeamConnection.Host(Path.Combine(home, "ThreeAccounts"), accounts: true);
        try
        {
            var session = new Messenger(settings, address, key);
            var login = new MessengerLogin(session, address, "");
            login.Loaded += MainWindow.CheckUpdates;
            session.Show(login);
            var listener = ThreadPool.RegisterWaitForSingleObject(launches, (_, _) =>
                login.Dispatcher.InvokeAsync(() =>
                {
                    if (!session.done.Task.IsCompleted) session.Login(address);
                }), null, Timeout.Infinite, false);
            try { await session.done.Task; }
            finally { listener.Unregister(null); }
        }
        finally { await TeamConnection.Stop(server); }
    }

    public void Login(string address, string invite = "") => Show(new MessengerLogin(this, address, invite));

    public void Show(Window window)
    {
        var count = Application.Current.Windows.Cast<Window>().Count(w => w.IsVisible && w.GetType() == window.GetType());
        if (count > 0)
        {
            var area = SystemParameters.WorkArea;
            var offset = 36 * (count % 5);
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = area.Left + Math.Max(0, Math.Min(area.Width - window.Width, (area.Width - window.Width) / 2 + offset));
            window.Top = area.Top + Math.Max(0, Math.Min(area.Height - window.Height, (area.Height - window.Height) / 2 + offset));
        }
        windows++;
        window.Closed += (_, _) => { if (--windows == 0) done.TrySetResult(); };
        window.Show();
    }
}

public partial class MessengerLogin : Window
{
    readonly Messenger session;
    bool signup, creatingFirst;
    int Minimum => Remote.IsChecked == true ? Credentials.ServerMinimum : Credentials.LocalMinimum;
    bool First => Remote.IsChecked != true && session.FirstKey.Length != 0;

    internal MessengerLogin(Messenger session, string address, string invite)
    {
        this.session = session;
        InitializeComponent();
        if (address != session.Endpoint)
        {
            Remote.IsChecked = true;
            Address.Text = address;
        }
        if (invite != "")
        {
            Remote.IsEnabled = Address.IsEnabled = false;
            Invite.Password = invite;
            Invite.IsEnabled = false;
        }
        SetMode(First || invite != "");
        Activated += (_, _) =>
        {
            if (creatingFirst && !First) SetMode(false);
        };
        Loaded += (_, _) => User.Focus();
        Closing += (_, e) => e.Cancel = !Form.IsEnabled;
    }

    void SetMode(bool register)
    {
        signup = register;
        creatingFirst = register && First;
        Title = "Collivon  ·  " + (register ? "회원가입" : "로그인");
        Heading.Text = !register ? "로그인" : First ? "첫 계정 만들기" : "회원가입";
        Hint.Text = !register ? "아이디와 비밀번호를 입력하세요." :
            (First ? "첫 가입자가 팀 관리자가 됩니다." : Invite.IsEnabled ? "관리자에게 받은 초대 코드를 입력하세요." : "초대가 적용되었습니다.") + $"\n비밀번호는 {Minimum}자 이상으로 설정하세요.";
        NameArea.Visibility = register ? Visibility.Visible : Visibility.Collapsed;
        CodeArea.Visibility = register && !First && Invite.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        Submit.Content = register ? "가입하고 시작하기" : "로그인";
        Switch.Content = register ? "이미 계정이 있어요 · 로그인" : "회원가입";
        Error.Text = "";
    }

    void ChangeMode(object sender, RoutedEventArgs e) => SetMode(!signup);
    void ChangeServer(object sender, RoutedEventArgs e)
    {
        Address.Visibility = Remote.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        Pass.Clear();
        Invite.Clear();
        SetMode(First);
    }

    void Theme(object sender, RoutedEventArgs e) => App.SwitchTheme(session.Settings);

    async void Enter(object sender, RoutedEventArgs e)
    {
        if (!Form.IsEnabled) return;
        var address = Remote.IsChecked == true ? Address.Text.Trim() : session.Endpoint;
        var code = !signup ? "" : First ? session.FirstKey : Invite.Password.Trim();
        if (address == "") { Error.Text = "팀 서버 주소를 입력하세요."; return; }
        if (!Regex.IsMatch(User.Text.Trim(), @"\A[\p{L}\p{N}_.-]{1,32}\z"))
        { Error.Text = "아이디에는 문자, 숫자, 밑줄, 점, 하이픈만 사용할 수 있습니다."; return; }
        var display = signup ? ProfileName.Text.Trim() : "";
        if (display.Length > 0 && !Credentials.ValidDisplayName(display))
        { Error.Text = "이름은 문자, 숫자, 한 칸 공백, 밑줄, 점, 하이픈으로 32자까지 입력하세요."; return; }
        if (Pass.Password.Length < Minimum) { Error.Text = $"비밀번호를 {Minimum}자 이상 입력하세요."; return; }
        if (signup && code == "") { Error.Text = "초대 코드를 입력하세요."; return; }
        Form.IsEnabled = false;
        Error.Text = "연결 중…";
        var chat = new TeamWindow { MessengerSession = session };
        chat.Endpoint.Text = address;
        chat.Nickname.Text = User.Text.Trim();
        chat.SignupName.Text = display;
        chat.Password.Password = Pass.Password;
        chat.Secret.Password = code;
        await chat.Connect(false);
        Form.IsEnabled = true;
        if (!chat.Workspace.IsEnabled)
        {
            Error.Text = chat.Notice.Text;
            chat.Close();
            return;
        }
        session.Show(chat);
        Close();
        chat.Message.Focus();
    }
}

public partial class TeamWindow
{
    internal Messenger? MessengerSession { get; init; }
    bool logout, arranged;

    void MessengerConnected()
    {
        Title = $"Collivon  ·  {ChatName}";
        Brand.Text = "Collivon";
        Connection.Text = ChatName + (role == "admin" ? "  ·  관리자" : role == "viewer" ? "  ·  열람 전용" : "");
        AccountActions.Visibility = Visibility.Visible;
        InviteMember.Visibility = Manage.Visibility;
        Share.Visibility = ShareHint.Visibility = Visibility.Collapsed;
        if (arranged) return;
        arranged = true;
        DesktopAlerts.IsChecked=MessengerSession!.Settings.Notifications;
        ((System.Collections.Specialized.INotifyCollectionChanged)Channels.Items).CollectionChanged += (_, _) => ArrangeRooms();
        ArrangeRooms();
        RoomList.SelectionChanged += (_, _) => {
            if (!arranging && RoomList.SelectedItem is string channel) Channels.SelectedItem = channel;
        };
        Closed += (_, _) => { if (logout) MessengerSession!.Login(Endpoint.Text); };
        ShowDocuments(false);
        Notice.Text = "공개 채널은 팀 전체가 볼 수 있습니다. 선택한 사람과 대화하려면 방 만들기를 누르세요.";
    }

    void ShowDocuments(bool show)
    {
        Workspace.ColumnDefinitions[0].Width = show ? new GridLength(1, GridUnitType.Star) : new GridLength(245);
        Workspace.ColumnDefinitions[1].Width = show ? new GridLength(355) : new GridLength(1, GridUnitType.Star);
        DocumentsPanel.Visibility = PeoplePanel.Visibility = ChannelPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        RoomSidebar.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        DocumentsButton.Content = show ? "채팅으로" : "공동 문서";
    }

    void ToggleDocuments(object sender, RoutedEventArgs e) => ShowDocuments(!DocumentsPanel.IsVisible);
    void AnotherLogin(object sender, RoutedEventArgs e) => MessengerSession!.Login(Endpoint.Text);
    void Logout(object sender, RoutedEventArgs e)
    {
        logout = true;
        Close();
        logout = false;
    }

    async void InviteAccount(object sender, RoutedEventArgs e)
    {
        InviteMember.IsEnabled = false;
        try
        {
            var code = await ConnectionHub.InvokeAsync<string>("Invite", "editor");
            if (!closed) MessengerSession!.Login(Endpoint.Text, code);
        }
        catch (Exception ex) { Notice.Text = ex.GetBaseException().Message; }
        finally { InviteMember.IsEnabled = true; }
    }
}
