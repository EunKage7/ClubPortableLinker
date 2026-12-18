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
        string Script);

    // Общая часть каждого скрипта: решить, можно ли менять текущий путь.
    private const string LibraryScriptHeader = """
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
        // Ubisoft Connect: %LOCALAPPDATA%\Ubisoft Game Launcher\settings.yaml, misc:
        // game_installation_path: D:/Games/ (прямые слэши, слэш на конце).
        new("Ubisoft", (_, _, c) => c.Contains("Ubisoft"), ["Ubisoft", "Ubisoft Games"], LibraryScriptHeader + """
            $f = Join-Path $env:LOCALAPPDATA 'Ubisoft Game Launcher\settings.yaml'
            if (-not (Test-Path -LiteralPath $f)) { exit 0 }
            $want = ($Lib -replace '\\', '/') + '/'
            $t = Read-Text $f
            if ($null -eq $t) { exit 0 }
            $m = [regex]::Match($t, '(?m)^(\s*game_installation_path:[ \t]*)([^\r\n]*)')
            if ($m.Success) {
                if (-not (Test-NeedsPath $m.Groups[2].Value)) { exit 0 }
                $t = $t.Substring(0, $m.Groups[2].Index) + $want + $t.Substring($m.Groups[2].Index + $m.Groups[2].Length)
            } else {
                $misc = [regex]::Match($t, '(?m)^misc:[ \t]*\r?\n')
                if (-not $misc.Success) { exit 0 }
                $at = $misc.Index + $misc.Length
                $t = $t.Substring(0, $at) + '  game_installation_path: ' + $want + "`r`n" + $t.Substring($at)
            }
            Write-Text $f $t
            """),

        // Battle.net: %APPDATA%\Battle.net\Battle.net.config (JSON), Client.Install.DefaultInstallPath,
        // сам клиент пишет "D:\/Games". Ключа нет — клиент ещё не настраивали, не выдумываем структуру.
        new("BattleNet", (_, _, c) => c.Contains("BattleNet"), ["Battle.net", "Blizzard Games", "Blizzard"], LibraryScriptHeader + """
            $f = Join-Path $env:APPDATA 'Battle.net\Battle.net.config'
            if (-not (Test-Path -LiteralPath $f)) { exit 0 }
            $t = Read-Text $f
            if ($null -eq $t) { exit 0 }
            $m = [regex]::Match($t, '("DefaultInstallPath"\s*:\s*")((?:[^"\\]|\\.)*)(")')
            if (-not $m.Success) { exit 0 }
            $cur = $m.Groups[2].Value -replace '\\/', '/' -replace '\\\\', '\'
            if (-not (Test-NeedsPath $cur)) { exit 0 }
            $want = ($Lib -replace '\\', '/') -replace '/', '\/'
            $t = $t.Substring(0, $m.Groups[2].Index) + $want + $t.Substring($m.Groups[2].Index + $m.Groups[2].Length)
            Write-Text $f $t
            """),

        // EA app: %ProgramData%\EA Desktop\machine.ini, machine.downloadinplacedir=C:\Program Files\EA Games\
        // (обратные слэши, слэш на конце, key=value без секций).
        new("EA", (_, _, c) => c.Contains("EA"), ["EA Games", "EA"], LibraryScriptHeader + """
            $f = Join-Path $env:ProgramData 'EA Desktop\machine.ini'
            if (-not (Test-Path -LiteralPath $f)) { exit 0 }
            $want = $Lib + '\'
            $t = Read-Text $f
            if ($null -eq $t) { exit 0 }
            $m = [regex]::Match($t, '(?m)^(machine\.downloadinplacedir=)([^\r\n]*)')
            if ($m.Success) {
                if (-not (Test-NeedsPath $m.Groups[2].Value)) { exit 0 }
                $t = $t.Substring(0, $m.Groups[2].Index) + $want + $t.Substring($m.Groups[2].Index + $m.Groups[2].Length)
            } else {
                if ($t.Length -gt 0 -and -not $t.EndsWith("`n")) { $t += "`r`n" }
                $t += 'machine.downloadinplacedir=' + $want + "`r`n"
            }
            Write-Text $f $t
            """),

        // Epic: %LOCALAPPDATA%\EpicGamesLauncher\Saved\Config\Windows(Editor)\GameUserSettings.ini,
        // [Launcher] DefaultAppInstallLocation= (имя ключа — из EpicGamesLauncher.exe; что лаунчер
        // предлагает этот путь в окне установки — не проверено, по умолчанию там Program Files).
        new("Epic", (_, _, c) => c.Contains("Epic"), ["Epic Games"], LibraryScriptHeader + """
            foreach ($sub in 'Windows', 'WindowsEditor') {
                $f = Join-Path $env:LOCALAPPDATA "EpicGamesLauncher\Saved\Config\$sub\GameUserSettings.ini"
                if (-not (Test-Path -LiteralPath $f)) { continue }
                $t = Read-Text $f
                if ($null -eq $t) { continue }
            if ($null -eq $t) { exit 0 }
                $m = [regex]::Match($t, '(?m)^(DefaultAppInstallLocation=)([^\r\n]*)')
                if ($m.Success) {
                    if (-not (Test-NeedsPath $m.Groups[2].Value)) { continue }
                    $t = $t.Substring(0, $m.Groups[2].Index) + $Lib + $t.Substring($m.Groups[2].Index + $m.Groups[2].Length)
                } else {
                    $sec = [regex]::Match($t, '(?m)^\[Launcher\][ \t]*(\r?\n|\z)')
                    if ($sec.Success) {
                        $at = $sec.Index + $sec.Length
                        $pre = if ($sec.Groups[1].Length -eq 0) { "`r`n" } else { '' }
                        $t = $t.Substring(0, $at) + $pre + 'DefaultAppInstallLocation=' + $Lib + "`r`n" + $t.Substring($at)
                    } else {
                        if ($t.Length -gt 0 -and -not $t.EndsWith("`n")) { $t += "`r`n" }
                        $t += "[Launcher]`r`nDefaultAppInstallLocation=" + $Lib + "`r`n"
                    }
                }
                Write-Text $f $t
            }
            """),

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
        lines.AddRange(LibraryLocatorLines(label, variable, LibraryCandidates(spec.OwnFolders), roots: roots));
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
