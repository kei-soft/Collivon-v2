using System.IO;
using System.IO.Packaging;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;

namespace Collivon;

internal static class Office
{
    const string Relations = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    const string Mime = "application/vnd.openxmlformats-officedocument.";
    static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    static readonly XNamespace X = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    static readonly Uri Word = new("/word/document.xml", UriKind.Relative);
    static readonly Uri Book = new("/xl/workbook.xml", UriKind.Relative);
    static readonly Uri Sheet = new("/xl/worksheets/sheet1.xml", UriKind.Relative);

    public static byte[] Write(string text, bool excel)
    {
        using var buffer = new MemoryStream();
        using (var package = Package.Open(buffer, FileMode.Create, FileAccess.ReadWrite))
        {
            PackagePart Part(Uri uri, string type, XElement xml)
            {
                var part = package.CreatePart(uri, Mime + type + "+xml", CompressionOption.Normal);
                using var stream = part.GetStream(FileMode.Create, FileAccess.Write);
                xml.Save(stream, SaveOptions.DisableFormatting);
                return part;
            }
            package.CreateRelationship(excel ? Book : Word, TargetMode.Internal, Relations + "/officeDocument");
            var lines = text.ReplaceLineEndings("\n").Split('\n');
            if (!excel)
            {
                Part(Word,"wordprocessingml.document.main", new XElement(W+"document", new XAttribute(XNamespace.Xmlns+"w", W),
                    new XElement(W+"body", lines.Select(line => new XElement(W+"p",
                        new XElement(W+"r", new XElement(W+"t", new XAttribute(XNamespace.Xml+"space","preserve"),line)))))));
            }
            else
            {
                var book = Part(Book,"spreadsheetml.sheet.main", new XElement(X+"workbook",
                    new XAttribute(XNamespace.Xmlns+"r",Relations), new XElement(X+"sheets",
                    new XElement(X+"sheet",new XAttribute("name","Collivon"),new XAttribute("sheetId",1),new XAttribute(XName.Get("id",Relations),"rId1")))));
                book.CreateRelationship(new Uri("worksheets/sheet1.xml",UriKind.Relative),TargetMode.Internal,Relations+"/worksheet","rId1");
                var rows = lines.Select(line => line.Split('\t')).ToArray();
                if (rows.Any(row => row.Length > 256 || row.Any(v => v.Length > 32767))) throw new IOException("최대 256열, 셀당 32,767자까지 지원합니다.");
                Part(Sheet,"spreadsheetml.worksheet", new XElement(X+"worksheet",
                    new XElement(X+"cols", new XElement(X+"col", new XAttribute("min",1),new XAttribute("max",rows.Max(r => r.Length)),
                        new XAttribute("width",32),new XAttribute("customWidth",1))),
                    new XElement(X+"sheetData", rows.Select(row => new XElement(X+"row",row.Select(v =>
                        new XElement(X+"c",new XAttribute("t","inlineStr"),new XElement(X+"is",new XElement(X+"t",new XAttribute(XNamespace.Xml+"space","preserve"),v)))))))));
            }
        }
        return buffer.ToArray();
    }

    public static string Read(Stream input, bool excel)
    {
        if (input.Length > 12_000_000) throw new IOException("문서는 12 MB까지 읽을 수 있습니다.");
        using var package = Package.Open(input,FileMode.Open,FileAccess.Read);
        XDocument ReadPart(Uri part)
        {
            using var stream = package.GetPart(part).GetStream();
            using var reader = XmlReader.Create(stream,new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit,
                MaxCharactersInDocument = 4_000_000, XmlResolver = null });
            return XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        }
        if (!excel) return string.Join("\n",ReadPart(Word).Descendants(W+"p").Select(p =>
            string.Concat(p.Descendants(W+"t").Select(t => t.Value))));
        var strings = new Uri("/xl/sharedStrings.xml", UriKind.Relative);
        static string Values(XElement cell) => string.Concat(cell.Descendants(X+"t").Select(t => t.Value));
        var lookup = package.PartExists(strings) ? ReadPart(strings).Descendants(X+"si").Select(Values).ToArray() : [];
        var sheet = ReadPart(Sheet);
        var text = new System.Text.StringBuilder();
        var firstRow = true;
        foreach (var row in sheet.Descendants(X+"row"))
        {
            if (text.Length > 65536) throw new IOException("팀 파일 크기를 초과했습니다.");
            if (!firstRow) text.Append('\n');
            firstRow = false;
            int column = 0;
            foreach (var cell in row.Elements(X+"c"))
            {
                int position = 0;
                foreach (char letter in (string?)cell.Attribute("r") ?? "")
                {
                    if (letter is < 'A' or > 'Z') break;
                    position = position * 26 + letter - 'A' + 1;
                    if (position > 256) throw new IOException("최대 256열을 지원합니다.");
                }
                if (position == 0) position = column + 1;
                if (position <= column || position > 256) throw new IOException("셀 순서를 확인하세요.");
                text.Append('\t',position - Math.Max(1,column));
                column = position;
                var value = cell.Element(X+"v")?.Value ?? "";
                var result = (string?)cell.Attribute("t") switch
                {
                    "s" => lookup[int.Parse(value)],
                    "inlineStr" => Values(cell),
                    _ => value
                };
                if (text.Length + result.Length > 65536) throw new IOException("팀 파일 크기를 초과했습니다.");
                text.Append(result.ReplaceLineEndings(" ").Replace('\t',' '));
            }
        }
        return text.ToString();
    }
}

public partial class TeamWindow
{
    void OfficeMenu(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = (Button)sender };
        void Option(string label, Func<Task> action, bool enabled)
        {
            var item = new MenuItem { Header = label, IsEnabled = enabled };
            item.Click += async (_,_) =>
            {
                try { await action(); }
                catch (Exception ex) { Notice.Text = ex.GetBaseException().Message; }
            };
            menu.Items.Add(item);
        }
        void Template(string title, string body) => Option("+  " + title, async () =>
        {
            var filename = Microsoft.VisualBasic.Interaction.InputBox("현재 방에 공유할 새 문서 이름",title,$"{title}-{DateTime.Today:yyyyMMdd}.md");
            if (filename != "") await AddPage(filename, $"# {title}\n\n" + body);
        }, CanEdit);
        Template("기획서","## 목표\n\n## 대상과 요구 사항\n\n## 추진 일정\n\n## 예산\n\n## 성공 기준");
        Template("회의록",$"일시 · {DateTime.Now:yyyy-MM-dd HH:mm}\n참석자 · \n\n## 논의 내용\n\n## 결정 사항\n\n## 후속 업무\n담당자\t기한\t할 일");
        Template("업무 보고서","## 핵심 결과\n\n## 실적과 근거\n\n## 위험 및 대응\n\n## 다음 계획");
        Template("업무 분석","## 현황과 수치\n\n## 원인 가설\n\n## 대안 비교\n\n## 권고안과 검증 방법");
        Option("두 AI로 병렬 분석…", () =>
        {
            if (Message.Text != "" && !Confirm("현재 채팅 초안을 분석 요청으로 교체할까요?")) return Task.CompletedTask;
            ConversationTabs.SelectedIndex = 0;
            Message.Text = "@Codex /병렬 현재 문서에서 실행 과제와 위험을 분석하고 담당자와 기한이 포함된 보고서를 작성해 줘.";
            Message.Focus();
            return Task.CompletedTask;
        }, CanEdit && current != null);
        menu.Items.Add(new Separator());
        Option("Word · Excel 내용 가져오기…", async () =>
        {
            var picker = new OpenFileDialog { Filter = "Word · Excel|*.docx;*.xlsx" };
            if (picker.ShowDialog(this) != true) return;
            var excel = Path.GetExtension(picker.FileName).Equals(".xlsx", StringComparison.OrdinalIgnoreCase);
            using var stream = File.OpenRead(picker.FileName);
            var body = Office.Read(stream,excel);
            if (string.IsNullOrWhiteSpace(body) || body.Length > 65536) throw new IOException("내용이 비어 있거나 65,536자를 초과합니다.");
            var name = Path.GetFileNameWithoutExtension(picker.SafeFileName) + (excel ? ".tsv" : ".txt");
            var preview = new TextBox { Text = body, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            var share = new Button { Content = $"{name} · 현재 방에 공유", Style = (Style)FindResource("Accent") };
            DockPanel.SetDock(share,Dock.Bottom);
            var dialog = new Window { Title = "추출된 텍스트 확인 · 서식 제외 · Excel은 sheet1의 저장된 값만", Owner = this,
                Width = 680, Height = 520, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new DockPanel { Margin = new Thickness(16), Children = { share, preview } } };
            share.Click += (_,_) => dialog.DialogResult = true;
            if (dialog.ShowDialog() == true) await AddPage(name, body);
        }, CanEdit);
        foreach (var ext in new[] { ".docx", ".xlsx" })
            Option(ext == ".docx" ? "Word로 저장…" : "Excel로 저장 · 탭으로 열 구분…", async () =>
            {
                if (current == null) return;
                var picker = new SaveFileDialog { FileName = Path.GetFileNameWithoutExtension(current.Base.Name) + ext,
                    DefaultExt = ext, Filter = $"문서|*{ext}", OverwritePrompt = false };
                if (picker.ShowDialog(this) != true) return;
                var bytes = Office.Write(current.Text,ext == ".xlsx");
                using var stream = File.Open(picker.FileName,FileMode.CreateNew,FileAccess.Write);
                await stream.WriteAsync(bytes);
                Notice.Text = "문서 사본을 저장했습니다.";
            }, current != null);
        Option("PDF 저장 · 인쇄…", () =>
        {
            var print = new PrintDialog();
            using var server = new System.Printing.LocalPrintServer();
            using var pdf = server.GetPrintQueues().FirstOrDefault(p => p.Name == "Microsoft Print to PDF");
            if (pdf != null) print.PrintQueue = pdf;
            if (current != null && print.ShowDialog() == true)
            {
                var doc = new FlowDocument(new Paragraph(new Run(current.Text))) { FontSize = 14, ColumnWidth = double.PositiveInfinity,
                    PageWidth = print.PrintableAreaWidth, PageHeight = print.PrintableAreaHeight, PagePadding = new Thickness(42) };
                print.PrintDocument(((IDocumentPaginatorSource)doc).DocumentPaginator, current.Base.Name);
            }
            return Task.CompletedTask;
        }, current != null);
        menu.IsOpen = true;
    }
}
