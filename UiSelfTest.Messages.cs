using System.Text.RegularExpressions;

namespace ClubPortableLinker;

// Проверка ТЕКСТОВ, которые видит человек.
//
// Три находки подряд (2026-08-29) оказались одного сорта: сообщение писалось изнутри кода,
// а не с места оператора.
//   • `throw new DirectoryNotFoundException(путь)` — конструктор принял путь за СООБЩЕНИЕ,
//     и в журнале оставалась голая строка «C:\Program Files\…» без единого слова о том,
//     что не так;
//   • «откройте платформу на вкладке «Пакет»» — вкладки с таким именем на экране нет;
//   • «WScript.Shell недоступен» — внутреннее имя COM-объекта в лицо оператору.
//
// Глазами такое не ловится: сообщение видно только когда ошибка случилась. Поэтому
// разбираем ИСХОДНИКИ и сверяем их с живым окном — названия в кавычках должны существовать
// среди того, что реально нарисовано.
internal static partial class UiSelfTestMessages
{
    // Строки, которые доходят до человека: предупреждения, журнал операций и исключения.
    [GeneratedRegex(@"(?:Warn|Append)\(\s*\$?""((?:[^""\\]|\\.)*)""|throw new \w*Exception\(\s*\$?""((?:[^""\\]|\\.)*)""")]
    private static partial Regex MessageLiteral();

    // Название в «ёлочках» — ссылка на элемент интерфейса: кнопку, поле, вкладку, карточку.
    [GeneratedRegex("«([^»]{2,40})»")]
    private static partial Regex QuotedName();

    // Исключение, чьё сообщение — ОДНА переменная: `new XException(path)`. Именно так путь
    // и подменял собой объяснение.
    // Только СТАНДАРТНЫЕ исключения: у них первый аргумент — сообщение, и путь в этой
    // позиции подменяет собой объяснение. У своих типов (PackageBusyException) конструктор
    // принимает данные, а текст собирает сам.
    [GeneratedRegex(@"throw new (?:DirectoryNotFound|FileNotFound|IO|InvalidOperation|Argument|ArgumentNull|NotSupported)Exception\(\s*([A-Za-z_][A-Za-z0-9_.]*)\s*\)")]
    private static partial Regex BareVariableThrow();

    // Внутренние термины, которым нечего делать в сообщении оператору. Список намеренно
    // короткий: сюда попадает только то, что уже ловили живьём или что заведомо ничего не
    // объясняет человеку за стойкой.
    private static readonly string[] TechnicalTerms =
    [
        "WScript", "ProgID", "HRESULT", "COM-объект", "NullReference", "InvalidOperation",
        "ArgumentOutOfRange", "stack trace", "Exception:", "System."
    ];

    // Имена файлов и команд — это НЕ элементы интерфейса, их в кавычках упоминать нормально.
    private static readonly string[] NotUiNames =
    [
        ".bat", ".exe", ".reg", ".json", ".log", ".zip", "--", "\\", "/"
    ];

    internal static IEnumerable<(string Kind, string Where, string Detail)> Check(string sourcesDir, Control window)
    {
        if (!Directory.Exists(sourcesDir))
        {
            yield break;   // на машине без исходников проверка просто не запускается
        }

        var uiNames = CollectUiNames(window);

        foreach (var file in Directory.EnumerateFiles(sourcesDir, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains(@"\tests\", StringComparison.OrdinalIgnoreCase)
                || file.Contains(@"\obj\", StringComparison.OrdinalIgnoreCase)
                || file.Contains(@"\bin\", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string text;
            try { text = File.ReadAllText(file); }
            catch { continue; }

            var name = Path.GetFileName(file);

            foreach (Match match in BareVariableThrow().Matches(text))
            {
                var variable = match.Groups[1].Value;
                // Отсеиваем осмысленные конструкторы вида `new XException(message)`.
                if (variable.Contains("message", StringComparison.OrdinalIgnoreCase)
                    || variable.Contains("text", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                yield return ("сообщение = переменная", name,
                    $"«{match.Value.Trim()}» — если это путь или имя, оператор увидит его "
                    + "вместо объяснения. Добавьте текст: что не так и что сделать.");
            }

            foreach (Match match in MessageLiteral().Matches(text))
            {
                var message = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
                if (message.Length < 6)
                {
                    continue;
                }

                foreach (var finding in Inspect(message, name, uiNames))
                {
                    yield return finding;
                }
            }
        }
    }

    private static IEnumerable<(string Kind, string Where, string Detail)> Inspect(
        string message, string file, HashSet<string> uiNames)
    {
        var term = TechnicalTerms.FirstOrDefault(t => message.Contains(t, StringComparison.OrdinalIgnoreCase));
        if (term is not null)
        {
            yield return ("технический термин", file,
                $"«{term}» в сообщении: {Shorten(message)}");
        }

        // «Смотрите строки «НЕ ПРОЧИТАНО»» — речь о строках ЖУРНАЛА, а не о кнопке.
        // Такие сообщения кавычками цитируют вывод, и сверять их с окном бессмысленно.
        if (message.Contains("строк", StringComparison.OrdinalIgnoreCase))
        {
            yield break;
        }

        foreach (Match quoted in QuotedName().Matches(message))
        {
            var reference = quoted.Groups[1].Value.Trim();
            if (NotUiNames.Any(marker => reference.Contains(marker, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            // Плейсхолдеры интерполяции ({name}) проверять бессмысленно.
            if (reference.Contains('{') || reference.Contains('}'))
            {
                continue;
            }

            if (!MatchesUi(Normalize(reference), uiNames))
            {
                yield return ("ссылка на несуществующий элемент", file,
                    $"«{reference}» — такого текста в окне нет. Сообщение: {Shorten(message)}");
            }
        }
    }

    // Служебные слова журнала — не элементы интерфейса: «дождитесь строки «Готово»» говорит
    // о СТРОКЕ в ленте, а не о кнопке.
    private static readonly HashSet<string> LogWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "ошибка", "готово", "внимание", "успех", "план"
    };

    private static bool MatchesUi(string reference, HashSet<string> uiNames)
    {
        if (LogWords.Contains(reference) || uiNames.Contains(reference))
        {
            return true;
        }

        foreach (var name in uiNames)
        {
            // Элемент часто назван подробнее, чем его упоминают: поле «Куда собрать — папка
            // на игровом диске» в тексте зовут «Куда собрать». Это не ошибка.
            if (name.StartsWith(reference, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // Падежи: «в «Библиотеке»» против вкладки «Библиотека». Сравниваем по основе —
            // без последней буквы у обоих.
            if (reference.Length > 5 && name.Length > 5
                && Stem(name).StartsWith(Stem(reference), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string Stem(string word) => word[..^1];

    // Всё, что реально нарисовано: вкладки, кнопки, метки, заголовки карточек, колонки.
    private static HashSet<string> CollectUiNames(Control root)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Walk(root, names);
        return names;
    }

    private static void Walk(Control control, HashSet<string> names)
    {
        if (!string.IsNullOrWhiteSpace(control.Text))
        {
            names.Add(Normalize(control.Text));
        }

        switch (control)
        {
            case TabControl tabs:
                foreach (TabPage page in tabs.TabPages)
                {
                    names.Add(Normalize(page.Text));
                }

                break;

            case ListView list:
                foreach (ColumnHeader column in list.Columns)
                {
                    names.Add(Normalize(column.Text));
                }

                break;
        }

        foreach (Control child in control.Controls)
        {
            Walk(child, names);
        }
    }

    // Номера вкладок («② Применить / Проверить»), лишние пробелы и регистр не должны
    // мешать сверке: в сообщении оператору пишут название, а не его оформление.
    private static string Normalize(string text)
    {
        var cleaned = new string(text.Where(c => !"①②③④⑤⑥⑦⑧⑨".Contains(c)).ToArray());
        return Regex.Replace(cleaned, @"\s+", " ").Trim().TrimEnd('…', '.', ':').ToLowerInvariant();
    }

    private static string Shorten(string text) =>
        text.Length <= 70 ? text : text[..67] + "…";
}
