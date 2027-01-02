using System.Text;

namespace ClubPortableLinker;

// Путь библиотеки игр у лаунчеров. На чистом клубном ПК лаунчер должен сразу ставить и искать
// игры на игровом диске (D:\Games, D:\OnlineGames…), а не в своём пути по умолчанию на C: —
// бездиск откатывает C: при перезагрузке, и игра «пропадает».
//
// Каждый лаунчер хранит этот путь по-своему (yaml, json, ini), поэтому у каждого — свой
// маленький .ps1 в .portable, а PortablePreRun.bat находит библиотеку на диске и вызывает его.
// Правило общее для всех скриптов: путь меняем, только если он пустой, лежит на системном
// диске или ведёт в несуществующую папку. Осознанный выбор клуба (E:\Games) не трогаем.
//
// Где что лежит — проверено на этом ПК 18.12 (файлы и поля); что подхватывает сам лаунчер
// после правки — помечено в описании каждого.
public static partial class AutoPortableBuilder
{
    internal sealed record LibrarySpec(
        string Id,
        Func<AppProfile, IReadOnlyCollection<string>, ISet<string>, bool> Applies,
        string[] OwnFolders,
        string Script,
        bool WithoutLibrary = false);

    // Строка в Library-<Имя>.ps1: то, что выше неё, папки игр не требует и выполняется всегда.
    internal const string LibraryNeededMark = "# --- дальше нужна папка игр ---";
    private const string LibraryNeededCheck = "if ([string]::IsNullOrWhiteSpace($Lib) -or -not (Test-Path -LiteralPath $Lib)) { exit 0 }";

    // Общая шапка + тело. С меткой проверка папки игр переезжает из шапки на место метки.
    internal static (string Script, bool WithoutLibrary) ComposeLibraryScript(string body) =>
        body.Contains(LibraryNeededMark, StringComparison.Ordinal)
            ? (LibraryScriptHeader.Replace(LibraryNeededCheck, "") + body.Replace(LibraryNeededMark, LibraryNeededCheck), true)
            : (LibraryScriptHeader + body, false);

    // Общая часть каждого скрипта: решить, можно ли менять текущий путь.
    private const string LibraryScriptHeader = LibraryPathCheck + ConfigTextFunctions;

    private const string LibraryPathCheck = """
        param([string]$Lib)
        $ErrorActionPreference = 'SilentlyContinue'
        if ([string]::IsNullOrWhiteSpace($Lib) -or -not (Test-Path -LiteralPath $Lib)) { exit 0 }
        $Lib = $Lib.TrimEnd('\')
        function Test-NeedsPath([string]$Current) {
            if ([string]::IsNullOrWhiteSpace($Current)) { return $true }
            $c = ($Current.Trim().Trim('"').Trim("'")) -replace '/', '\'
            if ($c.StartsWith($env:SystemDrive, [StringComparison]::OrdinalIgnoreCase)) { return $true }
            return -not (Test-Path -LiteralPath $c)
        }

        """;

    // Прочитать и записать чужой конфиг, не испортив его. Общее с Games-<id>.ps1 (GameFileWriter).
    internal const string ConfigTextFunctions = """
        # Читаем байты и запоминаем кодировку: пишем обратно в той же (UTF-8 с BOM/без, UTF-16 LE).
        # Не UTF-8 без BOM (ANSI с кириллицей) — не трогаем вовсе: перекодировка необратима.
        # Ошибка чтения (файл занят) — $null, и скрипт выходит, ничего не записав.
        $script:Enc = $null
        function Read-Text([string]$Path) {
            try { $b = [IO.File]::ReadAllBytes($Path) } catch { return $null }
            if ($b.Length -ge 3 -and $b[0] -eq 0xEF -and $b[1] -eq 0xBB -and $b[2] -eq 0xBF) {
                $script:Enc = New-Object Text.UTF8Encoding $true; return $script:Enc.GetString($b, 3, $b.Length - 3)
            }
            if ($b.Length -ge 2 -and $b[0] -eq 0xFF -and $b[1] -eq 0xFE) {
                $script:Enc = New-Object Text.UnicodeEncoding $false, $true; return $script:Enc.GetString($b, 2, $b.Length - 2)
            }
            try { $t = (New-Object Text.UTF8Encoding $false, $true).GetString($b) } catch { return $null }
            $script:Enc = New-Object Text.UTF8Encoding $false
            return $t
        }
        # Запись через временный файл и замену: оборванная запись не оставит обрезанный конфиг.
        function Write-Text([string]$Path, [string]$Text) {
            if ($null -eq $script:Enc) { return }
            $tmp = $Path + '.cpl-tmp'
            try {
                [IO.File]::WriteAllText($tmp, $Text, $script:Enc)
                [IO.File]::Replace($tmp, $Path, [NullString]::Value)
            } catch {
                Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue
            }
        }

        """;

    internal static readonly LibrarySpec[] LibrarySpecs =
    [
        // Ubisoft, Battle.net, EA, Epic — из рецептов (recipes/<id>.json + Library-<Имя>.ps1).
        RecipeLibrarySpec("ubisoft"),
        RecipeLibrarySpec("battlenet"),
        RecipeLibrarySpec("ea"),
        RecipeLibrarySpec("epic"),

        // EVE Online: %APPDATA%\EVE Online\launcher-data.json, state."shared-cache"."eve-online".location.path
        // (по умолчанию C:\Fenris Creations\EVE — общий кэш клиента ~100 ГБ). Своего правила у EVE нет,
        // узнаём по папкам пакета. Общая папка игр (D:\Games) получает подпапку EVE.
        new("EVE", (_, paths, _) => paths.Any(p => HasPathSegment(p, "eve-online") || HasPathSegment(p, "EVE Online")),
            ["EVE", "EVE Online", @"Fenris Creations\EVE"], LibraryScriptHeader + """
            $f = Join-Path $env:APPDATA 'EVE Online\launcher-data.json'
            if (-not (Test-Path -LiteralPath $f)) { exit 0 }
            $raw = Read-Text $f
            if ($null -eq $raw) { exit 0 }
            $j = $raw | ConvertFrom-Json
            $loc = $j.state.'shared-cache'.'eve-online'.location
            if ($null -eq $loc) { exit 0 }
            if (-not (Test-NeedsPath $loc.path)) { exit 0 }
            $want = $Lib
            if ((Split-Path $Lib -Leaf) -notmatch '^EVE') { $want = Join-Path $Lib 'EVE' }
            $loc.path = $want
            Write-Text $f ($j | ConvertTo-Json -Depth 64 -Compress)
            """)
    ];

    // Кандидаты для поиска библиотеки: своя папка лаунчера (в корне диска и внутри клубных
    // папок), потом общие клубные папки игр.
    internal static string[] LibraryCandidates(IEnumerable<string> own)
    {
        var ownList = own.ToList();
        return ownList
            .Concat(ownList.SelectMany(o => new[] { $@"OnlineGames\{o}", $@"Online Games\{o}", $@"Games\{o}" }))
            .Concat(["OnlineGames", "Online Games", "Games"])
            .ToArray();
    }

    internal static string LibraryScriptName(LibrarySpec spec) => $"Library-{spec.Id}.ps1";

    internal static IReadOnlyList<string> LibraryBlockLines(LibrarySpec spec, IEnumerable<string>? roots = null)
    {
        var label = "lib_" + spec.Id.ToLowerInvariant();
        var variable = "LIB_" + spec.Id.ToUpperInvariant();
        var lines = new List<string> { $"rem Point {spec.Id} at the games disk (only if its path is empty, on C: or missing)." };
        var locator = LibraryLocatorLines(label, variable, LibraryCandidates(spec.OwnFolders), roots: roots);
        lines.AddRange(spec.WithoutLibrary ? locator.SkipLast(1) : locator);
        lines.Add($"powershell -NoProfile -ExecutionPolicy Bypass -File \"%~dp0{LibraryScriptName(spec)}\" \"%{variable}%\" >nul 2>nul");
        lines.Add($":{label}_done");
        return lines;
    }

    // Записать скрипт и блок PreRun для каждого лаунчера, к которому это относится.
    private static void AddLibraryPathBlocks(AppProfile profile, IReadOnlyCollection<string> paths, string portableRoot, ISet<string> confirmed, Action<string> log)
    {
        foreach (var spec in LibrarySpecs.Where(s => s.Applies(profile, paths, confirmed)))
        {
            var dir = Path.Combine(portableRoot, ConfigStore.PortableDirectoryName);
            Directory.CreateDirectory(dir);
            // BOM обязателен: Windows PowerShell 5.1 без него читает скрипт в ANSI.
            File.WriteAllText(Path.Combine(dir, LibraryScriptName(spec)), spec.Script.Replace("\r\n", "\n").Replace("\n", "\r\n"), new UTF8Encoding(true));
            UpsertPreRunBlock(portableRoot, "Library " + spec.Id, LibraryBlockLines(spec), log);
            log($"{spec.Id}: путь библиотеки игр — на игровой диск, если у лаунчера он на C: или пустой.");
        }

        // Rockstar Games Launcher находит GTA V по тем же ключам, что Majestic/RAGE MP
        // (Rockstar Games\Grand Theft Auto V → InstallFolder*). Своя библиотека у него в
        // зашифрованном settings_user.dat — её не трогаем, только ключи игры.
        if (confirmed.Contains("Rockstar"))
        {
            UpsertPreRunBlock(portableRoot, "GTA V", GtaLocatorLines(), log);
            log("Rockstar: PreRun прописывает GTA V с игрового диска в ключи Rockstar.");
        }
    }
}
