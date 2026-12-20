namespace ClubPortableLinker;

// ВРЕМЕННО. Прежние захардкоженные правила Ubisoft, EA, Battle.net и Epic — эталон для
// RecipeParityTests (рецепт обязан давать то же самое). В сборке пакетов НЕ участвуют.
// Удалить целиком, когда паритет подтверждён на живом ПК (dotnet test + autotest).
public static partial class AutoPortableBuilder
{
    internal static readonly string[] LegacyEpicRegistry =
    [
        @"HKEY_CURRENT_USER\SOFTWARE\Epic Games",
        @"HKEY_LOCAL_MACHINE\SOFTWARE\Epic Games",
        @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Epic Games"
    ];

    internal static readonly string[] LegacyBattleNetRegistry =
    [
        @"HKEY_CURRENT_USER\SOFTWARE\Blizzard Entertainment",
        @"HKEY_LOCAL_MACHINE\SOFTWARE\Blizzard Entertainment",
        @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Blizzard Entertainment"
    ];

    internal static readonly string[] LegacyEaRegistry =
    [
        @"HKEY_CURRENT_USER\SOFTWARE\Electronic Arts",
        @"HKEY_LOCAL_MACHINE\SOFTWARE\Electronic Arts",
        @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Electronic Arts",
        @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\EA Games",
        @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Origin"
    ];

    internal static readonly string[] LegacyUbisoftRegistry =
    [
        @"HKEY_CURRENT_USER\SOFTWARE\Ubisoft",
        @"HKEY_LOCAL_MACHINE\SOFTWARE\Ubisoft",
        @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Ubisoft"
    ];

    internal static readonly LibrarySpec[] LegacyLibrarySpecs =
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
            """)
    ];

    // Epic Games Launcher: вся папка «Epic Games» (с установленными в ней играми) +
    // данные лаунчера + запуск EpicGamesLauncher.exe.
    internal static bool LegacyAddEpicRules(AppProfile profile, IReadOnlyCollection<string> paths, Action<string> log)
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

    // Battle.net (Blizzard): папка лаунчера + конфиги (в Blizzard Entertainment лежит
    // список игр и их пути) + запуск Battle.net.exe.
    internal static bool LegacyAddBattleNetRules(AppProfile profile, IReadOnlyCollection<string> paths, Action<string> log)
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
    internal static bool LegacyAddEaRules(AppProfile profile, IReadOnlyCollection<string> paths, Action<string> log)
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
    internal static bool LegacyAddUbisoftRules(AppProfile profile, IReadOnlyCollection<string> paths, Action<string> log)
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

    internal static bool LegacyIsEpic(AppProfile profile, IEnumerable<string> paths)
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

    internal static bool LegacyIsBattleNet(AppProfile profile, IEnumerable<string> paths)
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

    internal static bool LegacyIsEa(AppProfile profile, IEnumerable<string> paths)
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

    internal static bool LegacyIsUbisoft(AppProfile profile, IEnumerable<string> paths)
    {
        return profile.Name.Contains("Ubisoft", StringComparison.OrdinalIgnoreCase)
            || profile.Name.Contains("Uplay", StringComparison.OrdinalIgnoreCase)
            || paths.Any(path => path.Contains("Ubisoft", StringComparison.OrdinalIgnoreCase))
            || profile.Links.Any(link => link.Source.Contains("Ubisoft", StringComparison.OrdinalIgnoreCase) ||
                                         link.Target.Contains("Ubisoft", StringComparison.OrdinalIgnoreCase));
    }
}
