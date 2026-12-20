namespace ClubPortableLinker;

// Поиск собранных пакетов на дисках.
//
// Раньше эта логика жила только внутри окна (Form1.ScanPackageCatalog) и была недоступна
// из командной строки. Серверу она нужна не меньше: ночное обслуживание должно обойти те же
// пакеты, что видит оператор в «Библиотеке», а не отдельный список в скрипте.
public static class PackageCatalog
{
    // Имена каталогов, в которые не лезем при поиске: скорость и отсутствие смысла.
    private static readonly string[] SkipDirs =
    {
        "Windows", "$Recycle.Bin", "System Volume Information", "$WinREAgent",
        "Program Files", "Program Files (x86)", "ProgramData", "AppData",
        "node_modules", "Recovery", "PerfLogs", "WindowsApps"
    };

    // Типовые места пакетов на ВСЕХ фиксированных дисках плюс рабочий стол и папка программы.
    public static List<string> DefaultRoots(IEnumerable<string>? extra = null)
    {
        var roots = new List<string>(extra ?? []);

        try
        {
            roots.Add(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
            var exeDir = Path.GetDirectoryName(Environment.ProcessPath);
            if (!string.IsNullOrWhiteSpace(exeDir))
            {
                roots.Add(exeDir);
            }

            foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
            {
                roots.Add(Path.Combine(drive.Name, "Programs"));
                roots.Add(Path.Combine(drive.Name, "Portable"));
                roots.Add(Path.Combine(drive.Name, "ClubPortable"));
            }
        }
        catch
        {
            // недоступный диск не должен ломать поиск по остальным
        }

        return roots
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => r.TrimEnd('\\'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // Отложенные копии: «Club\_old», «Backup», «Архив», «Steam_old». Живой --serve 20.12:
    // пять заготовок из D:\Programs\Club\_old давали две «сломанных» строки, и вердикт смены
    // был «клиентов пускать нельзя» при исправных рабочих пакетах.
    private static readonly string[] RetiredNames =
        ["old", "_old", "backup", "_backup", "backups", "archive", "_archive", "архив", "старое"];

    internal static bool IsRetiredName(string name) =>
        RetiredNames.Contains(name, StringComparer.OrdinalIgnoreCase)
        || name.EndsWith("_old", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith("-old", StringComparison.OrdinalIgnoreCase);

    // Папки с .portable\manifest.json внутри указанных корней.
    public static List<string> Find(IEnumerable<string> roots, int maxDepth = 7, int budgetPerRoot = 20000) =>
        FindDetailed(roots, maxDepth, budgetPerRoot).Found;

    // Единый поиск для «Библиотеки», «Обслуживания» и --serve (2026-12-13). Раньше у окна был
    // свой поиск, и они расходились: «Библиотека» считала отложенные «*.dead-…» папки, а
    // обслуживание не видело папок, добавленных оператором. Бюджет — СВОЙ на каждый корень:
    // один жирный корень не должен лишать соседей скана; обрыв возвращается наружу.
    public static (List<string> Found, bool Truncated) FindDetailed(
        IEnumerable<string> roots, int maxDepth = 7, int budgetPerRoot = 20000)
    {
        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var truncated = false;

        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                continue;
            }

            var budget = budgetPerRoot;
            Scan(root, 0, found, seen, ref budget, maxDepth);
            truncated |= budget <= 0;
        }

        return (found, truncated);
    }

    /// <summary>Корни поиска: папки оператора из настроек + типовые места.</summary>
    public static List<string> OperatorRoots(LinkerSettings settings, IEnumerable<string>? extra = null) =>
        DefaultRoots((extra ?? []).Concat(settings.CatalogRoots));

    private static void Scan(string dir, int depth, List<string> found, HashSet<string> seen, ref int budget, int maxDepth)
    {
        if (budget <= 0 || depth > maxDepth)
        {
            return;
        }

        budget--;

        try
        {
            if (File.Exists(ConfigStore.GetManifestPath(dir)) && seen.Add(Path.GetFullPath(dir).TrimEnd('\\')))
            {
                found.Add(Path.GetFullPath(dir).TrimEnd('\\'));
                return;   // внутрь самого пакета углубляться незачем
            }
        }
        catch
        {
            // нет доступа — пропускаем
        }

        if (depth >= maxDepth)
        {
            return;
        }

        IEnumerable<string> subs;
        try
        {
            subs = Directory.EnumerateDirectories(dir);
        }
        catch
        {
            return;
        }

        foreach (var sub in subs)
        {
            if (budget <= 0)
            {
                return;
            }

            var name = Path.GetFileName(sub);
            if (name.StartsWith('.') || SkipDirs.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            // Папки, выведенные из эксплуатации («…​.dead-2026-08-19»), в обслуживание не
            // берём: они специально отложены и будут вечно портить сводку своими ошибками.
            if (name.Contains(".dead", StringComparison.OrdinalIgnoreCase)
                || name.Contains(".bak", StringComparison.OrdinalIgnoreCase)
                || name.Contains(".old", StringComparison.OrdinalIgnoreCase)
                || IsRetiredName(name))
            {
                continue;
            }

            try
            {
                // По junction не идём: уйдём в цель ссылки, а то и в цикл.
                if (new DirectoryInfo(sub).Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    continue;
                }
            }
            catch
            {
                continue;
            }

            Scan(sub, depth + 1, found, seen, ref budget, maxDepth);
        }
    }
}
