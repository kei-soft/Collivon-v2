using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Collivon;

public partial class MainWindow
{
    private bool showGit;
    private int revision;
    private bool staging;

    private void TogglePanel(object sender, RoutedEventArgs e)
    {
        if (Projects.SelectedItem == null) return;
        panelOpen = !panelOpen;
        Panel.Visibility = panelOpen ? Visibility.Visible : Visibility.Collapsed;
        if (panelOpen) RefreshPanel();
    }

    private void RefreshClick(object sender, RoutedEventArgs e) => RefreshPanel();
    private void ShowFiles(object sender, RoutedEventArgs e) { showGit = false; RefreshPanel(); }
    private void ShowChanges(object sender, RoutedEventArgs e) { showGit = true; RefreshPanel(); }

    private async void RefreshPanel()
    {
        if (Projects.SelectedItem is not Project project || !panelOpen) return;
        var request = ++revision;
        (showGit ? ChangesTab : FilesTab).SetResourceReference(BackgroundProperty, "Tint");
        (showGit ? FilesTab : ChangesTab).Background = Brushes.Transparent;
        Branch.Visibility = GitActions.Visibility = Visibility.Collapsed;
        Tree.Visibility = showGit ? Visibility.Collapsed : Visibility.Visible;
        Changes.Visibility = showGit ? Visibility.Visible : Visibility.Collapsed;
        PanelNote.Text = "";
        try
        {
            if (showGit)
            {
                Changes.ItemsSource = null;
                ChangesTab.Content = "Git 변경";
                PanelNote.Text = "변경 사항을 확인하고 있습니다…";
                var branch = await Files.CurrentBranch(project.Folder);
                var changes = await Files.Changes(project.Folder);
                if (request != revision) return;
                Branch.Text = branch;
                Branch.ToolTip = branch;
                Branch.Visibility = GitActions.Visibility = Visibility.Visible;
                Changes.ItemsSource = changes;
                UpdateGitActions();
                ChangesTab.Content = $"Git 변경  {changes.Count}";
                PanelNote.Text = changes.Count == 0 ? "변경된 파일이 없습니다." : "";
            }
            else
            {
                Tree.Items.Clear();
                Populate(Tree.Items, project.Folder);
                if (Tree.Items.Count == 0) PanelNote.Text = "폴더가 비어 있습니다.";
            }
        }
        catch (Exception ex) { if (request == revision) PanelNote.Text = ex.Message; }
    }

    private bool HasActiveRun(Project p) => Active.Any(s => s.Project == p);

    private void SelectedChange(object sender, SelectionChangedEventArgs e) => UpdateGitActions();

    private void UpdateGitActions()
    {
        GitActions.IsEnabled = !staging && Projects.SelectedItem is Project p && !HasActiveRun(p);
        GitActions.ToolTip = GitActions.IsEnabled ? null : "에이전트와 Git 작업이 끝나면 사용할 수 있습니다.";
        var change = Changes.SelectedItem as Change;
        AddChange.IsEnabled = change != null && change.Code[1] != ' ';
        Unstage.IsEnabled = change != null && change.Code[0] is not (' ' or '?');
    }

    private async void StageClick(object sender, RoutedEventArgs e)
    {
        if (Changes.SelectedItem is not Change change || staging || HasActiveRun(Current.Project)) return;
        if (AddChange.IsEnabled && Unstage.IsEnabled &&
            MessageBox.Show(this, $"{change.Path}\n스테이징한 버전과 작업 폴더의 내용이 다릅니다. 현재 스테이징한 버전을 교체하거나 해제할까요?",
                "스테이징 변경", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        staging = true;
        UpdateGitActions();
        try { await Files.Stage(Current.Project.Folder, change.Path, sender == AddChange); }
        catch (Exception ex) { if (IsVisible) Alert(ex.Message); }
        finally { staging = false; if (IsVisible) RefreshPanel(); }
    }

    private void ManageGit(object sender, RoutedEventArgs e)
    {
        if (staging || HasActiveRun(Current.Project)) return;
        var dialog = new GitDialog(Current.Project.Folder) { Owner = this };
        dialog.ShowDialog();
        if (dialog.Checkout != null) ActivateFolder(dialog.Checkout);
        else RefreshPanel();
    }

    private void Populate(ItemCollection items, string folder)
    {
        var entries = new DirectoryInfo(folder).EnumerateFileSystemInfos()
            .Where(f => f.Name != ".git" && !f.Attributes.HasFlag(FileAttributes.ReparsePoint))
            .OrderByDescending(f => f is DirectoryInfo).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var f in entries.Take(501))
        {
            if (items.Count == 500) { items.Add("첫 500개 항목만 표시합니다."); break; }
            var dir = f is DirectoryInfo;
            var header = new StackPanel { Orientation = Orientation.Horizontal };
            var icon = new TextBlock
            {
                Style = (Style)FindResource("Glyph"), FontSize = 15, Text = dir ? "\uE8B7" : "\uE7C3",
                Margin = new(0, 0, 8, 0)
            };
            icon.SetResourceReference(TextBlock.ForegroundProperty, dir ? "Primary" : "Muted");
            header.Children.Add(icon);
            header.Children.Add(new TextBlock { Text = f.Name, VerticalAlignment = VerticalAlignment.Center });
            var node = new TreeViewItem { Header = header, Tag = f, ToolTip = f.FullName };
            if (dir) node.Items.Add(null);
            items.Add(node);
        }
    }

    private void Expand(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not TreeViewItem { Tag: DirectoryInfo dir } node || node.Items.Count != 1 || node.Items[0] != null) return;
        node.Items.Clear();
        try { Populate(node.Items, dir.FullName); }
        catch (Exception ex) { node.Items.Add(ex.Message); }
    }

    private void FileKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) OpenFile(sender, e);
    }

    private void ChangeKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) OpenChange(sender, e);
    }

    private void OpenFile(object sender, RoutedEventArgs e)
    {
        if (Tree.SelectedItem is not TreeViewItem { Tag: FileInfo file }) return;
        try
        {
            new EditorWindow(Current.Project.Folder, file.FullName) { Owner = this }.ShowDialog();
            RefreshPanel();
        }
        catch (Exception ex) { Alert(ex.Message); }
    }

    private async void OpenChange(object sender, RoutedEventArgs e)
    {
        if (Changes.SelectedItem is not Change change) return;
        try
        {
            var project = Current.Project;
            var pairs = await Files.Diff(project.Folder, change);
            if (IsVisible && Current.Project == project)
                new DiffWindow(change.Path, pairs) { Owner = this }.ShowDialog();
        }
        catch (Exception ex) { if (IsVisible) Alert(ex.Message); }
    }
}
