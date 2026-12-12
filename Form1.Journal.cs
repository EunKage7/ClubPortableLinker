using System.Text.RegularExpressions;

namespace ClubPortableLinker;

// Журнал «по-человечески» (2026-12-12). Был сплошной Consolas: «[05:40:50] текст» одним
// цветом на строку, вложенные шаги и итоги выглядели одинаково, ошибку приходилось
// вычитывать. Теперь у каждой записи:
//   • время — мелким приглушённым моноширинным (Cascadia Mono / Consolas);
//   • значок по смыслу (✔ ✖ ⚠ ⏳ •) в цвете типа;
//   • текст — обычным шрифтом интерфейса (Segoe UI Variable / Segoe UI), перенос строки
//     идёт под текстом, а не под временем (висячий отступ);
//   • вложенные шаги («  ссылка создана») — без времени, приглушённо, под текстом родителя;
//   • заголовки «===== ПЛАН … =====» — секцией акцентным цветом;
//   • под ошибкой — «→ Что делать: …» из ErrorHelp (F1 откроет раздел справки целиком).
public partial class Form1
{
    private ErrorHelp.Entry? _lastErrorHelp;
    private readonly Dictionary<string, int> _hintShownAt = new(StringComparer.Ordinal);
    private int _logEntryNo;

    private static readonly Font LogTimeFont = new(UiFonts.Mono, 8.25F);
    private static readonly Font LogTextFont = new(UiFonts.Text, 9.5F);
    private static readonly Font LogSubFont = new(UiFonts.Text, 9F);
    private static readonly Font LogHeadFont = new(UiFonts.Text, 9F, FontStyle.Bold);
    private static readonly Font LogIconFont = new("Segoe UI Symbol", 9F);
    private static readonly Font LogGapFont = new(UiFonts.Text, 3.5F);

    private static readonly Regex SectionLine = new(@"^\s*={3,}\s*(.*?)\s*={3,}\s*$", RegexOptions.Compiled);
    private static readonly Regex RuleLine = new(@"^\s*[=\-─]{5,}\s*$", RegexOptions.Compiled);

    private int _logHang = -1;

    /// <summary>Ширина «времени + значка» в пикселях — на неё уходит висячий отступ текста.</summary>
    private int LogHang(RichTextBox box)
    {
        if (_logHang < 0)
        {
            var time = TextRenderer.MeasureText("00:00:00", LogTimeFont, Size.Empty, TextFormatFlags.NoPadding).Width;
            var icon = TextRenderer.MeasureText("✔", LogIconFont, Size.Empty, TextFormatFlags.NoPadding).Width;
            var gap = TextRenderer.MeasureText("  ", LogTextFont, Size.Empty, TextFormatFlags.NoPadding).Width;
            _logHang = time + icon + gap * 2 + 2;
        }

        return _logHang;
    }

    private static (string Icon, string Text) SplitIcon(string message)
    {
        var text = message.TrimStart();
        if (text.Length == 0)
        {
            return ("", text);
        }

        var first = text[0];
        if ("✔☑✖⚠⏳•→ℹ✓✗".Contains(first))
        {
            var rest = text[1..].TrimStart('️', ' ');
            var icon = first switch { '☑' or '✓' => "✔", '✗' => "✖", _ => first.ToString() };
            return (icon, rest);
        }

        return ("", text);
    }

    private void LogRun(RichTextBox box, string text, Font font, Color color)
    {
        box.SelectionStart = box.TextLength;
        box.SelectionLength = 0;
        box.SelectionFont = font;
        box.SelectionColor = color;
        box.SelectedText = text;
    }

    private void LogParagraph(RichTextBox box, int indent, int hanging)
    {
        box.SelectionStart = box.TextLength;
        box.SelectionLength = 0;
        box.SelectionIndent = indent;
        box.SelectionHangingIndent = hanging;
    }

    /// <summary>Нарисовать одну запись журнала в любом RichTextBox (панель и большое окно).</summary>
    private void WriteLogEntry(RichTextBox box, string time, string message, bool hints)
    {
        if (RuleLine.IsMatch(message))
        {
            return; // «==========» сам по себе — шум; секции разделяет отступ
        }

        var color = ClassifyLogColor(message);
        var isError = color == Danger;
        var hang = LogHang(box);
        var section = SectionLine.Match(message);
        var nested = message.Length > 0 && char.IsWhiteSpace(message[0]);

        if (section.Success && section.Groups[1].Value.Length > 0)
        {
            LogParagraph(box, 0, 0);
            LogRun(box, "\n", LogGapFont, LogFg);
            LogParagraph(box, hang, 0);
            LogRun(box, section.Groups[1].Value.ToUpperInvariant() + "\n", LogHeadFont, Accent);
            _logEntryNo++;
            return;
        }

        var (icon, text) = SplitIcon(message);

        if (nested)
        {
            // Глубина вложенности: каждые 2 пробела сверх первых двух — ещё ступенька.
            var spaces = message.Length - message.TrimStart().Length;
            var depth = Math.Max(0, (spaces - 2) / 2);
            var indent = hang + depth * 14;
            LogParagraph(box, indent, icon.Length > 0 ? 14 : 0);
            var subColor = color == LogFg || color == _log.ForeColor ? TextMuted : color;
            if (icon.Length > 0)
            {
                LogRun(box, icon + " ", LogIconFont, subColor);
            }

            LogRun(box, text + "\n", LogSubFont, subColor);
        }
        else
        {
            LogParagraph(box, 0, 0);
            LogRun(box, "\n", LogGapFont, LogFg);   // воздух между записями
            LogParagraph(box, 0, hang);
            LogRun(box, time + "  ", LogTimeFont, TextFaint);

            if (icon.Length == 0)
            {
                icon = isError ? "✖" : color == Success ? "✔" : color == Accent2 ? "⚠" : "•";
            }

            var iconColor = color == LogFg || color == _log.ForeColor ? TextFaint : color;
            LogRun(box, icon + "  ", LogIconFont, iconColor);
            LogRun(box, text + "\n", LogTextFont, color == _log.ForeColor ? LogFg : color);
            _logEntryNo++;
        }

        if (!hints || !isError)
        {
            return;
        }

        var help = ErrorHelp.Find(message, isError: true);
        if (help is null)
        {
            return;
        }

        if (box == _log)
        {
            _lastErrorHelp = help;
        }

        // Одну и ту же подсказку не повторяем под каждой из десятка одинаковых ошибок.
        if (_hintShownAt.TryGetValue(help.Id, out var at) && _logEntryNo - at < 25)
        {
            return;
        }

        _hintShownAt[help.Id] = _logEntryNo;
        LogParagraph(box, hang, 0);
        LogRun(box, "→ Что делать: ", LogHeadFont, Warning);
        LogRun(box, help.Steps[0], LogSubFont, LogFg);
        LogRun(box, "   F1 — подробнее\n", LogSubFont, TextFaint);
    }

    /// <summary>Строка накопителя «[HH:mm:ss] текст\r\n» → (время, текст).</summary>
    private static (string Time, string Body) ParseLogLine(string line)
    {
        var trimmed = line.TrimEnd('\r', '\n');
        if (trimmed.Length > 11 && trimmed[0] == '[' && trimmed[9] == ']')
        {
            return (trimmed[1..9], trimmed[11..]);
        }

        return ("", trimmed);
    }
}
