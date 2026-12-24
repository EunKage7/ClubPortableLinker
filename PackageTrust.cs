using System.Text;

namespace ClubPortableLinker;

// Какие ветки реестра пакет НЕ ИМЕЕТ ПРАВА прописывать — ни при сборке, ни на клиенте.
//
// Зачем: Run.bat импортирует ВСЕ .reg пакета (глобом по .portable\Registry) под
// администратором на каждом старте. Пакет лежит на игровом диске, а у не-системного тома
// права по умолчанию дают «Прошедшим проверку» изменение подпапок. То есть любой юзер клуба,
// положивший в пакет .reg с автозапуском или перехватом exe (Image File Execution Options),
// получал бы админа на следующем запуске лаунчера — а на сервере сразу на весь клуб.
//
// Лаунчеру эти ветки не нужны НИКОГДА: ни один из них не живёт в автозапуске Windows,
// политиках или Winlogon. Поэтому правило жёсткое и без исключений: файл с такой веткой
// не экспортируется при сборке, ловится проверкой пакета (registry_forbidden_key), уезжает в
// карантин при чистке и — главное — НЕ импортируется Run.bat'ом даже если его подложили
// после сборки (проверка прямо в батнике, см. PortableEngine.AppendRunBatServiceRoutines).
//
// Совпадение — подстрока в строке файла без учёта регистра, ровно как делает findstr /i /l
// в Run.bat. Так проверка сервера и проверка клиента не расходятся. Строки подобраны так,
// чтобы ни одна не кончалась обратной косой чертой и не содержала кавычек: у findstr «\\»
// и «\"» — escape-последовательности даже в режиме /l.
public static class PackageTrust
{
    internal static readonly string[] ForbiddenRegistryFragments =
    [
        // Автозапуск
        // Без «]» на конце: «reg import» принимает и «…\Run\]», и «…\Run<NUL>]» — оба ложатся
        // ровно в Run, а точное «Run]» их пропускало (проверено вживую 22.12).
        @"\Windows\CurrentVersion\Run",
        @"\CurrentVersion\Run]",
        @"\CurrentVersion\RunOnce",
        @"\CurrentVersion\RunServices",
        @"\Active Setup\Installed Components",
        @"\Command Processor",
        @"\Windows NT\CurrentVersion\Winlogon",
        @"\Windows NT\CurrentVersion\Windows",
        @"\ShellServiceObjectDelayLoad",
        @"\Explorer\ShellExecuteHooks",
        @"\Browser Helper Objects",
        // Перехват запуска любого exe
        @"\Image File Execution Options",
        @"\SilentProcessExit",
        // Обработчики типов. Три написания одной ветки: ...\Software\Classes\exefile,
        // HKEY_USERS\<SID>_Classes\exefile и [HKEY_CLASSES_ROOT\exefile] — в последнем нет
        // «\Classes\», поэтому фрагменты без ведущей косой плюс отдельные для CLASSES_ROOT.
        @"Classes\exefile",
        @"Classes\batfile",
        @"Classes\cmdfile",
        @"Classes\comfile",
        @"Classes\piffile",
        @"Classes\scrfile",
        @"Classes\htafile",
        @"Classes\lnkfile",
        @"CLASSES_ROOT\exefile",
        @"CLASSES_ROOT\batfile",
        @"CLASSES_ROOT\cmdfile",
        @"CLASSES_ROOT\comfile",
        @"CLASSES_ROOT\piffile",
        @"CLASSES_ROOT\scrfile",
        @"CLASSES_ROOT\htafile",
        @"CLASSES_ROOT\lnkfile",
        // Перенаправление расширения на чужой ProgID: [HKEY_CLASSES_ROOT\.exe] с @="evilfile"
        // (и ...\Classes\.exe, и Explorer\FileExts\.exe). Ключ ровно «.exe» лаунчеру не
        // нужен никогда; «\App Paths\Game.exe]» сюда не попадает — там перед точкой не «\».
        @"\.exe]",
        @"\.bat]",
        @"\.cmd]",
        @"\.com]",
        @"\.lnk]",
        @"\.scr]",
        @"\.pif]",
        @"\.hta]",
        // Скрипт входа и переменные, через которые в процессы подсаживают чужой код
        @"UserInitMprLogonScript",
        // Ядро, вход в систему, политики, защитник
        @"\Control\Session Manager",
        @"\Control\Lsa",
        @"\CurrentVersion\Policies",
        @"\SOFTWARE\Policies",
        @"\Windows Defender",
    ];

    /// <summary>Запрещённые фрагменты, найденные в .reg-файле (пусто — файл чистый).</summary>
    public static IReadOnlyList<string> FindForbidden(string regFile)
    {
        string text;
        try
        {
            // reg export пишет UTF-16 LE с BOM; ReadAllText сам узнаёт кодировку по BOM.
            text = File.ReadAllText(regFile);
        }
        catch
        {
            return [];
        }

        return FindForbiddenInText(text);
    }

    internal static IReadOnlyList<string> FindForbiddenInText(string text)
    {
        var hits = new List<string>();
        foreach (var fragment in ForbiddenRegistryFragments)
        {
            if (text.Contains(fragment, StringComparison.OrdinalIgnoreCase))
            {
                hits.Add(fragment.TrimEnd(']').TrimStart('\\'));
            }
        }

        if (MalformedKey.IsMatch(text))
        {
            hits.Add("кривая запись ключа или подключ исполняемого расширения");
        }

        return hits;
    }

    // Кривые записи ключа. «reg import» схлопывает лишние «\\», отбрасывает хвостовую «\» и
    // обрезает имя на NUL — и пишет ровно туда, куда нельзя, а поиск фрагмента такую строку не
    // видит (проверено вживую 22.12). reg export так не пишет никогда: файл подложен или
    // испорчен. Сюда же — подключи «.exe\shell…». Правило одно на сервер (regex) и Run.bat.
    private static readonly string[] ExecutableExtensions = ["exe", "bat", "cmd", "com", "lnk", "scr", "pif", "hta"];

    private static readonly System.Text.RegularExpressions.Regex MalformedKey = new(
        @"^[ \t]*\[-*HKEY_.*(?:\\\\|\\\]|\\\.(?:" + string.Join('|', ExecutableExtensions) + @")[^a-z0-9])",
        System.Text.RegularExpressions.RegexOptions.Multiline
        | System.Text.RegularExpressions.RegexOptions.IgnoreCase
        | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>То же правило для findstr /i /r. Шаблоны не кончаются косой чертой: перед
    /// кавычкой командная строка съела бы половину.</summary>
    internal static string MalformedKeyFindstrArguments()
    {
        const string key = @"^[ " + "\t" + @"]*\[-*HKEY_.*";
        return string.Join(' ', new[] { key + @"\\\\.", key + @"\\]" }
            .Concat(ExecutableExtensions.Select(ext => key + @"\\\." + ext + "[^a-z0-9]"))
            .Select(pattern => $"/c:\"{pattern}\""));
    }

    /// <summary>
    /// Удаления в .reg: «[-HKEY_…]» стирает ключ целиком, «"имя"=-» / «@=-» — значение.
    /// reg export их не пишет никогда, значит файл правили руками или подложили — а Run.bat
    /// импортирует его под админом на КАЖДОМ клиенте и стирает чужие ключи. Блокировать в
    /// Run.bat не стали (бывают осознанные правки), проверка пакета предупреждает.
    /// Возвращает строки-удаления (пусто — удалений нет).
    /// </summary>
    public static IReadOnlyList<string> FindDeletions(string regFile)
    {
        string text;
        try
        {
            text = File.ReadAllText(regFile);
        }
        catch
        {
            return [];
        }

        return FindDeletionsInText(text);
    }

    private static readonly System.Text.RegularExpressions.Regex DeletedValue = new(
        @"^\s*(?:@|""(?:[^""\\]|\\.)*"")\s*=\s*-\s*$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    internal static IReadOnlyList<string> FindDeletionsInText(string text)
    {
        var hits = new List<string>();
        string? section = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("[-", StringComparison.Ordinal))
            {
                hits.Add(trimmed.TrimEnd());
                section = null;
            }
            else if (trimmed.StartsWith('['))
            {
                section = trimmed.TrimEnd();
            }
            else if (DeletedValue.IsMatch(line))
            {
                hits.Add((section is null ? "" : section + " ") + trimmed.TrimEnd());
            }
        }

        return hits;
    }

    /// <summary>
    /// Сразу после «reg export»: если ветка запрещённая — файл удаляется, в журнал пишется
    /// почему. true — файл оставлен и годится в пакет.
    /// </summary>
    internal static bool KeepExport(string filePath, string key, Action<string> log)
    {
        var hits = FindForbidden(filePath);
        if (hits.Count == 0)
        {
            return true;
        }

        try
        {
            File.Delete(filePath);
        }
        catch
        {
            // не удалили — проверка пакета всё равно его поймает
        }

        log($"Пропущено: {key} — запрещённая ветка ({hits[0]}). Пакету нельзя прописывать автозапуск и системные ветки.");
        return false;
    }

    /// <summary>Все .reg, которые Run.bat импортирует глобом (те же три папки).</summary>
    internal static IEnumerable<string> RegistryFilesImportedByRunBat(string portableRoot)
    {
        var root = Path.GetFullPath(portableRoot).TrimEnd('\\');
        foreach (var folder in new[]
                 {
                     Path.Combine(root, ConfigStore.PortableDirectoryName, "Registry"),
                     Path.Combine(root, "Registry"),
                     Path.Combine(root, "Reg")
                 })
        {
            if (!Directory.Exists(folder))
            {
                continue;
            }

            List<string> files;
            try
            {
                files = Directory.EnumerateFiles(folder, "*.reg", SearchOption.AllDirectories).ToList();
            }
            catch
            {
                continue;
            }

            foreach (var file in files)
            {
                yield return file;
            }
        }
    }

    /// <summary>
    /// Аргументы findstr для Run.bat: «/c:"фрагмент"» через пробел. Из того же списка, что
    /// проверяет сервер, — поэтому правило одно.
    /// </summary>
    internal static string FindstrArguments()
    {
        var builder = new StringBuilder();
        foreach (var fragment in ForbiddenRegistryFragments)
        {
            if (builder.Length > 0)
            {
                builder.Append(' ');
            }

            // «\.» findstr даже с /l читает как просто «.»: «\.com]» ловил [HKLM\SOFTWARE\GOG.com],
            // и GOG Galaxy на чистом ПК оставался без своих веток. Удвоенная черта — это одна черта.
            builder.Append("/c:\"").Append(fragment.Replace("\\", "\\\\")).Append('"');
        }

        return builder.ToString();
    }
}
