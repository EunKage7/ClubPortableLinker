using System.Text.Json.Serialization;

namespace ClubPortableLinker;

// Рецепт лаунчера v2 (recipes/<id>.json): что линкер знает о платформе — как её узнать, чем
// запускать, что уезжает в пакет, какие ветки реестра её, где путь библиотеки игр и как она
// узнаёт об игре. Раньше всё это было размазано по Is*/Add*Rules, ExportSpecialRegistry,
// LibrarySpecs, LauncherCatalog и сканерам игр. Описание полей — ops/RECIPES.md.
//
// Рецепт — это то, что потом станет .reg и импортируется под админом на КАЖДОМ старте пакета.
// Поэтому загрузчик (RecipeStore) жёстко проверяет, что ключи реестра лежат под собственными
// вендорными ветками рецепта, а свой .ps1 разрешён только рецептам, вшитым в exe.
public sealed class LauncherRecipe
{
    public int SchemaVersion { get; set; }
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Hint { get; set; } = "";
    public string Notes { get; set; } = "";
    public List<string> Aliases { get; set; } = [];

    // Режим для случая «лаунчер переживает откат C:» (стоит в образе или на игровом диске).
    // Эффективный режим на конкретном ПК решает вердикт, а не рецепт.
    public string Mode { get; set; } = "full";
    public string ModeReason { get; set; } = "";
    public List<string> AllowedModes { get; set; } = [];
    public RecipeVerified? Verified { get; set; }

    public RecipeDetect Detect { get; set; } = new();
    public List<RecipeVariant> Variants { get; set; } = [];
    public RecipeLauncher? Launcher { get; set; }
    public List<RecipeFolder> Folders { get; set; } = [];
    public RecipeRegistry Registry { get; set; } = new();
    public RecipeLibrary? Library { get; set; }
    public RecipeGames? Games { get; set; }
    // Сессия аккаунта (Discord, Roblox): в пакете её быть не должно — клуб общий, следующий
    // клиент оказался бы в чужом аккаунте. Run.bat стирает эти пути перед каждым запуском.
    public List<RecipeFolder> Secrets { get; set; } = [];

    // Папки (хвост пути), права которых лаунчер переписывает сам. Явные права он стирает, поэтому
    // при закрытии пакета такая папка получает их только по наследству (PackageAcl).
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<string> SelfAclFolders { get; set; } = [];

    // Службы, которым установщик дал права обычным пользователям: имя и вывод «sc sdshow» с настоящей
    // установки. Нужны старым пакетам: там службу уже пересоздал Run.bat, и исходных прав не осталось.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<RecipeService> Services { get; set; } = [];

    // Программа обновляется в новую папку рядом со старой: `<хвост пути>\*\<файл>`, где файл — тот, что
    // она пишет последним. Пока его нет, папка недокачана, и Run.bat её не запускает (VersionFolder).
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? VersionReady { get; set; }

    // Вход лежит не в папке программы, а в диспетчере учётных данных Windows: имена записей.
    // Пакет сохраняет их и возвращает после отката (PackageCredentials). Только у встроенных рецептов.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<string> Credentials { get; set; } = [];

    // Записан линкером после удачной репетиции (RecipeLearner). Такой рецепт линкер вправе
    // обновить сам, а разведка при сборке продолжает его дополнять (новая версия, новые папки).
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool Learned { get; set; }

    // Откуда прочитан и вшит ли в exe — для журнала и правила «свой .ps1 только у встроенных».
    [JsonIgnore] public string SourceFile { get; set; } = "";
    [JsonIgnore] public bool BuiltIn { get; set; }
}

public sealed class RecipeService
{
    public string Name { get; set; } = "";
    public string Sddl { get; set; } = "";
}

public sealed class RecipeVerified
{
    public string? Mode { get; set; }
    public List<RecipeFact> Facts { get; set; } = [];
    public string ToVerify { get; set; } = "";
}

public sealed class RecipeFact
{
    public string Date { get; set; } = "";
    public string What { get; set; } = "";
    public string How { get; set; } = "";
}

public sealed class RecipeDetect
{
    public List<RecipeMatch> Match { get; set; } = [];
    public List<RecipeMatch> Exclude { get; set; } = [];
    public List<RecipeInstall> Install { get; set; } = [];
}

// On: name (имя профиля) | path (папки, которые собирают) | link (источник ссылки профиля) |
//     link-target (цель ссылки — у Ubisoft пакет с его именем подтверждает его самого).
// Kind: contains | word (целое слово, MatchesAppName) | segment (сегмент пути, HasPathSegment) |
//     equals | prefix.
public sealed class RecipeMatch
{
    public string On { get; set; } = "";
    public string Kind { get; set; } = "";
    public List<string> Any { get; set; } = [];
}

public sealed class RecipeInstall
{
    public string Dir { get; set; } = "";
    public string? Marker { get; set; }
}

public sealed class RecipeVariant
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public RecipeVariantWhen When { get; set; } = new();
    public RecipeVariantOverride? Override { get; set; }
}

public sealed class RecipeVariantWhen
{
    public string? File { get; set; }
    public RecipeFileVersion? FileVersion { get; set; }
    public RecipeRegistryCondition? Registry { get; set; }
}

public sealed class RecipeFileVersion
{
    public string? Min { get; set; }
    public string? Below { get; set; }
}

public sealed class RecipeRegistryCondition
{
    public string Key { get; set; } = "";
    public string? Value { get; set; }
    [JsonPropertyName("Equals")] public string? EqualsValue { get; set; }
}

public sealed class RecipeVariantOverride
{
    public string? Mode { get; set; }
}

public sealed class RecipeLauncher
{
    public List<string> Exe { get; set; } = [];
    public RecipeRoot Root { get; set; } = new();
    public RecipeBatch? Batch { get; set; }
}

// ParentNamed: корень = ближайшая папка-предок exe с этим именем (иначе — папка exe).
// ExeDir: корень = папка exe.
public sealed class RecipeRoot
{
    public string? ParentNamed { get; set; }
    public bool ExeDir { get; set; }
}

public sealed class RecipeBatch
{
    public string Name { get; set; } = "";
    public string Args { get; set; } = "%*";
    // exe — рабочая папка = папка exe; root — корень лаунчера.
    public string WorkDir { get; set; } = "exe";
    // Запускать по пути на C: (через ссылку), а не по папке пакета. Для лаунчеров, которые сверяют
    // свой путь с местом установки: WGC с диска D: отвечал «уже установлен» (8015) и закрывался.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool FromWindowsPath { get; set; }
}

public sealed class RecipeFolder
{
    public string Path { get; set; } = "";
    public string Why { get; set; } = "";
    // Файл новой версии программы. Он есть — значит эту папку новая версия опустошила сама, и пустой
    // она быть может (Epic: перешёл на новый лаунчер и забрал настройки старого).
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ReplacedBy { get; set; }
}

public sealed class RecipeRegistry
{
    public List<string> Export { get; set; } = [];
    public RecipeOwns Owns { get; set; } = new();
}

public sealed class RecipeOwns
{
    // Без корня куста: «SOFTWARE\Ubisoft». Покрывает HKCU\…, HKLM\… и HKLM\SOFTWARE\WOW6432Node\….
    public List<string> Prefixes { get; set; } = [];
    public List<string> Markers { get; set; } = [];
    // Папки лаунчера, где рецепту можно править файлы (Library.Files, Games.Write с File).
    public List<string> Folders { get; set; } = [];
}

public sealed class RecipeLibrary
{
    public List<string> Files { get; set; } = [];
    public string? Key { get; set; }
    public List<string> Folders { get; set; } = [];
    // Свой скрипт «Library-<Имя>.ps1», вшитый в exe рядом с рецептом. Имя файла попадает в
    // пакет как есть (.portable\Library-<Имя>.ps1) и в метки PreRun.
    public string? Script { get; set; }
}

public sealed class RecipePathStyle
{
    public string Slash { get; set; } = "\\";
    public bool Trailing { get; set; }
}

public sealed class RecipeGames
{
    public string Discovery { get; set; } = "none";
    public RecipeGamesRegistry? Registry { get; set; }
    public RecipeGamesFiles? Files { get; set; }
    public RecipeGamesDiskScan? DiskScan { get; set; }
    public RecipeGamesOnDisk? OnDisk { get; set; }
    public List<RecipeRegistryWrite> Write { get; set; } = [];
}

public sealed class RecipeGamesRegistry
{
    public List<string> Roots { get; set; } = [];
    public string? Root { get; set; }
    public string Id { get; set; } = "subkey";
    public string? InstallDirValue { get; set; }
    // Запасные имена значения с путём, по порядку (EA: «Install Dir», потом «InstallDir»).
    public List<string> InstallDirValues { get; set; } = [];
    public RecipePathStyle? PathStyle { get; set; }
    public List<string> ConfirmKeys { get; set; } = [];
    public string? Hook { get; set; }
    // Имя игры: «subkey» (имя подключа), «folder» (последняя папка пути), «value:<Имя>».
    public string Name { get; set; } = "subkey";
    // Имя, если из папки его не достать. {id} — имя подключа.
    public string? NameFallback { get; set; }
    // Подключи, которые не игры (Battle.net: сам клиент «Battle.net» и «Agent»).
    public List<string> SkipSubkeys { get; set; } = [];
    // Без пути запись не игра (Ubisoft). Иначе игра показывается с «папка неизвестна».
    public bool RequireInstallDir { get; set; }
    // Откуда сведения — для журнала (--list-games, --sync-games).
    public string? Source { get; set; }

    [JsonIgnore]
    public IEnumerable<string> AllRoots =>
        (Root is { Length: > 0 } ? [Root] : Array.Empty<string>()).Concat(Roots);

    [JsonIgnore]
    public IEnumerable<string> AllInstallDirValues =>
        (InstallDirValue is { Length: > 0 } ? [InstallDirValue] : Array.Empty<string>()).Concat(InstallDirValues);
}

public sealed class RecipeGamesFiles
{
    public string Dir { get; set; } = "";
    public string Pattern { get; set; } = "";
    public string? Format { get; set; }
    public string? InstallDirKey { get; set; }
    // Свойство с именем игры (Epic: DisplayName). Нет имени — манифест пропускается.
    public string? NameKey { get; set; }
}

public sealed class RecipeGamesDiskScan
{
    public string? Marker { get; set; }
    public string Trigger { get; set; } = "auto";
    public string? Fallback { get; set; }
}

public sealed class RecipeGamesOnDisk
{
    // Файл или папка в корне игры (uplay_install.state, .build.info, .egstore).
    public string? Marker { get; set; }
    // Текст, который обязан быть в файле-маркере. Нужен, когда маркер общий у двух лаунчеров:
    // game_info.xml есть и у Wargaming, и у Lesta, отличается только издатель внутри.
    public string? MarkerContains { get; set; }
    public string? IdHook { get; set; }
    // Код из файлов игры → имя, под которым её помнит лаунчер (Blizzard: «sc2» → «StarCraft II»).
    public Dictionary<string, string> IdNames { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    // Какие значения вправе прописать хук, если ветку назвал сам файл игры (EA installerdata.xml).
    // Пусто — такие записи не пишутся вовсе. Проверяет GameWriteGuard.
    public List<string> HookValues { get; set; } = [];
}

// Как прописать игру: ветка реестра {Key, Value, Data} или файл лаунчера
// {File, Format, AppendUnder, Element, UniqueBy} (WGC: preferences.xml).
public sealed class RecipeRegistryWrite
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
    public string Data { get; set; } = "";
    public string? File { get; set; }
    public string? Format { get; set; }
    public string? AppendUnder { get; set; }
    public string? Element { get; set; }
    public string? UniqueBy { get; set; }
    // Чем начать файл, если его ещё нет. Пусто — без файла ничего не пишем.
    public string? Create { get; set; }
}
