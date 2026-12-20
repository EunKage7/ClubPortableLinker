using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ClubPortableLinker;

public sealed class AutoBuildRequest
{
    public string AppName { get; set; } = "";
    public string PortableRoot { get; set; } = "";
    public string MainFolder { get; set; } = "";
    public bool ApplyAfterBuild { get; set; } = true;

    /// <summary>
    /// Брать ВСЕ новые папки из разницы снимков, а не только похожие по имени на название пакета.
    /// </summary>
    /// <remarks>
    /// Обычный способ А отбирает из разницы только похожее на имя программы — иначе в пакет
    /// уехало бы всё, что успело обновиться на машине за время установки. Но для режима
    /// «снимок без установщика» это ровно тот барьер, который делал способ бесполезным для
    /// инди: программа `watchgame.exe` кладёт данные в `NoNameStudio`, и по имени не совпадает
    /// ничего — сборка падала с «ни одна не похожа на …». Здесь оператор сам ставил программу
    /// минуту назад и видит список в журнале, поэтому доверяем ему, а не совпадению имён.
    /// </remarks>
    public bool TakeAllNewFolders { get; set; }

    // Режим применения после сборки. Раньше был жёстко зашит All: `--auto-folder --safe`
    // (или `--mode Registry`) молча ставил junction и переносил данные, хотя оператор
    // просил обратное. Теперь режим доходит до движка.
    public OperationMode ApplyMode { get; set; } = OperationMode.All;
}

// Запрос на портабл игры — в том числе не принадлежащей никакой платформе.
public sealed class GameBuildRequest
{
    public string GameName { get; set; } = "";
    public string PortableRoot { get; set; } = "";
    public string GameFolder { get; set; } = "";
    public bool ApplyAfterBuild { get; set; } = true;

    // Платформа, если игру удалось опознать по её файлам. Нужна, чтобы не выбросить
    // собственные ветки игры как «чужие ключи лаунчера».
    public string? Platform { get; set; }
}

public sealed class InstallSnapshot
{
    public DateTime CapturedAtUtc { get; set; }
    public List<DirectoryProbe> Directories { get; set; } = [];

    // Снимок содержит АБСОЛЮТНЫЕ пути, поэтому он годен только для той машины и того
    // профиля пользователя, где сделан. Переиспользование чужого снимка (скопировали
    // before-fs.json на другой ПК; UAC поднял процесс под другим админ-аккаунтом) делало
    // «новыми» ВСЕ папки чужого профиля — с --apply они уезжали в пакет. Пустые значения
    // (старые снимки) проверку не ломают: считаем их «неизвестно» и только предупреждаем.
    public string MachineName { get; set; } = "";
    public string UserLocalAppData { get; set; } = "";
}

public sealed class DirectoryProbe
{
    public string Root { get; set; } = "";
    public string Path { get; set; } = "";
    public DateTime LastWriteUtc { get; set; }
}

public static partial class AutoPortableBuilder
{
    private const int ExternalProcessTimeoutMs = 15000;

    // ПОЛНЫЙ путь к reg.exe. По имени («reg.exe») CreateProcess ищет сначала рядом с нашим
    // exe и в текущем каталоге — а тулза раздаётся копированием папки на сетевую шару, куда
    // у персонала есть запись. Подложенный туда reg.exe исполнялся бы с правами админа.
    private static readonly string RegExePath = Path.Combine(Environment.SystemDirectory, "reg.exe");

    private static readonly string[] LauncherBadWords =
    [
        "unins", "uninstall", "setup", "install", "update", "updater", "crash",
        "report", "helper", "service", "redist", "directx", "repair"
    ];

    // internal: используется и RegistryGameCollector — токены захвата reg игры
    // проходят тот же стоп-фильтр (без него игра «EVE Online» давала токен «Online»,
    // который reg-поиском утаскивал ключи посторонних вендоров).
    internal static readonly string[] TokenStopWords =
    [
        "program", "files", "launcher", "setup", "installer", "app", "game", "games",
        "client", "online", "service", "services", "x64", "x86", "net",
        // Родовые слова В НАЗВАНИЯХ ЛАУНЧЕРОВ. Живой случай: «Ubisoft Connect» тащил в пакет
        // COM-классы Office — `MsoTDAddin.Connect` и `MSOLAPUI140.ConnectDialog`: точка
        // считается границей слова, и «Connect» совпадал честно. Run.bat импортирует ВСЕ .reg
        // пакета глобом под админом, то есть чужая регистрация COM уезжала бы на каждый
        // клубный ПК. Специфичность имени остаётся в токене «Ubisoft».
        "connect", "store", "hub", "companion", "overlay", "assistant",
        // Родовые слова из многословных имён: как отдельные токены они матчат чужие папки
        // и чужие ветки реестра. Пруф из аудита: «Media Player Classic» уносил
        // «Windows Media Player» и данные BlueStacks («HD-Player»), «Video Studio Pro» —
        // Visual Studio и obs-studio. Специфичность имени сохраняется в полном/склеенном
        // токене («MediaPlayerClassic»), поэтому нужное приложение всё равно находится.
        // «microsoft»/«windows» тут же закрывают экспорт ветки SOFTWARE\Microsoft (9.5 МБ),
        // который прилетал от папки «Program Files (x86)\Microsoft» (WebView2 и подобное).
        "media", "player", "video", "audio", "sound", "music", "photo", "image",
        "editor", "viewer", "browser", "manager", "center", "centre", "studio",
        "desktop", "mobile", "remote", "server", "tool", "tools", "utility",
        "agent", "monitor", "driver", "drivers", "plugin", "plugins", "addon", "addons",
        "beta", "alpha", "release", "portable", "data", "cache", "temp", "logs", "docs",
        "pro", "plus", "lite", "free", "premium", "ultimate", "edition", "version",
        "windows", "microsoft", "common", "shared", "default", "user", "users", "system",
        "main", "core", "base", "home", "test", "demo", "trial", "full",
        "start", "launch", "play", "apps", "software", "programs", "file", "folder",
        "install", "resources", "assets", "content", "engine", "runtime", "framework",
        "library", "support", "shell", "host",
        // Инфраструктурные слова: никогда не идентичность приложения, но как токены
        // цепляли чужие ключи в reg-поиске (/s ищет и по значениям). Реальный случай:
        // папка «sirus-launcher-v2-updater» давала токен «updater», а он матчил
        // DisplayIcon=C:\RAGEMP\updater.exe и тащил в пакет Sirus чужой ключ RAGE.
        // Саму папку «...-updater» это не теряет — она находится по токену имени (sirus).
        "updater", "update", "pending", "helper", "redist", "crash", "crashpad",
        // Живой случай этапа 6: у Blizzard есть папка «Battle.net_components», её токен
        // «components» утащил в пакет COM-классы Windows «BDATuner.Components» (модель
        // ТВ-тюнеров) и ветку «Node.js\Components». Два из этих .reg вообще не
        // импортировались — «Ошибка при доступе к реестру» на каждом запуске Run.bat.
        "components", "component", "modules", "module", "binaries", "packages", "package"
    ];

    // Однозначно установочные маркеры — допускают подстроку (например
    // "InstallerTemp_12345"): такие папки точно мусорные.
    private static readonly string[] InstallerTempSubstringMarkers =
    [
        "installertemp", "setuptemp", "tempinstall", "installtemp"
    ];

    // Неоднозначные маркеры (кэш) — срабатывают только при ТОЧНОМ совпадении
    // имени папки, иначе бы резали легитимные папки игр вроде "WebCache".
    private static readonly string[] TemporaryFolderExactMarkers =
    [
        "installertemp", "setuptemp", "tempinstall", "installtemp",
        "downloadcache", "webcache"
    ];

    public static InstallSnapshot CaptureSnapshot(Action<string> log)
    {
        var snapshot = new InstallSnapshot
        {
            CapturedAtUtc = DateTime.UtcNow,
            Directories = CaptureDirectories(),
            MachineName = Environment.MachineName,
            UserLocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
        };

        log($"Снимок сделан: {snapshot.Directories.Count} папок под наблюдением.");
        return snapshot;
    }

    public static PackageBuildResult BuildFromInstalledFolder(AutoBuildRequest request, Action<string> log)
    {
        if (!Directory.Exists(request.MainFolder))
        {
            // Конструктор с одним аргументом принимает его за СООБЩЕНИЕ, а не за путь:
            // оператор видел голый «C:\Program Files\…» вместо объяснения, что не так.
            throw new DirectoryNotFoundException(
                $"Главная папка программы не найдена: {request.MainFolder}. "
                + "Укажите папку, где программа установлена сейчас.");
        }

        if (LooksLikePortableLayout(request.MainFolder))
        {
            log("Похоже на уже собранную portable-папку. Конвертирую layout без установки.");
            return BuildFromPortableLayout(request, log);
        }

        var appName = CleanName(request.AppName, request.MainFolder);
        var portableRoot = RequirePortableRoot(request.PortableRoot);
        var tokens = BuildTokens(appName, request.MainFolder);
        log($"Автосборка: {appName}");

        var paths = DiscoverRelatedDirectories(request.MainFolder, tokens, log);
        return BuildFromPaths(appName, portableRoot, paths, tokens, request.ApplyAfterBuild, request.ApplyMode, log);
    }

    // Портабл ЛЮБОЙ игры, в том числе не принадлежащей никакой платформе: репак, сборка
    // с торрента, просто скопированная папка.
    //
    // Обычная автосборка такую игру не берёт вовсе. Она рассчитана на программу,
    // установленную в стандартные места Windows: находит её папки в Program Files и
    // AppData и увозит на игровой диск. Игра же чаще всего УЖЕ лежит на игровом диске —
    // и сборка отвечала «Не найдено папок, которые можно вынести в portable», то есть
    // отказывалась работать ровно там, где её и ждут.
    //
    // Здесь всё наоборот: сама игра остаётся на месте (гигабайты никуда не едут), а в
    // пакет забирается то, что живёт на системном диске и погибнет при откате образа —
    // сейвы, конфиги и ветки реестра. Плюс Run.bat, который на клубной машине вернёт
    // ссылки, импортирует реестр и запустит игру.
    public static PackageBuildResult BuildPortableGame(GameBuildRequest request, Action<string> log)
    {
        var gameFolder = Path.GetFullPath(request.GameFolder).TrimEnd('\\');
        if (!Directory.Exists(gameFolder))
        {
            throw new DirectoryNotFoundException(
                $"Папка игры не найдена: {gameFolder}. Укажите папку, куда игра установлена.");
        }

        var appName = CleanName(request.GameName, gameFolder);
        var portableRoot = RequirePortableRoot(request.PortableRoot);
        var tokens = BuildTokens(appName, gameFolder);

        log($"Портабл игры: {appName}");
        log($"Папка игры: {gameFolder}");

        var systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        var gameOnSystemDrive = string.Equals(
            Path.GetPathRoot(gameFolder), systemRoot, StringComparison.OrdinalIgnoreCase);

        var profile = new AppProfile
        {
            Name = appName,
            PortableRoot = "{configDir}",
            ConfigDirectory = portableRoot
        };

        // Папку самой игры трогаем ТОЛЬКО если она на системном диске — оттуда её при
        // откате образа сотрёт. Игра на игровом диске остаётся ровно там, где лежит:
        // переносить 60 ГБ ради переноса бессмысленно и опасно.
        if (gameOnSystemDrive)
        {
            var target = MapPortableTarget(gameFolder) ?? @"{portableRoot}\Game\" + Path.GetFileName(gameFolder);
            log($"Игра на системном диске — забираю её в пакет: {target}");
            profile.Links.Add(new LinkRule
            {
                Name = Path.GetFileName(gameFolder),
                Source = gameFolder,
                Target = target,
                OverwriteEmptySource = true,
                ExistingSourceAction = ExistingSourceAction.MoveToTargetOrBackup
            });
        }
        else
        {
            log("Игра уже на игровом диске — остаётся на месте, в пакет едут только её данные с C:.");
        }

        // Данные игры на системном диске: сейвы, конфиги, профили.
        var external = DiscoverGameDataDirectories(gameFolder, appName, tokens, log);
        foreach (var folder in external)
        {
            var target = MapPortableTarget(folder);
            if (target is null)
            {
                log($"  пропуск (вне стандартных путей Windows): {folder}");
                continue;
            }

            if (profile.Links.Any(link => SamePath(PathTokens.Expand(link.Source, profile), folder)))
            {
                continue;
            }

            profile.Links.Add(new LinkRule
            {
                Name = Path.GetFileName(folder.TrimEnd('\\')),
                Source = folder,
                Target = target,
                OverwriteEmptySource = true,
                ExistingSourceAction = ExistingSourceAction.MoveToTargetOrBackup
            });
            log($"  данные игры: {folder}");
        }

        // Запускатель ищем В ПАПКЕ ИГРЫ. Тем же оценщиком, что и для лаунчеров: он умеет
        // отличать саму игру от апдейтеров, краш-репортеров и консольных утилит рядом.
        var launcher = FindBestLauncher([gameFolder], tokens, log);
        if (launcher is not null)
        {
            profile.Batches.Add(new BatchRule
            {
                Name = appName,
                Path = @"{portableRoot}\Run.bat",
                TargetExe = launcher,
                Arguments = "%*",
                WorkingDirectory = Path.GetDirectoryName(launcher) ?? ""
            });
            log($"Запуск игры: {launcher}");
        }
        else
        {
            log("ВНИМАНИЕ: главный .exe игры не определён — Run.bat запустит только восстановление, без игры.");
            log("          Пропишите путь вручную в манифесте (Batches → TargetExe).");
        }

        // Ветки платформы, к которой принадлежит игра, для НЕЁ не чужие. Без этого
        // защита от захвата чужого лаунчера выбрасывала собственные ключи игры:
        // «Пропущен чужой ключ (Ubisoft, не собирается): …\Ubisoft\Assassin's Creed
        // Syndicate» — а это ровно та ветка, где игра держит язык и настройки, и без неё
        // на клубной машине игра стартует с чужой локализацией.
        var confirmed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var vendor = PlatformVendorKey(request.Platform);
        if (vendor is not null)
        {
            confirmed.Add(vendor);
            log($"Ветки платформы {request.Platform} считаю своими: игра принадлежит ей.");
        }

        ExportRegistry(profile, portableRoot, tokens, confirmed, log);

        var config = new PortableConfig { SchemaVersion = PortableConfig.CurrentSchemaVersion, Profiles = [profile] };
        var configPath = ConfigStore.SavePackage(portableRoot, config);

        if (request.ApplyAfterBuild)
        {
            PortableEngine.Execute(profile, new ExecutionOptions(true, OperationMode.All), log);
        }
        else
        {
            log("Пакет собран, применение не запускалось (--no-apply).");
        }

        PackageIntegrity.Write(portableRoot, log);
        return new PackageBuildResult(portableRoot, configPath, profile);
    }

    // Имя вендора в терминах ForeignVendorFragments по названию платформы из сканера диска.
    private static string? PlatformVendorKey(string? platform)
    {
        return platform switch
        {
            "Ubisoft Connect" => "Ubisoft",
            "EA App" => "EA",
            "Battle.net" => "BattleNet",
            "Epic Games" => "Epic",
            "GOG Galaxy" => "GOG",
            "Steam" => "Steam",
            _ => null
        };
    }

    // Где игра держит своё на системном диске. От общего поиска отличается тем, что сюда
    // добавлен САМ Documents: обычная автосборка его не смотрит и правильно делает — там
    // личные файлы пользователя. Но у игр это стандартное место конфигов и сейвов
    // (у AC Syndicate там AC.ini и GFXSettings.ACS.xml), поэтому берём оттуда ТОЛЬКО
    // папку с точным совпадением имени — по токенам сюда лезть нельзя.
    private static List<string> DiscoverGameDataDirectories(
        string gameFolder,
        string appName,
        IReadOnlyCollection<string> tokens,
        Action<string> log)
    {
        var found = new List<string>();

        foreach (var candidate in DiscoverRelatedDirectories(gameFolder, tokens, log))
        {
            if (!SamePath(candidate, gameFolder))
            {
                found.Add(candidate);
            }
        }

        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        foreach (var name in new[] { appName, Path.GetFileName(gameFolder.TrimEnd('\\')) })
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var exact = Path.Combine(documents, name);
            if (Directory.Exists(exact) && !found.Any(f => SamePath(f, exact)))
            {
                found.Add(exact);
            }
        }

        return found;
    }

    private static PackageBuildResult BuildFromPortableLayout(AutoBuildRequest request, Action<string> log)
    {
        var sourceRoot = Path.GetFullPath(request.MainFolder);
        var portableRoot = RequirePortableRoot(request.PortableRoot);
        var appName = CleanName(request.AppName, sourceRoot);

        if (!SamePath(sourceRoot, portableRoot))
        {
            // Цель не должна быть ВНУТРИ источника — иначе CopyDirectory копировал бы
            // растущую цель саму в себя до заполнения диска.
            if (IsUnderRoot(portableRoot, sourceRoot))
            {
                throw new InvalidOperationException(
                    $"«Куда собрать» ({portableRoot}) находится внутри исходной папки ({sourceRoot}). Выберите папку вне источника.");
            }

            log($"Копирование portable-layout: {sourceRoot} -> {portableRoot}");
            CopyDirectory(sourceRoot, portableRoot);
        }

        var profile = new AppProfile
        {
            Name = appName,
            PortableRoot = "{configDir}",
            ConfigDirectory = portableRoot
        };

        var importedLauncherConfig = AddLauncherIniLayout(profile, portableRoot, appName, log);
        if (!importedLauncherConfig)
        {
            AddPortableLayoutLinks(profile, portableRoot, appName, log);
            AddPortableLayoutRegistry(profile, portableRoot, log);
        }

        var confirmedSpecial = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var specialLauncherAdded = importedLauncherConfig || AddSpecialAppRules(profile, [portableRoot], portableRoot, confirmedSpecial, log);

        var tokens = EnrichTokens(BuildTokens(appName, sourceRoot), Directory.GetDirectories(portableRoot));
        if (!specialLauncherAdded || !profile.AllBatches().Any())
        {
            var launcher = FindBestLauncher([portableRoot], tokens, log);
            if (launcher is not null)
            {
                profile.Batches.Add(new BatchRule
                {
                    Name = appName,
                    Path = @"{portableRoot}\Run.bat",
                    TargetExe = launcher,
                    Arguments = "%*",
                    WorkingDirectory = Path.GetDirectoryName(launcher) ?? ""
                });
            }
        }

        if (!importedLauncherConfig)
        {
            ExportRegistry(profile, portableRoot, tokens, confirmedSpecial, log);
        }
        else
        {
            log("Registry auto-search пропущен: используются reg/config из launcher-layout.");
        }

        ExportSpecialRegistry(profile, confirmedSpecial, portableRoot, log);
        Deduplicate(profile, log);
        CarryOverPreviousLinks(profile, portableRoot, log);
        // После особых правил: те переписывают PortablePreRun.bat целиком.
        WriteServicesPreRun(profile, portableRoot, log);
        var configPath = ConfigStore.SavePackage(portableRoot, new PortableConfig { Profiles = [profile] });
        log($"Служебный manifest записан: {configPath}");
        // Контрольные суммы манифеста и .reg — чтобы на клиенте поймать повреждение/неполную
        // доставку пакета (обрезанный ZIP, прерванное копирование, вырезанный антивирусом .reg).
        try
        {
            PackageIntegrity.Write(portableRoot, log);
        }
        catch (Exception ex)
        {
            log($"Не удалось записать контрольные суммы: {ex.Message} (пакет собран, проверка целостности будет пропущена).");
        }

        WriteBuildReport(profile, portableRoot, log);
        LogBuildPlan(profile, log);

        if (request.ApplyAfterBuild)
        {
            var result = PortableEngine.Execute(profile, new ExecutionOptions(true, OperationMode.All), log);
            if (!result.Success)
            {
                throw new InvalidOperationException("Конвертация portable-layout завершилась с ошибками. Проверьте лог.");
            }
        }

        return new PackageBuildResult(portableRoot, configPath, profile);
    }

    // Снимок хранит АБСОЛЮТНЫЕ пути и годен только для своей машины/профиля. Чужой снимок
    // делает «новыми» все папки текущего профиля — с --apply они уезжают в пакет.
    private static void EnsureSnapshotBelongsToThisMachine(InstallSnapshot before, Action<string> log)
    {
        var machine = Environment.MachineName;
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        if (string.IsNullOrWhiteSpace(before.MachineName) || string.IsNullOrWhiteSpace(before.UserLocalAppData))
        {
            log("Внимание: в снимке нет отметки о машине (старый формат) — проверьте, что он сделан здесь и под этим пользователем.");
            return;
        }

        if (!string.Equals(before.MachineName, machine, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Снимок сделан на другой машине ({before.MachineName}), а сейчас {machine}. " +
                "Пути в нём не совпадают с этим ПК — сделайте новый снимок здесь.");
        }

        if (!string.Equals(before.UserLocalAppData.TrimEnd('\\'), localAppData.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Снимок сделан под другим пользователем Windows " +
                $"({before.UserLocalAppData}), а сейчас {localAppData}. Сделайте новый снимок под текущим пользователем.");
        }
    }

    public static PackageBuildResult BuildFromSnapshot(InstallSnapshot before, AutoBuildRequest request, Action<string> log)
    {
        EnsureSnapshotBelongsToThisMachine(before, log);
        var portableRoot = RequirePortableRoot(request.PortableRoot);
        var initialName = CleanName(request.AppName, request.MainFolder);
        var tokens = BuildTokens(initialName, request.MainFolder);
        var skipped = new List<string>();
        var changed = DetectChangedDirectories(before, tokens, log, skipped);
        var mainFolder = request.MainFolder;

        if (!Directory.Exists(mainFolder))
        {
            mainFolder = InferMainFolder(changed, log) ?? "";
        }

        var appName = CleanName(request.AppName, mainFolder);
        tokens = BuildTokens(appName, mainFolder);

        if (Directory.Exists(mainFolder) && changed.All(path => !SamePath(path, mainFolder)))
        {
            changed.Insert(0, Path.GetFullPath(mainFolder));
        }

        // Режим «я ставлю сам»: имя пакета не обязано совпадать с папками программы, и
        // отбрасывать находки по имени здесь нельзя — иначе способ не работает ровно там,
        // ради чего сделан (инди, портабл-сборки, игра внутри лаунчера).
        if (changed.Count == 0 && skipped.Count > 0 && request.TakeAllNewFolders)
        {
            changed.AddRange(skipped);
            log($"Имя пакета не совпало ни с одной новой папкой — беру все появившиеся ({skipped.Count}):");
            foreach (var path in skipped.Take(12))
            {
                log("    " + path);
            }

            if (skipped.Count > 12)
            {
                log($"    …и ещё {skipped.Count - 12}");
            }
        }

        if (changed.Count == 0)
        {
            // Новые папки ЕСТЬ, но ни одна не совпала с названием пакета. Совет «используйте
            // способ Б» здесь был прямо вредным: программа только что установлена, а
            // оператор шёл искать несуществующую причину. Называем, что появилось, и просим
            // указать главную папку — имя пакета оператор задаёт своё, и совпадать с именем
            // программы на диске оно не обязано («Rodina RP» против «Arizona Games Launcher»).
            if (skipped.Count > 0)
            {
                var list = string.Join(Environment.NewLine, skipped.Take(8).Select(p => "    " + p));
                throw new InvalidOperationException(
                    $"После установки появились новые папки ({skipped.Count}), но ни одна не похожа на "
                    + $"«{initialName}»:{Environment.NewLine}{list}{Environment.NewLine}"
                    + "Укажите главную папку программы — поле «Главная папка программы» в окне "
                    + "или --source в командной строке — и повторите «Шаг 2». "
                    + "Название пакета при этом можно оставить своё.");
            }

            throw new InvalidOperationException(
                "После установки не найдено новых папок. Две причины: (1) установка ещё НЕ завершилась — " +
                "дождитесь окна «Finish/Готово» установщика и нажмите «Шаг 2» снова; (2) программа уже была " +
                "установлена ДО снимка — тогда новых папок и не появится. Для уже установленной программы " +
                "используйте «Способ B»: укажите её главную папку (напр. C:\\Program Files\\<Вендор>\\<Программа>) " +
                "и нажмите «Собрать портабл автоматически».");
        }

        return BuildFromPaths(appName, portableRoot, changed, tokens, request.ApplyAfterBuild, request.ApplyMode, log);
    }

    // ЧТО РАЗЪЕХАЛОСЬ: сравнивает реальность с манифестом уже СОБРАННОГО пакета.
    //
    // Зачем: `verify` отвечает «всё ли на месте по манифесту», но не отвечает на главный
    // вопрос сопровождения — «лаунчер обновился и завёл НОВУЮ папку, которой пакет не знает».
    // Такая папка не переносится, на бездисковом клиенте пропадает после ребута, а verify при
    // этом ЗЕЛЁНЫЙ. Именно так пакеты тихо протухают через месяц после сборки.
    /// <summary>
    /// Выгрузить из собранного пакета заготовку профиля-файла, которую оператор правит руками.
    /// </summary>
    /// <remarks>
    /// Писать профиль с нуля по документации никто не будет. А так: собрал программу один раз
    /// «как получилось», выгрузил рецепт, поправил пару строк — и дальше линкер собирает её
    /// сам, на любой машине, без правки исходников.
    /// </remarks>
    public static string ExportProfileTemplate(string packageFolder, Action<string> log)
    {
        var root = ConfigStore.ResolvePortableRoot(packageFolder);
        var config = ConfigStore.Load(root);
        var profile = config.Profiles[0];

        var external = new ExternalAppProfile
        {
            Name = profile.Name,
            Hint = $"Выгружено из пакета {root}. Проверьте пути и уберите лишнее.",
            DetectPaths = [],
            Folders = [],
            RegistryKeys = [],
        };

        foreach (var link in profile.AllLinks())
        {
            var source = PathTokens.Expand(link.Source, profile);
            if (string.IsNullOrWhiteSpace(source))
            {
                continue;
            }

            external.Folders.Add(Portablize(source));
        }

        // Маркер по умолчанию — первая папка: она почти всегда и есть «программа установлена».
        if (external.Folders.Count > 0)
        {
            external.DetectPaths.Add(external.Folders[0]);
        }

        // Ветки реестра достаём из самих .reg — в манифесте лежат только имена файлов.
        foreach (var regFile in profile.RegistryFiles ?? [])
        {
            var path = PathTokens.Expand(regFile, profile);
            if (!File.Exists(path))
            {
                continue;
            }

            try
            {
                var key = File.ReadLines(path)
                    .FirstOrDefault(l => l.StartsWith("[HK", StringComparison.OrdinalIgnoreCase));
                if (key is not null)
                {
                    var trimmed = key.Trim().TrimStart('[').TrimEnd(']');
                    if (!external.RegistryKeys.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                    {
                        external.RegistryKeys.Add(trimmed);
                    }
                }
            }
            catch
            {
                // нечитаемый .reg — просто не попадёт в заготовку
            }
        }

        var batch = profile.Batches.FirstOrDefault();
        if (batch is not null)
        {
            external.LauncherExe = Portablize(PathTokens.Expand(batch.TargetExe, profile));
            external.LauncherArgs = batch.Arguments ?? "%*";
        }

        var file = ExternalProfileStore.Save(external);
        log($"Заготовка профиля записана: {file}");
        log($"  папок: {external.Folders.Count}, веток реестра: {external.RegistryKeys.Count}");
        log("  Откройте файл, проверьте пути (маркер в DetectPaths) и правьте под себя — пересборка exe не нужна.");
        return file;
    }

    // Пути пользователя заменяем переменными: профиль должен работать и под другим логином.
    private static string Portablize(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return path;
        }

        foreach (var (variable, value) in new[]
                 {
                     ("%LOCALAPPDATA%", Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)),
                     ("%APPDATA%", Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)),
                     ("%ProgramData%", Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)),
                     ("%ProgramFiles(x86)%", Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)),
                     ("%ProgramFiles%", Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)),
                     ("%USERPROFILE%", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
                 })
        {
            if (!string.IsNullOrWhiteSpace(value) && path.StartsWith(value, StringComparison.OrdinalIgnoreCase))
            {
                return variable + path[value.Length..];
            }
        }

        return path;
    }

    /// <summary>
    /// Переприменить правила особого профиля (BlueStacks, Arizona, RAGE MP…) к УЖЕ собранному пакету.
    /// </summary>
    /// <remarks>
    /// Профили улучшаются, а пакеты собираются один раз и живут годами: пакет BlueStacks от мая
    /// запускал инстанс «Nougat32», которого после обновления эмулятора не существует, и починить
    /// это было нечем — только пересобирать пакет целиком (61 ГБ). Команда обновляет правила
    /// запуска и служебные скрипты .portable, не трогая ни данные, ни ссылки, ни реестр.
    /// </remarks>
    public static int RefreshProfileRules(string packageFolder, bool apply, Action<string> log)
    {
        var root = ConfigStore.ResolvePortableRoot(packageFolder);
        var config = ConfigStore.Load(root);
        var profile = config.Profiles[0];

        log($"Обновление правил профиля: {profile.Name}");
        if (config.Profiles.Count > 1)
        {
            // Молчать нельзя: остальные сборки пакета останутся со старыми правилами, и
            // оператор об этом не узнает.
            log($"  ВНИМАНИЕ: в пакете профилей {config.Profiles.Count}, обновляется только первый.");
        }

        // Приложение опознаётся по путям ссылок — и со стороны Windows, и со стороны пакета.
        var paths = profile.AllLinks()
            .SelectMany(link => new[] { PathTokens.Expand(link.Source, profile), PathTokens.Expand(link.Target, profile) })
            .Where(path => !string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Особые правила пишут PreRun-скрипты прямо на диск, поэтому без --apply отдаём им
        // временную папку: показ плана не должен менять пакет.
        var probeRoot = apply
            ? root
            : Path.Combine(Path.GetTempPath(), "cpl-refresh-" + Guid.NewGuid().ToString("N")[..8]);

        var clone = JsonSerializer.Deserialize<AppProfile>(JsonSerializer.Serialize(profile))
            ?? throw new InvalidOperationException($"Не удалось прочитать профиль «{profile.Name}» из манифеста пакета.");

        // ConfigDirectory помечен [JsonIgnore], а PortableRoot у собранных пакетов — токен
        // «{configDir}». Без переноса вручную «{portableRoot}\…» в клоне раскрывался бы от
        // корня диска, и детекторы искали бы приложение не в пакете.
        clone.ConfigDirectory = profile.ConfigDirectory;
        clone.Batches.Clear();

        var confirmed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var servicesAdded = 0;
        try
        {
            if (!AddSpecialAppRules(clone, paths, probeRoot, confirmed, log) || clone.Batches.Count == 0)
            {
                // Особых правил нет, но службы программы касаются любого пакета.
                return RefreshServicesOnly(profile, root, apply, log);
            }

            if (apply)
            {
                // Особое правило только что переписало PortablePreRun.bat — возвращаем вызов служб.
                servicesAdded = WriteServicesPreRun(profile, root, log);
            }
            else if (FindProgramServices(profile) is { Count: > 0 } planned)
            {
                log($"  службы программы, которые пакет будет регистрировать сам: {string.Join(", ", planned.Select(s => s.Name))}");
            }
        }
        finally
        {
            if (!apply)
            {
                try { Directory.Delete(probeRoot, true); } catch { /* временная папка — не критично */ }
            }
        }

        // Путь запускателя НЕ трогаем. Сборщик берёт exe по тому, что видит на машине СЕЙЧАС,
        // и для готового пакета это регресс: у EA он подставлял версионную папку
        // (13.778.0.6291-…), которая протухнет с ближайшим апдейтом, у RAGE MP — путь ВНУТРЬ
        // пакета (D:\Programs\…), убивающий переносимость на другой ПК. За гниющие пути
        // отвечает --refresh-launcher, который умеет искать стабильный стаб. Здесь обновляем
        // только то, что задаёт сам профиль: аргументы запуска и скрипты .portable.
        var changed = MergeProfileBatches(profile, clone.Batches);

        // Run.bat зовёт PortablePreRun.bat, только если тот был при его сборке. Пакет, у
        // которого PreRun появился сейчас (службы), без пересборки Run.bat их не увидит.
        // То же для PreRun, который записало само правило (блок GTA V у Majestic): старый
        // Run.bat без вызова PreRun его не выполнит.
        var preRunWritten = File.Exists(Path.Combine(root, ".portable", "PortablePreRun.bat"));
        if (changed.Count == 0 && apply && (servicesAdded > 0 || preRunWritten) && !RunBatCallsPreRun(root))
        {
            var rebuilt = PortableEngine.Execute(profile, new ExecutionOptions(true, OperationMode.Batches), log);
            if (!rebuilt.Success)
            {
                log("  ВНИМАНИЕ: скрипт служб записан, а Run.bat пересобрать НЕ удалось — повторите команду.");
                return 2;
            }

            PackageIntegrity.Write(root, log);
            log("  PreRun (службы/поиск игры) подключён к запуску, Run.bat пересобран.");
            return 1;
        }

        if (changed.Count == 0)
        {
            // С --apply скрипты .portable к этому моменту уже перезаписаны профилем заново —
            // говорим об этом прямо, иначе «уже актуальны» скрывает правку в пакете.
            log(apply
                ? $"  правила уже актуальны ({string.Join(", ", confirmed)}), скрипты .portable перезаписаны профилем"
                : $"  правила уже актуальны ({string.Join(", ", confirmed)})");
            return 0;
        }

        log($"  профиль: {string.Join(", ", confirmed)}");
        foreach (var line in changed) { log($"    {line}"); }

        if (!apply)
        {
            // Профиль уже переписал скрипты во ВРЕМЕННУЮ папку, пакет не тронут.
            log("  Это ПЛАН, добавьте --apply.");
            return 1;
        }

        ConfigStore.SavePackage(root, config);

        // Результат записи обязателен к проверке: WriteBatch падает штатно (Run.bat занят,
        // помечен «только чтение», пустой TargetExe), RunSafely это проглатывает — и раньше
        // оператору всё равно рапортовали «Run.bat пересобран», хотя манифест уже уехал
        // вперёд файла на диске. Рассинхрон молча доезжал до клубной машины.
        var written = PortableEngine.Execute(profile, new ExecutionOptions(true, OperationMode.Batches), log);
        if (!written.Success)
        {
            log("  ВНИМАНИЕ: правила в манифесте обновлены, а Run.bat пересобрать НЕ удалось.");
            log("  Повторите команду, когда файл освободится, иначе запуск останется старым.");
            return 2;
        }

        PackageIntegrity.Write(root, log);
        log("  Правила обновлены, Run.bat пересобран.");
        return 1;
    }

    private static bool RunBatCallsPreRun(string root)
    {
        var runBat = Path.Combine(root, "Run.bat");
        try
        {
            return File.Exists(runBat)
                   && File.ReadAllText(runBat).Contains("PortablePreRun.bat", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static int RefreshServicesOnly(AppProfile profile, string root, bool apply, Action<string> log)
    {
        var services = FindProgramServices(profile);
        var scriptExists = File.Exists(Path.Combine(root, ConfigStore.PortableDirectoryName, ServicesPreRunFile));
        // PreRun мог появиться только что (блок библиотеки игр у EVE и др. без особого правила),
        // а старый Run.bat его не зовёт — тогда Run.bat надо пересобрать и без служб.
        var preRunNotCalled = File.Exists(Path.Combine(root, ConfigStore.PortableDirectoryName, "PortablePreRun.bat")) && !RunBatCallsPreRun(root);
        if (services.Count == 0 && !scriptExists && !preRunNotCalled)
        {
            log("  особый профиль не распознан, служб у программы нет — обновлять нечего");
            return 0;
        }

        if (!apply)
        {
            log($"  службы программы, которые пакет должен регистрировать сам: {string.Join(", ", services.Select(s => s.Name))}");
            log("  Это ПЛАН, добавьте --apply.");
            return 1;
        }

        if (services.Count > 0 || scriptExists)
        {
            WriteServicesPreRun(profile, root, log);
        }

        var written = PortableEngine.Execute(profile, new ExecutionOptions(true, OperationMode.Batches), log);
        if (!written.Success)
        {
            log("  ВНИМАНИЕ: скрипт служб записан, а Run.bat пересобрать НЕ удалось — повторите команду.");
            return 2;
        }

        PackageIntegrity.Write(root, log);
        log("  PreRun (службы/библиотека игр) подключён к запуску, Run.bat пересобран.");
        return 1;
    }

    /// <summary>
    /// Перенести в свежий профиль ссылки прошлой сборки, которых новый обход не увидел.
    /// </summary>
    /// <remarks>
    /// Пересборка поверх собранного пакета — штатный сценарий («программа обновилась,
    /// пересоберу»). Но после первого применения соседние папки (AppData\Local\&lt;app&gt; и т. п.)
    /// уже стали junction, а обход их осознанно пропускает (junction — не источник для новой
    /// сборки). Второй проход находил ОДНУ папку вместо пяти и перезаписывал манифест целиком:
    /// junction на диске оставались, а правил для них больше не было — «Вернуть как было» их
    /// уже не снимало, и данные оператору приходилось возвращать руками.
    ///
    /// Переносим только те правила, чьи данные РЕАЛЬНО лежат в пакете: если папки-цели нет,
    /// правило мёртвое и тащить его в новый манифест незачем.
    /// </remarks>
    private static void CarryOverPreviousLinks(AppProfile profile, string portableRoot, Action<string> log)
    {
        if (!ConfigStore.HasHiddenManifest(portableRoot))
        {
            return;
        }

        PortableConfig previous;
        try
        {
            previous = ConfigStore.Load(portableRoot);
        }
        catch (Exception ex)
        {
            log($"Прежний манифест не прочитан ({ex.Message}) — ссылки прошлой сборки не переносим.");
            return;
        }

        var old = previous.Profiles.FirstOrDefault(
            p => string.Equals(p.Name, profile.Name, StringComparison.OrdinalIgnoreCase));
        if (old is null)
        {
            return;
        }

        var known = new HashSet<string>(
            profile.Links.Select(link => PathTokens.Expand(link.Source, profile).TrimEnd('\\')),
            StringComparer.OrdinalIgnoreCase);

        var carried = 0;
        foreach (var link in old.Links)
        {
            string source, target;
            try
            {
                source = PathTokens.Expand(link.Source, old).TrimEnd('\\');
                target = PathTokens.Expand(link.Target, old);
            }
            catch
            {
                continue; // битая запись прежнего манифеста — молча пропускаем
            }

            if (string.IsNullOrWhiteSpace(source) || !Directory.Exists(target) || !known.Add(source))
            {
                continue;
            }

            profile.Links.Add(link);
            carried++;
        }

        if (carried > 0)
        {
            log($"Перенесено правил из прежней сборки: {carried} — иначе их junction остались бы без правил и «Вернуть как было» их не сняло бы.");
        }
    }

    /// <summary>
    /// Слить свежие правила профиля в существующие: обновить аргументы, добавить новые правила,
    /// СОХРАНИВ путь запускателя и всё, чего профиль не задаёт.
    /// </summary>
    internal static List<string> MergeProfileBatches(AppProfile profile, IReadOnlyList<BatchRule> fresh)
    {
        var changed = new List<string>();

        foreach (var rule in fresh)
        {
            // Сверяем не только по имени: пакет, собранный обычным путём, назван так, как его
            // назвал оператор («BlueStacks 5»), а профиль даёт фиксированное «BlueStacks».
            // По одному имени правило не нашлось бы, и в манифест лёг бы ВТОРОЙ batch на тот
            // же Run.bat — с мёртвым TargetExe и двойной записью файла при каждом применении.
            var current = profile.Batches.FirstOrDefault(
                b => string.Equals(b.Name, rule.Name, StringComparison.OrdinalIgnoreCase));

            // Пустой Path сравнивать нельзя — иначе «совпадут» вообще все правила разом.
            if (current is null && !string.IsNullOrWhiteSpace(rule.Path))
            {
                current = profile.Batches.FirstOrDefault(
                    b => string.Equals(b.Path, rule.Path, StringComparison.OrdinalIgnoreCase));
            }

            if (current is null)
            {
                profile.Batches.Add(rule);           // правила, которого в старом пакете ещё не было
                changed.Add($"добавлено «{rule.Name}»: {rule.Arguments}");
                continue;
            }

            if (!string.Equals(current.Arguments, rule.Arguments, StringComparison.Ordinal))
            {
                changed.Add($"«{current.Name}»: {current.Arguments} → {rule.Arguments}");
                current.Arguments = rule.Arguments;
            }
        }

        return changed;
    }

    public static int DiffPackage(string packageFolder, string? profileName, Action<string> log)
    {
        var config = ConfigStore.Load(packageFolder);
        var profile = string.IsNullOrWhiteSpace(profileName)
            ? config.Profiles[0]
            : config.FindProfile(profileName);

        var known = profile.AllLinks()
            .Select(l => Path.GetFullPath(PathTokens.Expand(l.Source, profile)).TrimEnd('\\'))
            .ToList();
        var tokens = BuildTokens(profile.Name, "");
        // Токены пополняем именами уже вынесенных папок — иначе «Steam» не найдёт
        // «steamapps»-соседей, названных иначе.
        var enriched = EnrichTokens(tokens, known);

        log($"Сверка пакета «{profile.Name}» с текущим состоянием системы");
        log($"  в манифесте ссылок: {known.Count}");

        var found = new List<string>();
        foreach (var root in WatchRoots().Where(Directory.Exists))
        {
            foreach (var directory in EnumerateTopDirectories(root))
            {
                var full = Path.GetFullPath(directory).TrimEnd('\\');
                if (!MatchesTokens(Path.GetFileName(full), enriched))
                {
                    continue;
                }

                // Компоненты ОС и чужих лаунчеров «новым» не бывают. Живой случай 18.12: пакет
                // Wargaming(.net) получал в «новое» Microsoft.NET и Battle.net_components.
                if (IsSystemComponentFolder(Path.GetFileName(full))
                    || Path.GetFileName(full).Equals("Battle.net_components", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Уже наша ссылка (или лежит внутри неё) — это норма, а не «новое».
                if (known.Any(k => full.Equals(k, StringComparison.OrdinalIgnoreCase)
                                   || IsUnderRoot(full, k) || IsUnderRoot(k, full)))
                {
                    continue;
                }

                // Reparse-точка чужого пакета к этому пакету отношения не имеет.
                if (IsReparsePoint(full) || IsRelinkBackup(full) || MapPortableTarget(full) is null)
                {
                    continue;
                }

                found.Add(full);
            }
        }

        found = DeduplicatePaths(found);
        if (found.Count == 0)
        {
            log("Расхождений нет: новых папок приложения, которых нет в пакете, не найдено.");
            return 0;
        }

        log("");
        log("=== НОВОЕ, чего НЕТ в пакете (на клиенте пропадёт после перезагрузки) ===");
        long total = 0;
        foreach (var path in found)
        {
            var size = SafeDirectorySize(path);
            total += size;
            log($"  + [{FormatSize(size),9}]  {path}  ->  {MapPortableTarget(path)}");
        }

        log($"Итого: {found.Count} папок, {FormatSize(total)}.");
        log("Что делать: пересоберите пакет (Способ B по главной папке) — новые папки войдут в него.");
        return found.Count;
    }

    // Превью «что попадёт в портабл» БЕЗ переноса файлов: список папок + размеры.
    public static void PreviewBuild(AutoBuildRequest request, Action<string> log)
    {
        if (!Directory.Exists(request.MainFolder))
        {
            throw new DirectoryNotFoundException(
                $"Главная папка программы не найдена: {request.MainFolder}. "
                + "Укажите папку, где программа установлена сейчас.");
        }

        var appName = CleanName(request.AppName, request.MainFolder);
        var tokens = BuildTokens(appName, request.MainFolder);
        log($"Предпросмотр сборки: {appName} (файлы не переносятся)");
        log($"Самообновление приложения: {DescribeSelfUpdate(request.MainFolder)}");
        var paths = DiscoverRelatedDirectories(request.MainFolder, tokens, log);

        log("");
        log("=== Что попадёт в портабл ===");
        long total = 0;
        var count = 0;
        foreach (var path in paths.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (IsTemporaryInstallerFolder(path))
            {
                log($"  (пропуск, мусор установщика) {path}");
                continue;
            }

            var target = MapPortableTarget(path);
            if (target is null)
            {
                log($"  (пропуск, вне стандартных путей Windows) {path}");
                continue;
            }

            var size = SafeDirectorySize(path);
            total += size;
            count++;
            log($"  [{FormatSize(size),9}]  {path}  ->  {target}");
        }

        log($"Итого папок данных: {count}, объём {FormatSize(total)}");

        // Предпросмотр РЕЕСТРА: показываем ключи-кандидаты, НИЧЕГО не экспортируя. Раньше
        // увидеть, что уедет в пакет, можно было только по факту сборки — а именно на реестре
        // и случались неприятные сюрпризы (чужие ветки по родовому токену). Теперь оператор
        // видит список заранее и может поправить «Название» до сборки.
        log("");
        log("=== Какие ветки реестра будут захвачены (предпросмотр, ничего не пишется) ===");
        var enriched = EnrichTokens(tokens, paths);
        var previewKeys = RegistryCandidateKeys(enriched)
            .Concat(SearchRegistryKeys(enriched, log))
            .Concat(UninstallRegistryKeys(enriched))
            .GroupBy(NormalizeRegistryKey, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .Where(key => !IsTooBroadRegistryKey(key))
            .Where(key => ProcessReturnsZero(RegExePath, $"query \"{key}\""))
            .OrderBy(key => key.Length)
            .Take(40)
            .ToList();

        if (previewKeys.Count == 0)
        {
            log("  (ключей не найдено — при сборке reg добавится только спец-правилами платформы)");
        }
        else
        {
            foreach (var key in previewKeys)
            {
                log("  " + key);
            }

            log($"Итого ключей: {previewKeys.Count}. Если видите ЧУЖИЕ ветки — уточните «Название» (оно даёт токены поиска).");
        }

        log("Спец-правила платформы (её папки/ветки/службы) добавятся при фактической сборке.");
    }

    // Дельта-захват: что НОВОГО появилось после снимка (докачанная игра и т.п.)
    // и, при --apply, перенос новых папок в существующий пакет + junction.
    public static PackageBuildResult? CaptureDelta(
        InstallSnapshot before,
        string packageFolder,
        string? profileName,
        string? gameFilter,
        bool apply,
        Action<string> log)
    {
        var config = ConfigStore.Load(packageFolder);
        var profile = string.IsNullOrWhiteSpace(profileName)
            ? config.Profiles.FirstOrDefault() ?? throw new InvalidOperationException("В пакете нет профилей.")
            : config.FindProfile(profileName);

        EnsureSnapshotBelongsToThisMachine(before, log);

        // AllLinks(), а не profile.Links: ссылки уровня ИГРЫ тоже защищают путь, иначе
        // дельта повторно захватывала уже вынесенную папку игры.
        var existing = profile.AllLinks()
            .Select(l => Path.GetFullPath(PathTokens.Expand(l.Source, profile)).TrimEnd('\\'))
            .ToList();

        // Токены приложения — для фильтра «шумных» корней (ProgramData/Local/Roaming), как в
        // DetectChangedDirectories. Без них --capture-delta уносил ЛЮБЫЕ новые системные папки
        // (фоновые апдейтеры, антивирус, MSI-кэш) и ставил junction на месте системной папки.
        var deltaTokens = BuildTokens(profile.Name, "");
        var programFilesRoots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        };

        var beforeMap = before.Directories.ToDictionary(e => e.Path, StringComparer.OrdinalIgnoreCase);
        var deltaBeforeRoots = before.Directories.Select(e => e.Root).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<string>();
        foreach (var entry in CaptureDirectories())
        {
            if (beforeMap.ContainsKey(entry.Path) || SkipCommonFilesEntry(entry, deltaBeforeRoots))
            {
                continue; // папка уже была до установки (или Common Files, которого снимок не знал)
            }

            var full = Path.GetFullPath(entry.Path).TrimEnd('\\');
            if (IsTemporaryInstallerFolder(full) || MapPortableTarget(full) is null)
            {
                continue;
            }

            // Junction/symlink — это уже собранный ДРУГОЙ пакет (на бездисковом клиенте его
            // Run.bat мог создать ссылку после снимка). Захват означал бы, что два пакета
            // начнут драться за один путь, а чужая ссылка уедет в наш манифест.
            if (IsReparsePoint(full))
            {
                log($"  пропуск (это ссылка другого пакета): {full}");
                continue;
            }


            // В Program Files берём всё новое (вендорные имена ≠ имени проги), а в шумных
            // ProgramData/Local/Roaming — только совпадающее по токенам приложения.
            var inProgramFiles = programFilesRoots.Any(r => SamePath(entry.Root, r));
            if (!inProgramFiles && !MatchesTokens(Path.GetFileName(full), deltaTokens))
            {
                log($"  пропуск (посторонняя новая папка в системном корне): {full}");
                continue;
            }

            if (!string.IsNullOrWhiteSpace(gameFilter) &&
                !Path.GetFileName(full).Contains(gameFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // уже покрыта существующей ссылкой пакета?
            if (existing.Any(s => full.Equals(s, StringComparison.OrdinalIgnoreCase)
                || IsUnderRoot(full, s) || IsUnderRoot(s, full)))
            {
                continue;
            }

            candidates.Add(full);
        }

        candidates = DeduplicatePaths(candidates);
        if (candidates.Count == 0)
        {
            log("Новых папок для захвата не найдено.");
            return null;
        }

        log("");
        log("=== Новые папки после снимка (дельта) ===");
        long total = 0;
        foreach (var path in candidates)
        {
            var size = SafeDirectorySize(path);
            total += size;
            log($"  + [{FormatSize(size),9}]  {path}  ->  {MapPortableTarget(path)}");
        }
        log($"Итого: {candidates.Count} папок, {FormatSize(total)}");

        if (!apply)
        {
            log("Это предпросмотр. Добавьте --apply, чтобы перенести их в пакет и поставить junction.");
            return null;
        }

        foreach (var path in candidates)
        {
            profile.Links.Add(new LinkRule
            {
                Name = Path.GetFileName(path),
                Source = path,
                Target = MapPortableTarget(path)!,
                OverwriteEmptySource = true,
                ExistingSourceAction = ExistingSourceAction.MoveToTargetOrBackup
            });
        }

        Deduplicate(profile, log);
        var portableRoot = ConfigStore.ResolvePortableRoot(packageFolder);
        var configPath = ConfigStore.SavePackage(portableRoot, config);
        log($"Манифест обновлён: {configPath}");

        var result = PortableEngine.Execute(profile, new ExecutionOptions(true, OperationMode.All), log);
        if (!result.Success)
        {
            throw new InvalidOperationException("Захват дельты завершился с ошибками. Проверьте лог.");
        }

        return new PackageBuildResult(portableRoot, configPath, profile);
    }

    private static long SafeDirectorySize(string root)
    {
        long sum = 0;
        var stack = new Stack<(string Dir, bool IsRoot)>();
        stack.Push((root, true));
        while (stack.Count > 0)
        {
            var (dir, isRoot) = stack.Pop();
            try
            {
                // Внутрь вложенных junction/symlink не идём (зацикливание/двойной счёт),
                // но корень считаем даже если он сам ссылка — для превью уже слинкованной папки.
                if (!isRoot && (new DirectoryInfo(dir).Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    try { sum += new FileInfo(file).Length; }
                    catch { /* недоступный файл — пропускаем */ }
                }

                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    stack.Push((sub, false));
                }
            }
            catch { /* недоступная папка — пропускаем */ }
        }

        return sum;
    }

    private static string FormatSize(long bytes)
    {
        string[] units = { "Б", "КБ", "МБ", "ГБ", "ТБ" };
        double value = bytes;
        var i = 0;
        while (value >= 1024 && i < units.Length - 1)
        {
            value /= 1024;
            i++;
        }

        return $"{value:0.#} {units[i]}";
    }

    // Папка бинарей self-update Electron-лаунчера: electron-builder ставит per-user в
    // %LOCALAPPDATA%\Programs\<app>, а electron-updater обновляется АТОМАРНО — сносит эту
    // папку целиком и распаковывает заново. Junction на неё смертелен: обновление стирает
    // данные ВНУТРИ портабл-пакета через ссылку (реальный случай — Sirus Launcher на выходе
    // затирал Local\Programs\<app> в пакете и ломал портабл). Такие бинари в junction НЕ
    // выносим: они живут локально и обновляются на месте, а в портабл едет только конфиг.
    // Признаки: путь под %LOCALAPPDATA%\Programs\ + рядом апдейтер (<app>-updater) ИЛИ
    // внутри конфиг electron-updater resources\app-update.yml.
    // Тип механизма самообновления приложения — показываем оператору ДО сборки, чтобы он
    // сразу понимал, переживёт ли пакет апдейт лаунчера. Раньше это знание было размазано
    // по двум фиксам (electron-builder и Squirrel) и наружу не выходило вообще.
    internal static string DescribeSelfUpdate(string path)
    {
        try
        {
            var full = Path.GetFullPath(path).TrimEnd('\\');
            if (IsSelfUpdatingElectronBinaries(full))
            {
                return "electron-builder (апдейт сносит папку целиком — берём в пакет, Run.bat вернёт её через :absorb)";
            }

            // Squirrel: рядом Update.exe и версионные папки app-<версия>.
            var hasUpdateExe = File.Exists(Path.Combine(full, "Update.exe"));
            var hasVersionDirs = Directory.Exists(full) && Directory.EnumerateDirectories(full, "app-*")
                .Any(d => { var n = Path.GetFileName(d); return n.Length > 4 && char.IsDigit(n[4]); });
            if (hasUpdateExe && hasVersionDirs)
            {
                return "Squirrel (обновляется внутри своей папки — junction безопасен, запускаем стабильный стаб)";
            }

            if (Directory.Exists(full) && Directory.EnumerateDirectories(full)
                .Any(d => Path.GetFileName(d).EndsWith("-updater", StringComparison.OrdinalIgnoreCase)))
            {
                return "свой апдейтер рядом (проверьте после первого обновления, что пакет цел)";
            }

            return "не обнаружено (обычная установка)";
        }
        catch
        {
            return "не удалось определить";
        }
    }

    internal static bool IsSelfUpdatingElectronBinaries(string path)
    {
        string full;
        try { full = Path.GetFullPath(path).TrimEnd('\\'); }
        catch { return false; }

        var lad = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var localPrograms = Path.Combine(lad, "Programs");
        if (!full.StartsWith(localPrograms + "\\", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (File.Exists(Path.Combine(full, "resources", "app-update.yml")))
        {
            return true;
        }

        var name = Path.GetFileName(full);
        return Directory.Exists(Path.Combine(lad, name + "-updater"))
            || Directory.Exists(Path.Combine(localPrograms, name + "-updater"));
    }

    private static PackageBuildResult BuildFromPaths(
        string appName,
        string portableRoot,
        List<string> paths,
        IReadOnlyCollection<string> tokens,
        bool applyAfterBuild,
        OperationMode applyMode,
        Action<string> log)
    {
        Directory.CreateDirectory(portableRoot);
        var enrichedTokens = EnrichTokens(tokens, paths);

        var profile = new AppProfile
        {
            Name = appName,
            PortableRoot = "{configDir}",
            ConfigDirectory = portableRoot
        };

        // Бинари self-update Electron-лаунчеров junction'ить НЕЛЬЗЯ (автообновление
        // сносит папку через ссылку и стирает данные ВНУТРИ пакета). Их не выносим,
        // но в поиск запускателя отдаём — лаунчер стартует из локальной папки.
        var launcherOnlyFolders = new List<string>();
        foreach (var path in paths.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (IsTemporaryInstallerFolder(path))
            {
                log($"Пропущена временная папка установщика: {path}");
                continue;
            }

            var target = MapPortableTarget(path);
            if (target is null)
            {
                log($"Пропущено вне стандартных путей Windows: {path}");
                continue;
            }

            // Самообновляемые программы (electron-builder) раньше в пакет НЕ брались: их
            // апдейтер сносит свою папку и, если это junction, вычищает содержимое пакета.
            // Но без бинарей пакет перестаёт быть переносимым — на другой машине программы
            // просто нет, а линкер существует ради «взял, перенёс, работает».
            //
            // Берём в пакет, а риск закрываем в Run.bat подпрограммой :absorb: если пакет
            // опустел после обновления, программа втягивается в него обратно с диска.
            if (IsSelfUpdatingElectronBinaries(path))
            {
                launcherOnlyFolders.Add(path);
                log($"Самообновляемая программа: бинари берём в пакет, Run.bat вернёт их при обновлении (:absorb): {path}");
            }

            profile.Links.Add(new LinkRule
            {
                Name = Path.GetFileName(path.TrimEnd('\\')),
                Source = path,
                Target = target,
                OverwriteEmptySource = true,
                ExistingSourceAction = ExistingSourceAction.MoveToTargetOrBackup
            });
        }

        var confirmedSpecial = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var specialLauncherAdded = AddSpecialAppRules(profile, paths, portableRoot, confirmedSpecial, log);
        Deduplicate(profile, log);
        if (profile.Links.Count == 0 && profile.Batches.Count == 0 && !specialLauncherAdded)
        {
            // Отдельный случай: единственное, что нашли — папка бинарей self-update лаунчера,
            // и мы её СОЗНАТЕЛЬНО не выносим (апдейт снёс бы данные в пакете через ссылку).
            // Ронять сборку тут нельзя: у свежеустановленной программы конфига ещё нет, и
            // оператор видел бы «не найдено папок» сразу после строки «бинарь не выносим» —
            // тупик без объяснения. Пакет собираем: Run.bat + reg работают и без переноса,
            // а данные подхватятся при следующей пересборке.
            if (launcherOnlyFolders.Count == 0)
            {
                throw new InvalidOperationException("Не найдено папок, которые можно вынести в portable.");
            }

            log("Переносить нечего: у этого лаунчера бинарь обновляется сам и остаётся локально,");
            log("а папок с данными (конфиг/профиль) пока нет — вероятно, программу ещё не запускали.");
            log("Собираю пакет с Run.bat и реестром. Запустите программу и пересоберите — данные войдут в пакет.");
        }

        // Спец-профиль сработал, но запуска не задал (профиль-файл, выгруженный из пакета
        // без Run.bat, или профиль «только папки»). Раньше общий поиск exe при этом
        // выключался, и пакет собирался БЕЗ Run.bat с бодрым «Запускатель задан
        // спец-профилем» — тот же баг, что ловили на Arizona, только общий. Теперь в таком
        // случае ищем exe как обычно (полный прогон CLI 2026-12-12).
        if (specialLauncherAdded && !profile.AllBatches().Any())
        {
            log("Спец-профиль не задал запуск — ищу главный .exe сам.");
            specialLauncherAdded = false;
        }

        if (!specialLauncherAdded)
        {
            var launcher = FindBestLauncher(profile.Links.Select(link => link.Source).Concat(launcherOnlyFolders), enrichedTokens, log);
            if (launcher is not null)
            {
                profile.Batches.Add(new BatchRule
                {
                    Name = appName,
                    Path = @"{portableRoot}\Run.bat",
                    TargetExe = launcher,
                    Arguments = "%*",
                    WorkingDirectory = Path.GetDirectoryName(launcher) ?? ""
                });
                log($"Запускатель найден: {launcher}");
            }
            else
            {
                log("Запускатель .exe не найден автоматически. Run.bat не создан.");
            }
        }
        else
        {
            log("Запускатель задан спец-профилем.");
        }

        ExportRegistry(profile, portableRoot, enrichedTokens, confirmedSpecial, log);

        ExportSpecialRegistry(profile, confirmedSpecial, portableRoot, log);
        Deduplicate(profile, log);
        CarryOverPreviousLinks(profile, portableRoot, log);
        // После особых правил: те переписывают PortablePreRun.bat целиком.
        WriteServicesPreRun(profile, portableRoot, log);
        var configPath = ConfigStore.SavePackage(portableRoot, new PortableConfig { Profiles = [profile] });
        log($"Служебный manifest записан: {configPath}");
        // Контрольные суммы манифеста и .reg — чтобы на клиенте поймать повреждение/неполную
        // доставку пакета (обрезанный ZIP, прерванное копирование, вырезанный антивирусом .reg).
        try
        {
            PackageIntegrity.Write(portableRoot, log);
        }
        catch (Exception ex)
        {
            log($"Не удалось записать контрольные суммы: {ex.Message} (пакет собран, проверка целостности будет пропущена).");
        }

        WriteBuildReport(profile, portableRoot, log);
        LogBuildPlan(profile, log);

        if (applyAfterBuild)
        {
            var result = PortableEngine.Execute(profile, new ExecutionOptions(true, applyMode), log);
            if (!result.Success)
            {
                // Причина «папки заняты» известна поимённо — доносим её до вызывающего.
                // «Проверьте лог» отправляло оператора искать ответ в ленте, которая к тому
                // моменту уже уехала вверх (живой прогон 2026-08-29).
                if (result.Holders.Count > 0)
                {
                    throw new PackageBusyException(result.Holders);
                }

                throw new InvalidOperationException("Автосборка завершилась с ошибками. Проверьте лог.");
            }
        }

        return new PackageBuildResult(portableRoot, configPath, profile);
    }

    // confirmed пополняется именами платформ, чьё правило РЕАЛЬНО сработало (exe найден).
    // Только для них потом экспортируется спец-reg — иначе ключи чужой платформы
    // (напр. Steam, обновлявшийся в фоне) утекали в пакет по совпадению ключевого слова.
    private static bool AddSpecialAppRules(AppProfile profile, IReadOnlyCollection<string> paths, string portableRoot, ISet<string> confirmed, Action<string> log)
    {
        // Профили-файлы идут ПЕРВЫМИ и, если сработали, отменяют встроенные: оператор должен
        // иметь возможность переопределить наше поведение для своей программы, не дожидаясь
        // новой версии exe.
        if (AddExternalProfileRules(profile, paths, portableRoot, confirmed, log))
        {
            return true;
        }

        if (IsBlueStacks(profile, paths) && AddBlueStacksRules(profile, paths, portableRoot, log)) { confirmed.Add("BlueStacks"); }
        if (IsRsiLauncher(profile, paths) && AddRsiLauncherRules(profile, paths, portableRoot, log)) { confirmed.Add("RSI"); }
        if (IsRageMp(profile, paths) && AddRageMpRules(profile, paths, portableRoot, log)) { confirmed.Add("RAGEMP"); }
        if (IsArizonaLauncher(profile, paths) && AddArizonaLauncherRules(profile, paths, portableRoot, log)) { confirmed.Add("Arizona"); }
        if (IsMajestic(profile, paths) && AddMajesticRules(profile, paths, portableRoot, log)) { confirmed.Add("Majestic"); }
        if (IsGaijin(profile, paths) && AddGaijinRules(profile, paths, log)) { confirmed.Add("Gaijin"); }
        if (IsLoadingBay(profile, paths) && AddLoadingBayRules(profile, paths, portableRoot, log)) { confirmed.Add("LoadingBay"); }
        if (IsMinecraftLauncher(profile, paths) && AddMinecraftRules(profile, paths, log)) { confirmed.Add("Minecraft"); }
        if (IsSteam(profile, paths) && AddSteamRules(profile, paths, log)) { confirmed.Add("Steam"); }
        if (IsRiot(profile, paths) && AddRiotRules(profile, paths, log)) { confirmed.Add("Riot"); }
        if (IsFaceit(profile, paths) && AddFaceitRules(profile, paths, log)) { confirmed.Add("FACEIT"); }
        if (IsEpic(profile, paths) && AddEpicRules(profile, paths, log)) { confirmed.Add("Epic"); }
        if (IsDaVinci(profile, paths) && AddDaVinciRules(profile, paths, log)) { confirmed.Add("DaVinci"); }
        if (IsBattleNet(profile, paths) && AddBattleNetRules(profile, paths, log)) { confirmed.Add("BattleNet"); }
        if (IsEa(profile, paths) && AddEaRules(profile, paths, log)) { confirmed.Add("EA"); }
        if (IsUbisoft(profile, paths) && AddUbisoftRules(profile, paths, log)) { confirmed.Add("Ubisoft"); }
        if (IsGog(profile, paths) && AddGogRules(profile, paths, log)) { confirmed.Add("GOG"); }
        if (IsRockstar(profile, paths) && AddRockstarRules(profile, paths, log)) { confirmed.Add("Rockstar"); }
        if (IsWargaming(profile, paths) && AddWargamingRules(profile, paths, log)) { confirmed.Add("Wargaming"); }
        if (IsLesta(profile, paths) && AddLestaRules(profile, paths, log)) { confirmed.Add("Lesta"); }
        if (IsBattleState(profile, paths) && AddBattleStateRules(profile, paths, log)) { confirmed.Add("BattleState"); }
        if (IsVkPlay(profile, paths) && AddVkPlayRules(profile, paths, log)) { confirmed.Add("VKPlay"); }
        if (IsFourGame(profile, paths) && AddFourGameRules(profile, paths, log)) { confirmed.Add("4game"); }

        // После всех правил: те могут переписать PortablePreRun.bat целиком.
        AddLibraryPathBlocks(profile, paths, portableRoot, confirmed, log);
        return confirmed.Count > 0;
    }

    // Epic Games Launcher: вся папка «Epic Games» (с установленными в ней играми) +
    // данные лаунчера + запуск EpicGamesLauncher.exe.
    private static bool AddEpicRules(AppProfile profile, IReadOnlyCollection<string> paths, Action<string> log)
    {
        var epicExe = FindNamedExe(profile, paths, "EpicGamesLauncher.exe",
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Epic Games"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Epic Games")
        ]);

        if (string.IsNullOrWhiteSpace(epicExe))
        {
            return false;
        }

        var epicRoot = FindParentDirectoryNamed(epicExe, "Epic Games") ?? Path.GetDirectoryName(epicExe) ?? "";
        AddKnownDirectoryLink(profile, epicRoot, log); // вся папка Epic Games — игры внутри едут вместе
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Epic"), log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EpicGamesLauncher"), log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UnrealEngine"), log);

        // Epic Online Services — отдельный redist/сервис. Без него EOS-игры (Fortnite
        // и т.п.) на бездиске доустанавливают EOS при КАЖДОМ старте (C: откатывается).
        // Кладём его состояние на game-disk junction'ом. Common Files физически лежит
        // внутри Program Files, поэтому маппится через корень ProgramFiles/ProgramFilesX86.
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles), "Epic Online Services"), log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFilesX86), "Epic Online Services"), log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "EpicOnlineServices"), log);

        profile.Batches.Add(new BatchRule
        {
            Name = "Epic",
            Path = @"{portableRoot}\Run.bat",
            TargetExe = epicExe,
            Arguments = "%*",
            WorkingDirectory = Path.GetDirectoryName(epicExe) ?? epicRoot
        });

        log("Epic Games: ссылки (папка лаунчера с играми, ProgramData\\Epic, LocalAppData, Epic Online Services) и запуск через Run.bat.");
        return true;
    }

    // DaVinci Resolve (Blackmagic Design): вся папка Blackmagic Design (с Resolve и
    // компонентами) + данные и БАЗА ПРОЕКТОВ (ProgramData/AppData/LocalAppData) +
    // запуск Resolve.exe. Проекты Resolve по умолчанию лежат в Disk Database в
    // %AppData%\Blackmagic Design — поэтому её обязательно тащим в пакет.
    private static bool AddDaVinciRules(AppProfile profile, IReadOnlyCollection<string> paths, Action<string> log)
    {
        var exe = FindNamedExe(profile, paths, "Resolve.exe",
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Blackmagic Design"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Blackmagic Design")
        ]);

        if (string.IsNullOrWhiteSpace(exe))
        {
            return false;
        }

        var root = FindParentDirectoryNamed(exe, "Blackmagic Design") ?? Path.GetDirectoryName(exe) ?? "";
        AddKnownDirectoryLink(profile, root, log); // вся Blackmagic Design (DaVinci Resolve внутри)
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Blackmagic Design"), log); // база проектов (Disk Database лежит в ProgramData\Blackmagic Design\DaVinci Resolve\Support)
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Blackmagic Design"), log);      // пользовательские настройки/раскладки
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Blackmagic Design"), log);

        profile.Batches.Add(new BatchRule
        {
            Name = "DaVinci",
            Path = @"{portableRoot}\Run.bat",
            TargetExe = exe,
            Arguments = "%*",
            WorkingDirectory = Path.GetDirectoryName(exe) ?? root
        });

        log("DaVinci Resolve: ссылки (Blackmagic Design в Program Files, ProgramData [база проектов], AppData, LocalAppData) и запуск Resolve.exe через Run.bat.");
        return true;
    }

    private static bool IsDaVinci(AppProfile profile, IEnumerable<string> paths)
    {
        // «DaVinci» (специфичное слово) или путь Blackmagic Design / DaVinci Resolve —
        // не цепляемся за общие слова, чтобы не подтвердить чужое.
        return profile.Name.Contains("DaVinci", StringComparison.OrdinalIgnoreCase)
            || paths.Any(path => path.Contains("Blackmagic Design", StringComparison.OrdinalIgnoreCase) ||
                                 path.Contains("DaVinci Resolve", StringComparison.OrdinalIgnoreCase))
            || profile.Links.Any(link => link.Source.Contains("Blackmagic Design", StringComparison.OrdinalIgnoreCase) ||
                                         link.Source.Contains("DaVinci Resolve", StringComparison.OrdinalIgnoreCase));
    }

    // Battle.net (Blizzard): папка лаунчера + конфиги (в Blizzard Entertainment лежит
    // список игр и их пути) + запуск Battle.net.exe.
    private static bool AddBattleNetRules(AppProfile profile, IReadOnlyCollection<string> paths, Action<string> log)
    {
        var bnetExe = FindNamedExe(profile, paths, "Battle.net.exe",
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Battle.net"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Battle.net")
        ]);

        if (string.IsNullOrWhiteSpace(bnetExe))
        {
            return false;
        }

        var bnetRoot = Path.GetDirectoryName(bnetExe) ?? "";
        AddKnownDirectoryLink(profile, bnetRoot, log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Battle.net"), log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Blizzard Entertainment"), log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Battle.net"), log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Battle.net"), log);

        profile.Batches.Add(new BatchRule
        {
            Name = "Battle.net",
            Path = @"{portableRoot}\Run.bat",
            TargetExe = bnetExe,
            Arguments = "%*",
            WorkingDirectory = bnetRoot
        });

        log("Battle.net: ссылки (лаунчер + конфиги Blizzard) и запуск. Игры в отдельных папках Program Files добавьте вручную, если нужны.");
        return true;
    }

    // EA App (бывший Origin): EA Desktop + данные + папка игр EA Games + запуск EADesktop.exe.
    private static bool AddEaRules(AppProfile profile, IReadOnlyCollection<string> paths, Action<string> log)
    {
        var eaExe = FindNamedExe(profile, paths, "EADesktop.exe",
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Electronic Arts", "EA Desktop"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Electronic Arts", "EA Desktop")
        ]);

        if (string.IsNullOrWhiteSpace(eaExe))
        {
            return false;
        }

        var eaRoot = FindParentDirectoryNamed(eaExe, "EA Desktop") ?? Path.GetDirectoryName(eaExe) ?? "";
        AddKnownDirectoryLink(profile, eaRoot, log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "EA Desktop"), log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Electronic Arts"), log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Electronic Arts"), log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "EA Games"), log);

        profile.Batches.Add(new BatchRule
        {
            Name = "EA",
            Path = @"{portableRoot}\Run.bat",
            TargetExe = eaExe,
            Arguments = "%*",
            WorkingDirectory = Path.GetDirectoryName(eaExe) ?? eaRoot
        });

        log("EA App: ссылки (EA Desktop + Electronic Arts + EA Games) и запуск через Run.bat.");
        return true;
    }

    // Ubisoft Connect (бывший Uplay): папка лаунчера + кэш/сейвы в LocalAppData + запуск UbisoftConnect.exe.
    private static bool AddUbisoftRules(AppProfile profile, IReadOnlyCollection<string> paths, Action<string> log)
    {
        var ubiRoots = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Ubisoft", "Ubisoft Game Launcher"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Ubisoft", "Ubisoft Game Launcher")
        };

        var ubiExe = FindNamedExe(profile, paths, "UbisoftConnect.exe", ubiRoots)
            ?? FindNamedExe(profile, paths, "upc.exe", ubiRoots);

        if (string.IsNullOrWhiteSpace(ubiExe))
        {
            return false;
        }

        var ubiRoot = FindParentDirectoryNamed(ubiExe, "Ubisoft Game Launcher") ?? Path.GetDirectoryName(ubiExe) ?? "";
        AddKnownDirectoryLink(profile, ubiRoot, log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Ubisoft Game Launcher"), log);
        // ProgramData\Ubisoft — общий для всех пользователей список установленных файлов и
        // кэш статистики. Без него лаунчер на старте пишет в лог «Failed to create temporary
        // installed files … Installed_files_temp.txt, 3» и «Post patching operations have
        // failed» (видно живьём), а на бездисковом клиенте эта папка ещё и обнуляется
        // откатом образа. Папки нет — AddKnownDirectoryLink просто пропустит.
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Ubisoft"), log);

        profile.Batches.Add(new BatchRule
        {
            Name = "Ubisoft Connect",
            Path = @"{portableRoot}\Run.bat",
            TargetExe = ubiExe,
            Arguments = "%*",
            WorkingDirectory = Path.GetDirectoryName(ubiExe) ?? ubiRoot
        });

        log("Ubisoft Connect: ссылки (лаунчер + LocalAppData) и запуск через Run.bat. InstallDir восстанавливается из reg.");
        return true;
    }

    // GOG Galaxy: папка лаунчера + конфиг/база в ProgramData\GOG.com + запуск GalaxyClient.exe.
    private static bool AddGogRules(AppProfile profile, IReadOnlyCollection<string> paths, Action<string> log)
    {
        var gogExe = FindNamedExe(profile, paths, "GalaxyClient.exe",
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "GOG Galaxy"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "GOG Galaxy")
        ]);

        if (string.IsNullOrWhiteSpace(gogExe))
        {
            return false;
        }

        var gogRoot = Path.GetDirectoryName(gogExe) ?? "";
        AddKnownDirectoryLink(profile, gogRoot, log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "GOG.com"), log);

        profile.Batches.Add(new BatchRule
        {
            Name = "GOG Galaxy",
            Path = @"{portableRoot}\Run.bat",
            TargetExe = gogExe,
            Arguments = "%*",
            WorkingDirectory = gogRoot
        });

        log("GOG Galaxy: ссылки (лаунчер + ProgramData\\GOG.com) и запуск через Run.bat.");
        return true;
    }

    // Rockstar Games Launcher + Social Club: папки лаунчера + данные в LocalAppData/ProgramData + запуск Launcher.exe.
    private static bool AddRockstarRules(AppProfile profile, IReadOnlyCollection<string> paths, Action<string> log)
    {
        var rockstarExe = FindNamedExe(profile, paths, "Launcher.exe",
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Rockstar Games", "Launcher"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Rockstar Games", "Launcher")
        ]);

        // "Launcher.exe" — родовое имя (есть у многих). Берём только если найден
        // именно в Rockstar Games — иначе можно зацепить чужой Launcher.exe.
        if (string.IsNullOrWhiteSpace(rockstarExe) ||
            !rockstarExe.Contains(@"\Rockstar Games\", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var launcherRoot = Path.GetDirectoryName(rockstarExe) ?? "";
        AddKnownDirectoryLink(profile, launcherRoot, log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Rockstar Games", "Social Club"), log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Rockstar Games", "Social Club"), log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rockstar Games"), log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Rockstar Games"), log);

        profile.Batches.Add(new BatchRule
        {
            Name = "Rockstar Games",
            Path = @"{portableRoot}\Run.bat",
            TargetExe = rockstarExe,
            Arguments = "%*",
            WorkingDirectory = launcherRoot
        });

        log("Rockstar Games: ссылки (Launcher + Social Club + Local/ProgramData) и запуск через Run.bat.");
        return true;
    }

    // Wargaming.net Game Center (WoT/WoWs/WoWp): папка лаунчера + данные + запуск wgc.exe.
    private static bool AddWargamingRules(AppProfile profile, IReadOnlyCollection<string> paths, Action<string> log)
    {
        // Нынешний установщик WGC ставит лаунчер в ProgramData\Wargaming.net\GameCenter,
        // Program Files — старые версии. Вложенную ссылку (GameCenter внутри Wargaming.net)
        // схлопывает Deduplicate: переносится одна родительская папка.
        var wgcExe = FindNamedExe(profile, paths, "wgc.exe",
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Wargaming.net", "GameCenter"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Wargaming.net", "GameCenter"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Wargaming.net", "GameCenter")
        ]);

        if (string.IsNullOrWhiteSpace(wgcExe))
        {
            return false;
        }

        var wgcRoot = Path.GetDirectoryName(wgcExe) ?? "";
        AddKnownDirectoryLink(profile, wgcRoot, log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Wargaming.net"), log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Wargaming.net"), log);

        profile.Batches.Add(new BatchRule
        {
            Name = "Wargaming Game Center",
            Path = @"{portableRoot}\Run.bat",
            TargetExe = wgcExe,
            Arguments = "%*",
            WorkingDirectory = wgcRoot
        });

        log("Wargaming Game Center: ссылки (лаунчер + ProgramData/AppData Wargaming.net) и запуск через Run.bat.");
        return true;
    }

    // Lesta Game Center (Мир танков/кораблей/Blitz) — RU-форк Wargaming GC. Запуск lgc.exe.
    private static bool AddLestaRules(AppProfile profile, IReadOnlyCollection<string> paths, Action<string> log)
    {
        var lgcExe = FindNamedExe(profile, paths, "lgc.exe",
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Lesta", "GameCenter"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Lesta", "GameCenter"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Lesta Games", "GameCenter"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Lesta Games", "GameCenter")
        ]);

        if (string.IsNullOrWhiteSpace(lgcExe))
        {
            return false;
        }

        var lgcRoot = Path.GetDirectoryName(lgcExe) ?? "";
        AddKnownDirectoryLink(profile, lgcRoot, log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Lesta"), log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Lesta Games"), log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Lesta"), log);

        profile.Batches.Add(new BatchRule
        {
            Name = "Lesta Game Center",
            Path = @"{portableRoot}\Run.bat",
            TargetExe = lgcExe,
            Arguments = "%*",
            WorkingDirectory = lgcRoot
        });

        log("Lesta Game Center: ссылки (лаунчер + ProgramData/AppData Lesta) и запуск через Run.bat.");
        return true;
    }

    // BattleState Games (Escape from Tarkov / Arena) — BsgLauncher.exe.
    private static bool AddBattleStateRules(AppProfile profile, IReadOnlyCollection<string> paths, Action<string> log)
    {
        var bsgExe = FindNamedExe(profile, paths, "BsgLauncher.exe",
        [
            @"C:\Battlestate Games\BsgLauncher",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Battlestate Games", "BsgLauncher"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Battlestate Games", "BsgLauncher")
        ]);

        if (string.IsNullOrWhiteSpace(bsgExe))
        {
            return false;
        }

        var bsgRoot = Path.GetDirectoryName(bsgExe) ?? "";
        AddKnownDirectoryLink(profile, bsgRoot, log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Battlestate Games"), log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Battlestate Games"), log);

        profile.Batches.Add(new BatchRule
        {
            Name = "BattleState (Tarkov)",
            Path = @"{portableRoot}\Run.bat",
            TargetExe = bsgExe,
            Arguments = "%*",
            WorkingDirectory = bsgRoot
        });

        log("BattleState Games: ссылки (BsgLauncher + данные) и запуск через Run.bat.");
        return true;
    }

    // VK Play (бывший MY.GAMES / Mail.ru Game Center): vkplay.exe или GameCenter.exe.
    private static bool AddVkPlayRules(AppProfile profile, IReadOnlyCollection<string> paths, Action<string> log)
    {
        var vkRoots = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VKPlay"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VK Play"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameCenter"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "VK", "VK Play"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "VK", "VK Play"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "GameCenter")
        };

        var vkExe = FindNamedExe(profile, paths, "vkplay.exe", vkRoots)
            ?? FindNamedExe(profile, paths, "VKPlay.exe", vkRoots)
            ?? FindNamedExe(profile, paths, "GameCenter.exe", vkRoots);

        if (string.IsNullOrWhiteSpace(vkExe))
        {
            return false;
        }

        var vkRoot = Path.GetDirectoryName(vkExe) ?? "";
        AddKnownDirectoryLink(profile, vkRoot, log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VKPlay"), log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameCenter"), log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Mail.Ru"), log);

        profile.Batches.Add(new BatchRule
        {
            Name = "VK Play",
            Path = @"{portableRoot}\Run.bat",
            TargetExe = vkExe,
            Arguments = "%*",
            WorkingDirectory = vkRoot
        });

        log("VK Play: ссылки (лаунчер + LocalAppData/Mail.Ru) и запуск через Run.bat.");
        return true;
    }

    // 4game (Innova): Lineage II, Aion, Black Desert, PointBlank. Запуск 4game.exe.
    private static bool AddFourGameRules(AppProfile profile, IReadOnlyCollection<string> paths, Action<string> log)
    {
        var fgRoots = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "4game"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "4game"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "4game")
        };

        var fgExe = FindNamedExe(profile, paths, "4game.exe", fgRoots)
            ?? FindNamedExe(profile, paths, "4gameClient.exe", fgRoots);

        if (string.IsNullOrWhiteSpace(fgExe))
        {
            return false;
        }

        var fgRoot = Path.GetDirectoryName(fgExe) ?? "";
        AddKnownDirectoryLink(profile, fgRoot, log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "4game"), log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "4game"), log);

        profile.Batches.Add(new BatchRule
        {
            Name = "4game",
            Path = @"{portableRoot}\Run.bat",
            TargetExe = fgExe,
            Arguments = "%*",
            WorkingDirectory = fgRoot
        });

        log("4game (Innova): ссылки (лаунчер + Local/ProgramData 4game) и запуск через Run.bat.");
        return true;
    }

    /// <summary>
    /// Применить профили-файлы из папки «profiles» рядом с exe.
    /// </summary>
    /// <remarks>
    /// Профиль срабатывает, только если его маркер существует на машине И относится к тому,
    /// что собирают прямо сейчас. Без второй половины профиль инди-игры цеплялся бы к любой
    /// сборке (маркер-то на диске есть), и в пакет Steam уехали бы чужие папки.
    /// </remarks>
    internal static bool AddExternalProfileRules(AppProfile profile, IReadOnlyCollection<string> paths, string portableRoot, ISet<string> confirmed, Action<string> log)
    {
        var applied = false;

        foreach (var external in ExternalProfileStore.Load(log))
        {
            if (!ExternalProfileMatches(external, profile, paths))
            {
                continue;
            }

            log($"Профиль из файла: «{external.Name}» ({Path.GetFileName(external.SourceFile)}).");

            foreach (var folder in external.Folders)
            {
                var path = ExternalProfileStore.ExpandPath(folder);
                if (string.IsNullOrWhiteSpace(path))
                {
                    continue;
                }

                if (!Directory.Exists(path))
                {
                    log($"  папка пропущена (нет на этом ПК): {path}");
                    continue;
                }

                AddKnownDirectoryLink(profile, path, log);
            }

            foreach (var key in external.RegistryKeys.Where(k => !string.IsNullOrWhiteSpace(k)))
            {
                ExportRegistryKey(profile, portableRoot, key.Trim(), log);
            }

            var launcher = ExternalProfileStore.ExpandPath(external.LauncherExe);
            if (!string.IsNullOrWhiteSpace(launcher) && File.Exists(launcher))
            {
                profile.Batches.Add(new BatchRule
                {
                    Name = external.Name,
                    Path = @"{portableRoot}\Run.bat",
                    TargetExe = launcher,
                    Arguments = string.IsNullOrWhiteSpace(external.LauncherArgs) ? "%*" : external.LauncherArgs,
                    WorkingDirectory = Path.GetDirectoryName(launcher) ?? ""
                });
                log($"  запуск: {Path.GetFileName(launcher)}");
            }
            else if (!string.IsNullOrWhiteSpace(external.LauncherExe))
            {
                log($"  ВНИМАНИЕ: запускатель из профиля не найден — {external.LauncherExe}. Run.bat соберётся без него.");
            }

            if (external.PreRunLines.Count > 0)
            {
                AppendPreRunLines(portableRoot, external.PreRunLines, external.Name, log);
            }

            confirmed.Add(external.Name);
            applied = true;
        }

        return applied;
    }

    private static bool ExternalProfileMatches(ExternalAppProfile external, AppProfile profile, IReadOnlyCollection<string> paths)
    {
        if (external.DetectPaths.Count == 0)
        {
            return false; // профиль без маркера подошёл бы ко ВСЕМУ — это не профиль
        }

        var context = paths
            .Concat(profile.Links.Select(link => PathTokens.Expand(link.Source, profile)))
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => { try { return Path.GetFullPath(p).TrimEnd('\\'); } catch { return ""; } })
            .Where(p => p.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var raw in external.DetectPaths)
        {
            var detect = ExternalProfileStore.ExpandPath(raw);
            if (string.IsNullOrWhiteSpace(detect) || (!File.Exists(detect) && !Directory.Exists(detect)))
            {
                continue; // на этой машине такого нет
            }

            foreach (var item in context)
            {
                if (detect.Equals(item, StringComparison.OrdinalIgnoreCase)
                    || detect.StartsWith(item + "\\", StringComparison.OrdinalIgnoreCase)
                    || item.StartsWith(detect + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    // Дописать строки профиля в PortablePreRun.bat, не затирая то, что туда положил другой
    // профиль: вставляем ПЕРЕД завершающим «exit /b 0», иначе строки оказались бы в мёртвом коде.
    private static void AppendPreRunLines(string portableRoot, IEnumerable<string> lines, string profileName, Action<string> log)
    {
        var dir = Path.Combine(portableRoot, ConfigStore.PortableDirectoryName);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "PortablePreRun.bat");

        var block = new List<string> { "", $"rem --- {profileName} (профиль из файла) ---" };
        block.AddRange(lines.Where(l => l is not null).Select(l => l.TrimEnd()));

        var existing = File.Exists(path)
            ? File.ReadAllLines(path).ToList()
            : ["@echo off", "exit /b 0"];

        var exitAt = existing.FindLastIndex(l => l.Trim().Equals("exit /b 0", StringComparison.OrdinalIgnoreCase));
        if (exitAt >= 0)
        {
            existing.InsertRange(exitAt, block);
        }
        else
        {
            existing.AddRange(block);
            existing.Add("exit /b 0");
        }

        File.WriteAllLines(path, existing, new UTF8Encoding(false));
        log($"  PortablePreRun.bat: добавлено строк {block.Count - 2}.");
    }

    // Вставить/заменить именованный блок в PortablePreRun.bat (между маркерами) — повторная
    // сборка/обновление профиля не плодит копии. Блок встаёт перед последним «exit /b 0».
    internal static void UpsertPreRunBlock(string portableRoot, string marker, IReadOnlyList<string> lines, Action<string> log)
    {
        var dir = Path.Combine(portableRoot, ConfigStore.PortableDirectoryName);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "PortablePreRun.bat");
        var begin = $"rem >>> {marker}";
        var end = $"rem <<< {marker}";

        var existing = File.Exists(path) ? File.ReadAllLines(path).ToList() : ["@echo off", "exit /b 0"];
        var from = existing.FindIndex(l => l.Trim() == begin);
        var to = existing.FindIndex(l => l.Trim() == end);
        if (from >= 0 && to >= from)
        {
            existing.RemoveRange(from, to - from + 1);
        }

        var block = new List<string> { begin };
        block.AddRange(lines);
        block.Add(end);

        var exitAt = existing.FindLastIndex(l => l.Trim().Equals("exit /b 0", StringComparison.OrdinalIgnoreCase));
        if (exitAt >= 0)
        {
            existing.InsertRange(exitAt, block);
        }
        else
        {
            existing.AddRange(block);
            existing.Add("exit /b 0");
        }

        File.WriteAllLines(path, existing, new UTF8Encoding(false));
        log($"  PortablePreRun.bat: блок «{marker}» ({lines.Count} строк).");
    }

    // Где на игровом диске клуба лежит GTA V. Магазины кладут её по-разному (Steam —
    // steamapps\common, Epic — своя папка с .egstore, Rockstar — своя), а клубы — в свои папки
    // (D:\OnlineGames, D:\Online Games, D:\Games). Лаунчеры RP-серверов (Majestic, RAGE MP)
    // ищут игру в реестре Rockstar (InstallFolder / InstallFolderEpic / InstallFolderSteam);
    // на чистом ПК этих ключей нет — и лаунчер «не видит» игру, хотя она лежит на D:.
    internal static readonly string[] GtaCandidateFolders =
    [
        @"OnlineGames\Grand Theft Auto V", @"OnlineGames\GTAV", @"OnlineGames\GTA V", @"OnlineGames\GTA5",
        @"Online Games\Grand Theft Auto V", @"Online Games\GTAV", @"Online Games\GTA V",
        @"Games\Grand Theft Auto V", @"Games\GTAV", @"Games\GTA V", @"Games\GTA5",
        @"Steam\steamapps\common\Grand Theft Auto V", @"SteamLibrary\steamapps\common\Grand Theft Auto V",
        @"Steam\steamapps\common\Grand Theft Auto V Enhanced", @"SteamLibrary\steamapps\common\Grand Theft Auto V Enhanced",
        @"Epic Games\GTAV", @"Epic Games\GTAVEnhanced",
        @"Rockstar Games\Grand Theft Auto V", @"Rockstar Games\Grand Theft Auto V Enhanced",
        @"Grand Theft Auto V", @"GTAV", @"GTA5"
    ];

    // Строки для PortablePreRun.bat: найти GTA V (GTA5.exe или GTA5_Enhanced.exe) на D:/E:/F:,
    // определить магазин и прописать ключи Rockstar, по которым её находят лаунчеры. Итог —
    // в %GTA_DIR% (пусто, если игры нет) для правил, которым путь нужен ещё куда-то.
    internal static IReadOnlyList<string> GtaLocatorLines(IEnumerable<string>? roots = null, string rockstarKey = @"HKLM\SOFTWARE\WOW6432Node\Rockstar Games")
    {
        var list = string.Join(" ", GtaCandidateFolders.Select(f => $"\"{f}\""));
        var drives = string.Join(" ", (roots ?? ["D:", "E:", "F:", "G:"]).Select(r => $"\"{r.TrimEnd('\\')}\""));
        return
        [
            "rem Find GTA V on the games disk and register it for launchers (Majestic, RAGE MP, Rockstar).",
            "set \"GTA_DIR=\"",
            $"for %%r in ({drives}) do for %%s in ({list}) do if not defined GTA_DIR if exist \"%%~r\\%%~s\\GTA5.exe\" set \"GTA_DIR=%%~r\\%%~s\"",
            $"for %%r in ({drives}) do for %%s in ({list}) do if not defined GTA_DIR if exist \"%%~r\\%%~s\\GTA5_Enhanced.exe\" set \"GTA_DIR=%%~r\\%%~s\"",
            "if not defined GTA_DIR goto :gta_done",
            $"set \"GTA_KEY={rockstarKey}\\Grand Theft Auto V\"",
            "set \"GTA_VALUE=InstallFolder\"",
            // Без пайпа: в «echo | find && set» set выполняется в дочернем cmd и значение теряется.
            "if /i not \"%GTA_DIR:steamapps=%\"==\"%GTA_DIR%\" set \"GTA_VALUE=InstallFolderSteam\"",
            "if exist \"%GTA_DIR%\\.egstore\\\" set \"GTA_VALUE=InstallFolderEpic\"",
            "reg add \"%GTA_KEY%\" /v %GTA_VALUE% /t REG_SZ /d \"%GTA_DIR%\" /f >nul 2>nul",
            $"if /i \"%GTA_VALUE%\"==\"InstallFolderSteam\" reg add \"{rockstarKey}\\GTAV\" /v InstallFolderSteam /t REG_SZ /d \"%GTA_DIR%\" /f >nul 2>nul",
            ":gta_done"
        ];
    }

    // Игровые диски клуба, на которых PreRun ищет библиотеки игр.
    internal static readonly string[] GameDiskRoots = ["D:", "E:", "F:", "G:"];

    // Общий поиск библиотеки игр на игровом диске: первая существующая папка из списка
    // (если задан marker — только та, где он лежит). Итог — в %{variable}%, пусто, если
    // ничего нет; тогда блок прыгает на :{label}_done и лаунчер остаётся при своём.
    // Списки — константы кода, поэтому & ) % ! в пути не попадут.
    internal static List<string> LibraryLocatorLines(
        string label, string variable, IEnumerable<string> candidates, string? marker = null, IEnumerable<string>? roots = null)
    {
        var list = string.Join(" ", candidates.Select(f => $"\"{f}\""));
        var drives = string.Join(" ", (roots ?? GameDiskRoots).Select(r => $"\"{r.TrimEnd('\\')}\""));
        var probe = string.IsNullOrEmpty(marker) ? "\"%%~r\\%%~s\\\"" : $"\"%%~r\\%%~s\\{marker}\"";
        return
        [
            $"set \"{variable}=\"",
            // Папки — внешний цикл: своя папка лаунчера на E: важнее общей D:\Games.
            $"for %%s in ({list}) do for %%r in ({drives}) do if not defined {variable} if exist {probe} set \"{variable}=%%~r\\%%~s\"",
            $"if not defined {variable} goto :{label}_done"
        ];
    }

    private static bool IsLoadingBay(AppProfile profile, IEnumerable<string> paths)
    {
        return MatchesAppName(profile.Name, "LoadingBay", "Loading Bay", "Once Human", "OnceHuman")
            || paths.Any(path => HasPathSegment(path, "LoadingBay"));
    }

    // Папки, где клуб держит игры LoadingBay (NetEase: Once Human и др.). Своё имя лаунчера
    // первым — потом общие клубные папки.
    internal static readonly string[] LoadingBayLibraryFolders =
    [
        "Loading Bay Games", @"OnlineGames\Loading Bay Games", @"Online Games\Loading Bay Games",
        "OnlineGames", "Online Games", "Games"
    ];

    // Игры LoadingBay, которым PreRun сразу прописывает папку, если она лежит в библиотеке.
    // gameId из реестра лаунчера (live 18.12: Once Human = 23).
    internal static readonly (int Id, string[] Folders)[] LoadingBayGames =
    [
        (23, ["Once Human", "OnceHuman", "ONCE HUMAN"])
    ];

    // Строки PreRun для LoadingBay: путь библиотеки (setting\defaultGamePath, по умолчанию
    // C:/Loading Bay Games — на бездиске C: откатывается, и игра «пропадает») и папки
    // известных игр (game\<id>\InstallPath). Лаунчер пишет пути через «/».
    internal static IReadOnlyList<string> LoadingBayLibraryLines(
        IEnumerable<string>? roots = null, string regRoot = @"HKCU\Software\LoadingBay\LoadingBayInstaller")
    {
        // Путь, выбранный клубом осознанно (не пустой, не на системном диске, папка есть), не
        // трогаем — как у остальных лаунчеров. «tokens=2,*»: имя, тип, остальное — значение
        // (в нём бывают пробелы).
        var lines = new List<string>
        {
            "rem Point LoadingBay at the games disk (default is C:/Loading Bay Games), keep a deliberate choice.",
            "set \"LB_LIB=\"",
            "set \"LB_CUR=\"",
            // Без пайпа в find: в PATH бывает GNU find (Git). Пустые строки for /f пропускает сам,
            // skip=1 — строка с именем ветки, дальше — «имя тип значение».
            $"for /f \"skip=1 tokens=2,*\" %%a in ('reg query \"{regRoot}\\setting\" /v defaultGamePath 2^>nul') do set \"LB_CUR=%%b\"",
            // Подстановка %X:/=\% над НЕопределённой переменной ломает разбор всей строки (cmd
            // обрывает батник) — поэтому сначала goto, подстановка только над определённой.
            "if not defined LB_CUR goto :lb_find",
            "set \"LB_CURW=%LB_CUR:/=\\%\"",
            "if exist \"%LB_CURW%\\\" if /i not \"%LB_CUR:~0,2%\"==\"%SystemDrive%\" set \"LB_LIB=%LB_CURW%\"",
            ":lb_find",
            "if defined LB_LIB goto :lb_games"
        };
        lines.AddRange(LibraryLocatorLines("lb", "LB_LIB", LoadingBayLibraryFolders, roots: roots).Skip(1));
        lines.Add("set \"LB_LIBF=%LB_LIB:\\=/%\"");
        lines.Add($"reg add \"{regRoot}\\setting\" /v defaultGamePath /t REG_SZ /d \"%LB_LIBF%\" /f >nul 2>nul");
        lines.Add(":lb_games");
        lines.Add("set \"LB_LIBF=%LB_LIB:\\=/%\"");
        foreach (var (id, folders) in LoadingBayGames)
        {
            var names = string.Join(" ", folders.Select(f => $"\"{f}\""));
            var gameKey = $"{regRoot}\\game\\{id}";
            lines.Add("set \"LB_GCUR=\"");
            lines.Add($"for /f \"skip=1 tokens=2,*\" %%a in ('reg query \"{gameKey}\" /v InstallPath 2^>nul') do set \"LB_GCUR=%%b\"");
            lines.Add("set \"LB_GAME=\"");
            // Первое совпадение: ФС без учёта регистра, и «Once Human»/«ONCE HUMAN» — одна папка.
            lines.Add($"for %%g in ({names}) do if not defined LB_GAME if exist \"%LB_LIB%\\%%~g\\\" set \"LB_GAME=%%~g\"");
            lines.Add($"if not defined LB_GCUR goto :lb_g{id}");
            lines.Add("set \"LB_GCURW=%LB_GCUR:/=\\%\"");
            lines.Add("if exist \"%LB_GCURW%\\\" if /i not \"%LB_GCUR:~0,2%\"==\"%SystemDrive%\" set \"LB_GAME=\"");
            lines.Add($":lb_g{id}");
            lines.Add($"if defined LB_GAME reg add \"{gameKey}\" /v InstallPath /t REG_SZ /d \"%LB_LIBF%/%LB_GAME%\" /f >nul 2>nul");
        }

        lines.Add(":lb_done");
        return lines;
    }

    // LoadingBay — лаунчер NetEase (Once Human). Проверено живьём 18.12: Inno-установщик
    // ставит Program Files\LoadingBay (лаунчер, Qt+CEF), службу LoadingBayService в
    // Program Files\Common Files\LoadingBay (AUTO_START — линкер её регистрирует сам через
    // ServicesPreRun), при первом запуске — ProgramData\LoadingBayService и
    // %LOCALAPPDATA%\LoadingBay. Настройки и пути игр — HKCU\Software\LoadingBay.
    private static bool AddLoadingBayRules(AppProfile profile, IReadOnlyCollection<string> paths, string portableRoot, Action<string> log)
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var exe = FindNamedExe(profile, paths, "LoadingBayLauncher.exe", [Path.Combine(programFiles, "LoadingBay")]);
        if (string.IsNullOrWhiteSpace(exe))
        {
            return false;
        }

        var launcherDir = Path.GetDirectoryName(exe)!;
        AddKnownDirectoryLink(profile, launcherDir, log);
        foreach (var dir in new[]
                 {
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles), "LoadingBay"),
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "LoadingBayService"),
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LoadingBay")
                 })
        {
            if (Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any())
            {
                AddKnownDirectoryLink(profile, dir, log);
            }
        }

        if (!profile.AllBatches().Any())
        {
            profile.Batches.Add(new BatchRule
            {
                Name = string.IsNullOrWhiteSpace(profile.Name) ? "LoadingBay" : profile.Name,
                Path = @"{portableRoot}\Run.bat",
                TargetExe = exe,
                Arguments = "%*",
                WorkingDirectory = launcherDir
            });
        }

        UpsertPreRunBlock(portableRoot, "Game library", LoadingBayLibraryLines(), log);
        log("LoadingBay: лаунчер + служба (Common Files) + данные, PreRun направляет библиотеку игр на игровой диск.");
        return true;
    }

    private static bool IsGaijin(AppProfile profile, IEnumerable<string> paths)
    {
        return MatchesAppName(profile.Name, "War Thunder", "WarThunder", "Gaijin")
            || paths.Any(path => HasPathSegment(path, "WarThunder") || HasPathSegment(path, "War Thunder"));
    }

    // War Thunder (Gaijin). Проверено живьём 18.12: установщик кладёт лаунчер в
    // %LOCALAPPDATA%\WarThunder, и ЭТА ЖЕ папка — папка игры (launcher.exe сразу начинает
    // качать ~25 ГБ туда же). Настройки и сейвы — Documents\My Games\WarThunder, кэш загрузок —
    // ProgramData\WarThunder и ProgramData\Gaijin. Если клуб поставил игру на игровой диск
    // (D:\OnlineGames\War Thunder) — её не трогаем, переносим только настройки.
    private static bool AddGaijinRules(AppProfile profile, IReadOnlyCollection<string> paths, Action<string> log)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var exe = FindNamedExe(profile, paths, "launcher.exe", [Path.Combine(local, "WarThunder")]);
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(Path.Combine(Path.GetDirectoryName(exe)!, "gaijin_downloader.exe")))
        {
            return false;
        }

        var gameDir = Path.GetDirectoryName(exe)!;
        var systemDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        if (gameDir.StartsWith(systemDrive, StringComparison.OrdinalIgnoreCase))
        {
            AddKnownDirectoryLink(profile, gameDir, log);
        }
        else
        {
            log($"War Thunder: игра уже на игровом диске ({gameDir}) — в пакет идут только настройки.");
        }

        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        foreach (var dir in new[]
                 {
                     Path.Combine(programData, "WarThunder"),
                     Path.Combine(programData, "Gaijin"),
                     Path.Combine(local, "Gaijin"),
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "My Games", "WarThunder")
                 })
        {
            // Пустую папку не линкуем: ссылка в пустую папку пакета — ошибка проверки, а лаунчер
            // создаст её сам (живой случай 18.12: ProgramData\WarThunder 0 Б).
            if (Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any())
            {
                AddKnownDirectoryLink(profile, dir, log);
            }
        }

        if (!profile.AllBatches().Any())
        {
            profile.Batches.Add(new BatchRule
            {
                Name = string.IsNullOrWhiteSpace(profile.Name) ? "War Thunder" : profile.Name,
                Path = @"{portableRoot}\Run.bat",
                TargetExe = exe,
                Arguments = "%*",
                WorkingDirectory = gameDir
            });
        }

        log("War Thunder: лаунчер/игра + настройки (My Games), кэш загрузок (ProgramData).");
        return true;
    }

    private static bool IsMinecraftLauncher(AppProfile profile, IEnumerable<string> paths)
    {
        // TLauncher живёт в той же .minecraft, но это другой лаунчер: официальный по умолчанию
        // из Program Files (x86) ему в пакет тащить нельзя.
        if (MatchesAppName(profile.Name, "TLauncher") || paths.Any(path => path.Contains("TLauncher", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return MatchesAppName(profile.Name, "Minecraft")
            || paths.Any(path => HasPathSegment(path, "Minecraft Launcher"));
    }

    // Официальный Minecraft Launcher (MSI, не Store-версия). Проверено живьём 18.12: сам лаунчер —
    // Program Files (x86)\Minecraft Launcher, а ВСЁ остальное — игра, версии, профили, вход,
    // путь к игре (launcher_profiles.json → gameDir) — в %APPDATA%\.minecraft, которая появляется
    // при первом запуске. Без неё на чистом ПК лаунчер «как новый» и игру качает заново.
    private static bool AddMinecraftRules(AppProfile profile, IReadOnlyCollection<string> paths, Action<string> log)
    {
        var x86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var exe = FindNamedExe(profile, paths, "MinecraftLauncher.exe", [Path.Combine(x86, "Minecraft Launcher")]);
        if (string.IsNullOrWhiteSpace(exe))
        {
            return false;
        }

        var launcherDir = Path.GetDirectoryName(exe)!;
        AddKnownDirectoryLink(profile, launcherDir, log);
        var gameData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft");
        Directory.CreateDirectory(gameData);   // ещё не запускали — первая же игра ляжет в пакет
        AddKnownDirectoryLink(profile, gameData, log);
        // launcher_settings.json → productLibraryDir = %LOCALAPPDATA%\Mojang\products: туда лаунчер
        // качает сами продукты (Java Edition, рантайм). Вне пакета — на бездиске качал бы заново
        // после каждой перезагрузки (live 18.12: путь записан, папка ещё не создана).
        var products = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Mojang");
        Directory.CreateDirectory(products);
        AddKnownDirectoryLink(profile, products, log);

        if (!profile.AllBatches().Any())
        {
            profile.Batches.Add(new BatchRule
            {
                Name = string.IsNullOrWhiteSpace(profile.Name) ? "Minecraft" : profile.Name,
                Path = @"{portableRoot}\Run.bat",
                TargetExe = exe,
                Arguments = "%*",
                WorkingDirectory = launcherDir
            });
        }

        log("Minecraft: лаунчер + %APPDATA%\\.minecraft (игра, профили, вход). TLauncher живёт в той же .minecraft — двум пакетам её не делить.");
        return true;
    }

    private static bool IsMajestic(AppProfile profile, IEnumerable<string> paths)
    {
        return MatchesAppName(profile.Name, "Majestic")
            || paths.Any(path => HasPathSegment(path, "MajesticLauncher") || HasPathSegment(path, "majestic-launcher"));
    }

    // Majestic RP (Electron, GTA V RP). Проверено живьём 18.12:
    //  • бинари — %LOCALAPPDATA%\MajesticLauncher (NSIS per-user);
    //  • настройки и вход — %APPDATA%\majestic-launcher (prefs.latest.json: gtaPath, gtaPlatform),
    //    папка появляется при ПЕРВОМ запуске — без неё на чистом ПК лаунчер «новый»;
    //  • HKCU\Software\MAJESTIC-LAUNCHER — мелочи установщика;
    //  • игру ищет сам по реестру Rockstar/Steam/Epic → перед запуском прописываем найденную
    //    на игровом диске GTA V (GtaLocatorLines).
    private static bool AddMajesticRules(AppProfile profile, IReadOnlyCollection<string> paths, string portableRoot, Action<string> log)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var binaries = Path.Combine(local, "MajesticLauncher");
        var exe = Path.Combine(binaries, "Majestic Launcher.exe");
        if (!File.Exists(exe))
        {
            return false;
        }

        AddKnownDirectoryLink(profile, binaries, log);
        var settings = Path.Combine(roaming, "majestic-launcher");
        Directory.CreateDirectory(settings);   // ещё не запускали — пусть первая же настройка ляжет в пакет
        AddKnownDirectoryLink(profile, settings, log);

        if (!profile.AllBatches().Any())
        {
            profile.Batches.Add(new BatchRule
            {
                Name = string.IsNullOrWhiteSpace(profile.Name) ? "Majestic" : profile.Name,
                Path = @"{portableRoot}\Run.bat",
                TargetExe = exe,
                Arguments = "%*",
                WorkingDirectory = binaries
            });
        }

        UpsertPreRunBlock(portableRoot, "GTA V", GtaLocatorLines(), log);
        log("Majestic: бинари + настройки (%APPDATA%\\majestic-launcher), GTA V на игровом диске прописывается в реестр Rockstar перед запуском.");
        return true;
    }

    private static bool AddBlueStacksRules(AppProfile profile, IReadOnlyCollection<string> paths, string portableRoot, Action<string> log)
    {
        var programFiles = FindBlueStacksProgramFiles(profile, paths);
        if (string.IsNullOrWhiteSpace(programFiles))
        {
            return false;
        }

        var player = Path.Combine(programFiles, "HD-Player.exe");
        if (!File.Exists(player))
        {
            return false;
        }

        var instance = DetectBlueStacksInstance(profile, paths) ?? "Nougat32";
        // Имя инстанса берётся из bluestacks.conf (внешний файл) и идёт в Run.bat
        // как аргумент — оставляем только безопасные символы, без cmd-метасимволов.
        instance = Regex.Replace(instance, "[^A-Za-z0-9_.-]", "");
        if (string.IsNullOrEmpty(instance))
        {
            instance = "Nougat32";
        }
        // Имя инстанса НЕ замораживаем в Run.bat: BlueStacks переименовывает инстансы при
        // обновлении образа Android (Nougat32 → Rvc64), а оператор может создать свой. Пакет,
        // собранный полгода назад, запускал несуществующий инстанс. Поэтому Run.bat берёт имя
        // из %BS_INSTANCE%, которое PortablePreRun.bat вычисляет по факту перед каждым запуском.
        profile.Batches.Add(new BatchRule
        {
            Name = "BlueStacks",
            Path = @"{portableRoot}\Run.bat",
            TargetExe = player,
            Arguments = "--instance %BS_INSTANCE% %*",
            WorkingDirectory = programFiles
        });

        var multiInstance = Path.Combine(programFiles, "HD-MultiInstanceManager.exe");
        if (File.Exists(multiInstance))
        {
            profile.Batches.Add(new BatchRule
            {
                Name = "BlueStacks Multi-Instance",
                Path = @"{portableRoot}\.portable\Tools\MultiInstanceManager.bat",
                TargetExe = multiInstance,
                Arguments = "%*",
                WorkingDirectory = programFiles
            });
        }

        WriteBlueStacksPreRun(portableRoot, instance, log);
        log($"BlueStacks: запуск через HD-Player.exe, инстанс определяется перед стартом (сейчас — {instance}).");
        return true;
    }

    private static bool AddRsiLauncherRules(AppProfile profile, IReadOnlyCollection<string> paths, string portableRoot, Action<string> log)
    {
        var launcher = FindRsiLauncher(profile, paths);
        if (string.IsNullOrWhiteSpace(launcher))
        {
            return false;
        }

        var programRoot = FindRsiProgramRoot(launcher);
        RemoveChildLinks(profile, programRoot, log);
        AddKnownDirectoryLink(profile, programRoot, log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "rsilauncher"), log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "rsilauncher"), log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "rsilauncher-updater"), log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Roberts Space Industries"), log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roberts Space Industries"), log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Roberts Space Industries"), log);

        profile.Batches.Add(new BatchRule
        {
            Name = "RSI Launcher",
            Path = @"{portableRoot}\Run.bat",
            TargetExe = launcher,
            Arguments = "%*",
            WorkingDirectory = Path.GetDirectoryName(launcher) ?? programRoot
        });

        log("RSI Launcher: добавлены типовые ссылки Program Files/AppData и запуск через Run.bat.");
        return true;
    }

    private static void RemoveChildLinks(AppProfile profile, string parentPath, Action<string> log)
    {
        if (string.IsNullOrWhiteSpace(parentPath))
        {
            return;
        }

        var parent = Path.GetFullPath(parentPath).TrimEnd('\\');
        var removed = profile.Links.RemoveAll(link =>
        {
            var source = Path.GetFullPath(PathTokens.Expand(link.Source, profile)).TrimEnd('\\');
            return source.StartsWith(parent + "\\", StringComparison.OrdinalIgnoreCase);
        });

        if (removed > 0)
        {
            log($"Удалены перекрывающиеся дочерние ссылки: {removed}");
        }
    }

    private static bool AddRageMpRules(AppProfile profile, IReadOnlyCollection<string> paths, string portableRoot, Action<string> log)
    {
        var launcher = FindRageMpLauncher(profile, paths);
        if (string.IsNullOrWhiteSpace(launcher))
        {
            return false;
        }

        var rageRoot = Path.GetDirectoryName(launcher) ?? @"C:\RAGEMP";
        AddCustomDirectoryLink(profile, rageRoot, @"{portableRoot}\RAGEMP", log);

        // Сетевая папка ресурсов RAGE MP по умолчанию (\\SERVER\RAGEMP);
        // NormalizeShareRoot приводит пустое значение к этому дефолту.
        var shareRoot = NormalizeShareRoot("");

        WriteRageMpPreRun(portableRoot, shareRoot, log);
        profile.Batches.Add(new BatchRule
        {
            Name = "RAGE Multiplayer",
            Path = @"{portableRoot}\Run.bat",
            TargetExe = launcher,
            Arguments = "%*",
            WorkingDirectory = rageRoot
        });

        log($"RAGE MP: client_resources будут перенаправляться в сетевую папку {shareRoot}.");
        return true;
    }

    private static bool AddSteamRules(AppProfile profile, IReadOnlyCollection<string> paths, Action<string> log)
    {
        var steamExe = FindNamedExe(profile, paths, "steam.exe",
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Steam")
        ]);

        if (string.IsNullOrWhiteSpace(steamExe))
        {
            return false;
        }

        var steamRoot = Path.GetDirectoryName(steamExe) ?? "";
        AddKnownDirectoryLink(profile, steamRoot, log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Steam"), log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Steam"), log);

        profile.Batches.Add(new BatchRule
        {
            Name = "Steam",
            Path = @"{portableRoot}\Run.bat",
            TargetExe = steamExe,
            Arguments = "%*",
            WorkingDirectory = steamRoot
        });

        log("Steam: добавлены типовые ссылки и запуск через Run.bat.");
        return true;
    }

    private static bool AddRiotRules(AppProfile profile, IReadOnlyCollection<string> paths, Action<string> log)
    {
        var riotExe = FindNamedExe(profile, paths, "RiotClientServices.exe",
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Riot Games"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Riot Games"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Riot Games")
        ]);

        if (string.IsNullOrWhiteSpace(riotExe))
        {
            return false;
        }

        var riotRoot = FindParentDirectoryNamed(riotExe, "Riot Games") ?? Path.GetDirectoryName(riotExe) ?? "";
        AddKnownDirectoryLink(profile, riotRoot, log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Riot Games"), log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Riot Games"), log);

        var args = profile.Name.Contains("Valorant", StringComparison.OrdinalIgnoreCase)
            ? "--launch-product=valorant --launch-patchline=live %*"
            : "%*";

        profile.Batches.Add(new BatchRule
        {
            Name = "Riot Client",
            Path = @"{portableRoot}\Run.bat",
            TargetExe = riotExe,
            Arguments = args,
            WorkingDirectory = Path.GetDirectoryName(riotExe) ?? riotRoot
        });

        log("Riot Client: добавлены ссылки ProgramData/AppData и запуск через Run.bat.");
        return true;
    }

    private static bool AddFaceitRules(AppProfile profile, IReadOnlyCollection<string> paths, Action<string> log)
    {
        var faceitClient = FindNamedExe(profile, paths, "faceitclient.exe",
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "FACEIT AC"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "FACEIT AC")
        ]);

        if (string.IsNullOrWhiteSpace(faceitClient))
        {
            return false;
        }

        var faceitRoot = Path.GetDirectoryName(faceitClient) ?? "";
        AddKnownDirectoryLink(profile, faceitRoot, log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "FACEIT"), log);
        AddKnownDirectoryLink(profile, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FACEIT"), log);

        profile.Batches.Add(new BatchRule
        {
            Name = "FACEIT",
            Path = @"{portableRoot}\Run.bat",
            TargetExe = faceitClient,
            Arguments = "%*",
            WorkingDirectory = faceitRoot
        });

        log("FACEIT: добавлена служба FACEITService и запуск faceitclient.exe через Run.bat.");
        return true;
    }

    internal static void WriteBlueStacksPreRun(string portableRoot, string fallbackInstance, Action<string> log)
    {
        Directory.CreateDirectory(Path.Combine(portableRoot, ConfigStore.PortableDirectoryName));

        var scriptPath = Path.Combine(portableRoot, ConfigStore.PortableDirectoryName, "BlueStacksPreRun.ps1");
        var script = """
$ErrorActionPreference = 'SilentlyContinue'

$conf = Join-Path $env:ProgramData 'BlueStacks_nxt\bluestacks.conf'
$text = $null
if (Test-Path -LiteralPath $conf) {
    # try/catch обязателен: $ErrorActionPreference = 'SilentlyContinue' глушит и ошибки
    # .NET-методов. Без него занятый (запущенным BlueStacks) или недоступный по правам conf
    # давал $text = $null, обработка ниже превращала его в огрызок из одних наших ключей,
    # и запись СТИРАЛА настройки клиента — список инстансов, RAM, разрешение.
    try { $text = [IO.File]::ReadAllText($conf) } catch { $text = $null }
}

if (-not [string]::IsNullOrWhiteSpace($text)) {
    $settings = [ordered]@{
        'bst.launch_store_on_boot' = '0'
        'bst.enable_boot_banner' = '0'
        'bst.feature.show_boot_banner_preference' = '0'
        'bst.feature.show_gp_ads' = '0'
        'bst.feature.show_sdk_gp_popup' = '0'
        'bst.feature.programmatic_ads' = '0'
        'bst.feature.show_programmatic_ads_preference' = '0'
        'bst.enable_programmatic_ads' = '0'
        'bst.feature.show_ai_highlights' = '0'
        'bst.enable_ai_highlights' = '0'
        'bst.feature.nowgg_cloud_upload_enabled' = '0'
        'bst.enable_discord_integration' = '0'
        'bst.create_desktop_shortcuts' = '0'
        'bst.enable_bsx_app_shortcuts' = '0'
        'bst.feature.nowgg_login_popup' = '0'
        'bst.do_not_show_link_account_popup' = '1'
        'bst.feature.enable_mobile_notification' = '0'
        'bst.feature.send_notification_stats' = '0'
        'bst.feature.send_internal_notification_stats' = '0'
    }

    foreach ($entry in $settings.GetEnumerator()) {
        $line = "$($entry.Key)=`"$($entry.Value)`""
        $pattern = "(?m)^$([regex]::Escape($entry.Key))=`"[^`"]*`""
        if ($text -match $pattern) {
            $text = [regex]::Replace($text, $pattern, $line)
        } else {
            $text = $text.TrimEnd("`r", "`n") + "`r`n" + $line + "`r`n"
        }
    }

    # Звук Android при нажатии — выключаем во всех инстансах.
    $text = [regex]::Replace($text, '(?m)^(bst\.instance\.[^.]+\.android_sound_while_tapping)="[^"]*"', '$1="0"')

    $utf8NoBom = New-Object Text.UTF8Encoding($false)
    [IO.File]::WriteAllText($conf, $text, $utf8NoBom)
}

# Авто-очистка логов и временных файлов BlueStacks (инстансы и игры НЕ трогаем).
$cleanTargets = @(
    (Join-Path $env:ProgramData 'BlueStacks_nxt\Logs'),
    (Join-Path $env:LOCALAPPDATA 'BlueStacks_nxt\Logs'),
    (Join-Path $env:ProgramData 'BlueStacks_nxt\Engine\Logs')
)
foreach ($t in $cleanTargets) {
    if (Test-Path -LiteralPath $t) {
        Get-ChildItem -LiteralPath $t -Force -ErrorAction SilentlyContinue |
            Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    }
}
Get-ChildItem -LiteralPath $env:TEMP -Filter 'BlueStacks*' -Force -ErrorAction SilentlyContinue |
    Remove-Item -Recurse -Force -ErrorAction SilentlyContinue

# --- Актуальное имя инстанса для Run.bat ---------------------------------
# BlueStacks переименовывает инстансы при смене образа Android (Nougat32 -> Rvc64),
# и оператор может создать свой. Имя, вмороженное при сборке, через полгода
# указывает в пустоту, поэтому выбираем инстанс заново перед каждым запуском.
function Get-BsScore([string]$name) {
    $n = $name.ToLowerInvariant()
    $s = 50
    if     ($n -like '*tiramisu*') { $s = 130 }   # Android 13
    elseif ($n -like '*rvc*')      { $s = 110 }   # Android 11
    elseif ($n -like '*pie*')      { $s = 90  }   # Android 9
    elseif ($n -like '*nougat*')   { $s = 70  }   # Android 7
    if ($n -like '*64*') { $s += 5 }              # 64-бит: нужен современным играм
    return $s
}

# Основной образ (не клон) — им BlueStacks стартует по умолчанию.
$primary = @()
if (Test-Path -LiteralPath $conf) {
    $m = [regex]::Match([IO.File]::ReadAllText($conf), 'bst\.installed_images="([^"]+)"')
    if ($m.Success) {
        $primary = $m.Groups[1].Value -split '[,;]' | ForEach-Object { $_.Trim() } | Where-Object { $_ }
    }
}

# Берём только инстансы с реальным диском — папка без .bstk/Data.vhdx не запустится.
$found = @()
$engine = Join-Path $env:ProgramData 'BlueStacks_nxt\Engine'
if (Test-Path -LiteralPath $engine) {
    foreach ($d in Get-ChildItem -LiteralPath $engine -Directory -ErrorAction SilentlyContinue) {
        if ((Test-Path -LiteralPath (Join-Path $d.FullName ($d.Name + '.bstk'))) -or
            (Test-Path -LiteralPath (Join-Path $d.FullName 'Data.vhdx'))) { $found += $d.Name }
    }
}

$pick = $found |
    Sort-Object -Descending `
        @{ Expression = { if ($primary -contains $_) { 1 } else { 0 } } },
        @{ Expression = { Get-BsScore $_ } } |
    Select-Object -First 1

if (-not $pick) { $pick = '__FALLBACK_INSTANCE__' }
# Имя уходит в командную строку Run.bat — оставляем только безопасные символы.
$pick = ($pick -replace '[^A-Za-z0-9_.-]', '')
if ($pick) {
    [IO.File]::WriteAllText((Join-Path $PSScriptRoot 'bluestacks-instance.txt'), $pick,
        (New-Object Text.ASCIIEncoding))
}
""";
        script = script.Replace("__FALLBACK_INSTANCE__", fallbackInstance);
        File.WriteAllText(scriptPath, script, new UTF8Encoding(false));

        var toolsRoot = Path.Combine(portableRoot, ConfigStore.PortableDirectoryName, "Tools");
        Directory.CreateDirectory(toolsRoot);

        var preRunPath = Path.Combine(portableRoot, ConfigStore.PortableDirectoryName, "PortablePreRun.bat");
        // setlocal здесь НЕЛЬЗЯ: BS_INSTANCE должна пережить возврат в Run.bat и дожить
        // до строки запуска HD-Player.exe.
        // Движок BlueStacks на ЭТОМ ПК (2026-12-12, живой тест «перенос на чистый ПК»).
        // Установщик регистрирует COM-классы движка (BstkSVC — это VirtualBox: 5 CLSID,
        // TypeLib, 224 Interface) и службу-драйвер BlueStacksDrv_nxt. В пакет это не попадает,
        // а импорт reg-ветки службы не помогает: Windows видит службу, созданную через реестр,
        // только после перезагрузки — а на бездисковом ПК перезагрузка откатывает реестр. Итог на
        // чужом ПК: «Упс! BlueStacks не смог запуститься». Регистрируем сами, если чего-то нет.
        // Именно batch, а не PowerShell: без этого шага BlueStacks не стартует вообще, а
        // PowerShell на клубных ПК бывает заблокирован политикой.
        var batch = """
@echo off
set "BS_DIR=%ProgramFiles%\BlueStacks_nxt"
if not exist "%BS_DIR%\HD-Player.exe" goto :bs_engine_done
reg query "HKLM\SOFTWARE\Classes\CLSID\{B584BAC7-D01F-49CF-A766-EB4C90CD3134}\LocalServer32" >nul 2>nul && goto :bs_com_ok
echo [пакет] Регистрирую движок BlueStacks на этом ПК...
"%BS_DIR%\BstkSVC.exe" /RegServer >nul 2>nul
regsvr32 /s "%BS_DIR%\BstkC.dll"
regsvr32 /s "%BS_DIR%\BstkProxyStub.dll"
:bs_com_ok
sc query BlueStacksDrv_nxt >nul 2>nul && goto :bs_drv_ok
echo [пакет] Ставлю драйвер BlueStacks на этом ПК...
sc create BlueStacksDrv_nxt type= kernel start= auto error= normal binPath= "%BS_DIR%\BstkDrv_nxt.sys" DisplayName= "BlueStacks Hypervisor_nxt" >nul 2>nul
:bs_drv_ok
sc start BlueStacksDrv_nxt >nul 2>nul
:bs_engine_done
if exist "%~dp0BlueStacksPreRun.ps1" powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0BlueStacksPreRun.ps1" >nul 2>nul
set "BS_INSTANCE=__FALLBACK_INSTANCE__"
rem Значение уходит в строку запуска Run.bat ВНЕ кавычек, поэтому проверяем его здесь, на
rem стороне чтения: фильтр внутри PowerShell-скрипта не спасает, если файл подменили или
rem скрипт вообще не отработал (PowerShell заблокирован политикой, снесён антивирусом).
rem findstr отбирает только строку из безопасных символов ДО того, как она попадёт в set.
if exist "%~dp0bluestacks-instance.txt" for /f "tokens=* delims=" %%i in ('findstr /R /C:"^[A-Za-z0-9_.-][A-Za-z0-9_.-]*$" "%~dp0bluestacks-instance.txt"') do set "BS_INSTANCE=%%i"
exit /b 0
""";
        batch = batch.Replace("__FALLBACK_INSTANCE__", fallbackInstance);
        File.WriteAllText(preRunPath, batch, new UTF8Encoding(false));
        log("BlueStacks: PortablePreRun.bat отключает старт магазина и баннеры и подбирает живой инстанс перед запуском.");
    }

    private static void WriteRageMpPreRun(string portableRoot, string shareRoot, Action<string> log)
    {
        Directory.CreateDirectory(Path.Combine(portableRoot, ConfigStore.PortableDirectoryName));
        Directory.CreateDirectory(Path.Combine(portableRoot, ConfigStore.PortableDirectoryName, "Logs"));

        shareRoot = NormalizeShareRoot(shareRoot);
        var preRunPath = Path.Combine(portableRoot, ConfigStore.PortableDirectoryName, "PortablePreRun.bat");
        var gtaLocatorBlock = string.Join("\r\n", GtaLocatorLines());
        var batch = $$"""
@echo off
setlocal EnableExtensions
set "RAGE_SHARE={{shareRoot}}"
set "gtasteam=D:\Steam\steamapps\common\Grand Theft Auto V"
set "gtaepic=D:\OnlineGames\GTAV"
set "gtarockstar=D:\OnlineGames\Grand Theft Auto V"
set "_share_no_slashes=%RAGE_SHARE:~2%"
for /f "tokens=1 delims=\" %%s in ("%_share_no_slashes%") do set "RAGE_SERVER=%%s"

if not defined PORTABLE_ROOT for %%d in ("%~dp0..") do set "PORTABLE_ROOT=%%~fd\"
set "RAGE_ROOT=%PORTABLE_ROOT%RAGEMP"
if not exist "%RAGE_ROOT%\updater.exe" set "RAGE_ROOT=%PORTABLE_ROOT%"
set "LOCAL_RES=%RAGE_ROOT%\client_resources"
set "RESOURCE_MODE=shared"

if /I "%RAGEMP_RESOURCE_MODE%"=="pc" set "RESOURCE_MODE=pc"
for %%a in (%*) do (
  if /I "%%~a"=="-pcresources" set "RESOURCE_MODE=pc"
  if /I "%%~a"=="-sharedresources" set "RESOURCE_MODE=shared"
)

rem SID пользователя: wmic на актуальных Windows 11 удалён (ошибка тонула в 2>nul,
rem и reg add в HKEY_USERS тихо не выполнялся). whoami встроен везде; csv — одна
rem строка "user","SID", запятая в имени пользователя Windows невозможна.
set "sid="
for /f "tokens=2 delims=," %%i in ('whoami /user /fo csv /nh 2^>nul') do set "sid=%%~i"

set "gamepath="
for %%a in (%*) do (
  if /I "%%~a"=="-steam" set "gamepath=%gtasteam%"
  if /I "%%~a"=="-epic" set "gamepath=%gtaepic%"
  if /I "%%~a"=="-rockstar" set "gamepath=%gtarockstar%"
)
if not defined gamepath if exist "%gtasteam%\GTA5.exe" set "gamepath=%gtasteam%"
if not defined gamepath if exist "%gtaepic%\GTA5.exe" set "gamepath=%gtaepic%"
if not defined gamepath if exist "%gtarockstar%\GTA5.exe" set "gamepath=%gtarockstar%"
{{gtaLocatorBlock}}
if not defined gamepath if defined GTA_DIR set "gamepath=%GTA_DIR%"

if defined gamepath (
  reg add "HKCU\SOFTWARE\RAGE-MP" /v game_v_path /t REG_SZ /d "%gamepath%" /f >nul 2>nul
  if defined sid reg add "HKEY_USERS\%sid%\SOFTWARE\RAGE-MP" /v game_v_path /t REG_SZ /d "%gamepath%" /f >nul 2>nul
)

if /I "%RESOURCE_MODE%"=="pc" (
  set "RESOURCE_TARGET=%RAGE_SHARE%\%COMPUTERNAME%\client_resources"
) else (
  set "RESOURCE_TARGET=%RAGE_SHARE%\client_resources"
)

ping -n 1 -w 700 "%RAGE_SERVER%" >nul 2>nul
if errorlevel 1 (
  if not exist "%PORTABLE_ROOT%.portable\Logs" mkdir "%PORTABLE_ROOT%.portable\Logs" >nul 2>nul
  echo [%date% %time%] RAGE MP server not reachable: %RAGE_SERVER%>>"%PORTABLE_ROOT%.portable\Logs\RAGEMP.log"
  exit /b 0
)

if not exist "%RAGE_SHARE%\" (
  if not exist "%PORTABLE_ROOT%.portable\Logs" mkdir "%PORTABLE_ROOT%.portable\Logs" >nul 2>nul
  echo [%date% %time%] RAGE MP share not available: %RAGE_SHARE%>>"%PORTABLE_ROOT%.portable\Logs\RAGEMP.log"
  exit /b 0
)

if not exist "%RESOURCE_TARGET%" mkdir "%RESOURCE_TARGET%" >nul 2>nul
if not exist "%RESOURCE_TARGET%\" (
  echo [%date% %time%] Cannot create resource target: %RESOURCE_TARGET%>>"%PORTABLE_ROOT%.portable\Logs\RAGEMP.log"
  exit /b 0
)

if exist "%LOCAL_RES%" (
  fsutil reparsepoint query "%LOCAL_RES%" >nul 2>nul
  if errorlevel 1 (
    robocopy "%LOCAL_RES%" "%RESOURCE_TARGET%" /E /XO /XJ /R:1 /W:1 >nul
    if not errorlevel 8 rmdir /S /Q "%LOCAL_RES%" >nul 2>nul
  ) else (
    rmdir "%LOCAL_RES%" >nul 2>nul
  )
)

mklink /D "%LOCAL_RES%" "%RESOURCE_TARGET%" >nul 2>nul
exit /b 0
""";

        File.WriteAllText(preRunPath, batch, new UTF8Encoding(false));
        log($"RAGE MP: добавлен pre-run для game_v_path и client_resources -> {shareRoot}.");
    }

    private static bool IsBlueStacks(AppProfile profile, IEnumerable<string> paths)
    {
        return profile.Name.Contains("BlueStacks", StringComparison.OrdinalIgnoreCase)
            || paths.Any(path => path.Contains("BlueStacks", StringComparison.OrdinalIgnoreCase))
            || profile.Links.Any(link => link.Source.Contains("BlueStacks", StringComparison.OrdinalIgnoreCase) ||
                                         link.Target.Contains("BlueStacks", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsRsiLauncher(AppProfile profile, IEnumerable<string> paths)
    {
        return profile.Name.Contains("RSI", StringComparison.OrdinalIgnoreCase)
            || profile.Name.Contains("Roberts Space Industries", StringComparison.OrdinalIgnoreCase)
            || profile.Name.Contains("Star Citizen", StringComparison.OrdinalIgnoreCase)
            || paths.Any(path => path.Contains("RSI Launcher", StringComparison.OrdinalIgnoreCase) ||
                                 path.Contains("Roberts Space Industries", StringComparison.OrdinalIgnoreCase) ||
                                 path.Contains("StarCitizen", StringComparison.OrdinalIgnoreCase))
            || profile.Links.Any(link => link.Source.Contains("RSI Launcher", StringComparison.OrdinalIgnoreCase) ||
                                         link.Source.Contains("Roberts Space Industries", StringComparison.OrdinalIgnoreCase) ||
                                         link.Target.Contains("RSI Launcher", StringComparison.OrdinalIgnoreCase) ||
                                         link.Target.Contains("Roberts Space Industries", StringComparison.OrdinalIgnoreCase));
    }

    // ВНИМАНИЕ: сверка по имени — только по ЦЕЛОМУ слову. Подстрочный Contains("RAGE")
    // срабатывал на «Storage Wars», «Garage», «Average»: спец-правило считало себя
    // подтверждённым, находило РЕАЛЬНУЮ установку RAGE MP на машине и уносило её целиком
    // в пакет чужой игры (плюс подменяло Run.bat на её updater.exe). По путям — сегмент,
    // а не подстрока (как в IsSteam/IsEpic через HasPathSegment).
    // Лаунчер Arizona Games — он же лаунчер Родины: сайт rodina-rp.com отдаёт тот же файл,
    // а проект выбирается уже внутри окна. Разобрано на живой установке 2026-08-30.
    private static bool IsArizonaLauncher(AppProfile profile, IEnumerable<string> paths)
    {
        return MatchesAppName(profile.Name, "Rodina", "Родина", "Arizona")
            || paths.Any(path => HasPathSegment(path, "Arizona Games Launcher")
                                 || HasPathSegment(path, "arizona-launcher")
                                 || HasPathSegment(path, "arizona-launcher-updater"))
            || profile.Links.Any(link => HasPathSegment(link.Source, "arizona-launcher")
                                         || HasPathSegment(link.Source, "Arizona Games Launcher"));
    }

    // Что в этом лаунчере важно и неочевидно:
    //
    // 1. Сам он — electron-builder в %LOCALAPPDATA%\Programs: junction на его папку смертелен
    //    (автообновление сносит её целиком). Это решает общее правило self-update, здесь мы
    //    только следим, чтобы внутрь неё не уехала ссылка.
    // 2. КЛИЕНТ ИГРЫ он качает В СВОЮ папку `bin\<проект>` — 11 ГБ на СИСТЕМНОМ диске, — а
    //    затем распаковывает в игровую папку (`gamePath` из settings.json). После распаковки
    //    кэш не нужен: проверено опытом — папку спрятали, лаунчер показал «100% Готово к
    //    игре» и перекачку не начал. В пакет его тащить нельзя: это 11 ГБ мусора.
    // 3. Всё, что реально нужно портаблу, лежит в конфиге: аккаунт, автологин и ПУТЬ К ИГРЕ.
    //    Поэтому пакет выходит крошечным (~250 МБ), а сама игра живёт на игровом диске и
    //    откат образа её не трогает.
    private static bool AddArizonaLauncherRules(AppProfile profile, IReadOnlyCollection<string> paths, string portableRoot, Action<string> log)
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var config = Path.Combine(appData, "arizona-launcher");

        if (!Directory.Exists(config) && !paths.Any(p => HasPathSegment(p, "Arizona Games Launcher")))
        {
            return false;
        }

        AddKnownDirectoryLink(profile, config, log);
        AddKnownDirectoryLink(profile, Path.Combine(localAppData, "arizona-launcher-updater"), log);

        // Бинари лаунчера — ТОЖЕ в пакет, вопреки общему правилу про self-update Electron.
        //
        // Общее правило исключает такие папки: апдейтер сносит их через ссылку и стирает
        // данные внутри пакета. Но для клуба это означало «перенёс пакет — а он не
        // работает, ставь лаунчер руками на каждой машине», то есть не портабл вовсе.
        // Проверено на живой установке: лаунчер запускается через junction нормально, а
        // если обновление и снесёт саму ссылку — данные останутся в пакете, и Run.bat
        // пересоздаст её при следующем запуске (для того самолечение и есть).
        // Худшее, что случится при обновлении, — новые бинари лягут в пакет, что и нужно.
        var binaries = Path.Combine(localAppData, "Programs", "Arizona Games Launcher");
        if (Directory.Exists(binaries) || IsReparsePoint(binaries))
        {
            AddKnownDirectoryLink(profile, binaries, log);
        }

        // Кэш распаковки внутри папки лаунчера: 11 ГБ, после установки не нужен.
        var binCache = Path.Combine(localAppData, "Programs", "Arizona Games Launcher", "bin");
        RemoveChildLinks(profile, binCache, log);
        profile.Links = profile.Links
            .Where(link => !HasPathSegment(link.Source, "bin")
                           || !HasPathSegment(link.Source, "Arizona Games Launcher"))
            .ToList();

        // Спец-профиль ОБЯЗАН задать запуск сам: как только он сработал, общий поиск
        // запускателя выключается («Запускатель задан спец-профилем»). Без этой строки
        // пакет собирался с ссылками, но БЕЗ Run.bat — то есть не запускался вовсе, а при
        // пересборке batch-файл молча не обновлялся (Batches: 0).
        var launcherExe = Path.Combine(binaries, "Arizona Games Launcher.exe");
        if (File.Exists(launcherExe) && !profile.AllBatches().Any())
        {
            profile.Batches.Add(new BatchRule
            {
                Name = string.IsNullOrWhiteSpace(profile.Name) ? "Arizona" : profile.Name,
                Path = @"{portableRoot}\Run.bat",
                TargetExe = launcherExe,
                Arguments = "%*",
                WorkingDirectory = binaries
            });
        }

        // САМА ИГРА — тоже в пакет. Линкер существует ради готового переносного проекта:
        // «взял папку — там всё». Пока клиент лежал снаружи (D:\Games\<игра>), пакет был
        // половиной дела: его надо было помнить, копировать отдельно и следить, чтобы буква
        // диска совпала. Путь берём из конфига лаунчера (gamePath) — он его сам туда пишет.
        var gameFolder = ReadArizonaGamePath();
        if (!string.IsNullOrWhiteSpace(gameFolder) && Directory.Exists(gameFolder))
        {
            // Игра лежит на произвольном пути (D:\Games\<игра>), а не в известной папке
            // Windows — обычная ссылка такой путь не берёт («вне стандартных путей»).
            // Задаём цель в пакете явно, как это делает правило RAGEMP.
            var gameName = Path.GetFileName(gameFolder.TrimEnd('\\'));
            if (string.IsNullOrWhiteSpace(gameName)) { gameName = "Game"; }

            var size = TryFolderSizeGb(gameFolder);
            AddCustomDirectoryLink(profile, gameFolder, $@"{{portableRoot}}\Games\{gameName}", log);
            log($"  • игра ({size}) забирается в пакет: {gameFolder}");
        }

        WriteArizonaGamePathPreRun(portableRoot, log);

        log("Лаунчер Arizona/Родина:");
        log("  • бинари лаунчера — В ПАКЕТ: перенёс на другой ПК и работает, ставить нечего;");
        log("  • конфиг (аккаунт, автологин, путь к игре) — в пакет;");
        log("  • кэш распаковки bin\\<проект> в пакет не берём: после установки он не нужен;");
        log("  • сама игра остаётся на игровом диске по пути из settings.json (gamePath)");
        log("    и переносится копированием папки — откат образа её не трогает.");
        return true;
    }

    // Путь к игре живёт в settings.json лаунчера жёсткой строкой («D:\Games\Rodina») и
    // переезжает в пакет вместе с конфигом. На машине, где игровой диск назван другой
    // буквой или папка лежит иначе, лаунчер игру не находит и предлагает качать 11 ГБ
    // заново. Чинится не руками в JSON, а одной строкой в текстовом файле пакета: скрипт
    // перед каждым запуском подставляет актуальный путь.
    // Куда лаунчер поставил игру. Он сам пишет это в свой settings.json полем gamePath,
    // так что гадать по дискам не нужно.
    private static string ReadArizonaGamePath()
    {
        try
        {
            var settings = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "arizona-launcher", "settings.json");
            if (!File.Exists(settings))
            {
                return "";
            }

            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(settings));
            if (doc.RootElement.TryGetProperty("gamePath", out var value)
                && value.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                return value.GetString() ?? "";
            }
        }
        catch
        {
            // конфига нет или он битый — просто не добавим игру, сборка не падает
        }

        return "";
    }

    private static string TryFolderSizeGb(string folder)
    {
        try
        {
            var bytes = new DirectoryInfo(folder)
                .EnumerateFiles("*", SearchOption.AllDirectories)
                .Sum(f => f.Length);
            return bytes >= 1L << 30
                ? $"{bytes / (double)(1L << 30):0.#} ГБ"
                : $"{bytes / (double)(1L << 20):0} МБ";
        }
        catch
        {
            return "размер не посчитан";
        }
    }

    private static void WriteArizonaGamePathPreRun(string portableRoot, Action<string> log)
    {
        var hidden = Path.Combine(portableRoot, ConfigStore.PortableDirectoryName);
        Directory.CreateDirectory(hidden);

        // Текущий путь берём из живого конфига — он станет значением по умолчанию.
        var currentPath = "";
        try
        {
            var settings = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "arizona-launcher", "settings.json");
            if (File.Exists(settings))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(settings));
                if (doc.RootElement.TryGetProperty("gamePath", out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    currentPath = value.GetString() ?? "";
                }
            }
        }
        catch
        {
            // конфига ещё нет (лаунчер не запускали) — оператор впишет путь сам
        }

        var pathFile = Path.Combine(hidden, "game-path.txt");
        if (!File.Exists(pathFile))
        {
            File.WriteAllText(pathFile,
                "rem Папка с игрой на ЭТОМ ПК. Одна строка, без кавычек." + Environment.NewLine +
                "rem Пусто — линкер найдёт сам рядом с пакетом (…\\Games\\<имя>)." + Environment.NewLine +
                currentPath + Environment.NewLine,
                new UTF8Encoding(false));
        }

        var script = """
$ErrorActionPreference = 'SilentlyContinue'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$pkg  = Split-Path -Parent $here

function Test-Game([string]$p) {
    if (-not $p) { return $false }
    return (Test-Path (Join-Path $p 'models')) -or (Test-Path (Join-Path $p 'data'))
}

$cfgPath = Join-Path $env:APPDATA 'arizona-launcher\settings.json'

# 0. Путь, который сейчас стоит в лаунчере, РАБОТАЕТ — не трогаем ничего.
#    Иначе скрипт затирал бы осознанный выбор оператора: он перевыбрал папку в лаунчере,
#    скачал туда игру, а при следующем запуске путь молча возвращался к старому.
#    Чиним только то, что сломано.
if (Test-Path $cfgPath) {
    try {
        $cur = (Get-Content $cfgPath -Raw -Encoding UTF8 | ConvertFrom-Json).gamePath
        if (Test-Game $cur) { exit 0 }
    } catch { }
}

# 1. Путь из настройки пакета (первая строка без rem)
$wanted = ''
$file = Join-Path $here 'game-path.txt'
if (Test-Path $file) {
    $wanted = (Get-Content $file | Where-Object { $_ -and $_ -notmatch '^\s*rem\b' } | Select-Object -First 1).Trim()
}

# 2. Игра ВНУТРИ пакета — главный случай: путь сходится, куда пакет ни перенеси.
#    Ручная настройка выше имеет приоритет: она для игры, оставленной снаружи.
if (-not (Test-Game $wanted)) {
    $games = Join-Path $pkg 'Games'
    if (Test-Path $games) {
        foreach ($d in (Get-ChildItem $games -Directory -ErrorAction SilentlyContinue)) {
            if (Test-Game $d.FullName) { $wanted = $d.FullName; break }
        }
    }
}

# 3. Всё ещё нет — ищем рядом: тот же диск, соседняя папка Games
if (-not (Test-Game $wanted)) {
    $drive = Split-Path -Qualifier $pkg
    $guesses = @(
        (Join-Path $drive '\Games\Rodina'),
        (Join-Path (Split-Path -Parent $pkg) 'Games\Rodina'),
        (Join-Path (Split-Path -Parent (Split-Path -Parent $pkg)) 'Games\Rodina'),
        (Join-Path $pkg 'Game')
    )
    foreach ($g in $guesses) { if (Test-Game $g) { $wanted = $g; break } }
}

if (-not (Test-Game $wanted)) { exit 0 }   # игру не нашли — молча выходим, лаунчер спросит сам

# 4. Прописываем найденный путь в конфиг лаунчера
$cfg = $cfgPath
if (-not (Test-Path $cfg)) { exit 0 }
try {
    $j = Get-Content $cfg -Raw -Encoding UTF8 | ConvertFrom-Json
    $changed = $false
    if ("$($j.gamePath)" -ne $wanted) {
        if ($j.PSObject.Properties.Name -contains 'gamePath') { $j.gamePath = $wanted }
        else { $j | Add-Member -NotePropertyName gamePath -NotePropertyValue $wanted -Force }
        $changed = $true
    }
    foreach ($game in @('rodina','arizona')) {
        if ($j.$game -and "$($j.$game.gamePath)" -ne $wanted -and (Test-Game $wanted)) {
            if ($j.$game.PSObject.Properties.Name -contains 'gamePath') { $j.$game.gamePath = $wanted }
            else { $j.$game | Add-Member -NotePropertyName gamePath -NotePropertyValue $wanted -Force }
            $changed = $true
        }
    }
    if ($changed) {
        [System.IO.File]::WriteAllText($cfg, ($j | ConvertTo-Json -Depth 12), (New-Object System.Text.UTF8Encoding($false)))
    }
} catch { }
exit 0
""";
        File.WriteAllText(Path.Combine(hidden, "RodinaPreRun.ps1"), script, new UTF8Encoding(false));

        var preRun = """
@echo off
setlocal
if exist "%~dp0RodinaPreRun.ps1" powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0RodinaPreRun.ps1" >nul 2>nul
exit /b 0
""";
        File.WriteAllText(Path.Combine(hidden, "PortablePreRun.bat"), preRun, new UTF8Encoding(false));

        log($"  • путь к игре настраивается файлом .portable\\game-path.txt (сейчас: " +
            $"{(string.IsNullOrWhiteSpace(currentPath) ? "не задан, будет найден рядом" : currentPath)});");
    }

    private static bool IsRageMp(AppProfile profile, IEnumerable<string> paths)
    {
        return MatchesAppName(profile.Name, "RAGE", "RAGEMP", "RAGE MP", "RAGE Multiplayer")
            || paths.Any(path => HasPathSegment(path, "RAGEMP") ||
                                 HasPathSegment(path, "RAGE MP") ||
                                 HasPathSegment(path, "RAGE Multiplayer"))
            || profile.Links.Any(link => HasPathSegment(link.Source, "RAGEMP") ||
                                         HasPathSegment(link.Target, "RAGEMP"));
    }

    // Имя приложения содержит указанное слово как ЦЕЛОЕ слово (с учётом camelCase).
    private static bool MatchesAppName(string name, params string[] words)
    {
        return !string.IsNullOrWhiteSpace(name)
            && words.Any(word => ContainsTokenAtWordStart(name, word));
    }

    // Сегмент пути ровно равен name (\Steam\ или …\Steam в конце): подстрочный Contains
    // ловил «SteamWorld Dig», «Steamworks Shared» и т.п. — и чужой пакет «подтверждал»
    // Steam, после чего УСТАНОВЛЕННЫЙ Steam с машины физически утаскивался в этот пакет.
    private static bool HasPathSegment(string path, string name)
    {
        var trimmed = path.TrimEnd('\\', '/');
        return trimmed.EndsWith("\\" + name, StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("\\" + name + "\\", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSteam(AppProfile profile, IEnumerable<string> paths)
    {
        return profile.Name.Equals("Steam", StringComparison.OrdinalIgnoreCase)
            || profile.Name.StartsWith("Steam ", StringComparison.OrdinalIgnoreCase)
            || paths.Any(path => HasPathSegment(path, "Steam"))
            || profile.Links.Any(link => HasPathSegment(link.Source, "Steam") ||
                                         HasPathSegment(link.Target, "Steam"));
    }

    private static bool IsRiot(AppProfile profile, IEnumerable<string> paths)
    {
        // «League of Legends», а не голое «League»: пакет «Rocket League» подтверждал
        // Riot и утаскивал установленный Riot Client в чужой пакет.
        return profile.Name.Contains("Riot", StringComparison.OrdinalIgnoreCase)
            || profile.Name.Contains("Valorant", StringComparison.OrdinalIgnoreCase)
            || profile.Name.Contains("League of Legends", StringComparison.OrdinalIgnoreCase)
            || paths.Any(path => path.Contains("Riot Games", StringComparison.OrdinalIgnoreCase) ||
                                 path.Contains("Valorant", StringComparison.OrdinalIgnoreCase))
            || profile.Links.Any(link => link.Source.Contains("Riot Games", StringComparison.OrdinalIgnoreCase) ||
                                         link.Target.Contains("Riot Games", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsFaceit(AppProfile profile, IEnumerable<string> paths)
    {
        return profile.Name.Contains("FACEIT", StringComparison.OrdinalIgnoreCase)
            || paths.Any(path => path.Contains("FACEIT", StringComparison.OrdinalIgnoreCase))
            || profile.Links.Any(link => link.Source.Contains("FACEIT", StringComparison.OrdinalIgnoreCase) ||
                                         link.Target.Contains("FACEIT", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsEpic(AppProfile profile, IEnumerable<string> paths)
    {
        // «Epic Games», а не голое «Epic»: иначе мод/игра со словом Epic в названии
        // (EpicLoot, Epic Battle Fantasy) на ПК с установленным Epic подтверждала бы
        // Epic и утаскивала весь реальный каталог Epic Games в чужой пакет.
        return profile.Name.Equals("Epic", StringComparison.OrdinalIgnoreCase)
            || profile.Name.StartsWith("Epic Games", StringComparison.OrdinalIgnoreCase)
            || paths.Any(path => path.Contains("Epic Games", StringComparison.OrdinalIgnoreCase) ||
                                 path.Contains("EpicGamesLauncher", StringComparison.OrdinalIgnoreCase))
            || profile.Links.Any(link => link.Source.Contains("Epic Games", StringComparison.OrdinalIgnoreCase) ||
                                         link.Source.Contains("EpicGamesLauncher", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsBattleNet(AppProfile profile, IEnumerable<string> paths)
    {
        // «Battle.net», а не голое «Battle»: пакет «Battlefield» подтверждал Battle.net
        // и утаскивал установленный Battle.net с машины в чужой пакет.
        return profile.Name.Contains("Battle.net", StringComparison.OrdinalIgnoreCase)
            || profile.Name.Contains("Blizzard", StringComparison.OrdinalIgnoreCase)
            || paths.Any(path => path.Contains("Battle.net", StringComparison.OrdinalIgnoreCase) ||
                                 path.Contains("Blizzard Entertainment", StringComparison.OrdinalIgnoreCase))
            || profile.Links.Any(link => link.Source.Contains("Battle.net", StringComparison.OrdinalIgnoreCase) ||
                                         link.Source.Contains("Blizzard Entertainment", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsEa(AppProfile profile, IEnumerable<string> paths)
    {
        // «Origin» — только целым словом: Contains ловил «Assassin's Creed Origins» и уносил
        // всю установку EA App в пакет игры Ubisoft.
        return profile.Name.Equals("EA", StringComparison.OrdinalIgnoreCase)
            || MatchesAppName(profile.Name, "EA App", "EA Desktop", "Origin", "Electronic Arts")
            || paths.Any(path => HasPathSegment(path, "EA Desktop") ||
                                 HasPathSegment(path, "Electronic Arts"))
            || profile.Links.Any(link => HasPathSegment(link.Source, "EA Desktop") ||
                                         HasPathSegment(link.Source, "Electronic Arts"));
    }

    private static bool IsUbisoft(AppProfile profile, IEnumerable<string> paths)
    {
        return profile.Name.Contains("Ubisoft", StringComparison.OrdinalIgnoreCase)
            || profile.Name.Contains("Uplay", StringComparison.OrdinalIgnoreCase)
            || paths.Any(path => path.Contains("Ubisoft", StringComparison.OrdinalIgnoreCase))
            || profile.Links.Any(link => link.Source.Contains("Ubisoft", StringComparison.OrdinalIgnoreCase) ||
                                         link.Target.Contains("Ubisoft", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsGog(AppProfile profile, IEnumerable<string> paths)
    {
        return profile.Name.Contains("GOG", StringComparison.OrdinalIgnoreCase)
            || paths.Any(path => path.Contains("GOG Galaxy", StringComparison.OrdinalIgnoreCase) ||
                                 path.Contains("GOG.com", StringComparison.OrdinalIgnoreCase))
            || profile.Links.Any(link => link.Source.Contains("GOG Galaxy", StringComparison.OrdinalIgnoreCase) ||
                                         link.Target.Contains("GOG Galaxy", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsRockstar(AppProfile profile, IEnumerable<string> paths)
    {
        return profile.Name.Contains("Rockstar", StringComparison.OrdinalIgnoreCase)
            || profile.Name.Contains("Social Club", StringComparison.OrdinalIgnoreCase)
            || paths.Any(path => path.Contains("Rockstar Games", StringComparison.OrdinalIgnoreCase))
            || profile.Links.Any(link => link.Source.Contains("Rockstar Games", StringComparison.OrdinalIgnoreCase) ||
                                         link.Target.Contains("Rockstar Games", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsWargaming(AppProfile profile, IEnumerable<string> paths)
    {
        // ВНИМАНИЕ: не ловим бар «Game Center» — это слишком широко (Lesta Game Center,
        // VK Play «GameCenter», Mail.ru GameCenter). Только явный Wargaming.
        return profile.Name.Contains("Wargaming", StringComparison.OrdinalIgnoreCase)
            || paths.Any(path => path.Contains("Wargaming.net", StringComparison.OrdinalIgnoreCase))
            || profile.Links.Any(link => link.Source.Contains("Wargaming.net", StringComparison.OrdinalIgnoreCase) ||
                                         link.Target.Contains("Wargaming.net", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsLesta(AppProfile profile, IEnumerable<string> paths)
    {
        return profile.Name.Contains("Lesta", StringComparison.OrdinalIgnoreCase)
            || profile.Name.Contains("Мир танков", StringComparison.OrdinalIgnoreCase)
            || profile.Name.Contains("Мир кораблей", StringComparison.OrdinalIgnoreCase)
            || paths.Any(path => path.Contains("Lesta", StringComparison.OrdinalIgnoreCase))
            || profile.Links.Any(link => link.Source.Contains("Lesta", StringComparison.OrdinalIgnoreCase) ||
                                         link.Target.Contains("Lesta", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsBattleState(AppProfile profile, IEnumerable<string> paths)
    {
        return profile.Name.Contains("Battlestate", StringComparison.OrdinalIgnoreCase)
            || profile.Name.Contains("BattleState", StringComparison.OrdinalIgnoreCase)
            || profile.Name.Contains("Tarkov", StringComparison.OrdinalIgnoreCase)
            || paths.Any(path => path.Contains("Battlestate", StringComparison.OrdinalIgnoreCase) ||
                                 path.Contains("BsgLauncher", StringComparison.OrdinalIgnoreCase))
            || profile.Links.Any(link => link.Source.Contains("Battlestate", StringComparison.OrdinalIgnoreCase) ||
                                         link.Target.Contains("Battlestate", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsVkPlay(AppProfile profile, IEnumerable<string> paths)
    {
        return profile.Name.Contains("VK Play", StringComparison.OrdinalIgnoreCase)
            || profile.Name.Contains("VKPlay", StringComparison.OrdinalIgnoreCase)
            || profile.Name.Contains("MY.GAMES", StringComparison.OrdinalIgnoreCase)
            || paths.Any(path => path.Contains("VK Play", StringComparison.OrdinalIgnoreCase) ||
                                 path.Contains("VKPlay", StringComparison.OrdinalIgnoreCase) ||
                                 path.Contains("MailRuGameCenter", StringComparison.OrdinalIgnoreCase) ||
                                 path.Contains("vkplay.exe", StringComparison.OrdinalIgnoreCase))
            || profile.Links.Any(link => link.Source.Contains("VK Play", StringComparison.OrdinalIgnoreCase) ||
                                         link.Source.Contains("VKPlay", StringComparison.OrdinalIgnoreCase) ||
                                         link.Target.Contains("VK Play", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsFourGame(AppProfile profile, IEnumerable<string> paths)
    {
        // «Innova» целым словом — иначе матчилось «Innovative…».
        return MatchesAppName(profile.Name, "4game", "Innova")
            || paths.Any(path => HasPathSegment(path, "4game") ||
                                 HasPathSegment(path, "Innova"))
            || profile.Links.Any(link => HasPathSegment(link.Source, "4game") ||
                                         HasPathSegment(link.Target, "4game"));
    }

    private static string? FindBlueStacksProgramFiles(AppProfile profile, IEnumerable<string> paths)
    {
        foreach (var path in profile.Links.Select(link => PathTokens.Expand(link.Source, profile)).Concat(paths))
        {
            if (File.Exists(Path.Combine(path, "HD-Player.exe")))
            {
                return Path.GetFullPath(path);
            }
        }

        var defaultPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "BlueStacks_nxt");
        return File.Exists(Path.Combine(defaultPath, "HD-Player.exe")) ? defaultPath : null;
    }

    private static string? FindRsiLauncher(AppProfile profile, IEnumerable<string> paths)
    {
        var roots = profile.Links
            .SelectMany(link => new[] { PathTokens.Expand(link.Source, profile), PathTokens.Expand(link.Target, profile) })
            .Concat(paths)
            .Concat(new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Roberts Space Industries"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Roberts Space Industries")
            })
            .Where(Directory.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var root in roots)
        {
            foreach (var candidate in new[]
            {
                Path.Combine(root, "RSI Launcher.exe"),
                Path.Combine(root, "RSI Launcher", "RSI Launcher.exe")
            })
            {
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }

            var found = SafeEnumerateExe(root)
                .FirstOrDefault(exe => Path.GetFileName(exe).Equals("RSI Launcher.exe", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(found))
            {
                return Path.GetFullPath(found);
            }
        }

        return null;
    }

    private static string? FindRageMpLauncher(AppProfile profile, IEnumerable<string> paths)
    {
        var roots = profile.Links
            .SelectMany(link => new[] { PathTokens.Expand(link.Source, profile), PathTokens.Expand(link.Target, profile) })
            .Concat(paths)
            .Concat(new[] { @"C:\RAGEMP" })
            .Where(Directory.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var root in roots)
        {
            foreach (var candidate in new[]
            {
                Path.Combine(root, "updater.exe"),
                Path.Combine(root, "ragemp_v.exe")
            })
            {
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
        }

        return null;
    }

    private static string? FindNamedExe(AppProfile profile, IEnumerable<string> paths, string fileName, IEnumerable<string> defaults)
    {
        var roots = profile.Links
            .SelectMany(link => new[] { PathTokens.Expand(link.Source, profile), PathTokens.Expand(link.Target, profile) })
            .Concat(paths)
            .Concat(defaults)
            .Where(Directory.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var root in roots)
        {
            var direct = Path.Combine(root, fileName);
            if (File.Exists(direct))
            {
                return Path.GetFullPath(direct);
            }

            var found = SafeEnumerateExe(root)
                .FirstOrDefault(exe => Path.GetFileName(exe).Equals(fileName, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(found))
            {
                return Path.GetFullPath(found);
            }
        }

        return null;
    }

    private static string? FindParentDirectoryNamed(string fileOrDirectory, string directoryName)
    {
        var current = Directory.Exists(fileOrDirectory)
            ? new DirectoryInfo(fileOrDirectory)
            : new DirectoryInfo(Path.GetDirectoryName(fileOrDirectory) ?? fileOrDirectory);

        while (current.Parent is not null)
        {
            if (current.Name.Equals(directoryName, StringComparison.OrdinalIgnoreCase))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        return null;
    }

    private static string FindRsiProgramRoot(string launcher)
    {
        var current = new DirectoryInfo(Path.GetDirectoryName(launcher) ?? launcher);
        while (current.Parent is not null)
        {
            if (current.Name.Equals("Roberts Space Industries", StringComparison.OrdinalIgnoreCase))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        return Path.GetDirectoryName(launcher) ?? launcher;
    }

    // Папки, которые лаунчер ПЕРЕСОЗДАЁТ САМ при каждом запуске, снося чужую ссылку.
    // Ставить на них junction бессмысленно и вредно: ссылка живёт до первого старта
    // программы, после чего проверка пакета честно говорит «не применён», и оператор
    // каждый раз чинит то, что не ломалось.
    //
    // Замерено этапом 6 на живом Battle.net: сразу после применения
    // C:\ProgramData\Battle.net_components — junction в пакет; через 25 секунд после
    // запуска лаунчера на том же месте РЕАЛЬНАЯ папка (служба Update Helper при этом
    // остановлена, то есть папку пересоздаёт сам Battle.net, проверяя свои компоненты).
    // Данные в ней самовосстанавливающиеся — 3,5 МБ хелпера, которые лаунчер разложит
    // заново на любой машине, поэтому в пакете им делать нечего.
    internal static readonly string[] SelfHealingFolders =
    [
        "Battle.net_components"
    ];

    // «reg export» пишет многострочные строковые значения так, что «reg import» их не
    // читает: ветка восстанавливается, а значение становится пустым — молча, с кодом 0.
    // Переписываем такие значения в hex(1) сразу после экспорта, пока файл ещё наш.
    private static void NormalizeExport(string regFilePath, Action<string> log)
    {
        var fixedValues = RegistryExportFix.NormalizeMultilineValues(regFilePath);
        if (fixedValues > 0)
        {
            log($"  многострочных значений переписано в hex: {fixedValues} (иначе не восстановились бы)");
        }
    }

    // Папки, которые лаунчер создаёт и наполняет при первом запуске; правила берут их в пакет
    // заранее (пустыми), поэтому проверка не считает пустую папку пакета ошибкой.
    internal static readonly string[] FirstRunFolders = ["majestic-launcher", ".minecraft", "Mojang"];

    internal static bool IsFirstRunFolder(string path)
    {
        var name = Path.GetFileName(path.TrimEnd('\\'));
        return FirstRunFolders.Contains(name, StringComparer.OrdinalIgnoreCase);
    }

    internal static bool IsSelfHealingFolder(string path)
    {
        var name = Path.GetFileName(path.TrimEnd('\\'));
        return SelfHealingFolders.Contains(name, StringComparer.OrdinalIgnoreCase);
    }

    private static void AddKnownDirectoryLink(AppProfile profile, string source, Action<string> log)
    {
        if (string.IsNullOrWhiteSpace(source) || !Directory.Exists(source))
        {
            return;
        }

        if (IsSelfHealingFolder(source))
        {
            log($"Пропущена самовосстанавливающаяся папка (лаунчер пересоздаёт её сам): {source}");
            return;
        }

        if (profile.Links.Any(link => SamePath(PathTokens.Expand(link.Source, profile), source)))
        {
            return;
        }

        var target = MapPortableTarget(source);
        if (target is null)
        {
            return;
        }

        profile.Links.Add(new LinkRule
        {
            Name = Path.GetFileName(source.TrimEnd('\\')),
            Source = source,
            Target = target,
            OverwriteEmptySource = true,
            ExistingSourceAction = ExistingSourceAction.MoveToTargetOrBackup
        });
        log($"Добавлена типовая ссылка: {source}");
    }

    private static void AddCustomDirectoryLink(AppProfile profile, string source, string target, Action<string> log)
    {
        if (string.IsNullOrWhiteSpace(source) || !Directory.Exists(source))
        {
            return;
        }

        if (IsSelfHealingFolder(source))
        {
            log($"Пропущена самовосстанавливающаяся папка (лаунчер пересоздаёт её сам): {source}");
            return;
        }

        if (profile.Links.Any(link => SamePath(PathTokens.Expand(link.Source, profile), source)))
        {
            return;
        }

        profile.Links.Add(new LinkRule
        {
            Name = Path.GetFileName(source.TrimEnd('\\')),
            Source = source,
            Target = target,
            OverwriteEmptySource = true,
            ExistingSourceAction = ExistingSourceAction.MoveToTargetOrBackup
        });
        log($"Добавлена ссылка: {source} -> {target}");
    }

    private static string NormalizeShareRoot(string value)
    {
        var root = string.IsNullOrWhiteSpace(value)
            ? @"\\SERVER\RAGEMP"
            : value.Trim().TrimEnd('\\');

        if (!root.StartsWith(@"\\", StringComparison.OrdinalIgnoreCase))
        {
            root = @"\\" + root.TrimStart('\\');
        }

        var parts = root.TrimStart('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 1)
        {
            root = @"\\" + parts[0] + @"\RAGEMP";
        }

        return root.TrimEnd('\\');
    }

    private static string? DetectBlueStacksInstance(AppProfile profile, IEnumerable<string> paths)
    {
        // Инстансы и bluestacks.conf живут в ProgramData, а собирают BlueStacks обычно по
        // папке Program Files — без этого дефолта conf не находился и имя инстанса
        // сваливалось в fallback (пакет запускал несуществующий Nougat32).
        var defaultDataRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "BlueStacks_nxt");

        var candidates = profile.Links
            .SelectMany(link => new[] { PathTokens.Expand(link.Source, profile), PathTokens.Expand(link.Target, profile) })
            .Concat(paths)
            .Append(defaultDataRoot)
            .Select(path => Path.Combine(path, "bluestacks.conf"))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var names = new List<string>();

        foreach (var conf in candidates.Where(File.Exists))
        {
            string text;
            try
            {
                text = File.ReadAllText(conf); // conf может быть занят/битый — не роняем сборку
            }
            catch
            {
                continue;
            }

            var match = Regex.Match(text, "bst\\.installed_images=\"(?<images>[^\"]+)\"");
            if (match.Success)
            {
                names.AddRange(match.Groups["images"].Value
                    .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            }
        }

        foreach (var path in candidates.Select(Path.GetDirectoryName).Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var engine = Path.Combine(path!, "Engine");
            if (!Directory.Exists(engine))
            {
                continue;
            }

            foreach (var instance in Directory.GetDirectories(engine))
            {
                if (File.Exists(Path.Combine(instance, Path.GetFileName(instance) + ".bstk")) ||
                    File.Exists(Path.Combine(instance, "Data.vhdx")))
                {
                    names.Add(Path.GetFileName(instance));
                }
            }
        }

        // Предпочитаем самый свежий и 64-битный инстанс (Android 13/11/9 > Nougat,
        // 64-бит > 32-бит): современные игры (Brawl Stars и т.п.) требуют 64-бит.
        return names
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(InstanceScore)
            .FirstOrDefault();
    }

    private static int InstanceScore(string name)
    {
        var n = name.ToLowerInvariant();
        var score = n switch
        {
            _ when n.Contains("tiramisu") => 130, // Android 13
            _ when n.Contains("rvc") => 110,       // Android 11
            _ when n.Contains("pie") => 90,        // Android 9
            _ when n.Contains("nougat") => 70,     // Android 7
            _ => 50
        };

        if (n.Contains("64"))
        {
            score += 5; // 64-бит важнее 32-бит
        }

        return score;
    }

    // Экспортирует спец-ветки реестра ТОЛЬКО для платформ из confirmed (чьё правило
    // реально сработало — лаунчер найден). Раньше шло по IsXxx(paths) и тащило ключи
    // чужих платформ (напр. Steam в пакет Ubisoft), если их папка случайно была в paths.
    private static void ExportSpecialRegistry(AppProfile profile, ISet<string> confirmed, string portableRoot, Action<string> log)
    {
        if (confirmed.Contains("BlueStacks"))
        {
            var blueStacksKeys = new[]
            {
                @"HKEY_CURRENT_USER\SOFTWARE\BlueStacks_nxt",
                @"HKEY_CURRENT_USER\SOFTWARE\BlueStacks X",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\BlueStacks_nxt",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\BlueStacksInstaller",
                @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\BlueStacksDrv_nxt",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\.apk",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\.xapk",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\AppUserModelId\BlueStacks_nxt",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\BlueStacks_Apk",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\BlueStacks_Xapk",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\BlueStacksGP",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\BlueStacksX",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\BstLogcollector"
            };

            foreach (var key in blueStacksKeys)
            {
                ExportRegistryKey(profile, portableRoot, key, log);
            }
        }

        if (confirmed.Contains("RSI"))
        {
            var rsiKeys = new[]
            {
                @"HKEY_CURRENT_USER\SOFTWARE\Roberts Space Industries",
                @"HKEY_CURRENT_USER\SOFTWARE\Cloud Imperium Games",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Roberts Space Industries",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Cloud Imperium Games",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Roberts Space Industries",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Cloud Imperium Games"
            };

            foreach (var key in rsiKeys)
            {
                ExportRegistryKey(profile, portableRoot, key, log);
            }
        }

        if (confirmed.Contains("RAGEMP"))
        {
            var rageKeys = new[]
            {
                @"HKEY_CURRENT_USER\SOFTWARE\RAGE-MP",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\RAGE-MP",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\RAGE-MP"
            };

            foreach (var key in rageKeys)
            {
                ExportRegistryKey(profile, portableRoot, key, log);
            }
        }

        if (confirmed.Contains("Epic"))
        {
            foreach (var key in new[]
            {
                @"HKEY_CURRENT_USER\SOFTWARE\Epic Games",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Epic Games",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Epic Games"
            })
            {
                ExportRegistryKey(profile, portableRoot, key, log);
            }
        }

        if (confirmed.Contains("LoadingBay"))
        {
            ExportRegistryKey(profile, portableRoot, @"HKEY_CURRENT_USER\SOFTWARE\LoadingBay", log);
        }

        if (confirmed.Contains("Gaijin"))
        {
            ExportRegistryKey(profile, portableRoot, @"HKEY_CURRENT_USER\SOFTWARE\Gaijin", log);
        }

        if (confirmed.Contains("Minecraft"))
        {
            ExportRegistryKey(profile, portableRoot, @"HKEY_CURRENT_USER\SOFTWARE\Mojang", log);
        }

        if (confirmed.Contains("Majestic"))
        {
            ExportRegistryKey(profile, portableRoot, @"HKEY_CURRENT_USER\SOFTWARE\MAJESTIC-LAUNCHER", log);
        }

        if (confirmed.Contains("DaVinci"))
        {
            foreach (var key in new[]
            {
                @"HKEY_CURRENT_USER\SOFTWARE\Blackmagic Design",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Blackmagic Design",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Blackmagic Design"
            })
            {
                ExportRegistryKey(profile, portableRoot, key, log);
            }
        }

        if (confirmed.Contains("BattleNet"))
        {
            foreach (var key in new[]
            {
                @"HKEY_CURRENT_USER\SOFTWARE\Blizzard Entertainment",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Blizzard Entertainment",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Blizzard Entertainment"
            })
            {
                ExportRegistryKey(profile, portableRoot, key, log);
            }
        }

        if (confirmed.Contains("EA"))
        {
            foreach (var key in new[]
            {
                @"HKEY_CURRENT_USER\SOFTWARE\Electronic Arts",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Electronic Arts",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Electronic Arts",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\EA Games",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Origin"
            })
            {
                ExportRegistryKey(profile, portableRoot, key, log);
            }
        }

        if (confirmed.Contains("Steam"))
        {
            // Valve\Steam хранит SteamPath/InstallPath — без него часть игр не находит клиент.
            foreach (var key in new[]
            {
                @"HKEY_CURRENT_USER\SOFTWARE\Valve\Steam",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Valve\Steam",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam"
            })
            {
                ExportRegistryKey(profile, portableRoot, key, log);
            }
        }

        if (confirmed.Contains("Ubisoft"))
        {
            // Ubisoft\Launcher → InstallDir; без него Connect «теряет» себя после переобраза.
            foreach (var key in new[]
            {
                @"HKEY_CURRENT_USER\SOFTWARE\Ubisoft",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Ubisoft",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Ubisoft"
            })
            {
                ExportRegistryKey(profile, portableRoot, key, log);
            }
        }

        if (confirmed.Contains("GOG"))
        {
            foreach (var key in new[]
            {
                @"HKEY_CURRENT_USER\SOFTWARE\GOG.com",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\GOG.com",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\GOG.com"
            })
            {
                ExportRegistryKey(profile, portableRoot, key, log);
            }
        }

        if (confirmed.Contains("Rockstar"))
        {
            foreach (var key in new[]
            {
                @"HKEY_CURRENT_USER\SOFTWARE\Rockstar Games",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Rockstar Games",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Rockstar Games"
            })
            {
                ExportRegistryKey(profile, portableRoot, key, log);
            }
        }

        if (confirmed.Contains("Wargaming"))
        {
            foreach (var key in new[]
            {
                @"HKEY_CURRENT_USER\SOFTWARE\Wargaming.net",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Wargaming.net",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Wargaming.net"
            })
            {
                ExportRegistryKey(profile, portableRoot, key, log);
            }
        }

        if (confirmed.Contains("Lesta"))
        {
            foreach (var key in new[]
            {
                @"HKEY_CURRENT_USER\SOFTWARE\Lesta",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Lesta",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Lesta",
                @"HKEY_CURRENT_USER\SOFTWARE\Lesta.ru",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Lesta.ru"
            })
            {
                ExportRegistryKey(profile, portableRoot, key, log);
            }
        }

        if (confirmed.Contains("BattleState"))
        {
            foreach (var key in new[]
            {
                @"HKEY_CURRENT_USER\SOFTWARE\Battlestate Games",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Battlestate Games",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Battlestate Games"
            })
            {
                ExportRegistryKey(profile, portableRoot, key, log);
            }
        }

        if (confirmed.Contains("VKPlay"))
        {
            foreach (var key in new[]
            {
                @"HKEY_CURRENT_USER\SOFTWARE\VK",
                @"HKEY_CURRENT_USER\SOFTWARE\VK Play",
                @"HKEY_CURRENT_USER\SOFTWARE\Mail.Ru",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\VK",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Mail.Ru"
            })
            {
                ExportRegistryKey(profile, portableRoot, key, log);
            }
        }

        if (confirmed.Contains("4game"))
        {
            foreach (var key in new[]
            {
                @"HKEY_CURRENT_USER\SOFTWARE\4game",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\4game",
                @"HKEY_CURRENT_USER\SOFTWARE\Innova",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Innova"
            })
            {
                ExportRegistryKey(profile, portableRoot, key, log);
            }
        }
    }

    private static void ExportRegistryKey(AppProfile profile, string portableRoot, string key, Action<string> log)
    {
        if (!ProcessReturnsZero(RegExePath, $"query \"{key}\""))
        {
            return;
        }

        var registryRoot = Path.Combine(portableRoot, ConfigStore.PortableDirectoryName, "Registry");
        Directory.CreateDirectory(registryRoot);
        var fileName = SafeFileName(profile.Name + "__" + FriendlyRegistryName(key)) + ".reg";
        var filePath = Path.Combine(registryRoot, fileName);
        if (ProcessReturnsZero(RegExePath, $"export \"{key}\" \"{filePath}\" /y"))
        {
            NormalizeExport(filePath, log);
            if (!PackageTrust.KeepExport(filePath, key, log))
            {
                return;
            }

            profile.RegistryFiles.Add(@"{portableRoot}\" + ConfigStore.PortableDirectoryName + @"\Registry\" + fileName);
            log($"Реестр экспортирован: {key}");
        }
    }


    // Папки-компоненты Windows и Microsoft, которые нельзя утаскивать в пакет НИКОГДА,
    // даже если имя совпало с токеном приложения.
    //
    // Поймано живьём на Battle.net: имя платформы даёт токен «net», а он честно совпадает
    // с «Microsoft.NET» — точка считается границей слова. В план сборки попадала системная
    // папка .NET на 7,8 МБ, и применение увезло бы её на игровой диск, оставив на C:
    // junction. На бездисковой машине с откатом образа это ломает уже не игру, а систему.
    internal static bool IsSystemComponentFolder(string folderName)
    {
        if (string.IsNullOrWhiteSpace(folderName))
        {
            return false;
        }

        var name = folderName.Trim();
        foreach (var blocked in SystemComponentFolders)
        {
            if (name.Equals(blocked, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // Всё, что начинается с «Windows » или «Microsoft » — компоненты ОС: Windows Defender,
        // Windows NT, Microsoft Office, Microsoft Shared и подобные.
        return name.StartsWith("Windows ", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Microsoft ", StringComparison.OrdinalIgnoreCase);
    }

    private static readonly string[] SystemComponentFolders =
    [
        "Microsoft.NET", "dotnet", "Common Files", "WindowsApps", "WindowsPowerShell",
        "Windows", "Windows Defender", "Windows NT", "Windows Kits", "Windows Photo Viewer",
        "Internet Explorer", "Reference Assemblies", "MSBuild", "Package Cache",
        "ModifiableWindowsApps", "Microsoft", "Microsoft Shared", "Microsoft Office",
        "Uninstall Information", "Windows Sidebar", "Windows Mail", "Windows Media Player"
    ];

    private static List<string> DiscoverRelatedDirectories(string mainFolder, IReadOnlyCollection<string> tokens, Action<string> log)
    {
        var result = new List<string> { Path.GetFullPath(mainFolder) };

        foreach (var root in WatchRoots())
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            foreach (var directory in EnumerateTopDirectories(root))
            {
                var name = Path.GetFileName(directory);
                // Junction/symlink — уже портабл-изированная папка другого пакета, не
                // источник для новой сборки (иначе тянем чужой reg/данные по ложному токену).
                if (MatchesTokens(name, tokens) && !IsReparsePoint(directory) && !IsSystemComponentFolder(name))
                {
                    result.Add(directory);
                }
            }
        }

        result = DeduplicatePaths(result);
        log($"Найдено связанных папок: {result.Count}");
        foreach (var path in result)
        {
            log($"  папка: {path}");
        }

        return result;
    }

    private static bool LooksLikePortableLayout(string root)
    {
        if (!Directory.Exists(root))
        {
            return false;
        }

        var markerNames = new[]
        {
            "Reg", "Registry", "AppData", "ProgramData", "ProgramFiles", "ProgramFilesX86", "Local", "Roaming", "UserLocal", "UserRoaming"
        };

        // ВАЖНО: голый «*.bat в корне» — НЕ признак portable-layout. Куча обычных
        // программ носит .bat рядом с exe (DaVinci Resolve: CaptureLogs.bat,
        // DaVinciRemotePanel.bat и др.), из-за чего их папка ложно опознавалась как
        // готовый портабл → сборка шла не по той ветке и сваливала файлы в корень
        // пакета. Layout определяем строго: по layout-папкам или паре config.ini + Data.
        return markerNames.Any(name => Directory.Exists(Path.Combine(root, name)))
            || DataMirrorRoots().Any(m => Directory.Exists(Path.Combine(root, m.Folder)))
            || (File.Exists(Path.Combine(root, "config.ini")) && Directory.Exists(Path.Combine(root, "Data")))
            // Узкие «портабл»-имена батников в корне (а НЕ любой *.bat — сервисные
            // CaptureLogs.bat / DaVinciRemotePanel.bat как layout опознаваться не должны).
            || new[] { "Run.bat", "Start.bat", "Launch.bat", "Portable.bat" }
                .Any(b => File.Exists(Path.Combine(root, b)));
    }

    private static bool AddLauncherIniLayout(AppProfile profile, string portableRoot, string appName, Action<string> log)
    {
        var iniPath = Path.Combine(portableRoot, "config.ini");
        var dataRoot = Path.Combine(portableRoot, "Data");
        if (!File.Exists(iniPath) || !Directory.Exists(dataRoot))
        {
            return false;
        }

        Dictionary<string, Dictionary<string, string>> ini;
        try
        {
            ini = ReadIniFile(iniPath);
        }
        catch (Exception ex)
        {
            // Занятый/битый config.ini не должен ронять всю сборку.
            log($"Не удалось прочитать config.ini ({ex.Message}) — layout пропущен.");
            return false;
        }
        var launcherName = IniValue(ini, "Settings", "LauncherName");
        var gameFolder = ExpandLauncherValue(IniValue(ini, "Settings", "GameFolder"));
        var linkedGameFolder = ExpandLauncherValue(IniValue(ini, "Settings", "LinkedGameFolder"));
        var launcherExe = ExpandLauncherValue(IniValue(ini, "Settings", "LauncherExe"));
        var launcherArgs = SanitizeLauncherArgs(ExpandLauncherValue(IniValue(ini, "Settings", "LauncherArgs")));
        var backupFolders = LauncherBackupFolders(IniValue(ini, "Settings", "BackupFolders"));

        log($"Launcher-layout найден: {iniPath}");

        if (ini.TryGetValue("ProgramLinks", out var programLinks))
        {
            foreach (var (key, value) in programLinks)
            {
                var windowsRoot = KnownLauncherFolderRoot(key);
                var dataFolder = KnownLauncherDataFolder(key);
                if (string.IsNullOrWhiteSpace(windowsRoot) || string.IsNullOrWhiteSpace(dataFolder) || string.IsNullOrWhiteSpace(value))
                {
                    continue;
                }

                var source = Path.Combine(windowsRoot, value);
                var target = Path.Combine(dataRoot, dataFolder, value);
                var existingSourceAction = LauncherExistingSourceAction(backupFolders, key, dataFolder, value);
                profile.Links.Add(new LinkRule
                {
                    Name = value,
                    Source = source,
                    Target = ToPortableTokenPath(portableRoot, target),
                    OverwriteEmptySource = true,
                    ExistingSourceAction = existingSourceAction
                });
                log($"INI ProgramLinks: {source} -> {Path.GetRelativePath(portableRoot, target)}{DescribeLauncherExistingSourceAction(existingSourceAction)}");
            }
        }

        if (ini.TryGetValue("CustomLinks", out var customLinks))
        {
            foreach (var (folderName, sourcePath) in customLinks)
            {
                if (string.IsNullOrWhiteSpace(folderName) || string.IsNullOrWhiteSpace(sourcePath))
                {
                    continue;
                }

                var source = ExpandLauncherValue(sourcePath);
                var target = Path.Combine(dataRoot, folderName);
                var existingSourceAction = LauncherExistingSourceAction(backupFolders, folderName);
                profile.Links.Add(new LinkRule
                {
                    Name = folderName,
                    Source = source,
                    Target = ToPortableTokenPath(portableRoot, target),
                    OverwriteEmptySource = true,
                    ExistingSourceAction = existingSourceAction
                });
                log($"INI CustomLinks: {source} -> {Path.GetRelativePath(portableRoot, target)}{DescribeLauncherExistingSourceAction(existingSourceAction)}");
            }
        }

        if (!string.IsNullOrWhiteSpace(gameFolder) && !string.IsNullOrWhiteSpace(linkedGameFolder))
        {
            profile.Links.Add(new LinkRule
            {
                Name = Path.GetFileName(gameFolder.TrimEnd('\\')) is { Length: > 0 } name ? name : "GameFolder",
                Source = gameFolder,
                Target = linkedGameFolder,
                OverwriteEmptySource = true,
                ExistingSourceAction = LauncherExistingSourceAction(backupFolders, "GameFolder", "LinkedGameFolder")
            });
            log($"INI LinkedGameFolder: {gameFolder} -> {linkedGameFolder}");
        }

        if (!string.IsNullOrWhiteSpace(gameFolder) && ini.TryGetValue("GameLinks", out var gameLinks))
        {
            foreach (var (folderName, targetPath) in gameLinks)
            {
                if (string.IsNullOrWhiteSpace(folderName) || string.IsNullOrWhiteSpace(targetPath))
                {
                    continue;
                }

                var source = Path.Combine(gameFolder, folderName);
                var target = ExpandLauncherValue(targetPath);
                var existingSourceAction = LauncherExistingSourceAction(backupFolders, "GameLinks", folderName);
                profile.Links.Add(new LinkRule
                {
                    Name = folderName,
                    Source = source,
                    Target = target,
                    OverwriteEmptySource = true,
                    ExistingSourceAction = existingSourceAction
                });
                log($"INI GameLinks: {source} -> {target}{DescribeLauncherExistingSourceAction(existingSourceAction)}");
            }
        }

        var regsRoot = Path.Combine(dataRoot, "Regs");
        if (Directory.Exists(regsRoot))
        {
            foreach (var reg in Directory.GetFiles(regsRoot, "*.reg", SearchOption.AllDirectories).OrderBy(path => path))
            {
                profile.RegistryFiles.Add(@"{portableRoot}\" + Path.GetRelativePath(portableRoot, reg));
                log($"INI Regs: {reg}");
            }
        }

        var argSections = LauncherArgSections(ini).ToList();
        WriteLauncherIniPreRun(portableRoot, ini, argSections, log);

        if (!string.IsNullOrWhiteSpace(launcherExe))
        {
            var resolvedLauncherExe = ResolveLauncherRelativePath(portableRoot, launcherExe);
            var args = string.IsNullOrWhiteSpace(launcherArgs) ? "%*" : launcherArgs + " %*";
            if (argSections.Count > 0)
            {
                args = string.IsNullOrWhiteSpace(launcherArgs) ? "%CPL_LAUNCH_ARGS%" : launcherArgs + " %CPL_LAUNCH_ARGS%";
            }

            profile.Batches.Add(new BatchRule
            {
                Name = string.IsNullOrWhiteSpace(launcherName) ? appName : launcherName,
                Path = @"{portableRoot}\Run.bat",
                TargetExe = resolvedLauncherExe,
                Arguments = args,
                WorkingDirectory = Path.GetDirectoryName(resolvedLauncherExe) ?? "{portableRoot}"
            });
            log($"INI LauncherExe: {resolvedLauncherExe}");
        }

        return true;
    }

    private static IEnumerable<string> LauncherArgSections(Dictionary<string, Dictionary<string, string>> ini)
    {
        return ini.Keys
            .Where(section => section.StartsWith("Arg_", StringComparison.OrdinalIgnoreCase))
            .Select(section => section[4..])
            .Where(section => !string.IsNullOrWhiteSpace(section))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(section => section, StringComparer.OrdinalIgnoreCase);
    }

    private static void WriteLauncherIniPreRun(
        string portableRoot,
        Dictionary<string, Dictionary<string, string>> ini,
        IReadOnlyCollection<string> argSections,
        Action<string> log)
    {
        var hiddenRoot = Path.Combine(portableRoot, ConfigStore.PortableDirectoryName);
        var script = new StringBuilder()
            .AppendLine("@echo off")
            .AppendLine("setlocal")
            .AppendLine("set \"CPL_LAUNCH_ARGS=\"")
            .AppendLine("call :base")
            .AppendLine("for %%A in (%*) do call :handle_arg \"%%~A\"")
            .AppendLine("endlocal & set \"CPL_LAUNCH_ARGS=%CPL_LAUNCH_ARGS%\"")
            .AppendLine("exit /b 0")
            .AppendLine()
            .AppendLine(":handle_arg")
            .AppendLine("set \"CPL_ARG=%~1\"");

        var argLabels = argSections.ToDictionary(arg => arg, SafeBatchLabel, StringComparer.OrdinalIgnoreCase);
        foreach (var (arg, label) in argLabels)
        {
            script.AppendLine($"if /I \"%CPL_ARG%\"==\"-{arg}\" call :{label} & exit /b 0");
        }

        script
            .AppendLine("if defined CPL_LAUNCH_ARGS (set \"CPL_LAUNCH_ARGS=%CPL_LAUNCH_ARGS% %~1\") else set \"CPL_LAUNCH_ARGS=%~1\"")
            .AppendLine("exit /b 0")
            .AppendLine()
            .AppendLine(":base");

        var commandCount = 0;
        if (ini.TryGetValue("Registry", out var registry))
        {
            commandCount += AppendIniRegistryCommands(script, registry, key => key);
        }

        if (ini.TryGetValue("Settings", out var settings))
        {
            commandCount += AppendIniPreExeCommands(script, settings);
        }

        script.AppendLine("exit /b 0");

        foreach (var (arg, label) in argLabels)
        {
            script
                .AppendLine()
                .AppendLine($":{label}");

            if (ini.TryGetValue("Arg_" + arg, out var argSection))
            {
                commandCount += AppendIniPreExeCommands(script, argSection);
                commandCount += AppendIniRegistryCommands(
                    script,
                    argSection.Where(item => item.Key.StartsWith("Reg_", StringComparison.OrdinalIgnoreCase))
                        .ToDictionary(item => item.Key, item => item.Value, StringComparer.OrdinalIgnoreCase),
                    key => key[4..]);
            }

            script.AppendLine("exit /b 0");
        }

        if (commandCount == 0 && argSections.Count == 0)
        {
            return;
        }

        Directory.CreateDirectory(hiddenRoot);
        var launcherPreRunPath = Path.Combine(hiddenRoot, "LauncherIniPreRun.bat");
        File.WriteAllText(launcherPreRunPath, script.ToString(), new UTF8Encoding(false));

        var portablePreRunPath = Path.Combine(hiddenRoot, "PortablePreRun.bat");
        const string callLine = "call \"%~dp0LauncherIniPreRun.bat\" %*";
        if (File.Exists(portablePreRunPath))
        {
            var existing = File.ReadAllText(portablePreRunPath);
            if (!existing.Contains("LauncherIniPreRun.bat", StringComparison.OrdinalIgnoreCase))
            {
                File.AppendAllText(portablePreRunPath, Environment.NewLine + callLine + Environment.NewLine, new UTF8Encoding(false));
            }
        }
        else
        {
            File.WriteAllText(portablePreRunPath, "@echo off" + Environment.NewLine + callLine + Environment.NewLine, new UTF8Encoding(false));
        }

        log($"INI pre-run: добавлены registry/pre-exe/arg правила ({commandCount}).");
    }

    private static int AppendIniRegistryCommands(
        StringBuilder script,
        IReadOnlyDictionary<string, string> values,
        Func<string, string> valueNameSelector)
    {
        var count = 0;
        foreach (var (rawName, rawValue) in values)
        {
            if (string.IsNullOrWhiteSpace(rawValue))
            {
                continue;
            }

            var valueName = valueNameSelector(rawName).Trim();
            if (string.IsNullOrWhiteSpace(valueName))
            {
                continue;
            }

            var parts = rawValue.Split('|', StringSplitOptions.TrimEntries);
            if (parts.Length == 0 || string.IsNullOrWhiteSpace(parts[0]))
            {
                continue;
            }

            var key = NormalizeLauncherBatchValue(parts[0]);
            if (parts.Length == 2 && parts[1].Equals("DELETE", StringComparison.OrdinalIgnoreCase))
            {
                script.AppendLine($"reg delete \"{EscapeBatchQuoted(key)}\" /v \"{EscapeBatchQuoted(valueName)}\" /f >nul 2>nul");
                count++;
                continue;
            }

            var type = NormalizeRegType(parts.Length >= 2 ? parts[1] : "");
            var data = parts.Length >= 3 ? NormalizeLauncherBatchValue(parts[2]) : "";
            script.AppendLine($"reg add \"{EscapeBatchQuoted(key)}\" /v \"{EscapeBatchQuoted(valueName)}\" /t {type} /d \"{EscapeBatchQuoted(data)}\" /f >nul 2>nul");
            count++;
        }

        return count;
    }

    private static int AppendIniPreExeCommands(StringBuilder script, IReadOnlyDictionary<string, string> values)
    {
        var count = 0;
        foreach (var raw in OrderedPreExeValues(values))
        {
            var command = NormalizeLauncherBatchValue(raw);
            var (exe, rawArgs) = SplitLauncherCommand(command);
            if (string.IsNullOrWhiteSpace(exe))
            {
                continue;
            }

            // Аргументы идут в start ВНЕ кавычек — та же санитизация, что у LauncherArgs.
            var args = SanitizeLauncherArgs(rawArgs);
            script.AppendLine($"if exist \"{EscapeBatchQuoted(exe)}\" start \"\" \"{EscapeBatchQuoted(exe)}\" {args}".TrimEnd());
            // ping, а не timeout: timeout читает stdin и при запуске батника из скрипта
            // (перенаправленный ввод) падает, оставляя errorlevel 1 у успешного запуска.
            script.AppendLine("ping -n 2 127.0.0.1 >nul 2>nul");
            count++;
        }

        return count;
    }

    private static IEnumerable<string> OrderedPreExeValues(IReadOnlyDictionary<string, string> values)
    {
        return values
            .Where(item => IsPreExeKey(item.Key))
            .OrderBy(item => item.Key.Equals("PreExe", StringComparison.OrdinalIgnoreCase) ? 0 : PreExeIndex(item.Key))
            .Select(item => item.Value);
    }

    private static bool IsPreExeKey(string key)
    {
        if (key.Equals("PreExe", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return key.StartsWith("PreExe", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(key["PreExe".Length..], out _);
    }

    private static int PreExeIndex(string key)
    {
        return int.TryParse(key["PreExe".Length..], out var index) ? index : int.MaxValue;
    }

    private static (string Exe, string Args) SplitLauncherCommand(string command)
    {
        command = command.Trim();
        if (command.Length == 0)
        {
            return ("", "");
        }

        if (command.StartsWith('"'))
        {
            var end = command.IndexOf('"', 1);
            if (end > 0)
            {
                return (command[1..end], command[(end + 1)..].Trim());
            }

            return (command.Trim('"'), "");
        }

        var exeIndex = command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIndex >= 0)
        {
            var exeEnd = exeIndex + 4;
            return (command[..exeEnd].Trim(), command[exeEnd..].Trim());
        }

        var split = command.IndexOf(' ');
        return split > 0 ? (command[..split].Trim(), command[(split + 1)..].Trim()) : (command, "");
    }

    private static string NormalizeLauncherBatchValue(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        var replacements = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["AppDataLocal"] = "%LOCALAPPDATA%",
            ["AppDataRoaming"] = "%APPDATA%",
            ["ProgramData"] = "%ProgramData%",
            ["ProgramFiles"] = "%ProgramFiles%",
            ["ProgramFilesx86"] = "%ProgramFiles(x86)%",
            ["UserProfile"] = "%USERPROFILE%",
            ["Desktop"] = "%USERPROFILE%\\Desktop",
            ["Documents"] = "%USERPROFILE%\\Documents",
            ["Windows"] = "%WINDIR%",
            ["System32"] = "%WINDIR%\\System32",
            ["Temp"] = "%TEMP%",
            ["CommonAppData"] = "%ProgramData%"
        };

        var result = value.Trim();
        // "$ProgramFiles" — голый префикс без границы, поэтому при обработке короткого
        // токена раньше длинного ("ProgramFilesx86" начинается с "ProgramFiles") замена
        // съедала часть длинного токена ("$ProgramFilesx86" -> "%ProgramFiles%x86").
        // Сортировка по убыванию длины гарантирует, что длинный токен подставится первым.
        foreach (var (token, replacement) in replacements.OrderByDescending(kv => kv.Key.Length))
        {
            result = result
                .Replace("%" + token + "%", replacement, StringComparison.OrdinalIgnoreCase)
                .Replace("{" + token + "}", replacement, StringComparison.OrdinalIgnoreCase)
                .Replace("$" + token, replacement, StringComparison.OrdinalIgnoreCase);
        }

        return result;
    }

    private static string SafeBatchLabel(string value)
    {
        var label = Regex.Replace(value, @"[^A-Za-z0-9_]", "_");
        if (string.IsNullOrWhiteSpace(label))
        {
            label = "arg";
        }

        return char.IsDigit(label[0]) ? "arg_" + label : "arg_" + label;
    }

    // Значение из config.ini подставляется в батник ВНУТРИ кавычек. C-style «\"» cmd
    // не понимает: его трекер кавычек переключается на КАЖДОЙ «"», строка рвалась,
    // и «&»/«|» после разрыва исполнялись как отдельная команда. Правильно для cmd:
    //  - «"» → «""» — cmd переключает кавычки дважды (состояние сохраняется),
    //    а argv-парсер запускаемой программы (reg.exe, start) получает литеральную «"»;
    //  - backslash'и перед «"» и в хвосте значения удваиваются, иначе argv-парсер
    //    съедает закрывающую кавычку (классика: /d "C:\dir\" глотает « /f»).
    private static string EscapeBatchQuoted(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value ?? "";
        }

        var result = new StringBuilder(value.Length + 8);
        var backslashes = 0;
        foreach (var ch in value)
        {
            if (ch == '\\')
            {
                backslashes++;
                continue;
            }

            if (ch == '"')
            {
                result.Append('\\', backslashes * 2).Append("\"\"");
            }
            else
            {
                result.Append('\\', backslashes).Append(ch);
            }

            backslashes = 0;
        }

        return result.Append('\\', backslashes * 2).ToString();
    }

    // Аргументы запуска из внешнего config.ini идут в Run.bat как `start ... <args>`.
    // Убираем cmd-метасимволы (& | < > ^), которыми можно дописать произвольную
    // команду; обычным флагам/путям/кавычкам это не мешает.
    private static string SanitizeLauncherArgs(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value ?? "";
        }

        return new string(value.Where(c => c is not ('&' or '|' or '<' or '>' or '^')).ToArray());
    }

    // Тип reg-значения из ini подставляется в Run.bat ВНЕ кавычек (/t TYPE),
    // поэтому строго ограничиваем его белым списком: иначе мусор/опечатка в ini
    // (или «REG_SZ /f &amp; del ...») попали бы в батник как команда. Неизвестное → REG_SZ.
    private static string NormalizeRegType(string rawType)
    {
        var type = (rawType ?? "").Trim().ToUpperInvariant();
        var allowed = new[]
        {
            "REG_SZ", "REG_MULTI_SZ", "REG_EXPAND_SZ",
            "REG_DWORD", "REG_QWORD", "REG_BINARY", "REG_NONE"
        };
        return Array.IndexOf(allowed, type) >= 0 ? type : "REG_SZ";
    }

    private static Dictionary<string, Dictionary<string, string>> ReadIniFile(string path)
    {
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var section = "";
        foreach (var rawLine in File.ReadLines(path))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#'))
            {
                continue;
            }

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1].Trim();
                if (!result.ContainsKey(section))
                {
                    result[section] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                }
                continue;
            }

            var split = line.IndexOf('=');
            if (split <= 0 || string.IsNullOrWhiteSpace(section))
            {
                continue;
            }

            var key = line[..split].Trim();
            var value = line[(split + 1)..].Trim();
            result[section][key] = value;
        }

        return result;
    }

    private static string IniValue(Dictionary<string, Dictionary<string, string>> ini, string section, string key)
    {
        return ini.TryGetValue(section, out var values) && values.TryGetValue(key, out var value)
            ? value
            : "";
    }

    private static HashSet<string> LauncherBackupFolders(string value)
    {
        return value
            .Split([',', ';', '|', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static ExistingSourceAction LauncherExistingSourceAction(IReadOnlySet<string> backupFolders, params string[] names)
    {
        if (backupFolders.Count == 0)
        {
            return ExistingSourceAction.MoveToTargetOrBackup;
        }

        foreach (var name in names.Where(name => !string.IsNullOrWhiteSpace(name)))
        {
            if (backupFolders.Contains(name) || backupFolders.Contains(KnownLauncherDataFolder(name)))
            {
                return ExistingSourceAction.BackupOnly;
            }
        }

        return ExistingSourceAction.MoveToTargetOrBackup;
    }

    private static string DescribeLauncherExistingSourceAction(ExistingSourceAction action)
    {
        return action == ExistingSourceAction.BackupOnly ? " (backup local)" : "";
    }

    private static string KnownLauncherDataFolder(string key)
    {
        var known = new[] { "AppDataLocal", "AppDataRoaming", "ProgramData", "ProgramFilesx86", "ProgramFiles" };
        foreach (var folder in known)
        {
            if (key.Equals(folder, StringComparison.OrdinalIgnoreCase))
            {
                return folder;
            }

            if (key.StartsWith(folder, StringComparison.OrdinalIgnoreCase)
                && int.TryParse(key[folder.Length..], out _))
            {
                return folder;
            }
        }

        return key;
    }

    private static string KnownLauncherFolderRoot(string key)
    {
        var normalized = KnownLauncherDataFolder(key);
        return normalized.Equals("AppDataLocal", StringComparison.OrdinalIgnoreCase)
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : normalized.Equals("AppDataRoaming", StringComparison.OrdinalIgnoreCase)
                ? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
                : normalized.Equals("ProgramData", StringComparison.OrdinalIgnoreCase)
                    ? Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
                    : normalized.Equals("ProgramFiles", StringComparison.OrdinalIgnoreCase)
                        ? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
                        : normalized.Equals("ProgramFilesx86", StringComparison.OrdinalIgnoreCase)
                            ? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
                            : "";
    }

    private static string ExpandLauncherValue(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        var replacements = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["AppDataLocal"] = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            ["AppDataRoaming"] = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            ["ProgramData"] = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            ["ProgramFiles"] = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            ["ProgramFilesx86"] = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            ["UserProfile"] = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ["Desktop"] = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            ["Documents"] = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            ["Windows"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            ["System32"] = Environment.GetFolderPath(Environment.SpecialFolder.System),
            ["Temp"] = Path.GetTempPath().TrimEnd('\\'),
            ["CommonAppData"] = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
        };

        var result = value;
        // См. комментарий в NormalizeLauncherBatchValue: длинный токен ("ProgramFilesx86")
        // должен подставляться раньше короткого ("ProgramFiles"), иначе "$ProgramFiles"
        // как префикс без границы съедает часть длинного токена.
        foreach (var (token, replacement) in replacements.OrderByDescending(kv => kv.Key.Length))
        {
            if (string.IsNullOrWhiteSpace(replacement))
            {
                continue;
            }

            result = result
                .Replace("%" + token + "%", replacement, StringComparison.OrdinalIgnoreCase)
                .Replace("{" + token + "}", replacement, StringComparison.OrdinalIgnoreCase)
                .Replace("$" + token, replacement, StringComparison.OrdinalIgnoreCase);
        }

        return Environment.ExpandEnvironmentVariables(result);
    }

    private static string ResolveLauncherRelativePath(string portableRoot, string value)
    {
        if (Path.IsPathFullyQualified(value))
        {
            return value;
        }

        return ToPortableTokenPath(portableRoot, Path.Combine(portableRoot, value));
    }

    private static string ToPortableTokenPath(string portableRoot, string path)
    {
        var fullRoot = Path.GetFullPath(portableRoot).TrimEnd('\\') + "\\";
        var fullPath = Path.GetFullPath(path);
        return fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)
            ? @"{portableRoot}\" + Path.GetRelativePath(portableRoot, fullPath)
            : fullPath;
    }

    private static void AddPortableLayoutLinks(AppProfile profile, string portableRoot, string appName, Action<string> log)
    {
        AddLayoutChildren(profile, portableRoot, "ProgramFiles", Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), log);
        AddLayoutChildren(profile, portableRoot, "ProgramFilesX86", Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), log);
        AddLayoutChildren(profile, portableRoot, "ProgramData", Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), log);
        AddLayoutChildren(profile, portableRoot, "Local", Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), log);
        AddLayoutChildren(profile, portableRoot, "Roaming", Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), log);
        // Совместимость со старыми пакетами: раньше папки назывались UserLocal/UserRoaming.
        AddLayoutChildren(profile, portableRoot, "UserLocal", Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), log);
        AddLayoutChildren(profile, portableRoot, "UserRoaming", Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), log);

        // Раскладка как на клубном образе: Data\<тот же путь, что на C:>.
        foreach (var (folder, windowsRoot) in DataMirrorRoots())
        {
            AddLayoutChildren(profile, portableRoot, folder, windowsRoot, log);
        }

        var appData = Path.Combine(portableRoot, "AppData");
        if (Directory.Exists(appData))
        {
            profile.Links.Add(new LinkRule
            {
                Name = appName + " AppData",
                Source = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), appName),
                Target = @"{portableRoot}\AppData",
                OverwriteEmptySource = true
            });
            log($"Layout AppData: %APPDATA%\\{appName} -> AppData");
        }
    }

    internal static IEnumerable<(string Folder, string WindowsRoot)> DataMirrorRoots()
    {
        var d = PackageLayout.DataFolder;
        yield return (d + @"\Program Files", Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        yield return (d + @"\Program Files (x86)", Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        yield return (d + @"\ProgramData", Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
        yield return (d + @"\AppData\Local", Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        yield return (d + @"\AppData\Roaming", Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
        yield return (d + @"\AppData\LocalLow", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow"));
    }

    private static void AddLayoutChildren(AppProfile profile, string portableRoot, string folderName, string windowsRoot, Action<string> log)
    {
        var folder = Path.Combine(portableRoot, folderName);
        if (!Directory.Exists(folder) || string.IsNullOrWhiteSpace(windowsRoot))
        {
            return;
        }

        foreach (var child in Directory.GetDirectories(folder))
        {
            var name = Path.GetFileName(child);
            profile.Links.Add(new LinkRule
            {
                Name = name,
                Source = Path.Combine(windowsRoot, name),
                Target = @"{portableRoot}\" + folderName + "\\" + name,
                OverwriteEmptySource = true
            });
            log($"Layout {folderName}: {Path.Combine(windowsRoot, name)} -> {folderName}\\{name}");
        }
    }

    private static void AddPortableLayoutRegistry(AppProfile profile, string portableRoot, Action<string> log)
    {
        foreach (var folderName in new[] { "Reg", "Registry" })
        {
            var folder = Path.Combine(portableRoot, folderName);
            if (!Directory.Exists(folder))
            {
                continue;
            }

            foreach (var reg in Directory.GetFiles(folder, "*.reg", SearchOption.AllDirectories).OrderBy(path => path))
            {
                profile.RegistryFiles.Add(@"{portableRoot}\" + Path.GetRelativePath(portableRoot, reg));
                log($"Reg из layout: {reg}");
            }
        }
    }

    /// <param name="skipped">
    /// Новые папки, отброшенные по несовпадению имени. Нужны для честного отказа: имя пакета
    /// оператор задаёт своё («Rodina RP»), а программа на диске зовётся иначе («Arizona Games
    /// Launcher») — и тогда способ А отвечал «новых папок 0», хотя установка прошла. Поймано
    /// на лаунчере Родины (2026-08-30).
    /// </param>
    private static List<string> DetectChangedDirectories(
        InstallSnapshot before, IReadOnlyCollection<string> tokens, Action<string> log, List<string>? skipped = null)
    {
        var beforeMap = before.Directories.ToDictionary(entry => entry.Path, StringComparer.OrdinalIgnoreCase);
        var changed = new List<string>();
        var after = CaptureDirectories();
        // Снимок «до», снятый старой версией, Common Files не содержит — тогда все его папки
        // показались бы новыми. Корень сравниваем, только если он был в снимке «до».
        var beforeRoots = before.Directories.Select(entry => entry.Root).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in after)
        {
            var name = Path.GetFileName(entry.Path);

            // Временные папки установщика — мимо в любом случае.
            if (IsTemporaryInstallerFolder(entry.Path))
            {
                continue;
            }

            // Reparse-точка (junction/symlink) — это уже портабл-изированная папка ДРУГОГО
            // пакета, а НЕ новая установка (установщик кладёт реальные папки). Если её
            // подхватить в дельту, её имя утечёт в токены и потащит чужой reg: junction
            // C:\Program Files\OpenTTD от прошлой сборки давал токен «openttd» в пакете
            // Notepad++ и тянул в него ключи OpenTTD.
            if (IsReparsePoint(entry.Path))
            {
                continue;
            }

            // НОВАЯ папка верхнего уровня. В Program Files/(x86) установка кладёт свои
            // папки (в т.ч. вендорные, чьё имя ≠ имени проги — «Blackmagic Design» и т.п.) —
            // берём ВСЕ. А в ProgramData/Local/Roaming между снимками много ОС-шума (Package
            // Cache от MSI/WiX, авто-апдейтеры Chrome/Discord, антивирус) — там берём только
            // совпадающие по токенам, иначе снимок утаскивал бы и подменял junction'ом чужую
            // системную папку (деструктивно на бездиске).
            if (!beforeMap.TryGetValue(entry.Path, out var old))
            {
                var inCommonFiles = IsCommonFilesRoot(entry.Root);
                if (SkipCommonFilesEntry(entry, beforeRoots))
                {
                    continue;
                }

                var inProgramFiles = inCommonFiles
                    || SamePath(entry.Root, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles))
                    || SamePath(entry.Root, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
                if (inProgramFiles || MatchesTokens(name, tokens))
                {
                    changed.Add(entry.Path);
                }
                else
                {
                    log($"  пропуск (посторонняя новая папка в системном корне): {entry.Path}");
                    skipped?.Add(entry.Path);
                }

                continue;
            }

            // Уже существовавшая папка лишь изменена по времени: берём только если имя
            // совпадает с приложением — чтобы не тащить чужие папки, которые ОС или
            // другой софт случайно задели между снимками.
            if (entry.LastWriteUtc > old.LastWriteUtc.AddSeconds(2) && MatchesTokens(name, tokens))
            {
                changed.Add(entry.Path);
            }
        }

        changed = DeduplicatePaths(changed);
        log($"После установки найдено папок: {changed.Count}");
        foreach (var path in changed)
        {
            log($"  найдено: {path}");
        }

        return changed;
    }

    private static string? InferMainFolder(IReadOnlyCollection<string> changed, Action<string> log)
    {
        var programFiles = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        };

        var inferred = changed
            .Where(path => programFiles.Any(root => IsUnderRoot(path, root)))
            .OrderByDescending(path => SafeEnumerateExe(path).Any() ? 1 : 0)
            .ThenBy(path => path.Length)
            .FirstOrDefault()
            ?? changed.OrderBy(path => path.Length).FirstOrDefault();

        if (!string.IsNullOrWhiteSpace(inferred))
        {
            log($"Главная папка не указана, выбрана автоматически: {inferred}");
        }

        return inferred;
    }

    private static bool IsUnderRoot(string path, string root)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return false;
        }

        return Path.GetFullPath(path).StartsWith(
            Path.GetFullPath(root).TrimEnd('\\') + "\\",
            StringComparison.OrdinalIgnoreCase);
    }

    // Папки вида "<имя>.bak.<число>" создаёт :relink в Run.bat как резервную копию
    // при перепривязке junction. В свежий портабл их тащить НЕЛЬЗЯ: это бэкап-мусор,
    // он раздувает пакет (могут быть сотни МБ) и плодит дубли/вложенные ссылки.
    // Папка — reparse-точка (junction/symlink)? Такие в discovery/дельту не берём: это
    // уже собранные пакеты, а не новые установки. Ошибка чтения атрибутов => не reparse.
    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (new DirectoryInfo(path).Attributes & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsRelinkBackup(string path)
    {
        var name = Path.GetFileName(path.TrimEnd('\\', '/'));
        return System.Text.RegularExpressions.Regex.IsMatch(
            name, @"\.bak\.\d+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    private static List<DirectoryProbe> CaptureDirectories()
    {
        var result = new List<DirectoryProbe>();
        foreach (var root in WatchRoots())
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            foreach (var directory in EnumerateTopDirectories(root))
            {
                try
                {
                    result.Add(new DirectoryProbe
                    {
                        Root = root,
                        Path = Path.GetFullPath(directory),
                        LastWriteUtc = Directory.GetLastWriteTimeUtc(directory)
                    });
                }
                catch
                {
                    // Some system folders can race with installers. They are not critical for detection.
                }
            }
        }

        return result;
    }

    // Общие компоненты, которые ставятся «заодно» с разными играми: если отдать их одному
    // пакету, второй пакет начнёт драться за тот же путь.
    internal static readonly string[] CommonFilesShared =
    [
        "BattlEye", "EasyAntiCheat", "InstallShield", "Java", "Oracle", "Steam", "Designer",
        "System", "Services", "SpeechEngines", "VMware", "Adobe", "Intel", "Realtek", "NVIDIA Corporation"
    ];

    private static bool IsCommonFilesRoot(string root) =>
        SamePath(root, Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles))
        || SamePath(root, Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFilesX86));

    // Папку Common Files пропускаем, если снимок «до» этого корня не знал (снят старой версией —
    // тогда все его папки показались бы новыми), или это компонент ОС / общий компонент.
    private static bool SkipCommonFilesEntry(DirectoryProbe entry, ISet<string> beforeRoots)
    {
        if (!IsCommonFilesRoot(entry.Root))
        {
            return false;
        }

        var name = Path.GetFileName(entry.Path.TrimEnd('\\'));
        return !beforeRoots.Contains(entry.Root)
               || IsSystemComponentFolder(name)
               || CommonFilesShared.Contains(name, StringComparer.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> WatchRoots()
    {
        yield return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        // Program Files\Common Files — сюда вендоры кладут службы и общие компоненты (служба
        // LoadingBay, Epic Online Services, Rockstar). Сам Common Files — системный и пропускается
        // целиком, поэтому служба лаунчера на чистом ПК пропадала (live 18.12, Once Human).
        yield return Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFilesX86);

        // %LOCALAPPDATA%\Programs — стандартное место установки electron-builder: там живут
        // Obsidian, Discord, GitHub Desktop, Sirus и игровые RP-лаунчеры. Сама папка
        // «Programs» существует задолго до установки, поэтому в снимке по верхнему уровню
        // новое приложение НЕ появлялось никогда: способ А отвечал «новых папок 0» на любом
        // Electron-приложении. Поймано на лаунчере Родины (2026-08-30).
        yield return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs");
        yield return Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        // Documents\My Games — стандартная папка сейвов игр. Ищем в ней подпапку игры по
        // токену (Skyrim/Fallout/Civ/… держат сейвы тут), иначе на клиенте они теряются.
        // Сам Documents НЕ сканируем — там личные файлы (риск утащить не то).
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "My Games");
        // %USERPROFILE%\Saved Games — вторая стандартная папка сейвов Windows (Ubisoft-серии,
        // Cyberpunk, Fallout 76…). Без неё сейвы оттуда пропадали на клиенте при каждом ребуте.
        yield return PortableEngine.SavedGamesRoot();
    }

    private static IEnumerable<string> EnumerateTopDirectories(string root)
    {
        try
        {
            return Directory.EnumerateDirectories(root).ToList();
        }
        catch
        {
            return [];
        }
    }

    private static string? MapPortableTarget(string source)
    {
        var full = Path.GetFullPath(source).TrimEnd('\\');
        // My Games проверяем ПЕРВЫМ: он под Documents, но это данные игр — маппим в пакет
        // как MyGames\<игра>, чтобы сейвы ехали с портаблом.
        return TryMap(full, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "My Games"), "MyGames")
            ?? TryMap(full, PortableEngine.SavedGamesRoot(), "SavedGames")
            // Сам Documents — только для папок, которые сюда УЖЕ отобраны поимённо
            // (см. DiscoverGameDataDirectories: точное совпадение с названием игры).
            // Массовый обход Documents по-прежнему запрещён: там личные файлы.
            ?? TryMap(full, Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Documents")
            ?? TryMap(full, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ProgramFiles")
            ?? TryMap(full, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "ProgramFilesX86")
            ?? TryMap(full, Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ProgramData")
            ?? TryMap(full, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Local")
            ?? TryMap(full, Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Roaming");
    }

    private static string? TryMap(string full, string root, string portableFolder)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return null;
        }

        var normalizedRoot = Path.GetFullPath(root).TrimEnd('\\') + "\\";
        if (!full.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // Какие папки брать — решают корни выше; КУДА класть — общее правило раскладки:
        // Data\<тот же путь, что на C:> (portableFolder остался только как метка корня).
        return PackageLayout.TargetToken(full);
    }

    private static string? FindBestLauncher(IEnumerable<string> roots, IReadOnlyCollection<string> tokens, Action<string> log)
    {
        var candidates = new List<(string Path, int Score)>();
        foreach (var root in roots.Where(Directory.Exists))
        {
            foreach (var exe in SafeEnumerateExe(root).Take(5000))
            {
                var score = ScoreLauncher(exe, tokens, root);
                if (score > 0)
                {
                    candidates.Add((exe, score));
                }
            }
        }

        var best = candidates
            .OrderByDescending(candidate => candidate.Score)
            .ThenBy(candidate => candidate.Path.Length)
            .FirstOrDefault();

        if (best.Path is not null)
        {
            log($"Лучший .exe: {best.Path} (score {best.Score})");
        }

        return best.Path;
    }

    private static IEnumerable<string> SafeEnumerateExe(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        var budget = 20000; // потолок просмотренных папок — без зависаний на огромных деревьях
        while (pending.Count > 0 && budget-- > 0)
        {
            var current = pending.Pop();
            IEnumerable<string> files = [];
            IEnumerable<string> directories = [];

            try
            {
                files = Directory.EnumerateFiles(current, "*.exe");
                directories = Directory.EnumerateDirectories(current);
            }
            catch
            {
                continue;
            }

            foreach (var file in files)
            {
                yield return file;
            }

            foreach (var directory in directories)
            {
                // Не идём по junction/symlink — иначе уйдём в цель ссылки (в т.ч. в саму
                // portable-папку при повторной сборке) и можем зациклиться.
                try
                {
                    if (new DirectoryInfo(directory).Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        continue;
                    }
                }
                catch
                {
                    continue;
                }

                pending.Push(directory);
            }
        }
    }

    // «Главные» exe, которые программы САМИ регистрируют в App Paths при установке — эталон
    // «что именно запускает пользователь». Поймано живым тестом: у 7-Zip рядом лежат два
    // равных по формальным признакам GUI-exe (7zFM.exe — File Manager и 7zG.exe), скорер брал
    // 7zG.exe, а и App Paths, и ярлык в меню Пуск указывают на 7zFM.exe. Читаем один раз.
    private static readonly Lazy<HashSet<string>> RegisteredMainExes = new(() =>
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var roots = new (RegistryKey Hive, string SubKey)[]
        {
            (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths"),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths"),
            (Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths")
        };

        foreach (var (hive, subKey) in roots)
        {
            try
            {
                using var key = hive.OpenSubKey(subKey);
                if (key is null)
                {
                    continue;
                }

                foreach (var name in key.GetSubKeyNames())
                {
                    try
                    {
                        using var child = key.OpenSubKey(name);
                        var path = child?.GetValue("")?.ToString()?.Trim().Trim('"');
                        if (!string.IsNullOrWhiteSpace(path))
                        {
                            result.Add(Path.GetFullPath(path));
                        }
                    }
                    catch
                    {
                        // битая запись App Paths не должна ронять сборку
                    }
                }
            }
            catch
            {
                // недоступная ветка — просто меньше подсказок
            }
        }

        return result;
    });

    private static bool IsRegisteredMainExe(string exe)
    {
        try
        {
            return RegisteredMainExes.Value.Contains(Path.GetFullPath(exe));
        }
        catch
        {
            return false;
        }
    }

    internal static int ScoreLauncher(string exe, IReadOnlyCollection<string> tokens, string? scanRoot = null)
    {
        var fileName = Path.GetFileNameWithoutExtension(exe);
        var lowerPath = exe.ToLowerInvariant();
        var lowerName = fileName.ToLowerInvariant();

        if (LauncherBadWords.Any(word => lowerName.Contains(word, StringComparison.OrdinalIgnoreCase)))
        {
            return -100;
        }

        // Плохие слова раньше искались только в ИМЕНИ файла. Но апдейтеры кладут
        // скачанный пакет обновления в отдельную папку с НОРМАЛЬНЫМ именем exe —
        // напр. ...\sirus-launcher-v2-updater\pending\SirusLauncher-2.0.13.exe.
        // По имени он даже сильнее матчил токены и как крупный инсталлятор
        // выигрывал у настоящего лаунчера. Такой exe внутри updater/pending/cache/
        // temp/crash — это НЕ рабочий лаунчер, отсекаем по сегментам ПУТИ.
        // «temp»/«tmp» намеренно НЕ включены: легитимный лаунчер может оказаться под
        // путём с Temp-предком, и отсечь его хуже, чем пропустить апдейтер. Ключевые
        // маркеры скачанных обновлений/кэша — pending и *-updater — этого достаточно.
        // Сегменты берём только НИЖЕ корня сканирования. Предки корня к программе отношения
        // не имеют: «C:\Users\X\Downloads\App» отсекался как «папка загрузок» (-100), а
        // «D:\Games\2077\…» получал штраф «версионная папка» — оба exe оставались без
        // Run.bat («Запускатель .exe не найден»). Поймано полным прогоном CLI 2026-12-12.
        var dirPart = Path.GetDirectoryName(lowerPath) ?? string.Empty;
        if (!string.IsNullOrEmpty(scanRoot))
        {
            var lowerRoot = scanRoot.TrimEnd('\\', '/').ToLowerInvariant();
            if (dirPart.StartsWith(lowerRoot, StringComparison.Ordinal))
            {
                dirPart = dirPart[lowerRoot.Length..];
            }
        }

        var dirSegments = dirPart.Split('\\', '/', StringSplitOptions.RemoveEmptyEntries);
        if (dirSegments.Any(seg =>
                seg is "pending" or "cache" or "crashpad" or "crashes"
                    or "crashreports" or "download" or "downloads" or "backup" or "backups"
                || seg.EndsWith("-updater", StringComparison.Ordinal)
                || seg.EndsWith("_updater", StringComparison.Ordinal)
                || seg == "updater"))
        {
            return -100;
        }

        var score = 0;
        foreach (var token in tokens)
        {
            var lowerToken = token.ToLowerInvariant();
            if (lowerName.Contains(lowerToken, StringComparison.OrdinalIgnoreCase))
            {
                score += 80;
            }
            else if (lowerPath.Contains(lowerToken, StringComparison.OrdinalIgnoreCase))
            {
                score += 20;
            }
        }

        if (lowerName.Contains("launcher", StringComparison.OrdinalIgnoreCase) ||
            lowerName.Contains("client", StringComparison.OrdinalIgnoreCase) ||
            lowerName.Contains("player", StringComparison.OrdinalIgnoreCase))
        {
            score += 35;
        }

        try
        {
            score += (int)Math.Min(new FileInfo(exe).Length / 1024 / 1024, 30);
        }
        catch
        {
            // ignore
        }

        // Консольная утилита (PE subsystem = CUI) — это НЕ лаунчер: у 7-Zip крупный CLI
        // 7z.exe за счёт размера перебивал оконный 7zFM.exe (то, что реально запускают).
        // Лаунчер/игра — всегда оконное приложение, поэтому консольным даём штраф.
        // Программа сама зарегистрировала этот exe как свой главный — сильнейший сигнал,
        // перебивает эвристики по имени/размеру (иначе у 7-Zip побеждал 7zG.exe вместо 7zFM.exe).
        if (IsRegisteredMainExe(exe))
        {
            score += 150;
        }

        if (IsConsoleSubsystem(exe))
        {
            score -= 60;
        }

        // Squirrel-лаунчеры (GitHub Desktop, Discord, Slack…) держат exe в версионной папке
        // app-<версия>, а в корне — СТАБИЛЬНЫЙ стаб <app>.exe (всегда на текущую версию).
        // Путь app-<версия> МЕНЯЕТСЯ при каждом апдейте → Run.bat с ним сломается. Штрафуем
        // версионный exe, чтобы победил root-стаб. НЕ -100: если стаба нет, версионный —
        // единственный запускатель, пусть остаётся запасным.
        if (dirSegments.Any(seg => seg.StartsWith("app-", StringComparison.OrdinalIgnoreCase)
                && seg.Length > 4 && char.IsDigit(seg[4])))
        {
            score -= 70;
        }

        // Та же беда у Ubisoft Connect, но папка называется иначе: exe лежит в
        // `Ubisoft Game Launcher\patch\13225\UbisoftConnect.exe`, а в корне — стабильные
        // `upc.exe` и `UbisoftConnect.exe`. Номер патча растёт при каждом обновлении, и
        // Run.bat с ним ломается. Поймано живьём: собранный пакет Ubisoft указывал на
        // patch\13225. Штрафуем любой exe, лежащий в ЧИСТО ЧИСЛОВОЙ папке (13225, 1.2.3),
        // а также прямо в папке `patch`/`patches`.
        if (dirSegments.Any(IsVersionedSegment))
        {
            score -= 70;
        }

        return score;
    }

    // Сегмент пути, который меняется при обновлении программы: «13225», «1.2.3.4», «patch».
    // Из-за таких путь запускателя протухает после первого же апдейта лаунчера.
    private static bool IsVersionedSegment(string segment)
    {
        if (segment.Equals("patch", StringComparison.OrdinalIgnoreCase) ||
            segment.Equals("patches", StringComparison.OrdinalIgnoreCase) ||
            PackageVerifier.IsHashVersionSegment(segment))
        {
            return true;
        }

        // Только цифры и точки, и хотя бы одна цифра: «13225», «2.7.1». Имя вроде «x64»
        // сюда не попадает — в нём есть буквы.
        return segment.Length > 0
            && segment.Any(char.IsDigit)
            && segment.All(c => char.IsDigit(c) || c == '.');
    }

    // Поле Subsystem из PE-заголовка: 3 = IMAGE_SUBSYSTEM_WINDOWS_CUI (консоль), 2 = GUI.
    // Смещение Subsystem в Optional Header = 68 и для PE32, и для PE32+ (оно идёт раньше
    // полей, различающихся размером). Любая ошибка чтения => считаем не-консолью (не штрафуем).
    internal static bool IsConsoleSubsystem(string exe)
    {
        try
        {
            using var fs = File.OpenRead(exe);
            using var br = new BinaryReader(fs);
            fs.Seek(0x3C, SeekOrigin.Begin);
            var peOffset = br.ReadInt32();
            if (peOffset <= 0 || peOffset > fs.Length - 4)
            {
                return false;
            }

            fs.Seek(peOffset, SeekOrigin.Begin);
            if (br.ReadUInt32() != 0x00004550) // "PE\0\0"
            {
                return false;
            }

            // peOffset + 4 (сигнатура) + 20 (COFF header) = старт Optional Header; Subsystem на +68.
            fs.Seek(peOffset + 4 + 20 + 68, SeekOrigin.Begin);
            return br.ReadUInt16() == 3;
        }
        catch
        {
            return false;
        }
    }

    private static void ExportRegistry(AppProfile profile, string portableRoot, IReadOnlyCollection<string> tokens, ISet<string> confirmed, Action<string> log)
    {
        var registryRoot = Path.Combine(portableRoot, ConfigStore.PortableDirectoryName, "Registry");
        Directory.CreateDirectory(registryRoot);

        var exported = 0;
        var writtenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var keys = RegistryCandidateKeys(tokens)
            .Concat(SearchRegistryKeys(tokens, log))
            .Concat(UninstallRegistryKeys(tokens))
            .GroupBy(NormalizeRegistryKey, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .Where(key => !IsTooBroadRegistryKey(key))
            .Where(key => !IsForeignLauncherKey(key, confirmed, log))
            .OrderBy(key => key.Length)
            .ToList();

        foreach (var key in keys)
        {
            if (!ProcessReturnsZero(RegExePath, $"query \"{key}\""))
            {
                continue;
            }

            var fileName = SafeFileName(profile.Name + "__" + FriendlyRegistryName(key)) + ".reg";
            var filePath = Path.Combine(registryRoot, fileName);
            if (ProcessReturnsZero(RegExePath, $"export \"{key}\" \"{filePath}\" /y"))
            {
                NormalizeExport(filePath, log);
                if (!PackageTrust.KeepExport(filePath, key, log))
                {
                    continue;
                }

                // Снимок «до/после» ловит всё, что поменялось за время установки — в том числе
                // обновившийся рядом GitHub Desktop или Telegram. Такой ветке в пакете не место.
                if (ForeignSoftware.OwnerOfRegistryFile(profile.Name, filePath) is { } foreignOwner)
                {
                    File.Delete(filePath);
                    log($"Пропущено: {key} — ветка другой программы ({foreignOwner}).");
                    continue;
                }

                profile.RegistryFiles.Add(@"{portableRoot}\" + ConfigStore.PortableDirectoryName + @"\Registry\" + fileName);
                writtenFiles.Add(fileName);
                exported++;
                log($"Реестр экспортирован: {key}");
            }
        }

        RemoveStaleRegistryFiles(registryRoot, profile.Name, writtenFiles, log);

        if (exported == 0)
        {
            log("Связанные ключи реестра не найдены.");
        }
        else
        {
            log($"Reg-файлов добавлено в portable: {exported}");
        }
    }

    // Run.bat импортирует .reg ГЛОБОМ по папке, а не по манифесту. Поэтому при пересборке
    // пакета (переехали на другой диск, сменился путь установки, собрали в ту же папку другое
    // приложение) старые файлы с ПРЕЖНИМИ путями оставались рядом с новыми и перетирали их
    // на клиенте — порядок обхода ФС не определён. Удаляем только СВОИ файлы этого профиля
    // («<Профиль>__*.reg»), которых больше нет в манифесте. Файлы оператора (install.reg и
    // прочие без «__») и reg игр (они в подпапке Games) не трогаем.
    private static void RemoveStaleRegistryFiles(string registryRoot, string profileName, ISet<string> keep, Action<string> log)
    {
        var prefix = SafeFileName(profileName) + "__";
        var removed = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(registryRoot, "*.reg", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(file);
                if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || keep.Contains(name))
                {
                    continue;
                }

                try
                {
                    File.Delete(file);
                    removed++;
                }
                catch (Exception ex)
                {
                    log($"  не удалось убрать устаревший reg-файл {name}: {ex.Message}");
                }
            }
        }
        catch
        {
            // недоступная папка не должна ронять сборку
        }

        if (removed > 0)
        {
            log($"Убрано устаревших reg-файлов прошлой сборки: {removed}.");
        }
    }

    private static IEnumerable<string> RegistryCandidateKeys(IReadOnlyCollection<string> tokens)
    {
        foreach (var token in tokens)
        {
            yield return $@"HKEY_CURRENT_USER\SOFTWARE\{token}";
            yield return $@"HKEY_LOCAL_MACHINE\SOFTWARE\{token}";
            yield return $@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\{token}";
        }
    }

    // Ключ принадлежит ИЗВЕСТНОЙ платформе-лаунчеру? Если да и эта платформа НЕ
    // подтверждена (не её мы собираем) — это чужой ключ (напр. Steam при сборке Ubisoft),
    // его в пакет тащить нельзя. Защищает generic-экспорт от кросс-контаминации, когда
    // в paths/токены затесалась папка другого лаунчера.
    private static readonly (string Fragment, string App)[] ForeignVendorFragments =
    [
        (@"\Valve\Steam", "Steam"), ("Steam App", "Steam"),
        ("Epic Games", "Epic"), ("EpicGames", "Epic"),
        ("Blizzard Entertainment", "BattleNet"), ("Battle.net", "BattleNet"),
        ("Electronic Arts", "EA"), ("EA Desktop", "EA"), (@"\Origin", "EA"),
        ("Ubisoft", "Ubisoft"), ("Uplay", "Ubisoft"),
        ("GOG.com", "GOG"),
        ("Rockstar Games", "Rockstar"),
        ("Wargaming.net", "Wargaming"),
        (@"\Lesta", "Lesta"),
        ("Riot Games", "Riot"),
        ("Battlestate Games", "BattleState"),
        (@"\4game", "4game"), (@"\Innova", "4game"),
        ("BlueStacks", "BlueStacks"),
        ("Roberts Space Industries", "RSI"), ("Cloud Imperium", "RSI"),
        ("RAGE-MP", "RAGEMP"),
        ("FACEIT", "FACEIT"),
        ("VK Play", "VKPlay"), ("VKPlay", "VKPlay"), ("Mail.Ru", "VKPlay"),
    ];

    private static bool IsForeignLauncherKey(string key, ISet<string> confirmed, Action<string> log)
    {
        foreach (var (fragment, app) in ForeignVendorFragments)
        {
            if (ContainsVendorFragment(key, fragment) && !confirmed.Contains(app))
            {
                log($"Пропущен чужой ключ ({app}, не собирается): {key}");
                return true;
            }
        }

        return false;
    }

    // Фрагмент должен заканчиваться на ГРАНИЦЕ сегмента пути (дальше '\' или конец):
    // голый Contains ложно метил «…\Original War» как Origin (EA) и «…\Innovative Soft»
    // как Innova (4game) — ключи СВОЕЙ программы выкидывались из экспорта как чужие.
    private static bool ContainsVendorFragment(string key, string fragment)
    {
        var start = 0;
        while (true)
        {
            var idx = key.IndexOf(fragment, start, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                return false;
            }

            var end = idx + fragment.Length;
            if (end >= key.Length || key[end] == '\\' || key[end] == ' ')
            {
                return true;
            }

            start = idx + 1;
        }
    }

    private static IEnumerable<string> SearchRegistryKeys(IReadOnlyCollection<string> tokens, Action<string> log)
    {
        var keyRoots = new[]
        {
            @"HKCU\SOFTWARE",
            @"HKLM\SOFTWARE",
            @"HKLM\SOFTWARE\WOW6432Node"
        };

        // Ищем ОБХОДОМ РЕЕСТРА на ограниченную глубину, а не `reg query /s`.
        // Почему: `/k` без `/s` смотрит только ПРЯМЫХ детей SOFTWARE, и ключи вида
        // HKCU\SOFTWARE\<Вендор>\<Игра> не находились вовсе (замер: /f MediaPlayer /k → 0,
        // с /s → 151) — на клиенте игра каждый раз просила настройку. Но `/s` рекурсивно
        // сканирует весь куст на КАЖДЫЙ токен × 3 корня и вешает сборку на минуты
        // (поймано живым прогоном). Обход .NET на 2 уровня (вендор → продукт) закрывает
        // нужный случай и работает за доли секунды.
        foreach (var (hive, prefix, subKey) in RegistrySearchRoots())
        {
            foreach (var key in EnumerateRegistryKeysBounded(hive, prefix, subKey, depth: 2))
            {
                var name = key.Name;
                var matched = tokens.FirstOrDefault(token =>
                    token.Length >= 4 && ContainsTokenAtWordStart(name, token));
                if (matched is not null && IsUsefulRegistryKey(key.FullPath, matched))
                {
                    yield return key.FullPath;
                }
            }
        }
    }

    private static IEnumerable<(RegistryKey Hive, string Prefix, string SubKey)> RegistrySearchRoots()
    {
        yield return (Registry.CurrentUser, @"HKEY_CURRENT_USER\SOFTWARE", "SOFTWARE");
        yield return (Registry.LocalMachine, @"HKEY_LOCAL_MACHINE\SOFTWARE", "SOFTWARE");
        yield return (Registry.LocalMachine, @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node", @"SOFTWARE\WOW6432Node");
    }

    // Обход подключей на глубину depth. Имя ключа + полный путь; ошибки доступа к отдельным
    // ветвям пропускаем (часть HKLM закрыта даже админу).
    private static IEnumerable<(string Name, string FullPath)> EnumerateRegistryKeysBounded(
        RegistryKey hive, string prefix, string subKey, int depth)
    {
        RegistryKey? root = null;
        try { root = hive.OpenSubKey(subKey); }
        catch { root = null; }
        if (root is null)
        {
            yield break;
        }

        using (root)
        {
            string[] names;
            try { names = root.GetSubKeyNames(); }
            catch { yield break; }

            foreach (var name in names)
            {
                yield return (name, prefix + "\\" + name);

                if (depth <= 1)
                {
                    continue;
                }

                foreach (var child in EnumerateRegistryKeysBounded(hive, prefix + "\\" + name, subKey + "\\" + name, depth - 1))
                {
                    yield return child;
                }
            }
        }
    }

    private static IEnumerable<string> UninstallRegistryKeys(IReadOnlyCollection<string> tokens)
    {
        var strongTokens = tokens
            .Where(IsStrongRegistryToken)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (strongTokens.Count == 0)
        {
            yield break;
        }

        var roots = new (RegistryKey Hive, string SubKey, string FullPath)[]
        {
            (Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", @"HKEY_CURRENT_USER\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall", @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall")
        };

        foreach (var (hive, subKey, fullPath) in roots)
        {
            using var root = hive.OpenSubKey(subKey);
            if (root is null)
            {
                continue;
            }

            foreach (var childName in root.GetSubKeyNames())
            {
                using var child = root.OpenSubKey(childName);
                if (child is null)
                {
                    continue;
                }

                var haystack = string.Join(" ", new[]
                {
                    child.GetValue("DisplayName")?.ToString(),
                    child.GetValue("InstallLocation")?.ToString(),
                    child.GetValue("UninstallString")?.ToString(),
                    child.GetValue("QuietUninstallString")?.ToString(),
                    child.GetValue("DisplayIcon")?.ToString(),
                    child.GetValue("Publisher")?.ToString(),
                    child.GetValue("MenuDirectory")?.ToString()
                }.Where(value => !string.IsNullOrWhiteSpace(value)));

                if (strongTokens.Any(token => haystack.Contains(token, StringComparison.OrdinalIgnoreCase)))
                {
                    yield return fullPath + "\\" + childName;
                }
            }
        }
    }

    private static bool IsStrongRegistryToken(string token)
    {
        return token.Length >= 4 && !TokenStopWords.Contains(token, StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsUsefulRegistryKey(string key, string token)
    {
        if (IsTooBroadRegistryKey(key))
        {
            return false;
        }

        // Для Uninstall-ветки токен должен быть в ИМЕНИ листового подключа
        // (…\Uninstall\<имя с токеном>, без дальнейшей вложенности). Прежняя форма
        // была тавтологией (всегда true) — фильтр не работал, и /f-поиск мог
        // протащить «не свои» uninstall-записи.
        const string uninstallMarker = @"\microsoft\windows\currentversion\uninstall";
        var lower = NormalizeRegistryKey(key).ToLowerInvariant();
        var idx = lower.IndexOf(uninstallMarker, StringComparison.Ordinal);
        if (idx < 0)
        {
            return true;
        }

        var leaf = lower[(idx + uninstallMarker.Length)..].TrimStart('\\');
        return leaf.Length > 0
            && !leaf.Contains('\\')
            && leaf.Contains(token.ToLowerInvariant(), StringComparison.Ordinal);
    }

    // Список должен совпадать с RegistryGameCollector.IsTooBroadRegistryKey — раньше здесь
    // блокировались только три корня SOFTWARE, поэтому билдер экспортировал ЦЕЛИКОМ ветки
    // вроде HKCU\SOFTWARE\Microsoft (замер: 9.5 МБ), а Run.bat импортировал их на КАЖДОМ
    // старте на КАЖДОМ клубном ПК. Триггер бытовой: установщик тянет WebView2 → появляется
    // папка «Program Files (x86)\Microsoft» → EnrichTokens даёт токен «Microsoft».
    private static bool IsTooBroadRegistryKey(string key)
    {
        var normalized = NormalizeRegistryKey(key).TrimEnd('\\');
        var roots = new[]
        {
            @"HKEY_CURRENT_USER\SOFTWARE",
            @"HKEY_LOCAL_MACHINE\SOFTWARE",
            @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node"
        };

        var containers = new[]
        {
            "",
            @"\Microsoft",
            @"\Microsoft\Windows",
            @"\Microsoft\Windows\CurrentVersion",
            @"\Microsoft\Windows\CurrentVersion\Uninstall",
            @"\Classes"
        };

        return roots.Any(root => containers.Any(container =>
            string.Equals(normalized, root + container, StringComparison.OrdinalIgnoreCase)));
    }

    private static IEnumerable<string> ParseRegQueryKeys(string output, string token)
    {
        string? currentKey = null;
        var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawLine in SplitLines(output))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("HKEY_", StringComparison.OrdinalIgnoreCase))
            {
                currentKey = line;
            }

            if (currentKey is not null &&
                line.Contains(token, StringComparison.OrdinalIgnoreCase) &&
                emitted.Add(currentKey))
            {
                yield return currentKey;
            }
        }
    }

    private static bool ProcessReturnsZero(string fileName, string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        });

        if (process is null)
        {
            return false;
        }

        // Сливаем оба перенаправлённых потока, иначе чатти-процесс может
        // заполнить буфер pipe, заблокироваться и ложно «истечь по таймауту».
        var outTask = process.StandardOutput.ReadToEndAsync();
        var errTask = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(ExternalProcessTimeoutMs))
        {
            TryKill(process);
            return false;
        }

        outTask.GetAwaiter().GetResult();
        errTask.GetAwaiter().GetResult();
        return process.ExitCode == 0;
    }

    private static string CaptureProcessOutput(string fileName, string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        });

        if (process is null)
        {
            return "";
        }

        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(ExternalProcessTimeoutMs))
        {
            TryKill(process);
            return "";
        }

        return outputTask.GetAwaiter().GetResult() + Environment.NewLine + errorTask.GetAwaiter().GetResult();
    }

    private static void TryKill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch
        {
            // The process may have exited between timeout detection and kill.
        }
    }

    private static IEnumerable<string> SplitLines(string text)
    {
        return text.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
    }

    internal static IReadOnlyCollection<string> BuildTokens(string appName, string mainFolder)
    {
        var values = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddTokenSet(values, appName);

        if (!string.IsNullOrWhiteSpace(mainFolder))
        {
            AddTokenSet(values, Path.GetFileName(mainFolder.TrimEnd('\\')));
        }

        // Склейка слов имени («UbisoftGameLauncher») — специфичный токен и остаётся.
        // НО: если после отсева коротких слов осталось одно родовое слово, склейка вырождается
        // в него же и проскакивает мимо стоп-листа. Живой случай: «EA Desktop» → «EA» короче
        // трёх букв → склейка = «Desktop» → в токены попадали «Desktop» и «DesktopLauncher»,
        // и пакет EA утащил Telegram Desktop (2,3 ГБ переписки), Docker Desktop и GitHub
        // Desktop внутрь себя. Поэтому склейку тоже проверяем по стоп-листу.
        var joined = string.Concat(SplitWords(appName));
        if (joined.Length >= 3 && !TokenStopWords.Contains(joined, StringComparer.OrdinalIgnoreCase))
        {
            values.Add(joined);
            values.Add(joined + "Launcher");
        }

        // Финальный фильтр: ни один токен не имеет права быть родовым словом — как бы он
        // ни получился (из имени, из имени папки, из склейки).
        return values
            .Where(value => value.Length >= 3)
            .Where(value => !TokenStopWords.Contains(value, StringComparer.OrdinalIgnoreCase))
            .ToList();
    }

    private static IReadOnlyCollection<string> EnrichTokens(IReadOnlyCollection<string> tokens, IEnumerable<string> paths)
    {
        var values = new HashSet<string>(tokens, StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            AddTokenSet(values, Path.GetFileName(path.TrimEnd('\\')));
        }

        return values
            .Where(value => value.Length >= 3)
            .Where(value => !TokenStopWords.Contains(value, StringComparer.OrdinalIgnoreCase))
            .ToList();
    }

    private static void AddTokenSet(HashSet<string> values, string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        var trimmed = value.Trim();
        // НЕ добавляем токен, который сам является стоп-словом ("Launcher", "App",
        // "Games"…): иначе leaf-папка вроде "…\Rockstar Games\Launcher" даёт токен
        // "launcher", и он матчит ВСЕ чужие лаунчеры (Epic/Ubisoft/RSI/DayZ) —
        // их данные утекают в чужой пакет. Многословные имена ("Ubisoft Game
        // Launcher") стоп-словом не являются и остаются (они специфичны).
        if (!TokenStopWords.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
        {
            values.Add(trimmed);
        }

        var compactRaw = Regex.Replace(trimmed, @"[^\p{L}\p{Nd}]+", "");
        if (compactRaw.Length >= 3 && !TokenStopWords.Contains(compactRaw, StringComparer.OrdinalIgnoreCase))
        {
            values.Add(compactRaw);
        }

        var words = SplitWords(value)
            .Where(word => !TokenStopWords.Contains(word, StringComparer.OrdinalIgnoreCase))
            .ToList();

        foreach (var word in words)
        {
            values.Add(word);
        }

        if (words.Count > 1)
        {
            values.Add(string.Join(" ", words));
            values.Add(string.Concat(words));
        }
    }

    private static IEnumerable<string> SplitWords(string value)
    {
        return WordRegex()
            .Matches(value)
            .Select(match => match.Value)
            .Where(word => word.Length >= 3);
    }

    internal static bool MatchesTokens(string value, IReadOnlyCollection<string> tokens)
    {
        return tokens.Any(token => ContainsTokenAtWordStart(value, token));
    }

    // Токен должен совпасть с ЦЕЛЫМ словом: начаться на границе слова И на ней закончиться.
    // Раньше конец слова не проверялся, и родовой токен из многословного имени захватывал
    // чужие папки: имя «Video Studio Pro» давало токен «Pro», он матчил «Protection»
    // (Defender ATP) и «Programs» — то есть в пакет уезжал КОРЕНЬ всех per-user установок.
    // camelCase учитываем: «sirus» по-прежнему ловит «SirusLauncher» (граница — заглавная
    // после строчной), а «bluestacks» — «BlueStacks_nxt» (граница — «_»).
    internal static bool ContainsTokenAtWordStart(string value, string token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        var idx = value.IndexOf(token, StringComparison.OrdinalIgnoreCase);
        while (idx >= 0)
        {
            if (IsTokenWordStart(value, idx) && IsTokenWordEnd(value, idx + token.Length))
            {
                return true;
            }

            idx = value.IndexOf(token, idx + 1, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    // Начало слова: начало строки либо предыдущий символ — не буква (пробел, «-», «_», цифра).
    private static bool IsTokenWordStart(string value, int index)
    {
        return index == 0 || !char.IsLetter(value[index - 1]);
    }

    // Конец слова: конец строки, не-буква, либо camelCase-«горб» — заглавная после строчной
    // («Sirus|Launcher»). Именно эта проверка отсекает «pro» внутри «Programs»/«Protection»,
    // но не ломает CamelCase-имена приложений.
    private static bool IsTokenWordEnd(string value, int index)
    {
        if (index >= value.Length)
        {
            return true;
        }

        var next = value[index];
        if (!char.IsLetter(next))
        {
            return true;
        }

        return char.IsUpper(next) && index > 0 && char.IsLower(value[index - 1]);
    }

    private static bool IsTemporaryInstallerFolder(string path)
    {
        var name = Path.GetFileName(path.TrimEnd('\\'));
        var compact = Regex.Replace(name, @"[^\p{L}\p{Nd}]+", "").ToLowerInvariant();
        if (string.IsNullOrEmpty(compact))
        {
            return false;
        }

        // Точное совпадение имени с любым маркером — самый надёжный сигнал.
        if (TemporaryFolderExactMarkers.Any(marker =>
                compact.Equals(marker, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        // Подстрока — только для однозначно установочных маркеров.
        return InstallerTempSubstringMarkers.Any(marker =>
            compact.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }

    private static string CleanName(string appName, string mainFolder)
    {
        if (!string.IsNullOrWhiteSpace(appName))
        {
            return appName.Trim();
        }

        if (!string.IsNullOrWhiteSpace(mainFolder))
        {
            return Path.GetFileName(mainFolder.TrimEnd('\\'));
        }

        return "PortableApp";
    }

    // Пишет .portable\build-report.txt: что перенесено, reg, запуск, предупреждения —
    // чтобы было видно, «норм ли собрался» портабл, и как проверить целостность.
    private static void WriteBuildReport(AppProfile profile, string portableRoot, Action<string> log)
    {
        try
        {
            var lines = new List<string>
            {
                "ClubPortableLinker — отчёт сборки",
                $"Дата:      {DateTime.Now:yyyy-MM-dd HH:mm:ss}",
                $"Платформа: {profile.Name}",
                $"Пакет:     {portableRoot}",
            };

            var root = (Path.GetPathRoot(Path.GetFullPath(portableRoot)) ?? "").TrimEnd('\\');
            var sysRoot = (Path.GetPathRoot(Environment.SystemDirectory) ?? "").TrimEnd('\\');
            if (string.Equals(root, sysRoot, StringComparison.OrdinalIgnoreCase))
            {
                lines.Add("ВНИМАНИЕ: пакет на системном диске (C:). Для бездисковых ПК лучше игровой диск (D:/E:).");
            }

            lines.Add("");
            lines.Add($"Ссылки ({profile.Links.Count}) — путь Windows -> расположение в пакете:");
            foreach (var l in profile.Links)
            {
                lines.Add($"  {PathTokens.Expand(l.Source, profile)}  ->  {PathTokens.Expand(l.Target, profile)}");
            }

            lines.Add("");
            lines.Add($"Reg-файлы ({profile.RegistryFiles.Count}):");
            foreach (var r in profile.RegistryFiles)
            {
                lines.Add("  " + Path.GetFileName(PathTokens.Expand(r, profile)));
            }

            lines.Add("");
            lines.Add($"Запуск:  {string.Join(", ", profile.Batches.Select(b => b.Name))}");
            lines.Add($"Игры: {profile.Games.Count}");
            lines.Add("");
            lines.Add($"Проверка целостности: ClubPortableLinker.exe --verify-package --package \"{portableRoot}\"");

            var reportPath = Path.Combine(portableRoot, ConfigStore.PortableDirectoryName, "build-report.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
            // UTF-8 С BOM — чтобы кириллица корректно открывалась в любом редакторе.
            File.WriteAllText(reportPath, string.Join(Environment.NewLine, lines), new System.Text.UTF8Encoding(true));
            log($"Отчёт сборки: {reportPath}");
        }
        catch (Exception ex)
        {
            log("Отчёт сборки не записан: " + ex.Message);
        }
    }

    // Явный список в ЖУРНАЛ (не только в build-report.txt): что именно пакет перенесёт
    // и залинкует, какие reg импортит и что запускает. Печатается ПЕРЕД применением —
    // чтобы оператор видел план до необратимых junction/переноса.
    private static void LogBuildPlan(AppProfile profile, Action<string> log)
    {
        var links = profile.AllLinks().ToList();
        var regs = profile.AllRegistryFiles().ToList();
        var batches = profile.AllBatches().ToList();

        log("");
        log("========== ПЛАН ПАКЕТА: что переносится и линкуется ==========");
        log($"Папок (перенос данных на игровой диск + junction на старом пути): {links.Count}");
        foreach (var l in links)
        {
            // Пара путей ДВУМЯ строками: одной строкой (source -> target) в узкой
            // колонке журнала WordWrap рвал пути на 3-4 визуальные строки в кашу.
            log($"  [junction] {PathTokens.Expand(l.Source, profile)}");
            log($"      -> {PathTokens.Expand(l.Target, profile)}");
        }

        log($"Ветки реестра (.reg, импорт при каждом старте): {regs.Count}");
        foreach (var r in regs)
        {
            log("  " + Path.GetFileName(PathTokens.Expand(r, profile)));
        }

        if (profile.Games.Count > 0)
        {
            log($"Игры в пакете: {string.Join(", ", profile.Games.Select(g => g.Name + (g.Enabled ? "" : " [выкл]")))}");
        }

        log($"Запуск: {string.Join(", ", batches.Select(b => Path.GetFileName(PathTokens.Expand(b.Path, profile))))}");
        log("==============================================================");
        log("");
    }

    private static string RequirePortableRoot(string portableRoot)
    {
        if (string.IsNullOrWhiteSpace(portableRoot))
        {
            throw new InvalidOperationException("Укажите папку, куда собрать portable.");
        }

        return Path.GetFullPath(portableRoot);
    }

    private static void Deduplicate(AppProfile profile, Action<string> log)
    {
        // 1) Точные дубли по развёрнутому Source.
        var unique = profile.Links
            .GroupBy(link => Path.GetFullPath(PathTokens.Expand(link.Source, profile)).TrimEnd('\\'), StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();

        // 2) Отсечь .bak.<число> (бэкапы relink) и схлопнуть вложенность: ссылку,
        // чей Source лежит ВНУТРИ Source другой ссылки, убираем — родительская
        // ссылка уже переносит ребёнка (иначе junction-в-junction и двойной перенос).
        var ordered = unique
            .Select(l => (link: l, src: Path.GetFullPath(PathTokens.Expand(l.Source, profile)).TrimEnd('\\')))
            .Where(x => !IsRelinkBackup(x.src))
            .OrderBy(x => x.src.Length)
            .ToList();

        var keptLinks = new List<LinkRule>();
        var keptSources = new List<string>();
        foreach (var (link, src) in ordered)
        {
            var parent = keptSources.FirstOrDefault(root => IsUnderRoot(src, root));
            if (parent is not null)
            {
                log($"Пропуск вложенной ссылки {src} — уже покрыта родительской {parent}.");
                continue;
            }

            keptLinks.Add(link);
            keptSources.Add(src);
        }

        profile.Links = keptLinks;

        profile.RegistryFiles = profile.RegistryFiles
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Несколько платформ пишут в один и тот же Run.bat ({portableRoot}\Run.bat).
        // Дедуп по Path оставит только первый запускатель — об этом надо
        // явно предупредить, иначе второй лаунчер молча потеряется.
        var batchGroups = profile.Batches
            .GroupBy(batch => batch.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        foreach (var group in batchGroups.Where(g => g.Count() > 1))
        {
            var dropped = group.Skip(1).Select(b => b.Name);
            log($"Внимание: несколько запускателей пишут в один файл {group.Key}. " +
                $"Оставлен «{group.First().Name}», пропущены: {string.Join(", ", dropped)}. " +
                "Задайте им разные пути Run-файлов, если нужны оба.");
        }

        profile.Batches = batchGroups.Select(group => group.First()).ToList();
    }

    private static List<string> DeduplicatePaths(IEnumerable<string> paths)
    {
        var distinct = paths
            .Where(Directory.Exists)
            .Select(Path.GetFullPath)
            .Where(p => !IsRelinkBackup(p))           // отсечь .bak.<число> (бэкапы relink)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path.Length)             // родитель (короче) раньше ребёнка
            .ToList();

        // Коллапс вложенности: путь ВНУТРИ уже принятого пропускаем — родительская
        // ссылка уже покрывает ребёнка (иначе получили бы junction внутри junction).
        var kept = new List<string>();
        foreach (var p in distinct)
        {
            if (kept.Any(root => IsUnderRoot(p, root)))
            {
                continue;
            }

            kept.Add(p);
        }

        return kept;
    }

    private static void CopyDirectory(string source, string destination)
    {
        // Рекурсия вручную (а не SearchOption.AllDirectories), чтобы НЕ заходить
        // внутрь junction/symlink: иначе обход пошёл бы по ссылке за пределы папки
        // и мог зациклиться или продублировать данные.
        var sourceRoot = Path.GetFullPath(source);
        var destRoot = Path.GetFullPath(destination);
        var skipRelative = ConfigStore.PortableDirectoryName + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(destRoot);

        var stack = new Stack<string>();
        stack.Push(sourceRoot);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            var targetDir = Path.Combine(destRoot, Path.GetRelativePath(sourceRoot, dir));
            Directory.CreateDirectory(targetDir);

            foreach (var file in Directory.EnumerateFiles(dir))
            {
                var relative = Path.GetRelativePath(sourceRoot, file);
                if (relative.StartsWith(skipRelative, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                File.Copy(file, Path.Combine(destRoot, relative), true);
            }

            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                // junction/symlink не копируем как дерево — у них нет своих данных,
                // это лишь ссылка (часто на уже перенесённые портативные папки).
                if (new DirectoryInfo(sub).Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    continue;
                }

                stack.Push(sub);
            }
        }
    }

    private static bool SamePath(string left, string right)
    {
        return string.Equals(Path.GetFullPath(left).TrimEnd('\\'), Path.GetFullPath(right).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    }

    private static string SafeFileName(string value)
    {
        var safe = value.Replace('\\', '_').Replace('/', '_').Replace(':', '_');
        foreach (var invalid in Path.GetInvalidFileNameChars())
        {
            safe = safe.Replace(invalid, '_');
        }

        return safe;
    }

    private static string FriendlyRegistryName(string key)
    {
        var normalized = NormalizeRegistryKey(key);
        return normalized
            .Replace(@"HKEY_CURRENT_USER\SOFTWARE\", "HKCU_", StringComparison.OrdinalIgnoreCase)
            .Replace(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\", "HKLM_WOW6432_", StringComparison.OrdinalIgnoreCase)
            .Replace(@"HKEY_LOCAL_MACHINE\SOFTWARE\", "HKLM_", StringComparison.OrdinalIgnoreCase)
            .Replace(@"HKEY_CLASSES_ROOT\", "HKCR_", StringComparison.OrdinalIgnoreCase)
            .Replace(@"HKEY_USERS\", "HKU_", StringComparison.OrdinalIgnoreCase)
            .Replace('\\', '_');
    }

    private static string NormalizeRegistryKey(string key)
    {
        return key
            .Replace(@"HKCU\", @"HKEY_CURRENT_USER\", StringComparison.OrdinalIgnoreCase)
            .Replace(@"HKLM\", @"HKEY_LOCAL_MACHINE\", StringComparison.OrdinalIgnoreCase)
            .Replace(@"HKCR\", @"HKEY_CLASSES_ROOT\", StringComparison.OrdinalIgnoreCase)
            .Replace(@"HKU\", @"HKEY_USERS\", StringComparison.OrdinalIgnoreCase)
            .TrimEnd('\\');
    }

    [GeneratedRegex(@"[\p{L}\p{Nd}]+")]
    private static partial Regex WordRegex();
}
