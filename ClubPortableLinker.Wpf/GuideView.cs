namespace ClubPortableLinker.Wpf;

using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

// Справка в новом окне: тот же GUIDE.md, вшитый в exe, плюс раздел «Если что-то пошло не так»
// из ErrorHelp — как у старого окна (Form1.HelpWindow), но без перехода в старое окно.
// Разметка простая и своя: заголовки (setext и #), списки, `код`, **жирный**, блоки кода
// с отступом 4 пробела. Слева оглавление, сверху поиск (Enter — следующее совпадение).
public sealed class GuideView : UserControl
{
    private readonly FlowDocument _doc = new();
    private readonly FlowDocumentScrollViewer _viewer = new();
    private readonly ListBox _toc = new();
    private readonly TextBox _search = new();
    private readonly List<(string Title, int Level, Block Block)> _headings = [];
    private TextPointer? _lastFound;

    public GuideView()
    {
        var root = new DockPanel { Margin = new Thickness(28, 24, 28, 24) };

        var side = new DockPanel { Width = 280, Margin = new Thickness(0, 0, 18, 0) };
        var searchBox = new Border
        {
            Background = Res<Brush>("Surface2"), BorderBrush = Res<Brush>("Line"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 0, 12, 0), Height = 40, Margin = new Thickness(0, 0, 0, 12)
        };
        var hint = new TextBlock { Text = "Поиск (Enter — дальше)", Foreground = Res<Brush>("Ash"), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        _search.TextChanged += (_, _) => { hint.Visibility = _search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed; _lastFound = null; };
        _search.KeyDown += (_, e) => { if (e.Key == Key.Enter) { FindNext(); e.Handled = true; } };
        System.Windows.Automation.AutomationProperties.SetName(_search, "Поиск по справке");
        searchBox.Child = new Grid { Children = { hint, _search } };
        DockPanel.SetDock(searchBox, Dock.Top);
        side.Children.Add(new TextBlock { Text = "Справка", Style = Res<Style>("H1"), Margin = new Thickness(0, 0, 0, 14) });
        DockPanel.SetDock(side.Children[0], Dock.Top);
        side.Children.Add(searchBox);

        _toc.Background = Brushes.Transparent;
        _toc.BorderThickness = new Thickness(0);
        _toc.Foreground = Res<Brush>("Soft");
        _toc.FontFamily = Res<FontFamily>("Body");
        _toc.FontSize = 13;
        ScrollViewer.SetHorizontalScrollBarVisibility(_toc, ScrollBarVisibility.Disabled);
        _toc.SelectionChanged += (_, _) =>
        {
            if (_toc.SelectedIndex >= 0 && _toc.SelectedIndex < _headings.Count) _headings[_toc.SelectedIndex].Block.BringIntoView();
        };
        side.Children.Add(_toc);
        DockPanel.SetDock(side, Dock.Left);
        root.Children.Add(side);

        _doc.Background = Brushes.Transparent;
        _doc.Foreground = Res<Brush>("Soft");
        _doc.FontFamily = Res<FontFamily>("Body");
        _doc.FontSize = 14;
        _doc.PagePadding = new Thickness(26, 20, 26, 30);
        _doc.TextAlignment = TextAlignment.Left;
        _viewer.Document = _doc;
        _viewer.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        _viewer.IsToolBarVisible = false;
        root.Children.Add(new Border
        {
            Background = Res<Brush>("Panel"), BorderBrush = Res<Brush>("LineSoft"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14), Child = _viewer
        });

        Content = root;
        Render(Form1.GuideMarkdown() + Form1.TroubleshootingMarkdown());
        foreach (var (title, level, _) in _headings)
        {
            _toc.Items.Add(new TextBlock
            {
                Text = title, TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(level <= 2 ? 0 : 14, level <= 2 ? 6 : 2, 0, 2),
                FontWeight = level <= 2 ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = Res<Brush>(level <= 2 ? "Text" : "Muted")
            });
        }
    }

    // Перейти к разделу по началу заголовка (как Form1.OpenGuide(section)).
    public void GoTo(string? section)
    {
        if (string.IsNullOrWhiteSpace(section)) return;
        var index = _headings.FindIndex(h => h.Title.StartsWith(section, StringComparison.CurrentCultureIgnoreCase));
        if (index >= 0) _toc.SelectedIndex = index;
    }

    public void FocusSearch() => _search.Focus();

    private void FindNext()
    {
        var query = _search.Text.Trim();
        if (query.Length == 0) return;
        var found = Find(_lastFound ?? _doc.ContentStart, query) ?? Find(_doc.ContentStart, query);
        if (found is null) return;
        var end = found.GetPositionAtOffset(query.Length) ?? found;
        _viewer.Selection?.Select(found, end);
        (found.Paragraph as FrameworkContentElement ?? found.Parent as FrameworkContentElement)?.BringIntoView();
        _lastFound = end;
    }

    private static TextPointer? Find(TextPointer from, string query)
    {
        for (var p = from; p is not null; p = p.GetNextContextPosition(LogicalDirection.Forward))
        {
            if (p.GetPointerContext(LogicalDirection.Forward) != TextPointerContext.Text) continue;
            var run = p.GetTextInRun(LogicalDirection.Forward);
            var at = run.IndexOf(query, StringComparison.CurrentCultureIgnoreCase);
            if (at >= 0) return p.GetPositionAtOffset(at);
        }

        return null;
    }

    // ───────────── разметка ─────────────

    private void Render(string markdown)
    {
        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        var paragraph = new StringBuilder();
        List? list = null;
        var i = 0;

        void Flush()
        {
            if (paragraph.Length > 0)
            {
                _doc.Blocks.Add(Para(paragraph.ToString().Trim()));
                paragraph.Clear();
            }
        }

        while (i < lines.Length)
        {
            var line = lines[i];
            var next = i + 1 < lines.Length ? lines[i + 1] : "";

            if (line.Trim().Length > 0 && Regex.IsMatch(next, @"^\s*(=+|-{3,})\s*$"))
            {
                Flush(); list = null;
                Heading(line.Trim(), next.TrimStart().StartsWith('=') ? 1 : 2);
                i += 2;
                continue;
            }

            var atx = Regex.Match(line, @"^(#{1,4})\s+(.*)$");
            if (atx.Success)
            {
                Flush(); list = null;
                Heading(atx.Groups[2].Value.Trim(), atx.Groups[1].Value.Length);
                i++;
                continue;
            }

            if (line.Trim().Length == 0)
            {
                Flush();
                // Пустая строка между пунктами не рвёт список, если дальше снова пункт.
                if (!(i + 1 < lines.Length && Regex.IsMatch(lines[i + 1], @"^\s*(\d+\.|[-*])\s+"))) list = null;
                i++;
                continue;
            }

            if (line.StartsWith("    ", StringComparison.Ordinal) && paragraph.Length == 0 && list is null)
            {
                var code = new List<string>();
                while (i < lines.Length && (lines[i].StartsWith("    ", StringComparison.Ordinal) || lines[i].Trim().Length == 0))
                {
                    if (lines[i].Trim().Length == 0)
                    {
                        if (i + 1 < lines.Length && lines[i + 1].StartsWith("    ", StringComparison.Ordinal)) { code.Add(""); i++; continue; }
                        break;
                    }

                    code.Add(lines[i][4..]);
                    i++;
                }

                _doc.Blocks.Add(Code(code));
                continue;
            }

            var item = Regex.Match(line, @"^(\s*)(\d+\.|[-*])\s+(.*)$");
            if (item.Success)
            {
                Flush();
                var text = new StringBuilder(item.Groups[3].Value.Trim());
                i++;
                while (i < lines.Length && lines[i].Trim().Length > 0 && Regex.IsMatch(lines[i], @"^\s{2,}\S") && !Regex.IsMatch(lines[i], @"^\s*(\d+\.|[-*])\s+"))
                {
                    text.Append(' ').Append(lines[i].Trim());
                    i++;
                }

                var numbered = char.IsDigit(item.Groups[2].Value[0]);
                if (list is null || (list.MarkerStyle == TextMarkerStyle.Decimal) != numbered)
                {
                    list = new List
                    {
                        MarkerStyle = numbered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
                        Margin = new Thickness(item.Groups[1].Value.Length >= 2 ? 24 : 0, 0, 0, 10),
                        Padding = new Thickness(22, 0, 0, 0)
                    };
                    _doc.Blocks.Add(list);
                }

                var p = Para(text.ToString());
                p.Margin = new Thickness(0, 0, 0, 4);
                list.ListItems.Add(new ListItem(p));
                continue;
            }

            paragraph.Append(line.Trim()).Append(' ');
            i++;
        }

        Flush();
    }

    private void Heading(string text, int level)
    {
        var p = new Paragraph
        {
            FontFamily = Res<FontFamily>("Display"),
            FontSize = level switch { 1 => 26, 2 => 20, _ => 15.5 },
            Foreground = Res<Brush>("Text"),
            FontWeight = level >= 3 ? FontWeights.SemiBold : FontWeights.Normal,
            Margin = new Thickness(0, _doc.Blocks.Count == 0 ? 0 : level <= 2 ? 22 : 12, 0, 8)
        };
        p.Inlines.Add(new Run(text.TrimStart('#', ' ')));
        if (level == 2)
        {
            // Тонкий закатный штрих под разделом: тот же акцент, что у пилюли меню.
            p.BorderBrush = Res<Brush>("SunsetH");
            p.BorderThickness = new Thickness(0, 0, 0, 1);
            p.Padding = new Thickness(0, 0, 0, 6);
        }

        _doc.Blocks.Add(p);
        _headings.Add((text.TrimStart('#', ' '), level, p));
    }

    private Paragraph Para(string text)
    {
        var p = new Paragraph { Margin = new Thickness(0, 0, 0, 10), LineHeight = 22 };
        foreach (Match part in Regex.Matches(text, @"(\*\*[^*]+\*\*|`[^`]+`|[^*`]+|[*`])"))
        {
            var token = part.Value;
            if (token.StartsWith("**", StringComparison.Ordinal) && token.EndsWith("**", StringComparison.Ordinal) && token.Length > 4)
            {
                p.Inlines.Add(new Run(token[2..^2]) { FontWeight = FontWeights.SemiBold, Foreground = Res<Brush>("Text") });
            }
            else if (token.StartsWith('`') && token.EndsWith('`') && token.Length > 2)
            {
                p.Inlines.Add(new Run(" " + token[1..^1] + " ") { FontFamily = Res<FontFamily>("Mono"), FontSize = 12.5, Foreground = Res<Brush>("Silver"), Background = Res<Brush>("Surface2") });
            }
            else
            {
                p.Inlines.Add(new Run(token));
            }
        }

        return p;
    }

    private Block Code(List<string> code)
    {
        var p = new Paragraph(new Run(string.Join("\n", code)))
        {
            FontFamily = Res<FontFamily>("Mono"), FontSize = 12.5, Foreground = Res<Brush>("Silver"),
            Background = Res<Brush>("Surface2"), Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 0, 0, 12),
            LineHeight = 19
        };
        return p;
    }

    private static T Res<T>(string key) where T : class => (T)Application.Current.FindResource(key);
}
