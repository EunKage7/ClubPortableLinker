using System.Text;

namespace ClubPortableLinker;

// «reg.exe export» пишет файл, который «reg.exe import» читает НЕПРАВИЛЬНО — если значение
// содержит перевод строки. Экспорт вставляет переводы буквально, внутри кавычек:
//
//   "Desc"="Первая строка.
//
//   Вторая строка."
//
// Импорт такого файла завершается с кодом 0 и рапортует «операция успешно завершена»,
// а значение в реестре становится ПУСТЫМ. Проверено round-trip'ом на изолированной ветке:
// многострочное значение уехало в пустоту, соседнее однострочное восстановилось нормально.
//
// Для пакета это означает тихую потерю данных: ветка на клубной машине восстанавливается,
// но одно из значений в ней пустое, и никто об этом не узнает. Нашла это репетиция отката
// (--rollback-drill) на пакете Battle.net: сверка после самолечения показала, что
// «ApplicationDescription» из ветки Capabilities не вернулся.
//
// Лечение: переписать такие значения в формат hex(1) — REG_SZ, записанный байтами UTF-16LE.
// Его импорт читает точно, переводы строк внутри данных сохраняются.
public static class RegistryExportFix
{
    // cp1251 и прочие однобайтовые кодировки в .NET живут в CodePagesEncodingProvider —
    // без регистрации Encoding.GetEncoding(1251) бросает. Регистрация идемпотентна.
    static RegistryExportFix()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    // Кодировка файлов REGEDIT4 и .reg без BOM, которые не являются UTF-8. reg export так не
    // пишет (UTF-16 с BOM), это файлы, принесённые руками, — у клуба они из русской Windows.
    internal static Encoding AnsiEncoding => Encoding.GetEncoding(1251);

    // Возвращает число переписанных значений. Файл трогаем только если есть что чинить.
    public static int NormalizeMultilineValues(string regFilePath)
    {
        List<string> lines;
        Encoding encoding;
        try
        {
            encoding = DetectEncoding(regFilePath);
            // Делим только по \n и снимаем один \r: reg export пишет каждый \n как \r\n, поэтому \r\n внутри
            // значения выходит \r\r\n. ReadAllLines видел там два перевода строки и удваивал их.
            lines = [.. File.ReadAllText(regFilePath, encoding).Split('\n').Select(l => l.EndsWith('\r') ? l[..^1] : l)];
            if (lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        }
        catch
        {
            return 0;
        }

        var output = new List<string>(lines.Count);
        var fixedCount = 0;

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];

            // Интересуют только строковые значения: «"имя"="…» и «@="…». Одиночный \r строку файла не рвёт,
            // но reg import споткнётся и на нём.
            if (!LooksLikeStringValue(line) || !IsIncompleteString(line) && !line.Contains('\r'))
            {
                output.Add(line);
                continue;
            }

            // Собираем значение до строки, закрывающей кавычку.
            var collected = new StringBuilder(line);
            var j = i;
            var closed = !IsIncompleteString(line);
            while (!closed && ++j < lines.Count)
            {
                collected.Append('\n').Append(lines[j]);
                closed = !IsIncompleteString(collected.ToString());
            }

            if (!closed)
            {
                // Кавычка так и не закрылась — файл битый, чинить наугад нельзя.
                output.Add(line);
                continue;
            }

            var whole = collected.ToString();
            var separator = whole.IndexOf('=');
            var name = whole[..separator];
            var rawValue = whole[(separator + 1)..].Trim();

            // Снимаем обрамляющие кавычки и разэкранируем — получаем то, что реально
            // лежит в реестре.
            var content = Unescape(rawValue[1..^1]);
            output.Add($"{name}=hex(1):{ToHexBytes(content)}");
            fixedCount++;
            i = j;
        }

        if (fixedCount == 0)
        {
            return 0;
        }

        try
        {
            // Через временный файл: кончилось место посреди записи — оригинал остаётся целым, а
            // не обрывается на половине веток.
            var temp = regFilePath + ".tmp";
            File.WriteAllLines(temp, output, encoding);
            File.Move(temp, regFilePath, overwrite: true);
        }
        catch
        {
            return 0;
        }

        return fixedCount;
    }

    // Команда запуска и иконка с путём в профиль сборщика (C:\Users\Админ\…) у пользователя с другим
    // именем вели бы в пустоту. Проводник раскрывает в них %USERPROFILE%, если тип REG_EXPAND_SZ.
    // Остальные значения не трогаем: их читает сама программа и раскрывать не обязана.
    internal static string ShareUserPaths(string regText, string userProfile)
    {
        var profile = userProfile.TrimEnd('\\') + "\\";
        var lines = regText.Split('\n');
        var inCommand = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            if (line.StartsWith('['))
            {
                inCommand = line.EndsWith(@"\command]", StringComparison.OrdinalIgnoreCase) && line.Contains(@"\shell\", StringComparison.OrdinalIgnoreCase)
                            || line.EndsWith(@"\DefaultIcon]", StringComparison.OrdinalIgnoreCase);
            }
            else if (inCommand && line.StartsWith("@=\"", StringComparison.Ordinal) && line.Length > 4 && line.EndsWith('"') && !IsIncompleteString(line))
            {
                var value = Unescape(line[3..^1]);
                if (value.Contains(profile, StringComparison.OrdinalIgnoreCase))
                {
                    var shared = value.Replace(profile, @"%USERPROFILE%\", StringComparison.OrdinalIgnoreCase);
                    lines[i] = "@=hex(2):" + ToHexBytes(shared).Replace("\n", "\r\n") + (lines[i].EndsWith('\r') ? "\r" : "");
                }
            }
        }

        return string.Join('\n', lines);
    }

    // C:\\Users\\<имя> в значении .reg (черта удвоена). Общие профили и короткие имена (836D~1 — временные
    // папки установщика) не в счёт. Кавычка записана как \x22: выражение уходит и в Run.bat, в PowerShell.
    internal const string UserFolderPattern =
        @"[A-Za-z]:\\\\Users\\\\(?!(?:Public|Default|Default User|All Users)(?:\\|\x22))([^\\/:*?<>|~\x22\r\n]+)(?=\\\\|\x22)";

    // Под какими пользователями записаны пути в папки программы (inProfile — эти папки без C:\Users\<имя>\).
    // Остальное на запуск не влияет: откуда ставили (InstallSource), ярлык на столе. Сведения для
    // «Установка и удаление программ» — тоже: пакет удаляют не оттуда.
    internal static IReadOnlyList<string> UserFolders(string regText, IReadOnlyCollection<string> inProfile)
    {
        var found = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        // Файл в старой кодировке подстановка не трогает, значит, и обещать её нельзя.
        if (regText.StartsWith("REGEDIT4", StringComparison.Ordinal) || regText.Contains('\uFFFD'))
        {
            return [];
        }

        var uninstall = false;
        foreach (var line in regText.Split('\n'))
        {
            if (line.StartsWith('['))
            {
                uninstall = line.Contains(@"\CurrentVersion\Uninstall\", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (uninstall)
            {
                continue;
            }

            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(line, UserFolderPattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            {
                var rest = line[(m.Index + m.Length)..].Replace(@"\\", @"\").TrimStart('\\');
                if (inProfile.Any(f => rest.StartsWith(f, StringComparison.OrdinalIgnoreCase) && (rest.Length == f.Length || rest[f.Length] is '\\' or '"')))
                {
                    found.Add(m.Value.Replace(@"\\", @"\"));
                }
            }
        }

        return [.. found];
    }

    // Пути сборщика → пути того, кто сейчас за этим ПК. То же самое Run.bat делает на клиенте.
    internal static string RebaseUserPaths(string regText, string userProfile) =>
        System.Text.RegularExpressions.Regex.Replace(regText, UserFolderPattern, _ => userProfile.TrimEnd('\\').Replace(@"\", @"\\"),
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    // hex(1)/hex(2) обратно в читаемую строку: проверка на чужую программу смотрит на пути в тексте.
    internal static string DecodeHexStrings(string regText) =>
        System.Text.RegularExpressions.Regex.Replace(regText, @"=(hex\([12]\):(?:[0-9a-fA-F]{2},?(?:\\\r?\n\s*)?)*)",
            m => RollbackDrill.CanonicalValue(m.Groups[1].Value) is var text && !text.StartsWith("hex(", StringComparison.OrdinalIgnoreCase)
                ? "=\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"" : m.Value);

    // Есть ли в файле строковое значение с переводом строки внутри. Проверка для verify:
    // такие .reg лежат в уже собранных пакетах, и оператору нужно знать, что значение
    // не восстановится.
    public static bool HasMultilineStringValue(string regFilePath)
    {
        try
        {
            var lines = File.ReadAllLines(regFilePath, DetectEncoding(regFilePath));
            for (var i = 0; i < lines.Length; i++)
            {
                var trimmed = lines[i].TrimEnd('\r');
                if (LooksLikeStringValue(trimmed) && IsIncompleteString(trimmed))
                {
                    return true;
                }
            }
        }
        catch
        {
            // нечитаемый файл поймает проверка целостности
        }

        return false;
    }

    private static bool LooksLikeStringValue(string line)
    {
        var separator = line.IndexOf('=');
        if (separator <= 0 || separator + 1 >= line.Length)
        {
            return false;
        }

        var name = line[..separator].Trim();
        if (!name.StartsWith('"') && name != "@")
        {
            return false;
        }

        // Только строковые: dword:, hex:, hex(2): и прочее уже в безопасном формате.
        return line[(separator + 1)..].TrimStart().StartsWith('"');
    }

    // Значение открыло кавычку и не закрыло: число НЕэкранированных кавычек после «=» нечётно.
    internal static bool IsIncompleteString(string line)
    {
        var separator = line.IndexOf('=');
        if (separator < 0)
        {
            return false;
        }

        var value = line[(separator + 1)..];
        var quotes = 0;
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] != '"')
            {
                continue;
            }

            var slashes = 0;
            for (var j = i - 1; j >= 0 && value[j] == '\\'; j--)
            {
                slashes++;
            }

            if (slashes % 2 == 0)
            {
                quotes++;
            }
        }

        return quotes % 2 == 1;
    }

    private static string Unescape(string value)
    {
        var result = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 1 < value.Length && (value[i + 1] == '\\' || value[i + 1] == '"'))
            {
                result.Append(value[i + 1]);
                i++;
                continue;
            }

            result.Append(value[i]);
        }

        return result.ToString();
    }

    // REG_SZ в hex(1) — байты UTF-16LE плюс завершающий нуль-символ, как их хранит реестр.
    // Длинные значения переносим по строкам с «\» на конце: так же делает сам reg.exe,
    // и импорт это читает.
    // И в REGEDIT4 тоже UTF-16LE: reg import на NT кладёт байты hex(1) в реестр как есть
    // (проверено: ANSI-байты в REGEDIT4 дали «￠⻠…» вместо кириллицы).
    internal static string ToHexBytes(string content)
    {
        var bytes = Encoding.Unicode.GetBytes(content + "\0");
        var parts = bytes.Select(b => b.ToString("x2")).ToList();

        var builder = new StringBuilder();
        for (var i = 0; i < parts.Count; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
                // 25 байт в строке — формат самого reg.exe.
                if (i % 25 == 0)
                {
                    builder.Append("\\\n  ");
                }
            }

            builder.Append(parts[i]);
        }

        return builder.ToString();
    }

    // Кодировка .reg, в которой файл и пишется обратно:
    //   UTF-16 с BOM (так пишет reg export) → UTF-16; UTF-8 с BOM → UTF-8 с BOM;
    //   первая строка REGEDIT4 → ANSI (cp1251); иначе строгий UTF-8, а если байты не UTF-8 —
    //   тоже ANSI. Раньше всё без UTF-16 BOM читалось как UTF-8, и кириллица из ANSI-файла
    //   превращалась в «�», которые NormalizeMultilineValues записывал обратно навсегда.
    internal static Encoding DetectEncoding(string path)
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch
        {
            return new UTF8Encoding(false);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return new UnicodeEncoding(bigEndian: false, byteOrderMark: true);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return new UnicodeEncoding(bigEndian: true, byteOrderMark: true);
        }

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return new UTF8Encoding(true);
        }

        // «REGEDIT4» — чистый ASCII, одинаков в любой однобайтовой кодировке и в UTF-8.
        var head = Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 64)).TrimStart();
        if (head.StartsWith("REGEDIT4", StringComparison.OrdinalIgnoreCase))
        {
            return AnsiEncoding;
        }

        try
        {
            new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
            return new UTF8Encoding(false);
        }
        catch (DecoderFallbackException)
        {
            return AnsiEncoding;
        }
    }
}
