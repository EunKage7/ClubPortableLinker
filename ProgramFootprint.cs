using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClubPortableLinker;

// Разведка НЕЗНАКОМОЙ программы: что ей принадлежит на этом ПК и почему.
//
// Встроенные правила и рецепты знают два десятка лаунчеров, а клубу приносят сотни программ:
// HoYoPlay, NetEase, Kuro, Pearl Abyss, самописные RP-лаунчеры. Прежний общий поиск искал
// только папки ВЕРХНЕГО уровня, чьё имя совпало с именем программы, — и промахивался там, где
// программа называет свои папки не так, как себя:
//   - данные под издателем: %LOCALAPPDATA%\CCP\EVE, %APPDATA%\Cognosphere\HYP — имя «EVE
//     Online» или «HoYoPlay» на верхнем уровне не встречается вовсе;
//   - %USERPROFILE%\AppData\LocalLow — туда пишут все Unity-игры, его не смотрели совсем;
//   - реестр, названный по студии (SOFTWARE\Respawn\Apex), протоколы (hyp://, roblox-player://),
//     правила файрвола (без них клиент видит окно «Разрешить доступ?» на каждом ПК).
//
// Здесь программа опознаётся по ФАКТАМ, а не по имени: издатель и продукт — из версии exe и
// записи «Установка и удаление», чья папка совпала с папкой программы; реестр — по значениям,
// которые указывают В папку программы; протоколы — по команде, которая её запускает. Каждая
// находка несёт «почему» — оператор видит, что и за что линкер решил забрать.
//
// Безопасность (это всё потом импортируется под админом и переезжает junction'ом):
//   - папку издателя целиком берём, только если других программ этого издателя на ПК нет;
//   - системные компоненты, чужие программы (ForeignSoftware), ссылки других пакетов — мимо;
//   - Documents обходится только на точное совпадение с именем программы — там личные файлы;
//   - реестр Microsoft\Windows, Classes целиком, Policies — никогда (кроме конкретной записи
//     Uninstall, App Paths и своего протокола).
public sealed record FootprintFinding(string Kind, string Path, string Why, bool Take = true);

// Где лаунчер держит путь к играм: файл и ключ (или ветка реестра и значение) → папка на диске.
public sealed record LibraryHint(string Format, string Source, string Key, string Value);

public sealed class FootprintReport
{
    public string MainFolder { get; init; } = "";
    public string? MainExe { get; set; }
    public string Product { get; set; } = "";
    public string Vendor { get; set; } = "";
    public List<string> UninstallKeys { get; } = [];
    public List<FootprintFinding> Folders { get; } = [];
    public List<FootprintFinding> Registry { get; } = [];
    public List<FootprintFinding> Protocols { get; } = [];
    public List<FootprintFinding> Services { get; } = [];
    public List<FootprintFinding> Firewall { get; } = [];
    public List<FootprintFinding> Tasks { get; } = [];
    public List<FootprintFinding> Skipped { get; } = [];
    public List<LibraryHint> Libraries { get; } = [];
    public string ModeGuess { get; set; } = "full";
    public string ModeWhy { get; set; } = "";

    // Разрешающие правила файрвола: exe → направление (in/out). Нужны PreRun'у.
    public List<(string Exe, string Dir)> FirewallRules { get; } = [];

    public IEnumerable<string> TakenFolders => Folders.Where(f => f.Take).Select(f => f.Path);
    public IEnumerable<string> TakenRegistry =>
        Registry.Concat(Protocols).Where(f => f.Take).Select(f => f.Path);
}

// Всё, что разведка читает с машины: файлы, версии exe, реестр, задачи. Подменяется в тестах.
public interface IFootprintHost
{
    IRegistryView Registry { get; }
    string? KnownFolder(string id);
    bool DirectoryExists(string path);
    bool IsLink(string path);
    IEnumerable<string> Directories(string path);
    IEnumerable<string> Files(string path, string pattern, bool recursive);
    long FileSize(string path);
    (string Company, string Product) VersionInfo(string exe);
    string? ReadText(string path, int maxBytes);
    string SystemDrive { get; }
}

public static class ProgramFootprint
{
    // Корни, где ищутся папки программы. Documents отдельно: только точное совпадение.
    internal static readonly string[] ScanRoots =
    [
        "ProgramFiles", "ProgramFilesX86", "CommonFiles", "CommonFilesX86", "ProgramData",
        "Local", "LocalPrograms", "Roaming", "LocalLow", "MyGames", "SavedGames"
    ];

    // Корни реестра для поиска ссылок на папку (вендор → продукт → ...).
    private static readonly string[] RegistryRoots =
    [
        @"HKEY_CURRENT_USER\SOFTWARE",
        @"HKEY_LOCAL_MACHINE\SOFTWARE",
        @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node"
    ];

    internal static readonly string[] UninstallRoots =
    [
        @"HKEY_CURRENT_USER\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
        @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
        @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
    ];

    // Ветки вендоров, где программ нет, а ключей десятки тысяч (или это сама ОС).
    private static readonly HashSet<string> SkipVendors = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft", "Classes", "Policies", "Windows", "WOW6432Node", "Clients", "RegisteredApplications",
        "Intel", "AMD", "NVIDIA Corporation", "Khronos", "ODBC", "Realtek", "Google", "Mozilla",
        "Wow6432Node", "Partner", "DefaultUserEnvironment", "Macromedia", "Adobe", "Oracle", "JavaSoft",
        "Python", "ClubPortableLinker"
    };

    // Хвосты юр. формы и родовые слова, которые к имени издателя не относятся.
    private static readonly Regex VendorNoise = new(
        @"\b(co\.?|ltd\.?|limited|inc\.?|llc|l\.l\.c\.|corp\.?|corporation|gmbh|s\.a\.|pte\.?|plc|ooo|ооо|hf\.?|ehf\.?|ab|oy|s\.r\.o\.|k\.k\.|technology|technologies|holdings?|games? studio)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HelperExe = new(
        @"(unins|uninstall|setup|install|update|crash|report|helper|redist|vc_?redist|dxsetup|elevat|service|bugtrace|feedback|7z|curl|bspatch|repair)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Путь Windows внутри строки конфига: «D:\Games», «D:/Games», «D:\\Games» (json).
    private static readonly Regex PathInText = new(
        @"(?<![A-Za-z])([A-Za-z]):(?:\\\\|\\|/)(?:[^""'\r\n<>|*?\t]{1,240})",
        RegexOptions.Compiled);

    private static readonly Regex LocationValueName = new(
        @"^(?!\d)[^\\]*(install|path|dir|location|folder|root|home)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] ConfigExtensions = [".json", ".ini", ".cfg", ".conf", ".yaml", ".yml", ".xml", ".vdf", ".config"];

    public static FootprintReport Analyze(string mainFolder, string? appName, Action<string>? log = null) =>
        Analyze(mainFolder, appName, WindowsFootprintHost.Instance, log);

    public static FootprintReport Analyze(string mainFolder, string? appName, IFootprintHost host, Action<string>? log)
    {
        var main = Norm(mainFolder);
        var report = new FootprintReport { MainFolder = main };
        if (main.Length < 4 || !host.DirectoryExists(main))
        {
            report.ModeWhy = "папка программы не найдена";
            return report;
        }

        Identify(report, appName, host);
        var tokens = ProductTokens(report, appName);
        var vendorKeys = VendorKeys(report.Vendor);
        var vendorExclusive = VendorIsExclusive(report, host);

        FindFolders(report, tokens, vendorKeys, vendorExclusive, appName, host);
        var needles = new List<string> { main };
        needles.AddRange(report.TakenFolders.Where(f => !f.Equals(main, StringComparison.OrdinalIgnoreCase)));

        FindRegistry(report, tokens, vendorKeys, vendorExclusive, needles, host);
        FindProtocols(report, needles, host);
        FindServices(report, needles, host);
        FindFirewall(report, needles, host);
        FindTasks(report, needles, host);
        FindLibraries(report, host);
        GuessMode(report, host);

        log?.Invoke($"Разведка «{report.Product}»: папок {report.Folders.Count(f => f.Take)}, веток реестра {report.Registry.Count(f => f.Take)}, протоколов {report.Protocols.Count}, служб {report.Services.Count}, правил файрвола {report.Firewall.Count}.");
        return report;
    }

    // ── Кто это ──────────────────────────────────────────────────────────────────

    private static void Identify(FootprintReport report, string? appName, IFootprintHost host)
    {
        report.MainExe = PickMainExe(report.MainFolder, host, appName);
        var (company, product) = report.MainExe is null ? ("", "") : host.VersionInfo(report.MainExe);

        string displayName = "", publisher = "";
        foreach (var root in UninstallRoots)
        {
            foreach (var sub in host.Registry.SubKeyNames(root))
            {
                var key = root + "\\" + sub;
                if (!UninstallPointsInto(host.Registry, key, report.MainFolder))
                {
                    continue;
                }

                report.UninstallKeys.Add(key);
                if (displayName.Length == 0 && host.Registry.Value(key, "DisplayName") is string dn)
                {
                    displayName = dn.Trim();
                }

                if (publisher.Length == 0 && host.Registry.Value(key, "Publisher") is string pub)
                {
                    publisher = pub.Trim();
                }
            }
        }

        report.Product = FirstNonEmpty(appName, displayName, product, Path.GetFileName(report.MainFolder));
        report.Vendor = CleanVendor(FirstNonEmpty(publisher, company));
    }

    internal static string? PickMainExe(string folder, IFootprintHost host, string? appName = null)
    {
        var candidates = host.Files(folder, "*.exe", false).ToList();
        if (candidates.Count == 0)
        {
            foreach (var sub in host.Directories(folder).Take(12))
            {
                candidates.AddRange(host.Files(sub, "*.exe", false));
            }
        }

        // Имя exe совпало с папкой или названием (eve-online\eve-online.exe) — это и есть запуск,
        // даже если рядом лежит exe крупнее (LogLite.exe у EVE, Squirrel-заглушки у Electron-лаунчеров).
        var hints = new[] { appName, Path.GetFileName(folder.TrimEnd('\\')) }
            .Where(h => !string.IsNullOrWhiteSpace(h)).Select(h => Compact(h!)).Where(h => h.Length >= 3).ToList();
        bool NameMatches(string exe)
        {
            var name = Compact(Path.GetFileNameWithoutExtension(exe));
            return name.Length >= 3 && hints.Any(h => h.Equals(name, StringComparison.OrdinalIgnoreCase)
                || h.StartsWith(name, StringComparison.OrdinalIgnoreCase) || name.StartsWith(h, StringComparison.OrdinalIgnoreCase));
        }

        return candidates
            .Where(exe => !HelperExe.IsMatch(Path.GetFileNameWithoutExtension(exe)))
            .OrderByDescending(NameMatches)
            .ThenByDescending(host.FileSize)
            .FirstOrDefault()
            ?? candidates.OrderByDescending(host.FileSize).FirstOrDefault();
    }

    // Запись «Установка и удаление» принадлежит программе, если её папка или exe лежат в папке программы.
    internal static bool UninstallPointsInto(IRegistryView registry, string key, string folder)
    {
        foreach (var name in new[] { "InstallLocation", "DisplayIcon", "UninstallString", "QuietUninstallString" })
        {
            if (registry.Value(key, name) is string raw && ExtractPath(raw) is { } path && IsUnder(path, folder))
            {
                return true;
            }
        }

        return false;
    }

    internal static string CleanVendor(string vendor)
    {
        var text = VendorNoise.Replace(vendor ?? "", " ");
        text = Regex.Replace(text, @"[,.]+\s*$", "");
        text = Regex.Replace(text, @"\s{2,}", " ").Trim(' ', ',', '.', '-');
        return text;
    }

    // Ключи для сравнения с именами папок: «Kuro Games» → kurogames, kuro (первое слово ≥3).
    internal static IReadOnlyList<string> VendorKeys(string vendor)
    {
        var keys = new List<string>();
        if (string.IsNullOrWhiteSpace(vendor))
        {
            return keys;
        }

        var compact = Compact(vendor);
        if (compact.Length >= 3)
        {
            keys.Add(compact);
        }

        var first = Regex.Match(vendor, @"[\p{L}\p{Nd}]+").Value;
        if (first.Length >= 3 && !AutoPortableBuilder.TokenStopWords.Contains(first, StringComparer.OrdinalIgnoreCase))
        {
            keys.Add(Compact(first));
        }

        return keys.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static IReadOnlyCollection<string> ProductTokens(FootprintReport report, string? appName)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in new[] { appName, report.Product, Path.GetFileName(report.MainFolder),
                     report.MainExe is null ? null : Path.GetFileNameWithoutExtension(report.MainExe) })
        {
            if (!string.IsNullOrWhiteSpace(name))
            {
                foreach (var token in AutoPortableBuilder.BuildTokens(name!, ""))
                {
                    set.Add(token);
                }
            }
        }

        // Издатель — НЕ токен продукта: «Electronic Arts» не должен цеплять все игры EA. Кроме
        // случая, когда продукт назван по издателю (Astrum → Astrum Entertainment).
        var productNames = new[] { appName, report.Product, Path.GetFileName(report.MainFolder) }
            .Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => Compact(n!)).ToList();
        foreach (var vendorKey in VendorKeys(report.Vendor))
        {
            if (!productNames.Any(n => n.Contains(vendorKey, StringComparison.OrdinalIgnoreCase)))
            {
                set.Remove(vendorKey);
            }
        }

        return set;
    }

    // У издателя на этом ПК есть другие программы? Тогда его папку/ветку целиком не берём.
    private static bool VendorIsExclusive(FootprintReport report, IFootprintHost host)
    {
        if (string.IsNullOrWhiteSpace(report.Vendor))
        {
            return false;
        }

        foreach (var root in UninstallRoots)
        {
            foreach (var sub in host.Registry.SubKeyNames(root))
            {
                var key = root + "\\" + sub;
                if (report.UninstallKeys.Contains(key, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (host.Registry.Value(key, "Publisher") is string pub &&
                    CleanVendor(pub).Equals(report.Vendor, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
        }

        return true;
    }

    // ── Папки ────────────────────────────────────────────────────────────────────

    private static void FindFolders(FootprintReport report, IReadOnlyCollection<string> tokens,
        IReadOnlyList<string> vendorKeys, bool vendorExclusive, string? appName, IFootprintHost host)
    {
        var main = report.MainFolder;
        report.Folders.Add(new FootprintFinding("folder", main, "папка самой программы"));
        var exactNames = new[] { appName, report.Product, Path.GetFileName(main) }
            .Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => Compact(n!)).Where(n => n.Length >= 4)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var rootId in ScanRoots)
        {
            var root = host.KnownFolder(rootId);
            if (string.IsNullOrWhiteSpace(root) || !host.DirectoryExists(root))
            {
                continue;
            }

            foreach (var dir in host.Directories(root))
            {
                var name = Path.GetFileName(dir);
                var byName = AutoPortableBuilder.StartsWithOwnWord(name, tokens)
                             && AutoPortableBuilder.IsNamedAs(name, appName, report.Product, Path.GetFileName(main));
                // Чужие папки, не похожие на программу, в отчёт не тащим: «пропущено» — только то,
                // что могло быть её, но взять нельзя (уже ссылка, чужой софт).
                if (!byName && !vendorKeys.Contains(Compact(name), StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (Skip(report, dir, name, host))
                {
                    continue;
                }

                if (byName)
                {
                    AddFolder(report, dir, $"имя папки совпало с программой ({Short(rootId)})");
                    continue;
                }

                if (!vendorKeys.Contains(Compact(name), StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Папка издателя: внутри ищем продукт; целиком — только если издатель «наш».
                var children = host.Directories(dir).Where(c => !host.IsLink(c)).ToList();
                var mine = children.Where(c => AutoPortableBuilder.MatchesTokens(Path.GetFileName(c), tokens)).ToList();
                if (IsUnder(main, dir) && !main.Equals(dir, StringComparison.OrdinalIgnoreCase))
                {
                    // Программа сама лежит под папкой издателя (Program Files\Wargaming.net\GameCenter).
                    foreach (var child in mine.Where(c => !IsUnder(main, c) && !IsUnder(c, main)))
                    {
                        AddFolder(report, child, $"папка издателя «{name}» → «{Path.GetFileName(child)}»");
                    }

                    continue;
                }

                if (mine.Count > 0)
                {
                    foreach (var child in mine)
                    {
                        AddFolder(report, child, $"папка издателя «{name}» → «{Path.GetFileName(child)}»");
                    }
                }
                else if (vendorExclusive)
                {
                    AddFolder(report, dir, $"папка издателя «{report.Vendor}»; других его программ на ПК нет");
                }
                else
                {
                    report.Skipped.Add(new FootprintFinding("folder", dir,
                        $"папка издателя «{report.Vendor}», но у него на ПК есть другие программы — целиком не беру", false));
                }
            }
        }

        // Documents: только точное совпадение с названием (Black Desert → Documents\Black Desert).
        var documents = host.KnownFolder("Documents");
        if (!string.IsNullOrWhiteSpace(documents) && host.DirectoryExists(documents))
        {
            foreach (var dir in host.Directories(documents))
            {
                var name = Path.GetFileName(dir);
                if (exactNames.Contains(Compact(name)) && !Skip(report, dir, name, host))
                {
                    AddFolder(report, dir, "папка в «Документах» с точным именем программы");
                }
            }
        }
    }

    private static bool Skip(FootprintReport report, string dir, string name, IFootprintHost host)
    {
        if (dir.Equals(report.MainFolder, StringComparison.OrdinalIgnoreCase) || IsUnder(dir, report.MainFolder))
        {
            return true;
        }

        if (AutoPortableBuilder.IsSystemComponentFolder(name))
        {
            return true;
        }

        if (host.IsLink(dir))
        {
            report.Skipped.Add(new FootprintFinding("folder", dir, "уже ссылка (другой пакет)", false));
            return true;
        }

        if (ForeignSoftware.OwnerOfPath(report.Product, dir) is { } owner)
        {
            report.Skipped.Add(new FootprintFinding("folder", dir, $"чужая программа ({owner})", false));
            return true;
        }

        return false;
    }

    private static void AddFolder(FootprintReport report, string dir, string why)
    {
        dir = Norm(dir);
        if (report.Folders.Any(f => IsUnder(dir, f.Path)))
        {
            return;
        }

        report.Folders.RemoveAll(f => f.Path != report.MainFolder && IsUnder(f.Path, dir));
        report.Folders.Add(new FootprintFinding("folder", dir, why));
    }

    // ── Реестр ───────────────────────────────────────────────────────────────────

    private static void FindRegistry(FootprintReport report, IReadOnlyCollection<string> tokens,
        IReadOnlyList<string> vendorKeys, bool vendorExclusive, IReadOnlyList<string> needles, IFootprintHost host)
    {
        foreach (var key in report.UninstallKeys)
        {
            AddKey(report, key, "запись «Установка и удаление» программы");
        }

        foreach (var root in RegistryRoots)
        {
            foreach (var vendor in host.Registry.SubKeyNames(root))
            {
                if (SkipVendors.Contains(vendor))
                {
                    continue;
                }

                var vendorKey = root + "\\" + vendor;
                if (AutoPortableBuilder.MatchesTokens(vendor, tokens))
                {
                    AddKey(report, vendorKey, "ветка названа по программе");
                    continue;
                }

                var isVendor = vendorKeys.Contains(Compact(vendor), StringComparer.OrdinalIgnoreCase);
                var products = host.Registry.SubKeyNames(vendorKey);
                var matched = false;
                foreach (var product in products)
                {
                    var productKey = vendorKey + "\\" + product;
                    // У чужого издателя одного слова из имени мало: War Thunder и Activision\…Cold War.
                    if (AutoPortableBuilder.MatchesTokens(product, tokens)
                        && (isVendor || AutoPortableBuilder.IsNamedAs(product, report.Product, Path.GetFileName(report.MainFolder))))
                    {
                        AddKey(report, productKey, isVendor ? $"ветка издателя «{vendor}» → «{product}»" : "ветка названа по программе");
                        matched = true;
                        continue;
                    }

                    if (PointsInto(host.Registry, productKey, needles, depth: 2, locationNamesOnly: !isVendor) is { } value)
                    {
                        AddKey(report, productKey, $"значение «{value}» указывает в папку программы");
                        matched = true;
                    }
                }

                if (!matched && PointsInto(host.Registry, vendorKey, needles, depth: 0, locationNamesOnly: !isVendor) is { } vendorValue)
                {
                    AddKey(report, vendorKey, $"значение «{vendorValue}» указывает в папку программы");
                    matched = true;
                }

                if (!matched && isVendor && vendorExclusive && products.Count <= 1)
                {
                    AddKey(report, vendorKey, $"ветка издателя «{report.Vendor}»; других его программ на ПК нет");
                }
            }
        }

        // App Paths: «Выполнить → имя.exe» запускает программу.
        foreach (var hive in new[] { "HKEY_LOCAL_MACHINE", "HKEY_CURRENT_USER" })
        {
            var appPaths = hive + @"\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths";
            foreach (var exe in host.Registry.SubKeyNames(appPaths))
            {
                var key = appPaths + "\\" + exe;
                if (host.Registry.Value(key, "") is string raw && ExtractPath(raw) is { } path && needles.Any(n => IsUnder(path, n)))
                {
                    AddKey(report, key, "App Paths: запуск по имени exe");
                }
            }
        }
    }

    // Строковое значение ключа (или его подключей до depth), указывающее в одну из папок.
    // locationNamesOnly: ветка чужого издателя берётся, только если значение похоже на путь установки
    // (InstallPath, Install Dir, GameDir...). Иначе док-панели, ярлыки и MRU-списки, которые просто
    // помнят путь к exe (RocketDock\Icons\6-FileName → Discord.exe), попадали бы в пакет.
    internal static string? PointsInto(IRegistryView registry, string key, IReadOnlyList<string> needles, int depth,
        bool locationNamesOnly = false)
    {
        foreach (var name in registry.ValueNames(key))
        {
            if (locationNamesOnly && !LocationValueName.IsMatch(name))
            {
                continue;
            }

            if (registry.Value(key, name) is string raw && ExtractPath(raw) is { } path && needles.Any(n => IsUnder(path, n)))
            {
                return name.Length == 0 ? "(по умолчанию)" : name;
            }
        }

        if (depth <= 0)
        {
            return null;
        }

        foreach (var sub in registry.SubKeyNames(key).Take(400))
        {
            if (PointsInto(registry, key + "\\" + sub, needles, depth - 1, locationNamesOnly) is { } found)
            {
                return sub + "\\" + found;
            }
        }

        return null;
    }

    private static void AddKey(FootprintReport report, string key, string why)
    {
        if (report.Registry.Any(f => GameSync.KeyCoveredBy(key, f.Path)))
        {
            return;
        }

        report.Registry.RemoveAll(f => GameSync.KeyCoveredBy(f.Path, key));
        report.Registry.Add(new FootprintFinding("registry", key, why));
    }

    // ── Протоколы (scheme://) ────────────────────────────────────────────────────

    private static void FindProtocols(FootprintReport report, IReadOnlyList<string> needles, IFootprintHost host)
    {
        foreach (var key in ProtocolKeys(host.Registry, needles))
        {
            report.Protocols.Add(new FootprintFinding("protocol", key, $"ссылки {Path.GetFileName(key)}:// открывают программу"));
        }
    }

    // Протоколы, команда которых запускает exe из папок программы. По имени их искать нельзя:
    // у EA это link2ea, origin2, epic2ea — и пакет EA уходил без них, игры EA из Steam и Epic не открывались бы.
    internal static IEnumerable<string> ProtocolKeys(IRegistryView registry, IReadOnlyList<string> needles)
    {
        if (needles.Count == 0)
        {
            yield break;
        }

        foreach (var classes in new[] { @"HKEY_CURRENT_USER\SOFTWARE\Classes", @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes" })
        {
            foreach (var scheme in registry.SubKeyNames(classes))
            {
                // Расширения (.txt), CLSID, интерфейсы — не протоколы; отсекаем дёшево, до чтения значений.
                // discord-<число> — статус в Discord: игра регистрирует его сама при каждом запуске.
                if (scheme.StartsWith('.') || scheme.StartsWith('{') || scheme.Equals("CLSID", StringComparison.OrdinalIgnoreCase) || scheme.Length > 40
                    || scheme.StartsWith("discord-", StringComparison.OrdinalIgnoreCase)
                    // http, mailto, magnet — выбор пользователя, а не свойство программы.
                    || RecipeStore.SystemClasses.Contains(scheme, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                var key = classes + "\\" + scheme;
                if (registry.Value(key, "URL Protocol") is not null
                    && registry.Value(key + @"\shell\open\command", "") is string command
                    && ExtractPath(command) is { } exe && needles.Any(n => IsUnder(exe, n)))
                {
                    yield return key;
                }
            }
        }
    }

    // COM-серверы программы: отдельный exe из её папок (Ubisoft Connect так просит права админа) и его
    // AppID. По имени не найти — ключ зовётся GUID-ом. DLL (InprocServer32) не берём: это расширения
    // Проводника, они держали бы файлы пакета занятыми.
    internal static IEnumerable<string> ComServerKeys(IRegistryView registry, IReadOnlyList<string> needles)
    {
        if (needles.Count == 0)
        {
            yield break;
        }

        const string classes = @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes";
        foreach (var shelf in new[] { classes, classes + @"\WOW6432Node" })
        {
            foreach (var clsid in registry.SubKeyNames(shelf + @"\CLSID"))
            {
                var key = shelf + @"\CLSID\" + clsid;
                if (!clsid.StartsWith('{') || registry.Value(key + @"\LocalServer32", "") is not string command
                    || ExtractPath(command) is not { } exe || !needles.Any(n => IsUnder(exe, n)))
                {
                    continue;
                }

                yield return key;
                if (registry.Value(key, "AppID") is string app && app.StartsWith('{') && !app.Contains('\\'))
                {
                    foreach (var appKey in new[] { classes + @"\AppID\" + app, classes + @"\WOW6432Node\AppID\" + app }.Where(registry.KeyExists))
                    {
                        yield return appKey;
                    }
                }

                // Приложение Xbox показывает игры лаунчера через его же COM-класс: запись там — GUID без скобок.
                const string xbox = @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Xbox\GamingApp\Extensions";
                foreach (var product in registry.SubKeyNames(xbox + @"\CLSID"))
                {
                    if (clsid.Trim('{', '}').Equals(registry.Value(xbox + @"\CLSID\" + product, "") as string, StringComparison.OrdinalIgnoreCase))
                    {
                        yield return xbox + @"\CLSID\" + product;
                        if (registry.KeyExists(xbox + @"\Data\" + product))
                        {
                            yield return xbox + @"\Data\" + product;
                        }
                    }
                }
            }
        }
    }

    // ── Службы и драйверы ────────────────────────────────────────────────────────

    private static void FindServices(FootprintReport report, IReadOnlyList<string> needles, IFootprintHost host)
    {
        const string services = @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services";
        foreach (var name in host.Registry.SubKeyNames(services))
        {
            if (host.Registry.Value(services + "\\" + name, "ImagePath") is string raw &&
                ExtractPath(Environment.ExpandEnvironmentVariables(raw)) is { } path && needles.Any(n => IsUnder(path, n)))
            {
                report.Services.Add(new FootprintFinding("service", name,
                    $"служба/драйвер из папки программы ({Path.GetFileName(path)}) — Run.bat зарегистрирует её сам (sc create)"));
            }
        }
    }

    // ── Файрвол ──────────────────────────────────────────────────────────────────
    // Правила живут в HKLM\SYSTEM и откатываются с образом. Без них клиент на каждом ПК видит
    // «Брандмауэр заблокировал некоторые функции» (LAN-игры, голосовой чат, хост матча).
    private static void FindFirewall(FootprintReport report, IReadOnlyList<string> needles, IFootprintHost host)
    {
        const string rules = @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules";
        foreach (var name in host.Registry.ValueNames(rules))
        {
            if (host.Registry.Value(rules, name) is not string rule)
            {
                continue;
            }

            var fields = ParseFirewallRule(rule);
            if (!fields.TryGetValue("App", out var app) || !fields.TryGetValue("Action", out var action) ||
                !action.Equals("Allow", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var exe = Environment.ExpandEnvironmentVariables(app);
            if (!needles.Any(n => IsUnder(exe, n)) || exe.Contains('%') || exe.Contains('"'))
            {
                continue;
            }

            var dir = fields.TryGetValue("Dir", out var d) && d.Equals("Out", StringComparison.OrdinalIgnoreCase) ? "out" : "in";
            if (report.FirewallRules.Any(r => r.Exe.Equals(exe, StringComparison.OrdinalIgnoreCase) && r.Dir == dir))
            {
                continue;
            }

            report.FirewallRules.Add((exe, dir));
            report.Firewall.Add(new FootprintFinding("firewall", exe,
                $"разрешение файрвола ({dir}) — после отката пропадёт, PreRun вернёт его"));
        }
    }

    internal static Dictionary<string, string> ParseFirewallRule(string rule)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in rule.Split('|'))
        {
            var eq = part.IndexOf('=');
            if (eq > 0)
            {
                result.TryAdd(part[..eq], part[(eq + 1)..]);
            }
        }

        return result;
    }

    // Строки PreRun: вернуть разрешения файрвола (только в машинной части — нужны права админа).
    internal static List<string> FirewallPreRunLines(IEnumerable<(string Exe, string Dir)> rules, string packageName)
    {
        var lines = new List<string>
        {
            "rem Firewall allow rules of the program: they live in HKLM\\SYSTEM and roll back with the image.",
            "if /i \"%CPL_PHASE%\"==\"user\" goto :cpl_fw_done"
        };

        foreach (var (exe, dir) in rules)
        {
            var path = BatchPath(exe);
            if (path is null)
            {
                continue;
            }

            var name = SafeRuleName($"CPL {packageName} {Path.GetFileNameWithoutExtension(exe)} {dir}");
            lines.Add($"netsh advfirewall firewall show rule name=\"{name}\" >nul 2>nul || netsh advfirewall firewall add rule name=\"{name}\" dir={dir} action=allow program=\"{path}\" enable=yes >nul 2>nul");
        }

        lines.Add(":cpl_fw_done");
        return lines;
    }

    private static string SafeRuleName(string value) =>
        new(value.Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.').ToArray());

    // Путь для батника: профиль пользователя — через %USERPROFILE%, остальное как есть.
    // Символы, ломающие cmd (% ^ & ! " < > |), — не пишем вовсе: лучше без правила, чем дыра.
    internal static string? BatchPath(string path)
    {
        if (path.IndexOfAny(['%', '^', '&', '!', '"', '<', '>', '|']) >= 0)
        {
            return null;
        }

        var match = Regex.Match(path, @"^[A-Za-z]:\\Users\\(?!Public\\|Default\\)[^\\]+\\(?<rest>.+)$", RegexOptions.IgnoreCase);
        return match.Success ? "%USERPROFILE%\\" + match.Groups["rest"].Value : path;
    }

    // ── Планировщик ──────────────────────────────────────────────────────────────

    private static void FindTasks(FootprintReport report, IReadOnlyList<string> needles, IFootprintHost host)
    {
        var tasksRoot = host.KnownFolder("Tasks");
        if (string.IsNullOrWhiteSpace(tasksRoot) || !host.DirectoryExists(tasksRoot))
        {
            return;
        }

        foreach (var file in host.Files(tasksRoot, "*", true).Take(3000))
        {
            var text = host.ReadText(file, 64 * 1024);
            if (text is null)
            {
                continue;
            }

            var command = Regex.Match(text, @"<Command>(?<c>[^<]+)</Command>", RegexOptions.IgnoreCase).Groups["c"].Value;
            if (ExtractPath(command) is { } exe && needles.Any(n => IsUnder(exe, n)))
            {
                report.Tasks.Add(new FootprintFinding("task", Path.GetFileName(file),
                    $"задача планировщика запускает {Path.GetFileName(exe)} — обычно автообновление; на клиенте её не будет, пакету она не нужна", false));
            }
        }
    }

    // ── Где программа держит путь к играм ───────────────────────────────────────
    // Строка в конфиге или значение в реестре программы, указывающее на существующую папку
    // НЕ на системном диске, — это библиотека (или папка клиента у мини-загрузчика). Ровно
    // то, что PreRun должен прописывать на каждом ПК.
    private static void FindLibraries(FootprintReport report, IFootprintHost host)
    {
        var system = host.SystemDrive.TrimEnd('\\');
        var mainOffSystem = !report.MainFolder.StartsWith(system, StringComparison.OrdinalIgnoreCase);
        var scanned = 0;

        foreach (var folder in report.TakenFolders)
        {
            foreach (var file in host.Files(folder, "*", true))
            {
                if (scanned >= 400)
                {
                    break;
                }

                var ext = Path.GetExtension(file).ToLowerInvariant();
                if (!ConfigExtensions.Contains(ext) || file.Contains(@"\Cache", StringComparison.OrdinalIgnoreCase) ||
                    file.Contains(@"\logs\", StringComparison.OrdinalIgnoreCase) || host.FileSize(file) > 512 * 1024)
                {
                    continue;
                }

                scanned++;
                var text = host.ReadText(file, 512 * 1024);
                if (text is null)
                {
                    continue;
                }

                foreach (var (key, value) in ConfigPaths(text, ext))
                {
                    var path = Norm(value);
                    if (path.StartsWith(system, StringComparison.OrdinalIgnoreCase) || !host.DirectoryExists(path) ||
                        (mainOffSystem && (IsUnder(path, report.MainFolder) || IsUnder(report.MainFolder, path))) ||
                        report.Libraries.Any(l => l.Value.Equals(path, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    report.Libraries.Add(new LibraryHint(FormatOf(ext), file, key, path));
                }
            }
        }

        foreach (var key in report.Registry.Where(r => r.Take).Select(r => r.Path).Where(k => !k.Contains(@"\Uninstall\", StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var name in host.Registry.ValueNames(key))
            {
                if (host.Registry.Value(key, name) is string raw && ExtractPath(raw) is { } path &&
                    !path.StartsWith(system, StringComparison.OrdinalIgnoreCase) && host.DirectoryExists(path) &&
                    !(mainOffSystem && (IsUnder(path, report.MainFolder) || IsUnder(report.MainFolder, path))) &&
                    !report.Libraries.Any(l => l.Value.Equals(path, StringComparison.OrdinalIgnoreCase)))
                {
                    report.Libraries.Add(new LibraryHint("registry", key, name, path));
                }
            }
        }
    }

    private static string FormatOf(string ext) => ext switch
    {
        ".json" => "json",
        ".ini" or ".cfg" or ".conf" => "ini",
        ".yaml" or ".yml" => "yaml-line",
        ".xml" or ".config" => "xml",
        ".vdf" => "vdf",
        _ => "text"
    };

    // (ключ, путь) из текста конфига. JSON — честный путь через точку; ini — «Секция/Ключ»;
    // yaml/vdf/xml — имя ближайшего ключа в строке.
    internal static IEnumerable<(string Key, string Value)> ConfigPaths(string text, string ext)
    {
        if (ext == ".json")
        {
            var found = new List<(string, string)>();
            try
            {
                using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                WalkJson(doc.RootElement, "", found);
            }
            catch (JsonException)
            {
                // не JSON — разберём построчно ниже
            }

            if (found.Count > 0)
            {
                foreach (var item in found)
                {
                    yield return item;
                }

                yield break;
            }
        }

        var section = "";
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1];
                continue;
            }

            var match = PathInText.Match(line);
            if (!match.Success)
            {
                continue;
            }

            var key = Regex.Match(line, @"^[""<]?(?<k>[\w .\-]+?)[""]?\s*(?:[=:]|""\s+""|>)").Groups["k"].Value.Trim();
            if (ext is ".ini" or ".cfg" or ".conf" && section.Length > 0 && key.Length > 0)
            {
                key = section + "/" + key;
            }

            yield return (key, UnescapePath(match.Value));
        }
    }

    private static void WalkJson(JsonElement element, string path, List<(string, string)> found)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in element.EnumerateObject())
                {
                    WalkJson(prop.Value, path.Length == 0 ? prop.Name : path + "." + prop.Name, found);
                }

                break;
            case JsonValueKind.Array:
                var i = 0;
                foreach (var item in element.EnumerateArray())
                {
                    WalkJson(item, $"{path}[{i++}]", found);
                }

                break;
            case JsonValueKind.String:
                var text = element.GetString() ?? "";
                if (Regex.IsMatch(text, @"^[A-Za-z]:[\\/]"))
                {
                    found.Add((path, text));
                }

                break;
        }
    }

    private static string UnescapePath(string value) =>
        value.Replace(@"\\", @"\").Replace('/', '\\').TrimEnd(' ', ',', ';', '\\', '}', ']', ')');

    // ── Режим ────────────────────────────────────────────────────────────────────

    private static void GuessMode(FootprintReport report, IFootprintHost host)
    {
        var system = host.SystemDrive.TrimEnd('\\');
        var onSystem = report.TakenFolders.Where(f => f.StartsWith(system, StringComparison.OrdinalIgnoreCase)).ToList();
        var mainOnSystem = report.MainFolder.StartsWith(system, StringComparison.OrdinalIgnoreCase);
        var regCount = report.Registry.Count(r => r.Take) + report.Protocols.Count + report.Services.Count;

        if (!mainOnSystem && onSystem.Count == 0 && regCount == 0)
        {
            report.ModeGuess = "none";
            report.ModeWhy = $"программа целиком лежит на {Path.GetPathRoot(report.MainFolder)}, на системном диске от неё ничего нет — откат ей не страшен, хватит ярлыка.";
        }
        else if (!mainOnSystem && onSystem.Count == 0)
        {
            report.ModeGuess = "reg";
            report.ModeWhy = $"программа на {Path.GetPathRoot(report.MainFolder)}, но о ней знает реестр ({regCount}: ветки, протоколы, службы) — после отката их надо вернуть.";
        }
        else
        {
            report.ModeGuess = "full";
            report.ModeWhy = mainOnSystem
                ? "программа стоит на системном диске и пропадёт при откате — нужен полный пакет."
                : $"программа на игровом диске, но держит данные на C: ({onSystem.Count} папок) — они пропадут при откате.";
        }

        if (report.Libraries.Count > 0 && report.MainExe is not null)
        {
            var size = host.Files(report.MainFolder, "*", true).Take(5000).Sum(host.FileSize);
            if (size < 300L * 1024 * 1024)
            {
                report.ModeWhy += $" Похоже на загрузчик: сама программа небольшая, а данные ставит в {report.Libraries[0].Value} — путь туда прописывать на каждом ПК.";
            }
        }
    }

    // ── Отчёт и черновик рецепта ────────────────────────────────────────────────

    public static IEnumerable<string> Describe(FootprintReport r)
    {
        yield return $"Программа: {r.Product}" + (r.Vendor.Length > 0 ? $" (издатель {r.Vendor})" : "");
        yield return $"  папка: {r.MainFolder}" + (r.MainExe is null ? "" : $", запуск: {Path.GetFileName(r.MainExe)}");
        yield return $"  режим (догадка): {ModeDecider.Label(ModeDecider.ParseMode(r.ModeGuess) ?? LauncherMode.Full)} — {r.ModeWhy}";
        foreach (var (title, list) in new[] {
                     ("Папки", r.Folders), ("Реестр", r.Registry), ("Протоколы", r.Protocols), ("Службы", r.Services),
                     ("Файрвол", r.Firewall), ("Планировщик", r.Tasks), ("Пропущено", r.Skipped) })
        {
            if (list.Count == 0)
            {
                continue;
            }

            yield return title + ":";
            foreach (var f in list)
            {
                yield return $"  {(f.Take ? "+" : "-")} {f.Path} — {f.Why}";
            }
        }

        if (r.Libraries.Count > 0)
        {
            yield return "Где программа помнит путь к играм/клиенту:";
            foreach (var lib in r.Libraries)
            {
                yield return $"  {lib.Value} ← {lib.Source} [{lib.Format}: {lib.Key}]";
            }
        }
    }

    // Черновик рецепта по живой установке: оператор проверяет откатом и ставит Verified.
    public static LauncherRecipe DraftRecipe(FootprintReport r)
    {
        var id = Regex.Replace(Compact(r.Product).ToLowerInvariant(), "[^a-z0-9]", "");
        if (id.Length < 2)
        {
            // Имя без латиницы («Мой лаунчер»): общий «program» у двух таких программ совпал бы.
            var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(r.Product.ToUpperInvariant()));
            id = "program-" + Convert.ToHexString(hash)[..6].ToLowerInvariant();
        }

        var exe = r.MainExe is null ? null : Path.GetFileName(r.MainExe);
        var recipe = new LauncherRecipe
        {
            SchemaVersion = RecipeStore.CurrentSchemaVersion,
            Id = id,
            Name = r.Product,
            Hint = r.Vendor.Length > 0 ? $"издатель {r.Vendor}" : "",
            Mode = r.ModeGuess,
            ModeReason = "ГИПОТЕЗА разведки (--footprint): " + r.ModeWhy,
            Verified = new RecipeVerified
            {
                Mode = null,
                ToVerify = "Откатить C: (или --rollback-drill --clean-pc) и проверить: программа запускается, помнит вход, видит игры."
            },
            Notes = $"Черновик собран разведкой {DateTime.Now:yyyy-MM-dd} на живой установке.",
        };

        recipe.Detect.Match.Add(new RecipeMatch { On = "path", Kind = "segment", Any = [Path.GetFileName(r.MainFolder)] });
        recipe.Detect.Install.Add(new RecipeInstall { Dir = Portablize(r.MainFolder), Marker = exe });
        if (exe is not null)
        {
            recipe.Launcher = new RecipeLauncher
            {
                Exe = [exe],
                Root = new RecipeRoot { ExeDir = true },
                Batch = new RecipeBatch { Name = r.Product, Args = "%*", WorkDir = "exe" }
            };
        }

        foreach (var folder in r.Folders.Where(f => f.Take))
        {
            recipe.Folders.Add(new RecipeFolder
            {
                // {root} при сборке — папка exe. Если exe лежит глубже (bin\app.exe), это не главная папка.
                Path = folder.Path.Equals(r.MainFolder, StringComparison.OrdinalIgnoreCase)
                       && (r.MainExe is null || Norm(Path.GetDirectoryName(r.MainExe) ?? "").Equals(Norm(r.MainFolder), StringComparison.OrdinalIgnoreCase))
                    ? "{root}" : Portablize(folder.Path),
                Why = folder.Why
            });
        }

        foreach (var key in r.TakenRegistry)
        {
            recipe.Registry.Export.Add(key);
            var prefix = OwnPrefix(key);
            if (prefix is not null && !recipe.Registry.Owns.Prefixes.Contains(prefix, StringComparer.OrdinalIgnoreCase))
            {
                recipe.Registry.Owns.Prefixes.Add(prefix);
            }
        }

        // Ключ, для которого не нашлось своего префикса (чужая форма), в черновик не берём —
        // загрузчик всё равно отклонил бы рецепт.
        recipe.Registry.Export.RemoveAll(k => !RecipeStore.IsOwnedKey(recipe, k));

        if (r.Libraries.FirstOrDefault(l => l.Format is "json" or "ini" or "yaml-line" or "registry") is { } lib)
        {
            recipe.Library = new RecipeLibrary
            {
                Files = lib.Format == "registry" ? [] : [Portablize(lib.Source)],
                Key = lib.Format == "registry" ? lib.Source + "|" + lib.Key : lib.Key,
                Folders = [Path.GetFileName(lib.Value.TrimEnd('\\'))]
            };
        }

        recipe.Games = new RecipeGames { Discovery = "none" };
        OwnFolders(recipe, r.MainFolder);
        return recipe;
    }

    // Файл с путём библиотеки правит PreRun, поэтому загрузчик требует, чтобы он лежал в папке
    // самой программы. Без этого черновик программы, хранящей путь в json/ini, отклонялся всегда.
    internal static void OwnFolders(LauncherRecipe recipe, string mainFolder)
    {
        if (recipe.Library is not { Files.Count: > 0 } library)
        {
            return;
        }

        recipe.Registry.Owns.Folders = [.. recipe.Folders
            .Select(f => f.Path.Equals("{root}", StringComparison.OrdinalIgnoreCase) ? Portablize(mainFolder) : f.Path)
            .Where(folder => library.Files.Any(file => IsUnder(file, folder)))
            .Distinct(StringComparer.OrdinalIgnoreCase)];
        if (library.Files.Any(file => !RecipeStore.IsOwnedFile(recipe, file)))
        {
            recipe.Library = null;
        }
    }

    // Префикс владения для ключа: SOFTWARE\<Вендор>[\<Продукт>], Uninstall\<запись>, Classes\<протокол>.
    internal static string? OwnPrefix(string key)
    {
        var parts = key.Split('\\');
        var i = Array.FindIndex(parts, p => p.Equals("SOFTWARE", StringComparison.OrdinalIgnoreCase));
        if (i < 0 || i + 1 >= parts.Length)
        {
            return null;
        }

        var rest = parts.Skip(i + 1).ToList();
        if (rest[0].Equals("WOW6432Node", StringComparison.OrdinalIgnoreCase))
        {
            rest.RemoveAt(0);
        }

        if (rest.Count == 0)
        {
            return null;
        }

        var take = rest[0].Equals("Microsoft", StringComparison.OrdinalIgnoreCase) ? Math.Min(rest.Count, 6)
            : rest[0].Equals("Classes", StringComparison.OrdinalIgnoreCase) ? Math.Min(rest.Count, 2)
            : 1;
        var prefix = "SOFTWARE\\" + string.Join("\\", rest.Take(take));
        return RecipeStore.IsTooBroadPrefix(prefix) ? null : prefix;
    }

    public static string SaveDraft(LauncherRecipe recipe, string? folder = null)
    {
        var root = folder ?? RecipeStore.OperatorRoot;
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, recipe.Id + ".json");
        var json = JsonSerializer.Serialize(recipe, new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        // Атомарно: битый наполовину рецепт хуже отсутствующего.
        var temp = path + ".tmp";
        File.WriteAllText(temp, json, new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
        return path;
    }

    // ── Утилиты ─────────────────────────────────────────────────────────────────

    // Путь из значения реестра/команды: «"C:\A\b.exe" --x», «C:\A\b.exe,0», «C:/A/B».
    internal static string? ExtractPath(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var text = raw.Trim();
        string candidate;
        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            candidate = end > 1 ? text[1..end] : text.Trim('"');
        }
        else
        {
            var exeEnd = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            candidate = exeEnd > 0 ? text[..(exeEnd + 4)] : text.Split(',')[0];
        }

        candidate = candidate.Replace('/', '\\').Trim();
        // «\\?\C:\…» — тот же путь в длинной записи: так заводит службу GOG Galaxy (GalaxyClientService).
        if (candidate.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            candidate = candidate[4..];
        }

        return Regex.IsMatch(candidate, @"^[A-Za-z]:\\") ? Norm(candidate) : null;
    }

    internal static bool IsUnder(string path, string folder)
    {
        var p = Norm(path);
        var f = Norm(folder);
        return f.Length > 0 && (p.Equals(f, StringComparison.OrdinalIgnoreCase) ||
                                p.StartsWith(f + "\\", StringComparison.OrdinalIgnoreCase));
    }

    internal static string Norm(string path) => (path ?? "").Replace('/', '\\').Trim().TrimEnd('\\');

    internal static string Compact(string value) => Regex.Replace(value ?? "", @"[^\p{L}\p{Nd}]+", "");

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? "";

    private static string Short(string rootId) => rootId switch
    {
        "Local" => "AppData\\Local",
        "LocalLow" => "AppData\\LocalLow",
        "Roaming" => "AppData\\Roaming",
        "LocalPrograms" => "AppData\\Local\\Programs",
        "MyGames" => "Documents\\My Games",
        "SavedGames" => "Saved Games",
        _ => rootId
    };

    // Путь с переменными окружения, чтобы рецепт работал под любым пользователем.
    internal static string Portablize(string path)
    {
        foreach (var (variable, folder) in new[]
                 {
                     ("%LOCALAPPDATA%", Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)),
                     ("%APPDATA%", Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)),
                     ("%USERPROFILE%", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
                     ("%ProgramData%", Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)),
                     ("%ProgramFiles(x86)%", Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)),
                     ("%ProgramFiles%", Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)),
                 })
        {
            if (!string.IsNullOrWhiteSpace(folder) && IsUnder(path, folder))
            {
                return variable + Norm(path)[Norm(folder).Length..];
            }
        }

        return path;
    }
}

public sealed class WindowsFootprintHost : IFootprintHost
{
    public static readonly WindowsFootprintHost Instance = new();

    public IRegistryView Registry => WindowsRegistryView.Instance;

    public string SystemDrive => Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";

    public string? KnownFolder(string id)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        return id switch
        {
            "ProgramFiles" => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "ProgramFilesX86" => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            "CommonFiles" => Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles),
            "CommonFilesX86" => Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFilesX86),
            "ProgramData" => Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Local" => local,
            "LocalPrograms" => Path.Combine(local, "Programs"),
            "Roaming" => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "LocalLow" => Path.Combine(profile, "AppData", "LocalLow"),
            "MyGames" => Path.Combine(documents, "My Games"),
            "SavedGames" => PortableEngine.SavedGamesRoot(),
            "Documents" => documents,
            "Tasks" => Path.Combine(Environment.SystemDirectory, "Tasks"),
            _ => null
        };
    }

    public bool DirectoryExists(string path)
    {
        try { return Directory.Exists(path); }
        catch { return false; }
    }

    public bool IsLink(string path)
    {
        try { return new DirectoryInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint); }
        catch { return false; }
    }

    public IEnumerable<string> Directories(string path)
    {
        try { return Directory.EnumerateDirectories(path).ToList(); }
        catch { return []; }
    }

    // Рекурсивный обход НЕ заходит в ссылки: внутри junction'а — чужой пакет или петля.
    public IEnumerable<string> Files(string path, string pattern, bool recursive)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = recursive,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            MaxRecursionDepth = 4
        };
        try { return Directory.EnumerateFiles(path, pattern, options).Take(20000).ToList(); }
        catch { return []; }
    }

    public long FileSize(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return 0; }
    }

    public (string Company, string Product) VersionInfo(string exe)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(exe);
            return (info.CompanyName?.Trim() ?? "", info.ProductName?.Trim() ?? "");
        }
        catch
        {
            return ("", "");
        }
    }

    public string? ReadText(string path, int maxBytes)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > maxBytes)
            {
                return null;
            }

            // Задачи планировщика — UTF-16 с BOM; конфиги — UTF-8. StreamReader разберёт BOM сам.
            using var reader = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
        catch
        {
            return null;
        }
    }
}
