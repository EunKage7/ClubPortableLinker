using System.Text;

namespace ClubPortableLinker;

// Пакет на чужом ПК (.portable\Undo.ps1 и Remove.bat).
//
// Раньше Run.bat молча отодвигал папку уже стоявшей программы в «.bak» и заливал свой реестр поверх, а
// отключить пакет без линкера было нечем. Теперь при первом запуске на новом ПК Run.bat спрашивает,
// если программа там уже есть, и запоминает, что было в реестре, а Remove.bat возвращает как было.
//
// Запись хранится в реестре самого ПК (…\SOFTWARE\ClubPortableLinker\Undo\<пакет>): часть машины — в
// HKLM, куда обычному пользователю не написать, часть человека — в HKCU. Копия веток лежит там же:
// файл в ProgramData мог бы подменить любой пользователь, а возвращает её администратор.
// Какие ПК уже подключали — Data\.pc\<имя ПК>: после отката C: вопрос и снимок не повторяются.
internal static class PackageUndo
{
    internal const string RemoveBat = "Remove.bat";
    internal const string ScriptName = "Undo.ps1";
    internal const string KnownFolder = ".pc";
    internal const string UndoKey = @"SOFTWARE\ClubPortableLinker\Undo";

    internal static void Write(AppProfile profile, string portableRoot, string runPath, Action<string> log)
    {
        var portable = Path.Combine(portableRoot, ConfigStore.PortableDirectoryName);
        Directory.CreateDirectory(portable);
        var script = Path.Combine(portable, ScriptName);
        // PowerShell 5.1 без BOM читает русский текст в кодировке системы.
        File.WriteAllText(script, BuildScript(profile), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        PackageIntegrity.RefreshEntry(portableRoot, script, add: true);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(runPath)!, RemoveBat),
            BuildRemoveBat(profile, Path.GetRelativePath(Path.GetDirectoryName(runPath)!, script), Path.GetFileName(runPath)), new UTF8Encoding(false));
        log("  Remove.bat обновлён");
    }

    /// <summary>Ветки пакета, которые Remove.bat вправе удалить или вернуть. Системные не трогаем.</summary>
    internal static IReadOnlyList<string> Keys(AppProfile profile) =>
        [.. RollbackDrill.RootKeysOf(PortableEngine.PackageRegistryFiles(profile).SelectMany(f => RollbackDrill.ParseReg(f).Keys))
            .Where(k => !RollbackDrill.IsSystemKey(k) && !k.StartsWith("HKEY_USERS", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.OrdinalIgnoreCase)];

    internal static string BuildScript(AppProfile profile)
    {
        static string List(IEnumerable<string> items) => "@(" + string.Join(", ", items.Select(i => "'" + i.Replace("'", "''") + "'")) + ")";
        var links = profile.AllLinks().Select(l => PortableEngine.RunBatSourcePath(Path.GetFullPath(PathTokens.Expand(l.Source, profile)).TrimEnd('\\'))).Where(l => l.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase);
        return Script
            .Replace("<<ID>>", PackageRegistrySettings.PackageId(profile))
            .Replace("<<LINKS>>", List(links))
            .Replace("<<KEYS>>", List(Keys(profile)))
            .Replace("<<SERVICES>>", List(RuntimeNeeds.Services(profile).Select(x => x.Name).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)))
            .Replace("<<MARKS>>", List(profile.AllBatches().Select(b => PortableEngine.UpMarkName(profile, b)).Distinct()))
            .ReplaceLineEndings("\r\n");
    }

    // Пути ссылок — с переменными (%LOCALAPPDATA%): раскрываются под того, кто запустил.
    private const string Script = """
        # Служебное: что было на этом ПК до пакета (save) и возврат как было (remove). Зовут Run.bat и Remove.bat.
        param([string]$Do, [string]$Part)
        $ErrorActionPreference = 'Stop'
        $id = '<<ID>>'
        $links = <<LINKS>>
        $keys = <<KEYS>>
        $services = <<SERVICES>>
        $marks = <<MARKS>>
        $root = [IO.Path]::GetFullPath([IO.Path]::Combine($PSScriptRoot, '..')).TrimEnd('\')
        $undo = 'SOFTWARE\ClubPortableLinker\Undo\' + $id
        $parts = if ($Part -eq 'all') { 'machine', 'user' } else { , $Part }
        $problems = 0

        function Reg { $ErrorActionPreference = 'SilentlyContinue'; & "$env:SystemRoot\System32\reg.exe" @args 2>&1 | Out-Null; $LASTEXITCODE }
        function Hive($p) { if ($p -eq 'machine') { [Microsoft.Win32.Registry]::LocalMachine } else { [Microsoft.Win32.Registry]::CurrentUser } }
        function Short($p) { if ($p -eq 'machine') { 'HKLM' } else { 'HKCU' } }
        function KeyPart($k) { if ($k -like 'HKEY_CURRENT_USER\*') { 'user' } else { 'machine' } }
        function HasKey($k) { (Reg query $k) -eq 0 }
        function LinkPart($w) { if ($w.StartsWith($env:USERPROFILE + '\', [StringComparison]::OrdinalIgnoreCase)) { 'user' } else { 'machine' } }

        if ($Do -eq 'save') {
            foreach ($p in $parts) {
                $u = (Hive $p).CreateSubKey($undo)
                if ($u.GetValue('Saved')) { continue }   # первая запись главная: потом в реестре уже сам пакет
                $i = 0
                foreach ($k in @($keys | Where-Object { (KeyPart $_) -eq $p })) {
                    $had = HasKey $k
                    $e = $u.CreateSubKey("Keys\$i")
                    $e.SetValue('Path', $k)
                    $e.SetValue('Had', [int]$had)
                    if ($had -and (Reg copy $k "$(Short $p)\$undo\Keys\$i\Copy" /s /f) -ne 0) { $e.SetValue('Had', 2) }
                    $e.Close(); $i++
                }
                if ($p -eq 'machine') {
                    $s = $u.CreateSubKey('Services')
                    foreach ($name in $services) { $s.SetValue($name, [int](HasKey "HKLM\SYSTEM\CurrentControlSet\Services\$name")) }
                    $s.Close()
                }
                $u.SetValue('Root', $root); $u.SetValue('Saved', 1); $u.Close()
            }
            exit 0
        }

        if ($Do -ne 'remove') { exit 1 }
        foreach ($p in $parts) {
            $failed = 0
            # 1. Ссылки пакета. Чужие и настоящие папки не трогаем. Удаляется сама ссылка, данные в пакете целы.
            $mine = @($links | ForEach-Object { [Environment]::ExpandEnvironmentVariables($_) } | Where-Object { (LinkPart $_) -eq $p } | Sort-Object Length -Descending)
            foreach ($w in $mine) {
                $item = Get-Item -LiteralPath $w -Force -ErrorAction SilentlyContinue
                if (-not $item -or -not ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { continue }
                $to = ([string](@($item.Target)[0])).Replace('\??\', '')
                if (-not $to.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase)) { Write-Host "         Ссылка не этого пакета, оставляю: $w"; continue }
                try { [IO.Directory]::Delete($w, $false) } catch { $failed++; Write-Host "         [ОШИБКА] Ссылка занята: $w" }
            }

            $u = (Hive $p).OpenSubKey($undo, $true)
            if (-not $u) { if ($p -eq 'machine') { Write-Host '         Что было на этом ПК до пакета, не записано: реестр и службы оставляю как есть.' }; $problems += $failed; continue }

            # 2. Папки, которые Run.bat отложил в сторону.
            $f = $u.OpenSubKey('Folders')
            if ($f) {
                foreach ($w in @($f.GetValueNames() | Sort-Object Length)) {
                    $bak = [string]$f.GetValue($w)
                    if (-not (Test-Path -LiteralPath $bak)) { continue }
                    if (Test-Path -LiteralPath $w) { $failed++; Write-Host "         [ОШИБКА] Место занято, прежняя папка лежит тут: $bak"; continue }
                    try { [IO.Directory]::Move($bak, $w); Write-Host "         Вернул папку: $w" } catch { $failed++; Write-Host "         [ОШИБКА] Не вернулась папка, она лежит тут: $bak" }
                }
                $f.Close()
            }

            # 3. Службы, которых до пакета не было.
            $s = $u.OpenSubKey('Services')
            if ($s) {
                foreach ($name in $s.GetValueNames()) {
                    if ($s.GetValue($name) -ne 0 -or $services -notcontains $name) { continue }
                    if (-not (HasKey "HKLM\SYSTEM\CurrentControlSet\Services\$name")) { continue }
                    Stop-Service -Name $name -Force -NoWait -ErrorAction SilentlyContinue
                    & "$env:SystemRoot\System32\sc.exe" delete $name | Out-Null
                    if ($LASTEXITCODE -ne 0) { $failed++; Write-Host "         [ОШИБКА] Служба не удалилась: $name" }
                }
                $s.Close()
            }

            # 4. Реестр: чего не было, удаляем, что было, возвращаем из копии.
            $ks = $u.OpenSubKey('Keys')
            if ($ks) {
                foreach ($n in $ks.GetSubKeyNames()) {
                    $e = $ks.OpenSubKey($n); $k = [string]$e.GetValue('Path'); $had = [int]$e.GetValue('Had'); $e.Close()
                    if ($keys -notcontains $k -or $had -eq 2) { continue }
                    if ($had -eq 1 -and -not (HasKey "$(Short $p)\$undo\Keys\$n\Copy")) { $failed++; continue }
                    if ((HasKey $k) -and (Reg delete $k /f) -ne 0) { $failed++; Write-Host "         [ОШИБКА] Ветка не удалилась: $k"; continue }
                    if ($had -eq 1 -and (Reg copy "$(Short $p)\$undo\Keys\$n\Copy" $k /s /f) -ne 0) { $failed++; Write-Host "         [ОШИБКА] Ветка не вернулась: $k" }
                }
                $ks.Close()
            }
            if (-not $u.GetValue('Saved') -and $p -eq 'machine') { Write-Host '         Что было на этом ПК до пакета, не записано: реестр и службы оставляю как есть.' }
            $u.Close()

            # Не всё вышло — запись остаётся: Remove.bat можно запустить ещё раз.
            if ($failed -eq 0) { (Hive $p).DeleteSubKeyTree($undo, $false) }
            $problems += $failed
        }

        if ($parts -contains 'machine') {
            $up = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey('SOFTWARE\ClubPortableLinker\Up', $true)
            if ($up) { foreach ($n in $up.GetValueNames()) { if ($marks | Where-Object { $n -eq $_ -or $n.StartsWith($_ + '-', [StringComparison]::OrdinalIgnoreCase) }) { $up.DeleteValue($n, $false) } }; $up.Close() }
        }
        if ($parts -contains 'user') {
            $m = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('SOFTWARE\ClubPortableLinker\Settings', $true)
            if ($m) { $m.DeleteValue($id, $false); $m.Close() }
            Remove-Item -LiteralPath ($root + '\Data\.pc\' + $env:COMPUTERNAME) -Force -ErrorAction SilentlyContinue
        }
        if ($problems -gt 0) { exit 1 }
        exit 0

        """;

    internal static string BuildRemoveBat(AppProfile profile, string script, string runName)
    {
        var name = PortableEngine.SafeEchoText(profile.Name);
        var run = $"powershell -NoProfile -ExecutionPolicy Bypass -File \"%CPL_HOME%{script}\" remove";
        return new StringBuilder()
            .AppendLine("@echo off")
            .AppendLine("chcp 65001 >nul")
            .AppendLine("setlocal EnableExtensions")
            .AppendLine("set \"CPL_SELF=%~f0\"")
            .AppendLine("set \"CPL_HOME=%~dp0\"")
            .AppendLine("cd /d \"%SystemRoot%\\System32\"")
            .AppendLine("rem Отключить пакет от этого ПК: снять ссылки, вернуть реестр, службы и прежние папки. Файлы пакета остаются.")
            .AppendLine($"title {name} - отключение")
            .AppendLine("if /i \"%~1\"==\"/cpl-machine\" goto :machine")
            .AppendLine("echo.")
            .AppendLine($"echo   {name} - отключаю пакет от этого ПК")
            .AppendLine("echo   ----------------------------------------")
            .AppendLine("echo   Программа закроется, её ссылки, службы и реестр уйдут с этого ПК.")
            .AppendLine("echo   Если до пакета здесь стояла своя, она вернётся на место.")
            .AppendLine("echo   Сам пакет останется: Run.bat подключит его снова.")
            .AppendLine("echo.")
            .AppendLine("if defined CPL_NOPAUSE goto :go")
            .AppendLine("echo   1 - отключить,  Enter - ничего не делать")
            .AppendLine("set \"CPL_ANS=\"")
            .AppendLine("set /p \"CPL_ANS=  Выбор: \"")
            .AppendLine("if not \"%CPL_ANS%\"==\"1\" exit /b 1")
            .AppendLine(":go")
            // Настройки уходят в пакет до того, как их ветки сотрут.
            .AppendLine($"findstr /l /c:\"{PackageRegistrySettings.SaveSwitch}\" \"%CPL_HOME%{runName}\" >nul 2>nul && call \"%CPL_HOME%{runName}\" {PackageRegistrySettings.SaveSwitch}")
            .AppendLine("net session >nul 2>nul && (set \"CPL_PART=all\" & goto :work)")
            .AppendLine("set \"CPL_PART=user\"")
            .AppendLine("echo   Нужны права администратора - Windows спросит разрешение...")
            .AppendLine("powershell -NoProfile -Command \"try { $p = Start-Process -Verb RunAs -FilePath $env:CPL_SELF -ArgumentList '/cpl-machine' -Wait -PassThru -ErrorAction Stop; exit $p.ExitCode } catch { exit 99 }\" >nul 2>nul")
            .AppendLine("if errorlevel 99 (echo   [ОШИБКА] Без прав администратора пакет не отключить. Ничего не изменил. & goto :failed)")
            .AppendLine("if errorlevel 1 goto :failed")
            .AppendLine($"{run} user")
            .AppendLine("if errorlevel 1 goto :failed")
            .AppendLine("goto :done")
            .AppendLine(":machine")
            .AppendLine("set \"CPL_PART=machine\"")
            .AppendLine(":work")
            .AppendLine("setlocal")
            .AppendLine("set \"CPL_NOPAUSE=1\"")
            .AppendLine("call \"%CPL_HOME%Stop.bat\"")
            .AppendLine("if errorlevel 1 (endlocal & goto :failed)")
            .AppendLine("endlocal")
            .AppendLine($"{run} %CPL_PART%")
            .AppendLine("if errorlevel 1 goto :failed")
            .AppendLine("if \"%CPL_PART%\"==\"machine\" exit /b 0")
            .AppendLine(":done")
            .AppendLine("echo.")
            .AppendLine("echo   Готово: пакет отключён от этого ПК.")
            .AppendLine("if not defined CPL_NOPAUSE pause")
            .AppendLine("exit /b 0")
            .AppendLine(":failed")
            .AppendLine("echo.")
            .AppendLine("echo   [ОШИБКА] Отключилось не всё - см. выше. Закройте программу и запустите Remove.bat ещё раз.")
            .AppendLine("if not defined CPL_NOPAUSE pause")
            .AppendLine("exit /b 1")
            .ToString();
    }

    // ─── Run.bat ────────────────────────────────────────────────────────────────────

    internal static void AppendRoutines(StringBuilder content, string programName, bool absorb)
    {
        var known = $"%PORTABLE_ROOT%{PackageLayout.DataFolder}\\{KnownFolder}";
        var script = $"%PORTABLE_ROOT%{ConfigStore.PortableDirectoryName}\\{ScriptName}";
        content
            .AppendLine("rem Первый запуск на этом ПК? Без человека (репетиция, автоподключение) не спрашиваем и не записываем.")
            .AppendLine(":newpc")
            .AppendLine("set \"CPL_NEWPC=\"")
            .AppendLine("set \"CPL_BUSY=\"")
            .AppendLine("set \"CPL_SEEN=\"")
            .AppendLine("if defined CPL_NOPAUSE exit /b 0")
            .AppendLine($"if exist \"{known}\\%COMPUTERNAME%\" exit /b 0")
            .AppendLine($"reg query \"HKCU\\{UndoKey}\\%CPL_ID%\" >nul 2>nul && exit /b 0")
            .AppendLine("set \"CPL_PHASE=ask\"")
            .AppendLine("call :links")
            .AppendLine("set \"CPL_PHASE=\"")
            // Хоть одна ссылка уже стоит — пакет здесь работал (в том числе на ПК, где его собрали):
            // в реестре лежит он сам, и записывать это как «было до пакета» нельзя.
            .AppendLine("if defined CPL_SEEN goto :pc_known")
            .AppendLine("set \"CPL_NEWPC=1\"")
            .AppendLine("exit /b 0")
            .AppendLine()
            .AppendLine("rem Программа на новом ПК уже стоит - спросить, прежде чем откладывать её папки.")
            .AppendLine(":newpc_ask")
            .AppendLine("if not defined CPL_NEWPC exit /b 0")
            .AppendLine("if not defined CPL_BUSY exit /b 0")
            .AppendLine("echo.")
            .AppendLine($"echo   На этом ПК уже есть своя программа ({programName}) - папки выше.")
            .AppendLine("echo   Пакет отложит их рядом, в папки с .bak в имени, и поставит на их место свои.")
            .AppendLine("echo   Вернуть как было: Remove.bat в папке пакета.")
            .AppendLine("echo.")
            .AppendLine("echo   1 - подключить пакет,  Enter - ничего не менять")
            .AppendLine("set \"CPL_ANS=\"")
            .AppendLine("set /p \"CPL_ANS=  Выбор: \"")
            .AppendLine("if \"%CPL_ANS%\"==\"1\" exit /b 0")
            .AppendLine("exit /b 1")
            .AppendLine()
            .AppendLine(":link_ask")
            .AppendLine("call :is_link && (set \"CPL_SEEN=1\" & exit /b 0)")
            .AppendLine("if not exist \"%W%\\\" exit /b 0")
            .AppendLine("if not exist \"%T%\\\" exit /b 0")
            // Недовезённая папка — своя, про неё скажет :link.
            .AppendLine($"if exist \"%W%\\{PortableEngine.MovingMarker}\" exit /b 0")
            .AppendLine("dir /b /a \"%W%\" 2>nul | findstr /r /c:\".\" >nul || exit /b 0")
            // Пакет пуст, программа обновилась мимо него: её заберёт :absorb, это не чужая.
            .Append(absorb ? "if defined CPL_ABS call :link_ask_absorb && exit /b 0\r\n" : "")
            .AppendLine("set \"CPL_BUSY=1\"")
            .AppendLine("echo     \"%W%\"")
            .AppendLine("exit /b 0")
            .Append(absorb ? ":link_ask_absorb\r\ndir /b /a \"%T%\" 2>nul | findstr /r /c:\".\" >nul && exit /b 1\r\nexit /b 0\r\n" : "")
            .AppendLine()
            .AppendLine("rem Настоящая папка на месте ссылки: отложить и запомнить, куда (вернёт Remove.bat). Первая запись главная.")
            .AppendLine(":set_aside")
            .AppendLine("set \"B=%W%.bak.%RANDOM%\"")
            .AppendLine("move \"%W%\" \"%B%\" >nul 2>nul || exit /b 0")
            .AppendLine("echo   На месте ссылки была настоящая папка, отложил её рядом: \"%B%\"")
            .AppendLine("if defined CPL_NOPAUSE exit /b 0")
            .AppendLine("set \"H=HKLM\"")
            .AppendLine("if defined CPL_U set \"H=HKCU\"")
            .AppendLine($"set \"H=%H%\\{UndoKey}\\%CPL_ID%\\Folders\"")
            .AppendLine("reg query \"%H%\" /v \"%W%\" >nul 2>nul || reg add \"%H%\" /v \"%W%\" /d \"%B%\" /f >nul 2>nul")
            .AppendLine("exit /b 0")
            .AppendLine()
            .AppendLine("rem Что было в реестре до пакета - для Remove.bat.")
            .AppendLine(":undo_save")
            .AppendLine("if not defined CPL_NEWPC exit /b 0")
            .AppendLine($"if exist \"{script}\" powershell -NoProfile -ExecutionPolicy Bypass -File \"{script}\" save %CPL_PHASE% >nul 2>nul")
            .AppendLine("exit /b 0")
            .AppendLine()
            .AppendLine(":pc_known")
            .AppendLine($"if not exist \"{known}\\\" mkdir \"{known}\" >nul 2>nul")
            .AppendLine($"type nul >\"{known}\\%COMPUTERNAME%\" 2>nul")
            .AppendLine("exit /b 0")
            .AppendLine();
    }
}
