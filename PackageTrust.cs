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
        @"\CurrentVersion\Run]",
        @"\CurrentVersion\RunOnce",
        @"\CurrentVersion\RunServices",
        @"\Active Setup\Installed Components",
        @"\Command Processor",
        @"\Windows NT\CurrentVersion\Winlogon",
        @"\Windows NT\CurrentVersion\Windows]",
        @"\ShellServiceObjectDelayLoad",
        @"\Explorer\ShellExecuteHooks",
        @"\Browser Helper Objects",
        // Перехват запуска любого exe
        @"\Image File Execution Options",
        @"\SilentProcessExit",
        @"\Classes\exefile",
        @"\Classes\batfile",
        @"\Classes\cmdfile",
        @"\Classes\comfile",
        @"\Classes\piffile",
        @"\Classes\scrfile",
        @"\Classes\htafile",
        @"\Classes\lnkfile",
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

            builder.Append("/c:\"").Append(fragment).Append('"');
        }

        return builder.ToString();
    }
}
