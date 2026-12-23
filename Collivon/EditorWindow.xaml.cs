using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Rendering;
using ICSharpCode.AvalonEdit.Search;
using Microsoft.Win32;

namespace Collivon;

public partial class EditorWindow : Window
{
    private TextFile file;
    private readonly string folder;
    private readonly SearchPanel search;

    internal EditorWindow(string folder, string path)
    {
        this.folder = folder;
        file = new(folder, path);
        InitializeComponent();
        var extension = Path.GetExtension(path);
        Markdown.Visibility = extension.Equals(".md", StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
        Editor.SyntaxHighlighting = HighlightingManager.Instance.GetDefinitionByExtension(extension);
        Editor.TextArea.TextView.LineTransformers.Add(new Contrast());
        search = SearchPanel.Install(Editor);
        Editor.TextArea.Caret.PositionChanged += (_, _) => UpdatePosition();
        Editor.Document.UndoStack.PropertyChanged += (_, _) => UpdateTitle();
        Loaded += (_, _) => Editor.Focus();
        LoadText();
    }

    internal sealed class Contrast : IVisualLineTransformer
    {
        public void Transform(ITextRunConstructionContext context, IList<VisualLineElement> elements)
        {
            if (context.TextView.GetValue(System.Windows.Documents.TextElement.ForegroundProperty) is not SolidColorBrush { Color.R: > 180 }) return;
            foreach (var element in elements)
            {
                var style = element.TextRunProperties;
                if (style.ForegroundBrush is SolidColorBrush { Color: var c } && c.R + c.G * 2 + c.B < 540)
                    style.SetForegroundBrush(new SolidColorBrush(Color.FromRgb((byte)(115 + c.R / 2),
                        (byte)(125 + c.G / 2), (byte)(135 + c.B * 0.46))));
            }
        }
    }

    private void UpdatePosition() => Position.Text = $"{Editor.TextArea.Caret.Line}행   {Editor.TextArea.Caret.Column}열";
    private void UpdateTitle()
    {
        Title = Filename.Text = (!Editor.Document.UndoStack.IsOriginalFile ? "●  " : "") + Path.GetRelativePath(folder, file.Path);
        SaveButton.IsEnabled = !Editor.Document.UndoStack.IsOriginalFile;
    }

    private void LoadText()
    {
        Editor.Text = file.Text;
        Editor.IsModified = false;
        Info.Text = $"{file.Format}    ·    Ctrl+F 찾기    ·    Ctrl+S 저장";
        if (Preview.IsVisible) Preview.Document = MessageDocument.Render(file.Text);
        UpdateTitle();
        UpdatePosition();
    }

    private void TogglePreview(object sender, RoutedEventArgs e)
    {
        var show = Editor.IsVisible;
        if (show) Preview.Document = MessageDocument.Render(Editor.Text);
        Markdown.Content = show ? "편집" : "미리 보기";
        Preview.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        Editor.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        if (!show) Editor.Focus();
    }

    private void Reload(object sender, RoutedEventArgs e)
    {
        if (Editor.IsModified && MessageBox.Show(this, "저장하지 않은 수정을 버리고 다시 불러올까요?", Title,
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try { file = new(folder, file.Path); LoadText(); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, Title); }
    }

    private void SaveCopy(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { OverwritePrompt = false, FileName = Path.GetFileName(file.Path), InitialDirectory = Path.GetDirectoryName(file.Path), Title = "새 파일로 사본 저장" };
        if (dialog.ShowDialog(this) != true) return;
        try { file.Save(Editor.Text, dialog.FileName); Info.Text = "사본 저장 완료  ·  원본은 그대로 유지됩니다."; }
        catch (Exception ex) { MessageBox.Show(this, "새 파일 이름을 사용하세요.\n" + ex.Message, Title); }
    }

    private void SaveClick(object sender, RoutedEventArgs e) => Save();

    private bool Save()
    {
        if (!Editor.IsModified) return true;
        try
        {
            file.Save(Editor.Text);
            Editor.IsModified = false;
            Info.Text = $"{file.Format}    ·    저장됨";
            return true;
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "저장 실패"); return false; }
    }

    private void CheckSave(object? sender, CancelEventArgs e)
    {
        if (!Editor.IsModified) return;
        var answer = MessageBox.Show(this, "변경 내용을 저장할까요?", Title, MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question, MessageBoxResult.Cancel);
        e.Cancel = answer == MessageBoxResult.Cancel || (answer == MessageBoxResult.Yes && !Save());
    }

    private void Shortcut(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control) Save();
        else if (e.Key == Key.Escape && search.IsClosed) Close();
        else return;
        e.Handled = true;
    }
}
