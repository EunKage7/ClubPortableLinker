namespace ClubPortableLinker.Wpf;

using System.Collections.ObjectModel;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Threading;

// Тип записи журнала: по нему цвет, значок и фильтр. Одни правила на журнал,
// уведомления и счётчик ошибок в меню.
public enum JournalKind { Info, Busy, Success, Warning, Error, Section }

public sealed class JournalEntry
{
    public required string Time { get; init; }
    public required string Icon { get; init; }
    public required string Text { get; init; }
    public required JournalKind Kind { get; init; }

    // Вложенный шаг («  ссылка создана»): без времени, с отступом, приглушённо.
    public int Depth { get; init; }

    // «→ Что делать» из ErrorHelp под ошибкой и раздел справки, где подробнее.
    public string? Hint { get; init; }
    public string? HintSection { get; init; }

    // Последний заголовок «=== … ===» над вложенным шагом (обычно пакет): под фильтром
    // «Ошибки» строка «  ✖ link_data_lost…» без него не говорит, о каком пакете речь.
    public string? Context { get; init; }

    public string Line => Time.Length > 0 ? $"[{Time}] {Text}" : new string(' ', 2 + Depth * 2) + Text;
}

// Журнал сессии: записи для экрана и тот же текст в Logs\session-*.log рядом с
// exe. Add можно звать из любого потока: запись уходит в UI-поток.
public sealed class Journal
{
    private static readonly Regex SectionLine = new(@"^\s*={3,}\s*(.*?)\s*={0,}\s*$", RegexOptions.Compiled);
    private static readonly Regex RuleLine = new(@"^\s*[=\-─]{5,}\s*$", RegexOptions.Compiled);
    private static readonly Regex Stamp = new(@"^\[(\d\d:\d\d:\d\d)\]\s?", RegexOptions.Compiled);
    private static readonly Regex OkLine = new(@"^\s*(\S+:)?\s*\[OK\]", RegexOptions.Compiled);

    // Экран держит последние записи: за длинный день обход пакетов по десятку пакетов
    // даёт десятки тысяч строк, и список начинал подлагивать. Файл пишется целиком.
    private const int ScreenLimit = 5000;

    private readonly Dispatcher _ui;
    private readonly Dictionary<string, int> _hintShownAt = new(StringComparer.Ordinal);
    private readonly object _fileLock = new();
    private int _entryNo;
    private string? _section;

    public Journal(Dispatcher ui)
    {
        _ui = ui;
        FilePath = BuildFilePath();
    }

    public ObservableCollection<JournalEntry> Entries { get; } = [];

    public string FilePath { get; }

    public int Errors { get; private set; }
    public int Warnings { get; private set; }
    public int Successes { get; private set; }

    public event Action<JournalEntry>? Added;

    public static string Folder => Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory, "Logs");

    /// <summary>Строка вида «[HH:mm:ss] текст» или просто «текст» (время подставится).</summary>
    public void Add(string line)
    {
        if (!_ui.CheckAccess())
        {
            _ui.BeginInvoke(() => Add(line));
            return;
        }

        var time = DateTime.Now.ToString("HH:mm:ss");
        var stamp = Stamp.Match(line);
        if (stamp.Success)
        {
            time = stamp.Groups[1].Value;
            line = line[stamp.Length..];
        }

        WriteFile(time, line);
        var entry = Parse(time, PlainText.Of(line));
        if (entry is null) return;
        Entries.Add(entry);
        while (Entries.Count > ScreenLimit) Entries.RemoveAt(0);
        switch (entry.Kind)
        {
            case JournalKind.Error: Errors++; break;
            case JournalKind.Warning: Warnings++; break;
            case JournalKind.Success: Successes++; break;
        }

        Added?.Invoke(entry);
    }

    public string AllText() => string.Join(Environment.NewLine, Entries.Select(e => e.Line));

    public static JournalKind Classify(string message)
    {
        var t = message.TrimStart();
        // Итог проверки «[OK] Run.bat не сообщал об отказах» — успех, хоть в тексте и есть «отказ».
        if (OkLine.IsMatch(message)) return JournalKind.Success;
        if (t.StartsWith('✖') || t.StartsWith('✗') ||
            message.Contains("ОШИБКА", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("FAIL", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("Отказ", StringComparison.OrdinalIgnoreCase))
        {
            return JournalKind.Error;
        }

        if (t.StartsWith('✔') || t.StartsWith('☑') || t.StartsWith('✓') ||
            message.Contains("VERIFY OK", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("успеш", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("Готово", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("готов:", StringComparison.OrdinalIgnoreCase))
        {
            return JournalKind.Success;
        }

        if (t.StartsWith('⚠') ||
            message.Contains("Внимание", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("ПРОПУСК", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("Пропущен", StringComparison.OrdinalIgnoreCase))
        {
            return JournalKind.Warning;
        }

        return t.StartsWith('⏳') ? JournalKind.Busy : JournalKind.Info;
    }

    private JournalEntry? Parse(string time, string message)
    {
        if (string.IsNullOrWhiteSpace(message) || RuleLine.IsMatch(message)) return null;

        var section = SectionLine.Match(message);
        if (section.Success && section.Groups[1].Value.Length > 0)
        {
            _entryNo++;
            _section = section.Groups[1].Value.Trim();
            return new JournalEntry { Time = time, Icon = "", Text = _section, Kind = JournalKind.Section };
        }

        var kind = Classify(message);
        var spaces = message.Length - message.TrimStart().Length;
        var depth = spaces == 0 ? 0 : 1 + Math.Max(0, (spaces - 2) / 2);
        var text = message.TrimStart();
        var icon = "";
        if (text.Length > 0 && "✔☑✖⚠⏳•→ℹ✓✗".Contains(text[0]))
        {
            icon = text[0] switch { '☑' or '✓' => "✔", '✗' => "✖", _ => text[0].ToString() };
            text = text[1..].TrimStart('\uFE0F', ' ');
        }

        if (icon.Length == 0 && depth == 0)
        {
            icon = kind switch { JournalKind.Error => "✖", JournalKind.Success => "✔", JournalKind.Warning => "⚠", JournalKind.Busy => "⏳", _ => "•" };
        }

        string? hint = null, hintSection = null;
        // Общая подсказка («найдите в журнале…») под каждой строкой отчёта проверки — шум:
        // её показываем только под итоговыми записями и её второй, полезный шаг.
        if (kind == JournalKind.Error && ErrorHelp.Find(message, isError: true) is { } help && (help.Id != "generic" || depth == 0))
        {
            // Одну подсказку не повторяем под каждой из десятка одинаковых ошибок подряд.
            if (!_hintShownAt.TryGetValue(help.Id, out var at) || _entryNo - at >= 25)
            {
                _hintShownAt[help.Id] = _entryNo;
                hint = help.Id == "generic" ? help.Steps.ElementAtOrDefault(1) : help.Steps.FirstOrDefault();
                hintSection = help.GuideSection;
            }
        }

        if (depth == 0)
        {
            _entryNo++;
            _section = null;
        }
        return new JournalEntry
        {
            Time = depth == 0 ? time : "", Icon = icon, Text = text, Kind = kind, Depth = depth,
            Hint = hint, HintSection = hintSection, Context = depth > 0 ? _section : null
        };
    }

    private void WriteFile(string time, string message)
    {
        if (FilePath.Length == 0) return;
        lock (_fileLock)
        {
            try { File.AppendAllText(FilePath, $"[{time}] {message}{Environment.NewLine}"); }
            catch { /* журнал на экране важнее файла: папка только для чтения — живём без файла */ }
        }
    }

    private static string BuildFilePath()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            return Path.Combine(Folder, $"session-{DateTime.Now:yyyyMMdd-HHmmss}.log");
        }
        catch
        {
            return "";
        }
    }
}
