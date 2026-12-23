using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Collivon;

public partial class DiffWindow : Window
{
    private readonly List<Files.Comparison> pairs;

    internal DiffWindow(string path, List<Files.Comparison> pairs)
    {
        this.pairs = pairs;
        InitializeComponent();
        // Fluent centers the splitter over the left column by default.
        if (Viewer.FindName("Splitter") is GridSplitter splitter) splitter.HorizontalAlignment = HorizontalAlignment.Right;
        Title = Filename.Text = path;
        foreach (var pair in pairs) Versions.Items.Add(pair.Staged ? "스테이징한 변경" : "작업 폴더 변경");
        Versions.SelectedIndex = 0;
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape && !Versions.IsDropDownOpen) Close(); };
    }

    private void Compare(object sender, SelectionChangedEventArgs e)
    {
        var pair = pairs[Versions.SelectedIndex];
        Viewer.OldTextHeader = pair.Staged ? "HEAD" : "인덱스";
        Viewer.NewTextHeader = pair.Staged ? "인덱스" : "작업 폴더";
        Viewer.SetText(pair.Before, pair.After);
        Note.Text = pair.Before == pair.After ? "표시할 텍스트 차이가 없습니다. 파일 속성이나 Git 상태를 확인하세요."
            : "왼쪽은 변경 전, 오른쪽은 변경 후입니다. 줄바꿈과 인코딩 차이는 표시되지 않을 수 있습니다.";
    }

    private void Next(object sender, RoutedEventArgs e) => Viewer.NextDiff();
    private void Previous(object sender, RoutedEventArgs e) => Viewer.PreviousDiff();
}
