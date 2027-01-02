using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace ClubPortableLinker;

// Настройки, которые программа держит в реестре (HKCU\Software\<издатель>).
//
// Раньше реестр ходил в одну сторону: Run.bat каждый раз заливал .reg, снятые при сборке, и всё, что
// человек с тех пор поменял, возвращалось назад. Теперь Run.bat (перед импортом) и Stop.bat снимают
// эти ветки с ПК в Data\.settings, а после импорта Run.bat накладывает их поверх .reg пакета.
//
// Свежее ли в реестре этого ПК, чем в пакете, говорит метка в HKCU: её ставит Run.bat, когда настройки
// вернулись, а откат C: стирает вместе с настройками. Нет метки — с ПК не снимаем ничего, иначе
// чистый ПК затёр бы настройки пустотой.
//
// Data\.settings открыта на запись обычному пользователю (как и все данные программы), а Run.bat бывает
// запущен от администратора. Поэтому оттуда принимаются только ветки из списка в самом Run.bat.
internal static class PackageRegistrySettings
{
    internal const string FolderName = ".settings";
    internal const string UserFile = "user.dat";
    internal const string SaveSwitch = "/cpl-save";
    internal const string LoadSwitch = "/cpl-load";
    internal const string MarkKey = @"HKCU\SOFTWARE\ClubPortableLinker\Settings";

    internal static string Folder(string portableRoot) => Path.Combine(portableRoot, PackageLayout.DataFolder, FolderName);

    /// <summary>Постоянное имя пакета для отметок в реестре ПК: от пересборки не меняется.</summary>
    internal static string PackageId(AppProfile profile)
    {
        var name = profile.Name ?? "";
        var ascii = new string(name.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').ToArray());
        return $"{(ascii.Length == 0 ? "pkg" : ascii)}-{Hash(name)}";
    }

    private static string Hash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToLowerInvariant())), 0, 4).ToLowerInvariant();

    internal static string FileFor(string branch) =>
        new string(branch[(branch.LastIndexOf('\\') + 1)..].Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').ToArray())
        + "-" + Hash(branch) + ".reg";

    // Имя ветки уходит в cmd и в выражение findstr: берём только буквы, цифры и безобидные знаки.
    private static readonly Regex Plain = new(@"^HKEY_CURRENT_USER\\Software\\[A-Za-z0-9 _.\\()+-]+$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Ветки с настройками самой программы, которые пакет сохраняет с ПК.</summary>
    internal static IReadOnlyList<string> Branches(AppProfile profile)
    {
        // Рецепт стирает вход перед каждым запуском — значит, и из реестра его нельзя уносить в пакет.
        var exes = profile.Batches.Select(b => Path.GetFileName(b.TargetExe)).ToList();
        if (RecipeStore.All.Any(r => r.Secrets.Count > 0 && r.Launcher is { } l && l.Exe.Any(e => exes.Contains(e, StringComparer.OrdinalIgnoreCase))))
        {
            return [];
        }

        // Регистрацию игр ведёт линкер (новая буква диска, удалённые игры): живая копия её затёрла бы.
        var games = profile.Games.SelectMany(g => Keys(profile, g.RegistryFiles).Keys).ToList();
        var version = profile.Batches.Select(b => VersionFolder.Parse(b.TargetExe)).Where(v => v is not null).ToList();
        var own = Keys(profile, profile.RegistryFiles);
        return [.. RollbackDrill.RootKeysOf(own.Keys)
            .Where(key => Plain.IsMatch(key) && !Windows(key))
            .Where(key => !games.Any(game => Related(game, key)))
            // Путь к папке версии подставляет Run.bat: сохранённый вернул бы на прошлую версию.
            .Where(key => !version.Any(v => v!.NamesIn([own[key]]).Count > 0))
            .Order(StringComparer.OrdinalIgnoreCase)];
    }

    private static bool Windows(string key) => key.Split('\\') is not [_, _, var vendor, ..]
        || vendor.Equals("Classes", StringComparison.OrdinalIgnoreCase)
        || vendor.Equals("Microsoft", StringComparison.OrdinalIgnoreCase)
        || vendor.Equals("Wow6432Node", StringComparison.OrdinalIgnoreCase)
        || vendor.Equals("RegisteredApplications", StringComparison.OrdinalIgnoreCase)
        || vendor.Equals("Policies", StringComparison.OrdinalIgnoreCase);

    private static bool Related(string a, string b) =>
        (a + "\\").StartsWith(b + "\\", StringComparison.OrdinalIgnoreCase) || (b + "\\").StartsWith(a + "\\", StringComparison.OrdinalIgnoreCase);

    // Ветка → текст файла, где она лежит.
    private static Dictionary<string, string> Keys(AppProfile profile, IEnumerable<string> files)
    {
        var keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            string text;
            try
            {
                text = File.ReadAllText(PathTokens.Expand(file, profile));
            }
            catch
            {
                continue;   // файла нет — это скажет проверка пакета
            }

            foreach (Match match in Regex.Matches(text, @"^\[(HKEY_CURRENT_USER\\[^\r\n]+)\]\r?$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                keys[match.Groups[1].Value.TrimEnd('\\')] = text;
            }
        }

        return keys;
    }

    /// <summary>Сохранённые настройки: накладываются поверх .reg пакета.</summary>
    internal static IReadOnlyList<string> Files(AppProfile profile)
    {
        try
        {
            var folder = Folder(Path.GetFullPath(PathTokens.Expand(profile.PortableRoot, profile)));
            return [.. Branches(profile).Select(b => Path.Combine(folder, FileFor(b))).Where(File.Exists)];
        }
        catch
        {
            return [];
        }
    }

    /// <summary>Эти ветки только что сняты в .reg пакета заново: прежние сохранённые настройки старее их.</summary>
    internal static void Retire(AppProfile profile, IReadOnlyCollection<string> refreshed)
    {
        var folder = Folder(Path.GetFullPath(PathTokens.Expand(profile.PortableRoot, profile)));
        foreach (var file in Branches(profile).Where(b => refreshed.Any(r => Related(b, r))).Select(b => Path.Combine(folder, FileFor(b))).Where(File.Exists))
        {
            try
            {
                File.Move(file, Path.ChangeExtension(file, ".prev"), overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // занят — Run.bat перед следующим импортом всё равно снимет свежие
            }
        }
    }

    /// <summary>
    /// Ветка с настройками, которая есть в пакете, а этот ПК её от пакета ещё не получал: в реестре тут
    /// пустота чистого ПК, и снимать её в пакет нельзя.
    /// </summary>
    internal static bool StaleHere(AppProfile profile, IReadOnlyCollection<string> branches)
    {
        var folder = Folder(Path.GetFullPath(PathTokens.Expand(profile.PortableRoot, profile)));
        return !IsLive(profile) && Branches(profile).Any(b => branches.Any(r => Related(b, r)) && File.Exists(Path.Combine(folder, FileFor(b))));
    }

    // Та же проверка метки, что в :settings_out.
    private static bool IsLive(AppProfile profile)
    {
        using var marks = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(MarkKey[(MarkKey.IndexOf('\\') + 1)..]);
        return marks?.GetValue(PackageId(profile)) is string { Length: > 3 } root
            && string.Equals(Path.GetFullPath(root).TrimEnd('\\'), Path.GetFullPath(PathTokens.Expand(profile.PortableRoot, profile)).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    }

    internal static void Unmark(AppProfile profile)
    {
        using var marks = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(MarkKey[(MarkKey.IndexOf('\\') + 1)..], writable: true);
        marks?.DeleteValue(PackageId(profile), throwOnMissingValue: false);
    }

    /// <summary>
    /// Снять настройки с этого ПК сейчас (то же делают Run.bat и Stop.bat). Старый Run.bat не трогаем: он бы
    /// открыл программу. false — снять не вышло, и реестр этого ПК затирать нельзя.
    /// </summary>
    internal static bool Save(string runBat) => RunSwitch(runBat, SaveSwitch);

    /// <summary>Вернуть сохранённые настройки поверх только что импортированных .reg пакета.</summary>
    internal static bool Load(string runBat) => RunSwitch(runBat, LoadSwitch);

    private static bool RunSwitch(string runBat, string command)
    {
        try
        {
            if (!File.Exists(runBat) || !File.ReadAllText(runBat).Contains($"\"{command}\"", StringComparison.Ordinal))
            {
                return true;
            }

            var info = new ProcessStartInfo("cmd.exe", $"/c \"\"{runBat}\" {command}\"") { UseShellExecute = false, CreateNoWindow = true };
            info.Environment["CPL_NOPAUSE"] = "1";
            using var process = Process.Start(info);
            if (process is null || process.WaitForExit(30_000))
            {
                return process?.ExitCode == 0;
            }

            process.Kill(entireProcessTree: true);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    // Строки с переводом внутри — в hex(1), как RegistryExportFix.NormalizeMultilineValues.
    // reg export пишет каждый \n как \r\n, и \r\n внутри значения выходит \r\r\n: возвращаем, как было в реестре.
    private const string MultilineFix =
        @"$ErrorActionPreference='Stop'; $f=$env:CPL_ONE; $t=[IO.File]::ReadAllText($f); "
        + @"$t=[regex]::Replace($t,'(?m)^(\x22(?:[^\x22\\]|\\.)*\x22|@)=\x22((?:[^\x22\\]|\\.)*)\x22',{param($m) $v=$m.Groups[2].Value; "
        + @"if ($v -notmatch '[\r\n]') { $m.Value } else { $v=[regex]::Replace($v.Replace([string][char]13+[char]10,[string][char]10),'\\(.)','$1'); "
        + @"$b=[BitConverter]::ToString([Text.Encoding]::Unicode.GetBytes($v+[char]0)).Replace('-',',').ToLower(); "
        + @"$m.Groups[1].Value+'=hex(1):'+[regex]::Replace($b,'(?:..,){24}(?=.)',('$0\'+[char]13+[char]10+'  ')) } }); "
        + @"[IO.File]::WriteAllText($f,$t,[Text.Encoding]::Unicode)";

    // ─── Run.bat ────────────────────────────────────────────────────────────────────

    internal static void AppendRoutines(StringBuilder content, IReadOnlyList<string> branches)
    {
        content
            .AppendLine("rem Настройки программы из реестра этого ПК - в пакет. Без метки (чистый ПК) ничего не снимаем.")
            .AppendLine("rem CPL_KEEP=1 - снять не вышло (нет места на диске пакета): тогда и реестр этого ПК не трогаем.")
            .AppendLine(":settings_out")
            .AppendLine("set \"CPL_KEEP=\"");
        if (branches.Count == 0)
        {
            content.AppendLine("exit /b 0").AppendLine();
            return;
        }

        content
            .AppendLine("set \"CPL_LIVE=\"")
            // Точка на конце: «\"» в аргументе reg съел бы закрывающую кавычку.
            .AppendLine($"for /f \"skip=2 tokens=2,*\" %%a in ('reg query \"{MarkKey}\" /v \"%CPL_ID%\" 2^>nul') do if /i \"%%b\"==\"%PORTABLE_ROOT%.\" set \"CPL_LIVE=1\"")
            .AppendLine("if not defined CPL_LIVE exit /b 0")
            .AppendLine($"if not exist \"%CPL_SET%\\\" mkdir \"%CPL_SET%\" >nul 2>nul");
        foreach (var branch in branches)
        {
            content.AppendLine($"call :settings_take \"{branch}\" \"%CPL_SET%\\{Path.GetFileNameWithoutExtension(FileFor(branch))}\"");
        }

        content
            .AppendLine($">\"%CPL_SET%\\{UserFile}\" echo \"%USERPROFILE%\"")
            .AppendLine("if defined CPL_KEEP echo   Настройки с этого ПК не записались в пакет - проверьте место на диске. Реестр оставляю как есть.")
            .AppendLine("exit /b 0")
            .AppendLine()
            .AppendLine(":settings_take")
            .AppendLine("reg query \"%~1\" >nul 2>nul || exit /b 0")
            .AppendLine("reg export \"%~1\" \"%~2.new\" /y >nul 2>nul || goto :settings_lost")
            // Значение с переводом строки reg import прочитал бы как пустое (см. RegistryExportFix). Признак —
            // строка, которая открыла кавычку и не закрыла (кончается на \" — тоже: кавычка из самого значения).
            // Порядок шаблонов важен: «^» должен попасть
            // внутрь кавычек с точки зрения cmd, а всего кавычек — чётное число.
            .AppendLine("type \"%~2.new\" | findstr /r /c:\"=\\\"$\" /c:\"=\\\".*[^\\\"]$\" /c:\"\\\\\\\\\\\"$\" >nul || goto :settings_same")
            .AppendLine("set \"CPL_ONE=%~2.new\"")
            .AppendLine($"powershell -NoProfile -Command \"{MultilineFix}\" >nul 2>nul || goto :settings_lost")
            .AppendLine(":settings_same")
            .AppendLine("fc /b \"%~2.new\" \"%~2.reg\" >nul 2>nul && goto :settings_drop")
            .AppendLine("if exist \"%~2.reg\" copy /y \"%~2.reg\" \"%~2.prev\" >nul 2>nul")
            .AppendLine("move /y \"%~2.new\" \"%~2.reg\" >nul 2>nul && exit /b 0")
            .AppendLine(":settings_lost")
            .AppendLine("set \"CPL_KEEP=1\"")
            .AppendLine(":settings_drop")
            .AppendLine("if exist \"%~2.new\" del /f /q \"%~2.new\" >nul 2>nul")
            .AppendLine("exit /b 0")
            .AppendLine()
            .AppendLine("rem Сохранённые настройки - поверх .reg пакета, и метка: дальше свежее то, что в реестре.")
            .AppendLine(":settings_in")
            .AppendLine("set \"CPL_SETBAD=\"")
            .AppendLine("set \"CPL_OLDHOME=\"")
            .AppendLine($"if exist \"%CPL_SET%\\{UserFile}\" for /f \"usebackq delims=\" %%u in (\"%CPL_SET%\\{UserFile}\") do if /i not \"%%~u\"==\"%USERPROFILE%\" set \"CPL_OLDHOME=%%~u\"");
        foreach (var branch in branches)
        {
            // Удвоенная черта — это одна черта (см. PackageTrust.FindstrArguments).
            var pattern = "[" + branch.Replace(@"\", @"\\");
            content.AppendLine($"call :settings_copy \"%CPL_SET%\\{FileFor(branch)}\" && call :settings_import \"{pattern}\"");
        }

        content
            .AppendLine($"if not defined CPL_SETBAD reg add \"{MarkKey}\" /v \"%CPL_ID%\" /d \"%PORTABLE_ROOT%.\" /f >nul 2>nul")
            .AppendLine("exit /b 0")
            .AppendLine()
            // Проверяем и импортируем одну и ту же копию: исходник между двумя шагами могли бы подменить.
            .AppendLine(":settings_copy")
            .AppendLine("if not exist \"%~1\" exit /b 1")
            // %RANDOM% у батников, запущенных в одну секунду, одинаковый: два пакета делили один файл,
            // и настройки второго не возвращались.
            .AppendLine("set \"CPL_ONE=%TEMP%\\cpl-set-%CPL_ID%-%RANDOM%%RANDOM%.reg\"")
            .AppendLine("copy /y \"%~1\" \"%CPL_ONE%\" >nul 2>nul || (call :settings_alien & exit /b 1)")
            .AppendLine("if not defined CPL_OLDHOME exit /b 0")
            // Другой пользователь Windows: пути на его папку. Не вышло — настройки остаются как в .reg пакета.
            .AppendLine("powershell -NoProfile -Command \"$ErrorActionPreference='Stop'; $f=$env:CPL_ONE; $e={param($p) $p.TrimEnd('\\').Replace('\\','\\\\')}; $t=[IO.File]::ReadAllText($f); $t=[regex]::Replace($t,'(?i)'+[regex]::Escape((& $e $env:CPL_OLDHOME))+'(?=\\\\|[^\\w. -])',(& $e $env:USERPROFILE).Replace('$','$$')); [IO.File]::WriteAllText($f,$t,[Text.Encoding]::Unicode)\" >nul 2>nul || (call :settings_alien & exit /b 1)")
            .AppendLine("exit /b 0")
            .AppendLine()
            .AppendLine(":settings_import")
            // Строка-ключ не из этой ветки — файл чужой.
            .AppendLine("type \"%CPL_ONE%\" | findstr /r /c:\"^[ \t]*\\[\" | findstr /v /i /l /b /c:\"%~1]\" /c:\"%~1\\\\\\\\\" >nul && goto :settings_alien")
            // Ветка чужая в любом месте файла, даже за одиноким переводом строки, — не берём.
            .AppendLine("type \"%CPL_ONE%\" | findstr /i /l /c:\"HKEY_LOCAL_MACHINE\" /c:\"HKEY_CLASSES_ROOT\" /c:\"HKEY_USERS\" /c:\"HKEY_CURRENT_CONFIG\" /c:\"[HKLM\" /c:\"[HKCR\" /c:\"[HKU\" >nul && goto :settings_alien")
            .AppendLine("call :regbad \"%CPL_ONE%\" && goto :settings_alien")
            .AppendLine("reg import \"%CPL_ONE%\" >nul 2>nul || goto :settings_alien")
            .AppendLine("del /f /q \"%CPL_ONE%\" >nul 2>nul")
            .AppendLine("exit /b 0")
            .AppendLine()
            .AppendLine(":settings_alien")
            .AppendLine("set \"CPL_SETBAD=1\"")
            .AppendLine("if defined CPL_ONE del /f /q \"%CPL_ONE%\" >nul 2>nul")
            .AppendLine($"if not exist \"%PORTABLE_ROOT%{ConfigStore.PortableDirectoryName}\\Logs\\\" mkdir \"%PORTABLE_ROOT%{ConfigStore.PortableDirectoryName}\\Logs\" >nul 2>nul")
            .AppendLine($"echo %date% %time% Сохранённые настройки из реестра не вернулись, остались как при сборке>>\"%PORTABLE_ROOT%{ConfigStore.PortableDirectoryName}\\Logs\\{PackageLayout.RunLogName}\"")
            .AppendLine("exit /b 0")
            .AppendLine();
    }
}
