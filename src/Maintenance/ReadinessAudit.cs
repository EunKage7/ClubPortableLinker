using System.Text;

namespace ClubPortableLinker;

public sealed record MissingDependency(string Dll, string Explanation, IReadOnlyList<string> NeededBy);

/// <summary>Файл внутри пакета, в котором зашит путь, ломающийся на другом ПК.</summary>
public sealed record HardcodedPath(string File, string Kind, string Sample);

/// <summary>То, что должно быть в клубном ОБРАЗЕ, а не в пакете: runtime, компонент, служба.</summary>
public sealed record ImageRequirement(string Kind, string Name, IReadOnlyList<string> Sources);

public sealed record ReadinessReport(
    int ExecutablesChecked,
    IReadOnlyList<MissingDependency> Missing,
    IReadOnlyList<ImageRequirement> ImageNeeds,
    IReadOnlyList<HardcodedPath> PackagePathRefs,
    IReadOnlyList<HardcodedPath> UserPathRefs,
    int FilesScanned,
    IReadOnlyList<string> Notes)
{
    /// <summary>
    /// Готовность — это ПЕРЕНОСИМОСТЬ пакета. Требования к образу (VC++, WebView2, службы)
    /// сюда не входят: их накатывают в образ один раз, и в отчёте они нужны как список дел,
    /// а не как приговор пакету.
    /// </summary>
    public bool Ready => Missing.Count == 0 && PackagePathRefs.Count == 0 && UserPathRefs.Count == 0 && !LauncherMissing;

    /// <summary>Запускатель объявлен в манифесте, но его нет ни на диске, ни в пакете.</summary>
    public bool LauncherMissing { get; init; }
}

/// <summary>
/// Проверка ДОСТАТОЧНОСТИ пакета: заведётся ли он на чистой машине.
/// </summary>
/// <remarks>
/// `--verify-package` отвечает на вопрос «пакет не испорчен»: файлы на месте, хеши сходятся,
/// ссылки не висят. Но пакет может быть идеально целым и всё равно не запуститься на клубном
/// ПК — потому что программе нужен Visual C++ Redistributable, .NET или DirectX, которых на
/// чистой Windows нет. На машине сборщика они стоят, поэтому дефект не виден вообще никак:
/// линкер рапортует успех, оператор увозит пакет в клуб и получает там «MSVCP140.dll не найден».
///
/// Здесь мы читаем таблицу импорта PE-файлов (exe и dll рядом с ними) и делим требуемые
/// библиотеки на три части: лежит в пакете · штатная библиотека Windows · нет нигде.
/// Третья часть — и есть ответ, чего не хватит в клубе.
/// </remarks>
public static class ReadinessAudit
{
    // Что даёт недостающую библиотеку — чтобы оператор знал, что доустановить в образ.
    private static readonly (string Prefix, string Explanation)[] KnownRuntimes =
    [
        ("msvcp140",   "Visual C++ 2015–2022 Redistributable"),
        ("vcruntime140", "Visual C++ 2015–2022 Redistributable"),
        ("concrt140",  "Visual C++ 2015–2022 Redistributable"),
        ("msvcp120",   "Visual C++ 2013 Redistributable"),
        ("msvcr120",   "Visual C++ 2013 Redistributable"),
        ("msvcp110",   "Visual C++ 2012 Redistributable"),
        ("msvcr110",   "Visual C++ 2012 Redistributable"),
        ("msvcp100",   "Visual C++ 2010 Redistributable"),
        ("msvcr100",   "Visual C++ 2010 Redistributable"),
        ("msvcp90",    "Visual C++ 2008 Redistributable"),
        ("msvcr90",    "Visual C++ 2008 Redistributable"),
        ("msvcr80",    "Visual C++ 2005 Redistributable"),
        ("mfc",        "Visual C++ Redistributable (MFC)"),
        ("d3dx9",      "DirectX End-User Runtime (июнь 2010)"),
        ("d3dx10",     "DirectX End-User Runtime (июнь 2010)"),
        ("d3dx11",     "DirectX End-User Runtime (июнь 2010)"),
        ("xinput1_3",  "DirectX End-User Runtime (июнь 2010)"),
        ("x3daudio1_", "DirectX End-User Runtime (июнь 2010)"),
        ("xaudio2_",   "DirectX End-User Runtime (июнь 2010)"),
        ("physx",      "NVIDIA PhysX (обычно ставится с игрой)"),
        ("openal32",   "OpenAL (обычно ставится с игрой)"),
        ("mscoree",    ".NET Framework"),
        ("hostfxr",    ".NET Runtime"),
        ("coreclr",    ".NET Runtime"),
    ];

    /// <summary>Проверить пакет и вернуть отчёт о недостающем.</summary>
    public static ReadinessReport Inspect(string packageFolder, Action<string> log)
    {
        var root = ConfigStore.ResolvePortableRoot(packageFolder);
        var config = ConfigStore.Load(root);
        var profile = config.Profiles[0];
        var notes = new List<string>();

        // Проверяем то, что реально запускается: запускатели из манифеста и их соседей по папке.
        var executables = new List<string>();
        foreach (var batch in profile.AllBatches())
        {
            var exe = PathTokens.Expand(batch.TargetExe, profile);
            if (string.IsNullOrWhiteSpace(exe))
            {
                continue;
            }

            // TargetExe — путь со стороны Windows; данные лежат в пакете, поэтому смотрим оба.
            foreach (var candidate in new[] { exe, MapIntoPackage(exe, profile) })
            {
                if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate) && !executables.Contains(candidate, StringComparer.OrdinalIgnoreCase))
                {
                    executables.Add(candidate);
                }
            }
        }

        if (executables.Count == 0)
        {
            // Различаем два РАЗНЫХ случая. Раньше оба давали код 0 «проверять нечего», и
            // заведомо нерабочий пакет (запускатель прописан, но его нет ни на диске, ни
            // внутри пакета) уходил в обслуживание как готовый.
            var declared = profile.AllBatches().Count(b => !string.IsNullOrWhiteSpace(b.TargetExe));
            if (declared > 0)
            {
                notes.Add("Запускатель из манифеста не найден НИ на диске, НИ внутри пакета — запускать нечего. "
                    + "Обычно это значит, что программа обновилась и снесла свою папку через ссылку: "
                    + "поставьте её заново (файлы лягут прямо в пакет) или пересоберите пакет.");
                return new ReadinessReport(0, [], [], [], [], 0, notes) { LauncherMissing = true };
            }

            notes.Add("В манифесте пакета нет ни одного запуска — проверять нечего. Соберите Run.bat («Пересобрать Run.bat») и повторите.");
            return new ReadinessReport(0, [], [], [], [], 0, notes);
        }

        var required = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var exe in executables)
        {
            List<string> imports;
            try
            {
                imports = PeImports.Read(exe);
            }
            catch (Exception ex)
            {
                notes.Add($"Не удалось прочитать {Path.GetFileName(exe)}: {ex.Message}");
                continue;
            }

            foreach (var dll in imports)
            {
                if (!required.TryGetValue(dll, out var users))
                {
                    users = [];
                    required[dll] = users;
                }

                var name = Path.GetFileName(exe);
                if (!users.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    users.Add(name);
                }
            }
        }

        var missing = new List<MissingDependency>();
        var imageNeeds = new List<ImageRequirement>();
        foreach (var (dll, users) in required.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            // Порядок проверок принципиален.
            //
            // Лежит в пакете — доедет вместе с ним, вопрос закрыт.
            if (ExistsNextToAny(dll, executables) || ExistsInPackage(dll, root))
            {
                continue;
            }

            // Redistributable (VC++, DirectX, .NET) в чистую Windows не входит, но в клубный
            // образ он ставится один раз и навсегда — оператор не хочет видеть его в каждом
            // отчёте. Поэтому упоминаем отдельной заметкой и НЕ считаем пакет неготовым.
            var runtime = KnownRuntime(dll);
            if (runtime is not null)
            {
                AddRequirement(imageNeeds, "runtime", runtime, users);
                continue;
            }

            // Всё остальное: есть в системных папках — считаем штатным для Windows.
            if (IsSystemDll(dll))
            {
                continue;
            }

            missing.Add(new MissingDependency(dll, "библиотека программы — её нет ни в пакете, ни в Windows", users));
        }

        DetectWebView2(root, required, imageNeeds);
        DetectServices(profile, imageNeeds);

        var (packageRefs, userRefs, scanned) = ScanHardcodedPaths(root, notes);

        log($"Проверено запускателей: {executables.Count}, требуемых библиотек: {required.Count}, просмотрено файлов настроек: {scanned}.");
        return new ReadinessReport(executables.Count, missing, imageNeeds, packageRefs, userRefs, scanned, notes);
    }

    private static void AddRequirement(List<ImageRequirement> list, string kind, string name, IReadOnlyList<string> sources)
    {
        var existing = list.FirstOrDefault(r => r.Kind == kind && r.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            list.Add(new ImageRequirement(kind, name, sources.ToList()));
            return;
        }

        foreach (var source in sources.Where(s => !existing.Sources.Contains(s, StringComparer.OrdinalIgnoreCase)))
        {
            ((List<string>)existing.Sources).Add(source);
        }
    }

    // WebView2 — самая частая «невидимая» зависимость: на нём сидят лаунчеры на Electron и
    // WPF-приложения со встроенным браузером. Сама программа его не таскает, а на голой
    // Windows 10 его нет — окно просто не открывается, без внятной ошибки.
    private static void DetectWebView2(string root, Dictionary<string, List<string>> required, List<ImageRequirement> imageNeeds)
    {
        const string loader = "WebView2Loader.dll";

        var users = required
            .Where(pair => pair.Key.Contains("WebView2", StringComparison.OrdinalIgnoreCase))
            .SelectMany(pair => pair.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (users.Count == 0)
        {
            try
            {
                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    MaxRecursionDepth = 5,
                    AttributesToSkip = FileAttributes.ReparsePoint
                };
                var found = Directory.EnumerateFiles(root, loader, options).FirstOrDefault();
                if (found is not null)
                {
                    users.Add(Path.GetFileName(Path.GetDirectoryName(found) ?? found));
                }
            }
            catch
            {
                // не смогли обойти пакет — просто не добавляем требование
            }
        }

        if (users.Count > 0)
        {
            AddRequirement(imageNeeds, "компонент", "Microsoft Edge WebView2 Runtime", users);
        }
    }

    private static HashSet<string> SelfInstalledServices(AppProfile profile)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var root = PathTokens.Expand(profile.PortableRoot, profile);
            var scripts = new List<string> { PackageLayout.RunScript(root) };
            var portable = Path.Combine(root, ConfigStore.PortableDirectoryName);
            if (Directory.Exists(portable))
            {
                scripts.AddRange(Directory.EnumerateFiles(portable, "*.bat", SearchOption.TopDirectoryOnly));
            }

            foreach (var script in scripts.Where(File.Exists))
            {
                foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(
                             File.ReadAllText(script), @"(?im)^\s*sc(?:\.exe)?\s+create\s+""?([A-Za-z0-9_.-]+)"))
                {
                    names.Add(m.Groups[1].Value);
                }
            }
        }
        catch
        {
            // не прочитали скрипты — считаем, что пакет ничего сам не ставит
        }

        return names;
    }

    // Службы и драйверы: пакет их переносит reg-файлом, но на клиенте они должны быть
    // зарегистрированы и запущены. Античиты (EAC, BattlEye, FACEIT) и драйверы эмуляторов
    // живут именно тут, и без них программа стартует «вроде нормально», а игра не пускает.
    private static void DetectServices(AppProfile profile, List<ImageRequirement> imageNeeds)
    {
        // Службы, которые пакет ставит сам (sc create в Run.bat / PreRun), в образ не нужны:
        // так делает BlueStacks — на чужом ПК и после отката образа драйвер ставится на запуске.
        var selfInstalled = SelfInstalledServices(profile);
        foreach (var regFile in profile.RegistryFiles ?? [])
        {
            var path = PathTokens.Expand(regFile, profile);
            if (!File.Exists(path))
            {
                continue;
            }

            try
            {
                foreach (var line in File.ReadLines(path))
                {
                    if (!line.StartsWith("[HKEY_LOCAL_MACHINE\\SYSTEM", StringComparison.OrdinalIgnoreCase)
                        || line.IndexOf("\\Services\\", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }

                    var key = line.Trim().TrimStart('[').TrimEnd(']');
                    var idx = key.IndexOf("\\Services\\", StringComparison.OrdinalIgnoreCase);
                    var tail = key[(idx + "\\Services\\".Length)..];
                    var name = tail.Split('\\')[0];

                    if (!string.IsNullOrWhiteSpace(name) && !selfInstalled.Contains(name))
                    {
                        AddRequirement(imageNeeds, "служба", name, [Path.GetFileName(path)]);
                    }
                }
            }
            catch
            {
                // нечитаемый .reg — пропускаем
            }
        }
    }

    // Что читаем в поисках зашитых путей: настройки и экспорт реестра. Бинарники не трогаем —
    // там путь чаще всего безобиден (ресурсы, отладочная информация), а ложные срабатывания
    // хоронят доверие к проверке.
    private static readonly string[] TextExtensions =
        [".ini", ".cfg", ".conf", ".json", ".xml", ".yml", ".yaml", ".txt", ".reg", ".bat", ".cmd", ".ps1", ".url", ".lnk.txt"];

    // Служебные файлы САМОГО линкера. Они обязаны содержать абсолютные пути — это их работа
    // (манифест описывает, что откуда переехало; отчёт сборки пишет, где собирали). Ругаться
    // на них — значит выдавать ложную тревогу на каждом исправном пакете и приучать оператора
    // не читать отчёт.
    private static readonly string[] ServiceFiles =
        ["manifest.json", "integrity.json", "build-report.txt", "history.jsonl", "history.jsonl.1", "relink-errors.log", PackageLayout.RunLogName];

    // Логи, кэши и дампы. Пути в них есть ВСЕГДА — это их содержимое, а не настройка:
    // программа их перезапишет при первом запуске, на переносимость они не влияют.
    // Без этого фильтра каждый лаунчер выдавал ложную тревогу из-за собственного лога.
    private static readonly string[] NoiseFolders =
        ["logs", "log", "cache", "caches", "temp", "tmp", "crashes", "crashdumps", "dumps", "reports", "telemetry",
         // Живой --serve 20.12: War Thunder ругался на «.launcher_log\*.txt», EVE — на
         // «sentry\scope_v3.json». Это журнал и кэш отчётов о падениях, не настройки.
         "sentry", "crashpad", "crashreports", "crash reports", "gpucache", "shadercache", "code cache"];

    private static bool IsNoiseFolder(string part)
    {
        var name = part.TrimStart('.');
        return NoiseFolders.Contains(name, StringComparer.OrdinalIgnoreCase)
            || name.EndsWith("_log", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("-log", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("_logs", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("-logs", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Найти в настройках пакета пути, которые сломаются на другом ПК.
    /// </summary>
    /// <remarks>
    /// Это и есть настоящая переносимость, а не наличие библиотек. Два убийцы:
    /// 1) программа записала себе полный путь пакета (D:\Programs\X) — перенёс пакет в другую
    ///    папку или на другую букву, и она ищет данные там, где их нет;
    /// 2) в конфиге сохранён путь профиля СБОРЩИКА (C:\Users\Администратор\…) — на клубной
    ///    машине логин другой, и путь ведёт в пустоту.
    /// Ровно на втором обжигаются все, кто собирает пакет под своей учёткой.
    /// </remarks>
    /// <summary>
    /// Есть ли в тексте этот путь — в любом из написаний, которыми пользуются конфиги.
    /// </summary>
    /// <remarks>
    /// Искать только «D:\Programs\App» бесполезно: в JSON обратный слэш экранируется
    /// («D:\\Programs\\App»), а в yaml/ini/электронных конфигах путь часто пишут через прямой
    /// слэш. Первая версия проверки смотрела одно написание и молча пропускала ровно те файлы,
    /// ради которых делалась, — конфиги лаунчеров.
    /// </remarks>
    internal static bool ContainsPath(string text, string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var escaped = path.Replace("\\", "\\\\");
        // JSON многих лаунчеров пишет кириллицу кодами \u0410, а не буквами.
        var ascii = string.Concat(escaped.Select(ch => ch < 128 ? ch.ToString() : "\\u" + ((int)ch).ToString("x4")));
        foreach (var variant in new[] { path, escaped, path.Replace("\\", "/"), ascii })
        {
            if (text.Contains(variant, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    // ini старых программ пишутся в cp1251: как UTF-8 «Администратор» превращался в мусор, и путь
    // профиля не находился. Не читается как UTF-8 — значит ANSI.
    internal static string DecodeText(byte[] bytes)
    {
        try
        {
            using var reader = new StreamReader(new MemoryStream(bytes),
                new System.Text.UTF8Encoding(false, throwOnInvalidBytes: true), detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
        catch (System.Text.DecoderFallbackException)
        {
            return System.Text.CodePagesEncodingProvider.Instance.GetEncoding(1251)!.GetString(bytes);
        }
    }

    // Файл — шум, если это служебный артефакт линкера, лог или кэш.
    internal static bool IsNoise(string root, string file)
    {
        string relative;
        try
        {
            relative = Path.GetRelativePath(root, file);
        }
        catch
        {
            return false;
        }

        var name = Path.GetFileName(file);

        // Всё внутри служебной папки пакета — наше, а не программы: экспорт реестра, бэкапы
        // bat-файлов, изъятые чужие ветки, данные репетиции отката. Абсолютные пути там
        // ожидаемы по построению (мы же и записываем, что откуда переехало), и ругаться на них
        // значит топить единственную реальную находку в десятке служебных.
        //
        // Исключение — PreRun-скрипты: они РЕАЛЬНО выполняются на клубной машине, и зашитый
        // путь в них ломает запуск так же, как в конфиге программы.
        if (relative.StartsWith(ConfigStore.PortableDirectoryName + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && !name.Contains("PreRun", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (name.EndsWith(".log", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("_log.txt", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".log.txt", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var parts = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return parts.Take(parts.Length - 1).Any(IsNoiseFolder);
    }

    private static (List<HardcodedPath> PackageRefs, List<HardcodedPath> UserRefs, int Scanned) ScanHardcodedPaths(
        string root, List<string> notes)
    {
        var packageRefs = new List<HardcodedPath>();
        var userRefs = new List<HardcodedPath>();
        var scanned = 0;

        var packagePath = Path.GetFullPath(root).TrimEnd('\\');
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\');

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            MaxRecursionDepth = 6,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(root, "*", options);
        }
        catch (Exception ex)
        {
            notes.Add($"Настройки пакета просмотреть не удалось: {ex.Message}");
            return (packageRefs, userRefs, 0);
        }

        foreach (var file in files)
        {
            if (!TextExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)
                || ServiceFiles.Contains(Path.GetFileName(file), StringComparer.OrdinalIgnoreCase)
                || IsNoise(root, file))
            {
                continue;
            }

            // Потолок на файл и на общее число: у клубного пакета сотни тысяч файлов, и аудит
            // обязан оставаться операцией на минуту, а не на полчаса.
            if (scanned >= 4000)
            {
                notes.Add("Просмотрены не все файлы настроек (потолок 4000) — проверьте крупные пакеты выборочно.");
                break;
            }

            string text;
            try
            {
                var info = new FileInfo(file);
                if (info.Length > 4 * 1024 * 1024)
                {
                    continue;
                }

                text = DecodeText(File.ReadAllBytes(file));
            }
            catch
            {
                continue; // занят/недоступен — не повод валить проверку
            }

            scanned++;

            if (packageRefs.Count < 40 && ContainsPath(text, packagePath))
            {
                packageRefs.Add(new HardcodedPath(
                    Path.GetRelativePath(root, file),
                    "путь пакета",
                    packagePath));
            }

            if (userRefs.Count < 40 && ContainsPath(text, userProfile))
            {
                userRefs.Add(new HardcodedPath(
                    Path.GetRelativePath(root, file),
                    "путь профиля пользователя",
                    userProfile));
            }
        }

        return (packageRefs, userRefs, scanned);
    }

    /// <summary>Напечатать отчёт человеческим языком. Код 2 — «на чистом ПК не заведётся».</summary>
    public static int Print(ReadinessReport report, Action<string> log)
    {
        foreach (var note in report.Notes)
        {
            log("  " + note);
        }

        if (report.ExecutablesChecked == 0)
        {
            // Код 2 = «требуется внимание». Пакет с объявленным, но отсутствующим запускателем
            // нерабочий, и молчаливый ноль здесь означал бы «всё хорошо».
            return report.LauncherMissing ? 2 : 0;
        }

        // Требования к образу печатаем ВСЕГДА, даже у исправного пакета: это чек-лист
        // «что накатить в клубный образ один раз», а не дефект пакета.
        if (report.ImageNeeds.Count > 0)
        {
            log($"▸ Нужно в образе C: ({report.ImageNeeds.Count}) — накатывается один раз на все пакеты:");
            foreach (var need in report.ImageNeeds.OrderBy(n => n.Kind).ThenBy(n => n.Name))
            {
                var by = string.Join(", ", need.Sources.Take(3));
                log(need.Kind == "служба"
                    ? $"    служба {need.Name} — регистрируется reg-файлом пакета ({by}); проверьте, что она есть и запущена"
                    : $"    {need.Name} — нужен для: {by}");
            }
        }

        if (report.Ready)
        {
            log("✔ Пакет переносим: чужих путей внутри нет, библиотеки программы на месте.");
            return 0;
        }

        if (report.Missing.Count > 0)
        {
            log($"✖ Не хватает библиотек самой программы: {report.Missing.Count}. Их не даст ни образ, ни Windows — они должны лежать в пакете.");
            foreach (var item in report.Missing)
            {
                var by = string.Join(", ", item.NeededBy.Take(3));
                log($"    {item.Dll} (нужен для: {by})");
            }

            log("  Похоже, часть папки программы не попала в пакет — пересоберите с полной папкой.");
        }

        if (report.PackagePathRefs.Count > 0)
        {
            log($"✖ В настройках зашит путь самого пакета ({report.PackagePathRefs.Count} файлов): {report.PackagePathRefs[0].Sample}");
            foreach (var item in report.PackagePathRefs.Take(8))
            {
                log($"    {item.File}");
            }

            log("  Пакет НЕЛЬЗЯ класть в другую папку или на другую букву — программа будет искать данные по старому пути.");
        }

        if (report.UserPathRefs.Count > 0)
        {
            log($"✖ В настройках зашит профиль пользователя-сборщика ({report.UserPathRefs.Count} файлов): {report.UserPathRefs[0].Sample}");
            foreach (var item in report.UserPathRefs.Take(8))
            {
                log($"    {item.File}");
            }

            log("  На другом ПК логин другой — эти пути уведут в пустоту. Проверьте эти файлы перед раздачей.");
        }

        return 2;
    }

    // Путь со стороны Windows → соответствующее место внутри пакета (данные-то переехали туда).
    private static string MapIntoPackage(string exe, AppProfile profile)
    {
        foreach (var link in profile.AllLinks().OrderByDescending(l => PathTokens.Expand(l.Source, profile).Length))
        {
            var source = PathTokens.Expand(link.Source, profile).TrimEnd('\\');
            var target = PathTokens.Expand(link.Target, profile).TrimEnd('\\');
            if (source.Length == 0 || target.Length == 0)
            {
                continue;
            }

            if (exe.StartsWith(source + "\\", StringComparison.OrdinalIgnoreCase))
            {
                return target + exe[source.Length..];
            }
        }

        return "";
    }

    private static bool ExistsNextToAny(string dll, IEnumerable<string> executables)
        => executables.Select(Path.GetDirectoryName)
            .Where(dir => !string.IsNullOrWhiteSpace(dir))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Any(dir => File.Exists(Path.Combine(dir!, dll)));

    // Библиотека может лежать и в другой папке пакета (bin, runtime и т.п.) — ищем неглубоко,
    // чтобы не обходить 60-гигабайтное дерево ради одного имени файла.
    private static bool ExistsInPackage(string dll, string root)
    {
        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                MaxRecursionDepth = 4,
                AttributesToSkip = FileAttributes.ReparsePoint
            };
            return Directory.EnumerateFiles(root, dll, options).Any();
        }
        catch
        {
            return false;
        }
    }

    // Штатные библиотеки Windows: есть на любой машине, тащить их в пакет не надо (и нельзя).
    private static bool IsSystemDll(string dll)
    {
        if (dll.StartsWith("api-ms-win-", StringComparison.OrdinalIgnoreCase)
            || dll.StartsWith("ext-ms-win-", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (var dir in new[] { Environment.SystemDirectory, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SysWOW64") })
        {
            try
            {
                if (File.Exists(Path.Combine(dir, dll)))
                {
                    return true;
                }
            }
            catch
            {
                // недоступная системная папка — считаем, что библиотеки там нет
            }
        }

        return false;
    }

    /// <summary>Известный runtime-пакет для этой библиотеки, или null — если это не redistributable.</summary>
    internal static string? KnownRuntime(string dll)
    {
        var name = Path.GetFileNameWithoutExtension(dll).ToLowerInvariant();
        foreach (var (prefix, explanation) in KnownRuntimes)
        {
            if (name.StartsWith(prefix, StringComparison.Ordinal))
            {
                return explanation;
            }
        }

        return null;
    }
}

/// <summary>Чтение таблицы импорта PE-файла: какие DLL нужны бинарю для старта.</summary>
internal static class PeImports
{
    /// <summary>64-битный ли файл (от этого зависит, где Windows ищет его библиотеки).</summary>
    public static bool Is64(string path)
    {
        using var reader = new BinaryReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        if (reader.BaseStream.Length < 0x40 || reader.ReadUInt16() != 0x5A4D)
        {
            return false;
        }

        reader.BaseStream.Position = 0x3C;
        var pe = reader.ReadUInt32();
        if (pe + 26 > reader.BaseStream.Length)
        {
            return false;
        }

        reader.BaseStream.Position = pe + 24;
        return reader.ReadUInt16() == 0x20B;
    }

    public static List<string> Read(string path)
    {
        var result = new List<string>();
        var bytes = File.ReadAllBytes(path);

        if (bytes.Length < 0x40 || bytes[0] != 'M' || bytes[1] != 'Z')
        {
            return result; // не PE — скрипт, ярлык, что угодно
        }

        var peOffset = BitConverter.ToInt32(bytes, 0x3C);
        if (peOffset <= 0 || peOffset + 24 > bytes.Length
            || bytes[peOffset] != 'P' || bytes[peOffset + 1] != 'E')
        {
            return result;
        }

        var sectionCount = BitConverter.ToUInt16(bytes, peOffset + 6);
        var optionalSize = BitConverter.ToUInt16(bytes, peOffset + 20);
        var optionalOffset = peOffset + 24;
        if (optionalOffset + optionalSize > bytes.Length || optionalSize < 96)
        {
            return result;
        }

        var magic = BitConverter.ToUInt16(bytes, optionalOffset);
        // Каталоги данных идут после фиксированной части: у PE32 она короче на 16 байт, чем у PE32+.
        var dataDirOffset = optionalOffset + (magic == 0x20B ? 112 : 96);
        if (dataDirOffset + 16 > bytes.Length)
        {
            return result;
        }

        var importRva = BitConverter.ToUInt32(bytes, dataDirOffset + 8);
        if (importRva == 0)
        {
            return result; // импортов нет вовсе
        }

        var sections = new List<(uint Rva, uint Size, uint Raw)>();
        var sectionOffset = optionalOffset + optionalSize;
        for (var i = 0; i < sectionCount; i++)
        {
            var entry = sectionOffset + i * 40;
            if (entry + 40 > bytes.Length)
            {
                break;
            }

            sections.Add((
                BitConverter.ToUInt32(bytes, entry + 12),
                Math.Max(BitConverter.ToUInt32(bytes, entry + 8), BitConverter.ToUInt32(bytes, entry + 16)),
                BitConverter.ToUInt32(bytes, entry + 20)));
        }

        var importOffset = ToFileOffset(importRva, sections);
        if (importOffset <= 0)
        {
            return result;
        }

        // Массив дескрипторов по 20 байт, до полностью нулевой записи.
        for (var i = 0; ; i++)
        {
            var entry = importOffset + i * 20;
            if (entry + 20 > bytes.Length)
            {
                break;
            }

            var nameRva = BitConverter.ToUInt32(bytes, entry + 12);
            if (nameRva == 0)
            {
                break;
            }

            var nameOffset = ToFileOffset(nameRva, sections);
            if (nameOffset <= 0 || nameOffset >= bytes.Length)
            {
                break;
            }

            var name = ReadAscii(bytes, nameOffset);
            if (name.Length > 0 && !result.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(name);
            }

            if (i > 4096)
            {
                break; // защита от битого файла с бесконечным «массивом»
            }
        }

        return result;
    }

    private static int ToFileOffset(uint rva, List<(uint Rva, uint Size, uint Raw)> sections)
    {
        foreach (var (start, size, raw) in sections)
        {
            if (rva >= start && rva < start + size)
            {
                return (int)(raw + (rva - start));
            }
        }

        return -1;
    }

    private static string ReadAscii(byte[] bytes, int offset)
    {
        var sb = new StringBuilder();
        for (var i = offset; i < bytes.Length && i < offset + 260; i++)
        {
            if (bytes[i] == 0)
            {
                break;
            }

            sb.Append((char)bytes[i]);
        }

        return sb.ToString();
    }
}
