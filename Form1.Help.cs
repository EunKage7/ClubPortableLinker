using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace ClubPortableLinker;

// Встроенная справка (2026-12-12). GUIDE.md раньше лежал рядом с exe и открывался внешней
// программой: файл теряли при копировании exe на другой сервер, а «Блокнот» показывал
// голую разметку. Теперь гайд вшит в exe ресурсом и показывается своим окном: оглавление,
// поиск, оформление в палитре окна, плюс раздел «Если что-то пошло не так», собранный из
// тех же подсказок, что видит оператор под ошибками в журнале.
public partial class Form1
{
    private HelpWindow? _helpWindow;

    /// <summary>Шрифты с запасными вариантами: на Win10 нет Segoe UI Variable и Cascadia.</summary>
    internal static class UiFonts
    {
        private static readonly HashSet<string> Installed = new(
            System.Drawing.FontFamily.Families.Select(f => f.Name), StringComparer.OrdinalIgnoreCase);

        private static string Pick(params string[] names) => names.FirstOrDefault(Installed.Contains) ?? names[^1];

        public static readonly string Text = Pick("Segoe UI Variable Text", "Segoe UI");
        public static readonly string Display = Pick("Segoe UI Variable Display Semib", "Segoe UI Variable Display", "Segoe UI Semibold");
        public static readonly string Mono = Pick("Cascadia Mono", "Cascadia Code", "Consolas");
    }

    internal static string GuideMarkdown()
    {
        try
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("ClubPortableLinker.GUIDE.md");
            if (stream is not null)
            {
                using var reader = new StreamReader(stream, Encoding.UTF8);
                return reader.ReadToEnd();
            }
        }
        catch
        {
            // ниже — запасной текст
        }

        return "Club Portable Linker\n====================\n\nСправка не найдена в сборке.\n";
    }

    internal static string TroubleshootingMarkdown()
    {
        var sb = new StringBuilder();
        sb.AppendLine().AppendLine("Если что-то пошло не так").AppendLine("------------------------").AppendLine();
        sb.AppendLine("Под каждой ошибкой в журнале линкер пишет первый шаг. Здесь — все шаги целиком.").AppendLine();
        foreach (var entry in ErrorHelp.All)
        {
            sb.AppendLine("### " + entry.Title).AppendLine();
            if (entry.Why.Length > 0)
            {
                sb.AppendLine(entry.Why).AppendLine();
            }

            for (var i = 0; i < entry.Steps.Length; i++)
            {
                sb.AppendLine($"{i + 1}. {entry.Steps[i]}");
            }

            sb.AppendLine();
        }

        return sb.ToString();
    }

    /// <summary>Открыть справку, при необходимости — на разделе (по началу заголовка).</summary>
    internal void OpenGuide(string? section = null)
    {
        try
        {
            if (_helpWindow is not { IsDisposed: false })
            {
                _helpWindow = new HelpWindow(GuideMarkdown() + TroubleshootingMarkdown());
                _helpWindow.FormClosed += (_, _) => _helpWindow = null;
                _helpWindow.Show(this);
            }
            else
            {
                if (_helpWindow.WindowState == FormWindowState.Minimized)
                {
                    _helpWindow.WindowState = FormWindowState.Normal;
                }

                _helpWindow.Activate();
            }

            if (!string.IsNullOrWhiteSpace(section))
            {
                _helpWindow.GoTo(section);
            }
        }
        catch (Exception ex)
        {
            Append("ОШИБКА: не удалось открыть справку — " + ex.Message);
        }
    }

    private sealed class HelpWindow : Form
    {
        private readonly RichTextBox _view = new();
        private readonly ListBox _toc = new();
        private readonly TextBox _search = new();
        private readonly List<(string Title, int Level, int Position)> _headings = [];
        private int _searchFrom;

        private static readonly Color CodeBg = Color.FromArgb(24, 26, 31);
        private static readonly Color CodeFg = Color.FromArgb(255, 196, 150);

        public HelpWindow(string markdown)
        {
            Text = "Справка — Club Portable Linker";
            StartPosition = FormStartPosition.CenterParent;
            Size = new Size(1100, 760);
            MinimumSize = new Size(760, 480);
            BackColor = Bg;
            ForeColor = TextPrimary;
            Font = new Font(UiFonts.Text, 9.5F);
            KeyPreview = true;
            ShowIcon = false;

            HandleCreated += (_, _) =>
            {
                try
                {
                    var dark = 1;
                    DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int));
                    var caption = ToColorRef(HeaderBg);
                    DwmSetWindowAttribute(Handle, 35, ref caption, sizeof(int));
                }
                catch
                {
                    // без тёмного заголовка — не критично
                }
            };

            // ---- левая колонка: поиск + оглавление ----
            var side = new Panel { Dock = DockStyle.Left, Width = 290, BackColor = HeaderBg, Padding = new Padding(14, 16, 10, 14) };
            side.Paint += (_, e) =>
            {
                using var line = new Pen(Border);
                e.Graphics.DrawLine(line, side.Width - 1, 0, side.Width - 1, side.Height);
            };

            var title = new Label
            {
                Text = "Справка",
                Dock = DockStyle.Top,
                Height = 34,
                Font = new Font(UiFonts.Display, 14F, FontStyle.Bold),
                ForeColor = TextPrimary,
                BackColor = Color.Transparent
            };

            var searchHost = new Panel { Dock = DockStyle.Top, Height = 40, Padding = new Padding(2, 6, 4, 8), BackColor = Color.Transparent };
            _search.PlaceholderText = "Поиск по справке (Enter — дальше)";
            Fill(_search);
            _search.BackColor = Surface2;
            searchHost.Controls.Add(_search);
            _search.KeyDown += (_, e) =>
            {
                if (e.KeyCode == Keys.Enter)
                {
                    e.SuppressKeyPress = true;
                    FindNext();
                }
            };
            _search.TextChanged += (_, _) => { _searchFrom = 0; FindNext(); };

            _toc.Dock = DockStyle.Fill;
            _toc.BorderStyle = BorderStyle.None;
            _toc.BackColor = HeaderBg;
            _toc.ForeColor = TextPrimary;
            _toc.DrawMode = DrawMode.OwnerDrawVariable;
            _toc.IntegralHeight = false;
            _toc.MeasureItem += (_, e) => e.ItemHeight = _headings[e.Index].Level <= 2 ? 34 : 26;
            _toc.DrawItem += DrawTocItem;
            _toc.SelectedIndexChanged += (_, _) =>
            {
                if (_toc.SelectedIndex >= 0 && _toc.Focused)
                {
                    ScrollTo(_headings[_toc.SelectedIndex].Position);
                }
            };
            _toc.MouseMove += (_, e) =>
            {
                var hot = _toc.IndexFromPoint(e.Location);
                _toc.Cursor = hot >= 0 ? Cursors.Hand : Cursors.Default;
            };

            side.Controls.Add(_toc);
            side.Controls.Add(searchHost);
            side.Controls.Add(title);

            // ---- текст ----
            var page = new Panel { Dock = DockStyle.Fill, BackColor = LogBg, Padding = new Padding(34, 22, 18, 10) };
            _view.Dock = DockStyle.Fill;
            _view.ReadOnly = true;
            _view.BorderStyle = BorderStyle.None;
            _view.BackColor = LogBg;
            _view.ForeColor = LogFg;
            _view.HideSelection = false;
            _view.DetectUrls = false;
            _view.ScrollBars = RichTextBoxScrollBars.Vertical;
            _view.Cursor = Cursors.Arrow;
            page.Controls.Add(_view);

            Controls.Add(page);
            Controls.Add(side);

            Render(markdown);
            foreach (var heading in _headings)
            {
                _toc.Items.Add(heading.Title);
            }

            _view.SelectionStart = 0;
            _view.ScrollToCaret();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape) { Close(); return true; }
            if (keyData == (Keys.Control | Keys.F)) { _search.Focus(); _search.SelectAll(); return true; }
            if (keyData == Keys.F3) { FindNext(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void DrawTocItem(object? sender, DrawItemEventArgs e)
        {
            if (e.Index < 0)
            {
                return;
            }

            var (text, level, _) = _headings[e.Index];
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (var back = new SolidBrush(HeaderBg))
            {
                g.FillRectangle(back, e.Bounds);
            }

            var selected = (e.State & DrawItemState.Selected) != 0;
            var rect = Rectangle.Inflate(e.Bounds, -2, -2);
            if (selected)
            {
                using var path = RoundedRect(rect, 7);
                using var fill = new SolidBrush(AccentSoft);
                g.FillPath(fill, path);
                using var bar = new SolidBrush(Accent);
                g.FillRectangle(bar, rect.X, rect.Y + (rect.Height - 14) / 2, 3, 14);
            }

            var indent = level <= 2 ? 12 : 26;
            using var font = new Font(UiFonts.Text, level <= 2 ? 9.5F : 9F, level <= 2 ? FontStyle.Bold : FontStyle.Regular);
            TextRenderer.DrawText(g, text, font, new Rectangle(rect.X + indent, rect.Y, rect.Width - indent - 4, rect.Height),
                selected ? Accent : level <= 2 ? TextPrimary : TextMuted,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        public void GoTo(string section)
        {
            var index = _headings.FindIndex(h => h.Title.StartsWith(section, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                index = _headings.FindIndex(h => h.Title.Contains(section, StringComparison.OrdinalIgnoreCase));
            }

            if (index < 0)
            {
                return;
            }

            _toc.SelectedIndex = index;
            ScrollTo(_headings[index].Position);
        }

        // Сначала в самый конец, потом к цели: RichEdit докручивает минимально, и без этого
        // заголовок оказывался внизу окна, а не вверху.
        private void ScrollTo(int position)
        {
            _view.SelectionStart = _view.TextLength;
            _view.ScrollToCaret();
            _view.SelectionStart = position;
            _view.SelectionLength = 0;
            _view.ScrollToCaret();
        }

        private void FindNext()
        {
            var query = _search.Text.Trim();
            if (query.Length < 2)
            {
                return;
            }

            var at = _view.Find(query, Math.Min(_searchFrom, _view.TextLength), RichTextBoxFinds.None);
            if (at < 0 && _searchFrom > 0)
            {
                at = _view.Find(query, 0, RichTextBoxFinds.None);   // по кругу
            }

            if (at >= 0)
            {
                _searchFrom = at + query.Length;
                ScrollTo(at);
                _view.Select(at, query.Length);
                _search.BackColor = Surface2;
            }
            else
            {
                _search.BackColor = Color.FromArgb(58, 30, 34);   // «не найдено»
            }
        }

        // ---------- мини-рендер Markdown (ровно то, что встречается в GUIDE.md) ----------

        private void Render(string markdown)
        {
            var lines = markdown.Replace("\r\n", "\n").Split('\n');
            var paragraph = new StringBuilder();
            var i = 0;

            void FlushParagraph()
            {
                if (paragraph.Length > 0)
                {
                    WriteParagraph(paragraph.ToString().Trim(), 0, 0, null);
                    paragraph.Clear();
                }
            }

            while (i < lines.Length)
            {
                var line = lines[i];
                var next = i + 1 < lines.Length ? lines[i + 1] : "";

                // Setext-заголовки: «Текст» + строка из === или ---.
                if (line.Trim().Length > 0 && Regex.IsMatch(next, @"^\s*(=+|-{3,})\s*$"))
                {
                    FlushParagraph();
                    WriteHeading(line.Trim(), next.TrimStart().StartsWith('=') ? 1 : 2);
                    i += 2;
                    continue;
                }

                var atx = Regex.Match(line, @"^(#{1,4})\s+(.*)$");
                if (atx.Success)
                {
                    FlushParagraph();
                    WriteHeading(atx.Groups[2].Value.Trim(), atx.Groups[1].Value.Length);
                    i++;
                    continue;
                }

                if (line.Trim().Length == 0)
                {
                    FlushParagraph();
                    i++;
                    continue;
                }

                // Блок кода: строки с отступом 4+ пробела, начатые после пустой строки.
                if (line.StartsWith("    ", StringComparison.Ordinal) && paragraph.Length == 0)
                {
                    var code = new List<string>();
                    while (i < lines.Length && (lines[i].StartsWith("    ", StringComparison.Ordinal) || lines[i].Trim().Length == 0))
                    {
                        if (lines[i].Trim().Length == 0)
                        {
                            // пустая строка внутри блока — только если дальше снова код
                            if (i + 1 < lines.Length && lines[i + 1].StartsWith("    ", StringComparison.Ordinal))
                            {
                                code.Add("");
                                i++;
                                continue;
                            }

                            break;
                        }

                        code.Add(lines[i][4..]);
                        i++;
                    }

                    WriteCode(code);
                    continue;
                }

                var item = Regex.Match(line, @"^(\s*)(\d+\.|[-*])\s+(.*)$");
                if (item.Success)
                {
                    FlushParagraph();
                    var text = new StringBuilder(item.Groups[3].Value.Trim());
                    var depth = item.Groups[1].Value.Length >= 2 ? 1 : 0;
                    i++;
                    // Продолжение пункта: строки с отступом, не новый пункт и не код.
                    while (i < lines.Length && lines[i].Trim().Length > 0
                           && Regex.IsMatch(lines[i], @"^\s{2,}\S")
                           && !Regex.IsMatch(lines[i], @"^\s*(\d+\.|[-*])\s+"))
                    {
                        text.Append(' ').Append(lines[i].Trim());
                        i++;
                    }

                    var marker = item.Groups[2].Value;
                    WriteParagraph(text.ToString(), 22 + depth * 20, 20, marker is "-" or "*" ? "•" : marker);
                    continue;
                }

                paragraph.Append(line.Trim()).Append(' ');
                i++;
            }

            FlushParagraph();
        }

        private void Start(int indent, int hanging)
        {
            _view.SelectionStart = _view.TextLength;
            _view.SelectionLength = 0;
            _view.SelectionIndent = indent;
            _view.SelectionHangingIndent = hanging;
            _view.SelectionBackColor = LogBg;
        }

        private void Run(string text, Font font, Color color, Color? back = null)
        {
            _view.SelectionStart = _view.TextLength;
            _view.SelectionLength = 0;
            _view.SelectionFont = font;
            _view.SelectionColor = color;
            _view.SelectionBackColor = back ?? LogBg;
            _view.SelectedText = text;
        }

        private void Spacer(float size)
        {
            Start(0, 0);
            Run("\n", new Font(UiFonts.Text, size), LogFg);
        }

        private void WriteHeading(string text, int level)
        {
            if (_view.TextLength > 0)
            {
                Spacer(level <= 2 ? 12f : 6f);
            }

            Start(0, 0);
            _headings.Add((text.TrimStart('#', ' '), level, _view.TextLength));
            var font = level switch
            {
                1 => new Font(UiFonts.Display, 20F, FontStyle.Bold),
                2 => new Font(UiFonts.Display, 14F, FontStyle.Bold),
                _ => new Font(UiFonts.Display, 11.5F, FontStyle.Bold)
            };
            Run(text + "\n", font, level == 2 ? Accent : TextPrimary);
            Spacer(level == 1 ? 6f : 3f);
        }

        private void WriteParagraph(string text, int indent, int hanging, string? marker)
        {
            Start(indent, hanging);
            var body = new Font(UiFonts.Text, 10.5F);
            if (marker is not null)
            {
                var markerText = marker == "•" ? "•" : marker;
                Run(markerText.PadRight(marker == "•" ? 3 : 4), new Font(UiFonts.Text, 10.5F, FontStyle.Bold), Accent);
                // Висячий отступ меряется от первой строки — выравниваем текст после маркера.
                _view.SelectionHangingIndent = hanging;
            }

            WriteInline(text, body);
            Run("\n", body, LogFg);
            Spacer(4f);
        }

        private void WriteInline(string text, Font body)
        {
            // **жирный** и `код`; всё остальное — обычный текст.
            foreach (Match part in Regex.Matches(text, @"(\*\*[^*]+\*\*|`[^`]+`|[^*`]+|[*`])"))
            {
                var token = part.Value;
                if (token.StartsWith("**", StringComparison.Ordinal) && token.EndsWith("**", StringComparison.Ordinal) && token.Length > 4)
                {
                    Run(token[2..^2], new Font(body, FontStyle.Bold), TextPrimary);
                }
                else if (token.StartsWith('`') && token.EndsWith('`') && token.Length > 2)
                {
                    Run(" " + token[1..^1] + " ", new Font(UiFonts.Mono, 9.5F), CodeFg, CodeBg);
                }
                else
                {
                    Run(token, body, LogFg);
                }
            }
        }

        private void WriteCode(List<string> code)
        {
            var mono = new Font(UiFonts.Mono, 9.5F);
            foreach (var line in code)
            {
                Start(26, 0);
                Run("  " + line + "  ", mono, CodeFg, CodeBg);
                Run("\n", mono, LogFg);
            }

            Spacer(6f);
        }
    }
}
