using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using ColorCode;
using ColorCode.Compilation;
using ColorCode.Parsing;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Md = Markdig.Extensions.Tables;

namespace Collivon;

internal static class MessageDocument
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().DisableHtml().UsePipeTables().Build();
    private static readonly LanguageParser Parser = new(new LanguageCompiler(new(), new()),
        new ColorCode.Common.LanguageRepository(Languages.All.ToDictionary(l => l.Id)));
    private static readonly FontFamily Mono = new("Consolas, Malgun Gothic");

    public static FlowDocument Render(string text)
    {
        var doc = new FlowDocument { PagePadding = new Thickness(0), FontSize = 14, LineHeight = 22 };
        doc.SetResourceReference(FlowDocument.ForegroundProperty, "Ink");
        try
        {
            if (text.Length <= 150_000) Blocks(Markdown.Parse(text, Pipeline), doc.Blocks);
        }
        catch (Exception) { doc.Blocks.Clear(); }
        if (doc.Blocks.Count == 0) doc.Blocks.Add(new Paragraph(new Run(text)));
        return doc;
    }

    private static void Blocks(ContainerBlock source, BlockCollection target)
    {
        foreach (var block in source)
        {
            switch (block)
            {
                case CodeBlock code:
                    var body = code.Lines.ToString();
                    var lang = (code as FencedCodeBlock)?.Info ?? "";
                    var header = new Paragraph(new Run(lang.Length == 0 ? "code" : lang)) { FontSize = 12, Margin = new(0, 6, 0, 2) };
                    var copy = new Button { Content = "코드 복사", Style = (Style)Application.Current.FindResource("Flat"), MinHeight = 20, Padding = new(7, 0, 7, 0), Margin = new(10, 0, 0, 0) };
                    copy.Click += (_, _) => MainWindow.CopyText(body);
                    header.Inlines.Add(new InlineUIContainer(copy) { BaselineAlignment = BaselineAlignment.Center });
                    target.Add(header);
                    var paragraph = Code(body, lang);
                    paragraph.SetResourceReference(TextElement.BackgroundProperty, "Light");
                    paragraph.Padding = new(12, 8, 12, 8);
                    target.Add(paragraph);
                    break;
                case ListBlock list:
                    var items = new List { MarkerStyle = list.IsOrdered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
                        Padding = new(23, 0, 0, 0), Margin = new(0, 4, 0, 4) };
                    foreach (var item in list.OfType<ListItemBlock>())
                    {
                        var row = new ListItem();
                        Blocks(item, row.Blocks);
                        items.ListItems.Add(row);
                    }
                    target.Add(items);
                    break;
                case Md.Table table:
                    var grid = new Table { CellSpacing = 1, Margin = new(0, 6, 0, 6) };
                    var group = new TableRowGroup();
                    grid.RowGroups.Add(group);
                    foreach (var r in table.OfType<Md.TableRow>())
                    {
                        var row = new TableRow { FontWeight = r.IsHeader ? FontWeights.SemiBold : FontWeights.Normal };
                        group.Rows.Add(row);
                        foreach (var c in r.OfType<Md.TableCell>())
                        {
                            var cell = new TableCell { Padding = new(6, 2, 6, 2) };
                            cell.SetResourceReference(TextElement.BackgroundProperty, r.IsHeader ? "Tint" : "Light");
                            Blocks(c, cell.Blocks);
                            row.Cells.Add(cell);
                        }
                    }
                    target.Add(grid);
                    break;
                case QuoteBlock quote:
                    var section = new Section { BorderThickness = new(3, 0, 0, 0), Padding = new(12, 0, 0, 0) };
                    section.SetResourceReference(System.Windows.Documents.Block.BorderBrushProperty, "Primary");
                    Blocks(quote, section.Blocks);
                    target.Add(section);
                    break;
                case ThematicBreakBlock:
                    var line = new Paragraph { BorderThickness = new(0, 1, 0, 0), LineHeight = 2 };
                    line.SetResourceReference(System.Windows.Documents.Block.BorderBrushProperty, "Line");
                    target.Add(line);
                    break;
                case LeafBlock leaf when leaf.Inline != null:
                    var p = new Paragraph { Margin = new(0, 3, 0, 4) };
                    if (leaf is HeadingBlock h)
                    {
                        p.FontWeight = FontWeights.Bold;
                        p.FontSize = Math.Max(15, 23 - h.Level * 2);
                        p.LineHeight = p.FontSize + 7;
                        p.Margin = new(0, 9, 0, 5);
                    }
                    Inlines(leaf.Inline, p.Inlines);
                    target.Add(p);
                    break;
                case ContainerBlock nested: Blocks(nested, target); break;
            }
        }
    }

    private static void Inlines(ContainerInline source, InlineCollection target)
    {
        foreach (var token in source)
        {
            switch (token)
            {
                case LineBreakInline: target.Add(new LineBreak()); break;
                case CodeInline code:
                    var run = new Run(code.Content) { FontFamily = Mono };
                    run.SetResourceReference(TextElement.ForegroundProperty, "Primary");
                    run.SetResourceReference(TextElement.BackgroundProperty, "Tint");
                    target.Add(run);
                    break;
                case ContainerInline nested:
                    Span span = nested switch
                    {
                        EmphasisInline { DelimiterCount: 1 } => new Italic(),
                        EmphasisInline => new Bold(),
                        LinkInline link => new Underline { ToolTip = link.Url },
                        _ => new Span()
                    };
                    Inlines(nested, span.Inlines);
                    target.Add(span);
                    break;
                case AutolinkInline link: target.Add(new Run(link.Url)); break;
                case HtmlEntityInline entity: target.Add(new Run(entity.Transcoded.ToString())); break;
                default: target.Add(new Run(token.ToString())); break;
            }
        }
    }

    public static Paragraph Code(string text, string language)
    {
        var p = new Paragraph { FontFamily = Mono, FontSize = 13, LineHeight = 20, Margin = new(0) };
        var key = language.TrimStart('.').ToLowerInvariant() switch
        {
            "cs" or "csharp" => "c#", "py" => "python", "js" => "javascript", "ts" => "typescript",
            "ps1" or "pwsh" => "powershell", "xaml" or "csproj" => "xml", "c++" => "cpp",
            var value => value
        };
        var lexer = Languages.All.FirstOrDefault(l => l.Id == key);
        if (lexer != null && text.Length <= 32_000)
        {
            try
            {
                Parser.Parse(text, lexer, (part, scopes) => Paint(p.Inlines, part, scopes, 0, part.Length));
                return p;
            }
            catch (Exception) { p.Inlines.Clear(); }
        }
        p.Inlines.Add(new Run(text));
        return p;
    }

    private static void Paint(InlineCollection target, string text, IList<Scope> scopes, int start, int end)
    {
        foreach (var scope in scopes)
        {
            if (scope.Index < start || scope.Index + scope.Length > end) continue;
            if (start < scope.Index) target.Add(new Run(text[start..scope.Index]));
            var span = new Span();
            span.SetResourceReference(TextElement.ForegroundProperty, "Code." + scope.Name);
            target.Add(span);
            start = scope.Index + scope.Length;
            Paint(span.Inlines, text, scope.Children, scope.Index, start);
        }
        if (start < end) target.Add(new Run(text[start..end]));
    }
}
