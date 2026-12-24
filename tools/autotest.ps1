#requires -Version 5.1
<#
    Автотест функциональности на синтетике (ops\ROADMAP.md, этап 3).

    Синтетика = свои папки и файлы во временном каталоге: полный цикл сборки/применения/
    отката и одиннадцать НЕГАТИВНЫХ сценариев из ops\TEST-PLAN.md — то, на чём линкер реально
    ломался. Ничего в системе не трогает: работает только внутри своей временной папки,
    junction ставит там же, реестр не пишет.

        powershell -ExecutionPolicy Bypass -File tools\autotest.ps1            # Quick
        powershell -ExecutionPolicy Bypass -File tools\autotest.ps1 -Level Full

    Quick — синтетика целиком (минуты). Full — то же плюс место под реальные программы
    (этап 4), пока помечается как пропущенное.

    Код выхода: 0 — все сценарии прошли, 1 — есть провалы.
#>
param(
    [ValidateSet('Quick', 'Full', 'Max')]
    [string]$Level = 'Quick',
    # Что гонять на уровне Max: ключи из каталога (7zip, npp, vlc, openttd, steam).
    # Пусто — все «лёгкие», платформы только по явному указанию.
    [string[]]$Apps = @(),
    # Не удалять программы, которые тест установил сам.
    [switch]$KeepInstalled,
    # Разрешить цикл на ЧУЖОЙ (уже стоявшей) установке. По умолчанию запрещено: такой
    # прогон переносит рабочие данные пользователя, а если программа занята процессами —
    # останавливается на середине. Поймано живьём на Steam с запущенным Wallpaper Engine.
    [switch]$Live,
    # Куда собирать пакеты в циклах. По умолчанию — рядом с временными файлами (тот же
    # диск). Указав папку на ДРУГОМ физическом диске (D:\cpl-test), получаем проверку
    # переноса между дисками — ту самую ветку robocopy, которую на одном диске не увидеть.
    [string]$PackageRoot = '',
    # Папка с уже скачанными дистрибутивами: если файл там есть, качать не будем.
    # Пусто — вычислим сами относительно tools\ (см. ниже).
    [string]$LocalDistr = '',
    [string]$Exe = "$PSScriptRoot\..\bin\Release\net10.0-windows\ClubPortableLinker.exe",
    [string]$WorkRoot = (Join-Path $env:TEMP ("cpl-autotest-" + (Get-Date -Format 'yyyyMMdd-HHmmss'))),
    # Копия установки на время цикла занимает столько же места, сколько сама программа,
    # плюс столько же под пакет. Лимит бережёт системный диск от неожиданных 60 ГБ.
    [int]$MaxCopyMb = 600
)

$ErrorActionPreference = 'Stop'
# Run.bat/Stop.bat при ошибке ждут человека (pause/timeout) — в автотесте его нет.
$env:CPL_NOPAUSE = '1'
$script:Results = @()

# powershell.exe -File отдаёт «-Apps 7zip,vlc,steam» ОДНОЙ строкой, а не массивом —
# разбираем запятые сами, иначе список приложений молча оказывается пустым.
$Apps = @($Apps | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })

# Локальный склад дистрибутивов: <корень Work template>_Test_Downloads. Считаем его
# от папки скрипта, а не строкой с «..\..» — такая строка в LiteralPath ломается.
if ([string]::IsNullOrWhiteSpace($LocalDistr)) {
    $repoRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent   # ..._Source\Symbolics
    $workRootDir = Split-Path (Split-Path $repoRoot -Parent) -Parent    # ...\Work template
    $LocalDistr = Join-Path $workRootDir '04_Distributions'
}

# Программа пишет UTF-8; без этой строки PowerShell 5.1 читает её вывод в OEM-кодировке
# и русский текст в отчёте превращается в мусор.
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }

if (-not (Test-Path $Exe)) { throw "Не найден exe: $Exe. Сначала: dotnet build -c Release" }
$Exe = (Resolve-Path $Exe).Path

# cpl.cmd рядом с exe ждёт GUI-процесс и отдаёт его код выхода; при прямом вызове exe
# PowerShell не ждёт и $LASTEXITCODE остаётся пустым.
$Cpl = Join-Path (Split-Path $Exe -Parent) 'cpl.cmd'
if (-not (Test-Path $Cpl)) { throw "Рядом с exe нет cpl.cmd — без него код выхода не получить." }

New-Item -ItemType Directory -Force -Path $WorkRoot | Out-Null
Write-Host "Рабочая папка: $WorkRoot" -ForegroundColor DarkGray
if ($PackageRoot) {
    Write-Host "Пакеты собираются в: $PackageRoot" -ForegroundColor DarkGray
    if ((Split-Path $PackageRoot -Qualifier) -ne (Split-Path $WorkRoot -Qualifier)) {
        Write-Host "  (другой диск — проверяется междисковый перенос)" -ForegroundColor DarkGray
    }
}

# Папки от прошлых ПРОВАЛЬНЫХ прогонов не удаляются намеренно (чтобы было что разбирать),
# но копятся сотнями мегабайт. Чистим то, что старше суток. Junction снимаем отдельно
# через rmdir: рекурсивное удаление может уйти по ссылке и вынести её цель.
Get-ChildItem (Split-Path $WorkRoot -Parent) -Directory -Filter 'cpl-autotest-*' -ErrorAction SilentlyContinue |
    Where-Object { $_.FullName -ne $WorkRoot -and $_.CreationTime -lt (Get-Date).AddDays(-1) } |
    ForEach-Object {
        Get-ChildItem $_.FullName -Recurse -Directory -Force -ErrorAction SilentlyContinue |
            Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint } |
            Sort-Object { $_.FullName.Length } -Descending |
            ForEach-Object { cmd /c rmdir "$($_.FullName)" 2>&1 | Out-Null }
        Remove-Item $_.FullName -Recurse -Force -ErrorAction SilentlyContinue
    }

function Invoke-Cpl {
    param([string[]]$CplArgs)
    # Вызываем .cmd напрямую: PowerShell сам запустит его через cmd.exe, дождётся
    # GUI-процесса и отдаст код выхода. Обёртка «cmd.exe /c "..."» ломала кавычки в
    # путях с пробелами — вывод пропадал, а код возврата приходил от cmd, а не от программы.
    #
    # ErrorActionPreference на время вызова снимаем: при 2>&1 PowerShell считает ЛЮБУЮ строку
    # stderr ошибкой и с 'Stop' рвёт скрипт исключением. А отказ применить подделанный
    # манифест — это ожидаемое поведение, которое мы и проверяем, а не сбой теста.
    $saved = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $out = & $Cpl @CplArgs 2>&1
        $code = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $saved
    }

    [pscustomobject]@{ Code = $code; Text = (($out | ForEach-Object { $_.ToString() }) -join "`n") }
}

function Test-Case {
    param([string]$Name, [scriptblock]$Body)
    try {
        $problem = & $Body
        if ([string]::IsNullOrWhiteSpace($problem)) {
            $script:Results += [pscustomobject]@{ Name = $Name; Ok = $true; Note = '' }
            Write-Host ("  OK   {0}" -f $Name) -ForegroundColor Green
        }
        else {
            $script:Results += [pscustomobject]@{ Name = $Name; Ok = $false; Note = $problem }
            Write-Host ("  FAIL {0} — {1}" -f $Name, $problem) -ForegroundColor Red
        }
    }
    catch {
        $script:Results += [pscustomobject]@{ Name = $Name; Ok = $false; Note = $_.Exception.Message }
        Write-Host ("  FAIL {0} — исключение: {1}" -f $Name, $_.Exception.Message) -ForegroundColor Red
    }
}

# Уже применённые пакеты этой машины (папка превратилась в junction) — их цикл не гоняем,
# но по ним видно, что механизм работает на живой системе.
$script:AppliedPackages = @()

# Хеши всего дерева: единственный честный способ сказать «после отката данные те же».
function Get-TreeHash {
    param([string]$Root)
    $map = @{}
    foreach ($f in Get-ChildItem -LiteralPath $Root -Recurse -File -Force -ErrorAction SilentlyContinue) {
        $rel = $f.FullName.Substring($Root.Length).TrimStart('')
        try { $map[$rel] = (Get-FileHash -LiteralPath $f.FullName -Algorithm SHA256).Hash }
        catch { $map[$rel] = 'UNREADABLE' }
    }
    return $map
}

function Compare-TreeHash {
    param([hashtable]$Before, [hashtable]$After)
    $lost = @($Before.Keys | Where-Object { -not $After.ContainsKey($_) })
    if ($lost.Count -gt 0) { return ("пропало файлов: {0} (напр. {1})" -f $lost.Count, $lost[0]) }
    $extra = @($After.Keys | Where-Object { -not $Before.ContainsKey($_) })
    if ($extra.Count -gt 0) { return ("появились лишние файлы: {0} (напр. {1})" -f $extra.Count, $extra[0]) }
    foreach ($k in $Before.Keys) {
        if ($Before[$k] -ne $After[$k]) { return "изменилось содержимое: $k" }
    }
    return ''
}

# Запуск бинаря, лежащего в пакете и вызываемого через junction. Консольные утилиты
# проверяем по коду возврата, GUI — по тому, что процесс поднялся и живёт; окно тут же
# закрываем, чтобы тест не оставлял за собой запущенных программ.
function Start-ExeFromPackage {
    param([string]$Exe, [switch]$IsConsole)
    try {
        if ($IsConsole) {
            $p = Start-Process -FilePath $Exe -PassThru -WindowStyle Hidden -RedirectStandardOutput ([IO.Path]::GetTempFileName())
            if (-not $p.WaitForExit(20000)) { $p.Kill(); return "консольный exe из пакета не завершился за 20 с" }
            return ''
        }

        $p = Start-Process -FilePath $Exe -PassThru -WindowStyle Minimized
        Start-Sleep -Seconds 4
        if ($p.HasExited -and $p.ExitCode -ne 0) { return "GUI из пакета упал сразу, код $($p.ExitCode)" }
        if (-not $p.HasExited) { $p.Kill(); $p.WaitForExit(5000) | Out-Null }
        return ''
    }
    catch {
        return "не удалось запустить из пакета: $($_.Exception.Message)"
    }
}

# Остановить всё, что держит файлы программы: её службы, названные процессы и вообще любой
# процесс, запущенный из её папки. Иначе перенос упрётся в занятый файл и остановится на
# середине — ровно та ситуация, из-за которой пакет получается полусобранным.
function Stop-AppProcesses {
    param([hashtable]$App, [string]$Dir)

    foreach ($svc in @($App.StopServices | Where-Object { $_ })) {
        try { Stop-Service -Name $svc -Force -ErrorAction SilentlyContinue } catch { }
    }

    foreach ($name in @($App.StopProcesses | Where-Object { $_ })) {
        Get-Process -Name $name -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    }

    Get-Process -ErrorAction SilentlyContinue | Where-Object {
        $path = $null
        try { $path = $_.Path } catch { }
        $path -and $Dir -and $path.StartsWith($Dir, [StringComparison]::OrdinalIgnoreCase)
    } | Stop-Process -Force -ErrorAction SilentlyContinue

    Start-Sleep -Seconds 3
}

# Настоящий ли это .exe: первые два байта «MZ». Ловит скачанную HTML-страницу ошибки,
# которую иначе установили бы как программу.
function Test-IsExecutable {
    param([string]$Path)
    try {
        if ([string]::IsNullOrWhiteSpace($Path)) { return $false }
        if (-not (Test-Path -LiteralPath $Path)) { return $false }
        if ((Get-Item -LiteralPath $Path).Length -lt 100KB) { return $false }
        $fs = [IO.File]::OpenRead($Path)
        try {
            $buf = New-Object byte[] 2
            [void]$fs.Read($buf, 0, 2)
            return ($buf[0] -eq 0x4D -and $buf[1] -eq 0x5A)
        }
        finally { $fs.Dispose() }
    }
    catch { return $false }
}

# Корень пакета по любому пути внутри него: поднимаемся, пока не найдём .portable\manifest.json.
function Find-PackageRoot {
    param([string]$AnyPathInside)
    $dir = $AnyPathInside
    for ($i = 0; $i -lt 8 -and $dir; $i++) {
        if (Test-Path (Join-Path $dir '.portable\manifest.json')) { return $dir }
        $dir = Split-Path $dir -Parent
    }
    return $null
}

# Синтетическая «установленная программа»: exe-заглушка + данные, которые должны переехать.
function New-FakeApp {
    param([string]$Root, [string]$Name = 'FakeApp')
    $app = Join-Path $Root $Name
    New-Item -ItemType Directory -Force -Path $app | Out-Null
    New-Item -ItemType Directory -Force -Path (Join-Path $app 'data') | Out-Null
    Set-Content -LiteralPath (Join-Path $app "$Name.exe") -Value 'MZ fake' -Encoding Ascii
    Set-Content -LiteralPath (Join-Path $app 'data\save.dat') -Value 'progress=42' -Encoding Ascii
    Set-Content -LiteralPath (Join-Path $app 'readme.txt') -Value 'synthetic' -Encoding Ascii
    return $app
}

function Get-Manifest {
    param([string]$Package)
    $path = Join-Path $Package '.portable\manifest.json'
    if (-not (Test-Path $path)) { return $null }
    return Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json
}

function Set-Manifest {
    param([string]$Package, $Manifest)
    $path = Join-Path $Package '.portable\manifest.json'
    $Manifest | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $path -Encoding UTF8
}

function Test-IsJunction {
    param([string]$Path)
    if (-not (Test-Path -LiteralPath $Path)) { return $false }
    return ((Get-Item -LiteralPath $Path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0
}

# Ссылка на самом пути или на любой папке выше. Test-Path на висячей ссылке (её пакет на
# отключённом диске) отвечает «нет» — поэтому смотрим атрибуты напрямую. Поймано 2026-12-14:
# C:\Program Files (x86)\Ubisoft вёл на пропавший D:, и установщик молча писал в никуда.
function Get-LinkAbove {
    param([string]$Path)
    $p = $Path
    while ($p -and $p.Length -gt 3) {
        try {
            $info = New-Object IO.DirectoryInfo $p
            if ([int]$info.Attributes -ne -1 -and ($info.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                # Test-Path на висячей ссылке в PowerShell 5.1 отвечает True — живость проверяем
                # чтением содержимого: у висячей оно бросает исключение.
                $alive = $true
                try { [void][IO.Directory]::GetFileSystemEntries($p) } catch { $alive = $false }
                $target = '?'
                $m = cmd /c "fsutil reparsepoint query `"$p`" 2>nul" | Select-String '[A-Za-z]:\\' | Select-Object -First 1
                if ($m) { $target = ($m.Line -replace '^.*?([A-Za-z]:\\)', '$1').Trim() }
                return [pscustomobject]@{ Path = $p; Target = $target; Alive = $alive }
            }
        }
        catch { }
        $p = Split-Path $p -Parent
    }
    return $null
}

# ── Полный цикл ────────────────────────────────────────────────────────────────────
Write-Host "`n== Полный цикл на синтетике ==" -ForegroundColor Cyan

$cycleRoot = Join-Path $WorkRoot 'cycle'
$srcRoot = Join-Path $cycleRoot 'src'
New-Item -ItemType Directory -Force -Path $srcRoot | Out-Null
$app = New-FakeApp -Root $srcRoot
$pkg = Join-Path $cycleRoot 'pkg'

Test-Case 'план (--plan) ничего не меняет на диске' {
    $before = (Get-ChildItem -LiteralPath $app -Recurse -File).Count
    $r = Invoke-Cpl @('--auto-folder', '--source', $app, '--destination', $pkg, '--name', 'FakeApp', '--plan')
    if ($r.Code -ne 0) { return "код выхода $($r.Code): $($r.Text)" }
    if (Test-IsJunction $app) { return 'источник стал junction при --plan' }
    $after = (Get-ChildItem -LiteralPath $app -Recurse -File).Count
    if ($before -ne $after) { return "число файлов изменилось: было $before, стало $after" }
    ''
}

Test-Case 'сборка и применение (--auto-folder)' {
    $r = Invoke-Cpl @('--auto-folder', '--source', $app, '--destination', $pkg, '--name', 'FakeApp')
    if ($r.Code -ne 0) { return "код выхода $($r.Code): $($r.Text)" }
    if (-not (Test-Path (Join-Path $pkg '.portable\manifest.json'))) { return 'манифест не создан' }
    if (-not (Test-IsJunction $app)) { return 'на исходном пути не появился junction' }
    ''
}

Test-Case 'данные доехали в пакет и читаются через ссылку' {
    $viaLink = Join-Path $app 'data\save.dat'
    if (-not (Test-Path -LiteralPath $viaLink)) { return 'файл не читается через junction' }
    if ((Get-Content -LiteralPath $viaLink -Raw).Trim() -ne 'progress=42') { return 'содержимое файла испортилось' }
    ''
}

Test-Case 'verify применённого пакета = OK' {
    $r = Invoke-Cpl @('--verify-package', '--package', $pkg)
    if ($r.Code -ne 0) { return "код выхода $($r.Code): $($r.Text)" }
    if ($r.Text -notmatch 'VERIFY OK') { return "нет VERIFY OK: $($r.Text)" }
    if ($r.Text -match 'PENDING') { return "применённый пакет считается непримененным: $($r.Text)" }
    ''
}

Test-Case 'Run.bat и Stop.bat созданы' {
    foreach ($b in @('Run.bat', 'Stop.bat')) {
        if (-not (Test-Path (Join-Path $pkg $b))) { return "$b не создан" }
    }
    $run = Get-Content -LiteralPath (Join-Path $pkg 'Run.bat') -Raw
    if ($run -notmatch ':relink|mklink') { return 'Run.bat не восстанавливает ссылки' }
    ''
}

Test-Case '--history пишет, что делали с машиной' {
    $r = Invoke-Cpl @('--history', '--package', $pkg)
    if ($r.Code -ne 0) { return "код выхода $($r.Code)" }
    if ($r.Text -notmatch 'apply|link') { return "журнал пуст: $($r.Text)" }
    ''
}

Test-Case '--diff-package на свежем пакете не находит нового' {
    $r = Invoke-Cpl @('--diff-package', '--package', $pkg)
    if ($r.Code -notin @(0, 2)) { return "неожиданный код $($r.Code): $($r.Text)" }
    ''
}

Test-Case 'откат (--restore-package --apply) возвращает данные' {
    $r = Invoke-Cpl @('--restore-package', '--package', $pkg, '--apply')
    if ($r.Code -ne 0) { return "код выхода $($r.Code): $($r.Text)" }
    if (Test-IsJunction $app) { return 'junction остался после отката' }
    $restored = Join-Path $app 'data\save.dat'
    if (-not (Test-Path -LiteralPath $restored)) { return 'данные не вернулись на исходный путь' }
    if ((Get-Content -LiteralPath $restored -Raw).Trim() -ne 'progress=42') { return 'данные вернулись повреждёнными' }
    ''
}

# ── Негативные сценарии (ops\TEST-PLAN.md) ────────────────────────────────────────
Write-Host "`n== Негативные сценарии ==" -ForegroundColor Cyan

# 1. Залоченный файл
Test-Case '1. файл занят процессом — перенос не рвёт данные' {
    $root = Join-Path $WorkRoot 'neg-locked'
    $a = New-FakeApp -Root $root -Name 'LockedApp'
    $p = Join-Path $root 'pkg'
    $lockPath = Join-Path $a 'data\save.dat'
    $stream = [IO.File]::Open($lockPath, 'Open', 'ReadWrite', 'None')
    try {
        $r = Invoke-Cpl @('--auto-folder', '--source', $a, '--destination', $p, '--name', 'LockedApp')
        # Данные обязаны остаться доступными: либо перенос отменён, либо файл на месте.
        $reachable = (Test-Path -LiteralPath $lockPath) -or (Test-Path (Join-Path $p 'data\save.dat'))
        if (-not $reachable) { return "данные исчезли: код $($r.Code)" }
    }
    finally { $stream.Dispose() }
    ''
}

# 2. Целевая папка пакета отсутствует
Test-Case '2. пакет недоступен — Run.bat не трогает данные' {
    $root = Join-Path $WorkRoot 'neg-nodest'
    $a = New-FakeApp -Root $root -Name 'GoneApp'
    $p = Join-Path $root 'pkg'
    Invoke-Cpl @('--auto-folder', '--source', $a, '--destination', $p, '--name', 'GoneApp') | Out-Null
    $run = Join-Path $p 'Run.bat'
    if (-not (Test-Path $run)) { return 'Run.bat не создан' }
    $text = Get-Content -LiteralPath $run -Raw
    # Журнал Run.bat с 2026-12-14 — .portable\Logs\run.log (был relink-errors.log в корне).
    if ($text -notmatch 'Logs\\run\.log') { return 'Run.bat не пишет журнал .portable\Logs\run.log' }
    if ($text -notmatch 'exist') { return 'Run.bat не проверяет наличие данных перед ссылками' }
    ''
}

# 3. Подложенный чужой .reg
Test-Case '3. подложен чужой .reg — verify даёт код 2' {
    $root = Join-Path $WorkRoot 'neg-reg'
    $a = New-FakeApp -Root $root -Name 'RegApp'
    $p = Join-Path $root 'pkg'
    Invoke-Cpl @('--auto-folder', '--source', $a, '--destination', $p, '--name', 'RegApp', '--no-apply') | Out-Null
    $regDir = Join-Path $p '.portable\Registry'
    New-Item -ItemType Directory -Force -Path $regDir | Out-Null
    Set-Content -LiteralPath (Join-Path $regDir 'evil.reg') -Value 'Windows Registry Editor Version 5.00' -Encoding Unicode
    $r = Invoke-Cpl @('--verify-package', '--package', $p)
    if ($r.Code -ne 2) { return "ожидался код 2, получен $($r.Code): $($r.Text)" }
    if ($r.Text -notmatch 'integrity_mismatch') { return "verify не назвал причиной целостность: $($r.Text)" }
    ''
}

# 4. Reg из манифеста отсутствует
Test-Case '4. reg из манифеста пропал — apply не притворяется успехом' {
    $root = Join-Path $WorkRoot 'neg-regmissing'
    $a = New-FakeApp -Root $root -Name 'RegMissApp'
    $p = Join-Path $root 'pkg'
    Invoke-Cpl @('--auto-folder', '--source', $a, '--destination', $p, '--name', 'RegMissApp', '--no-apply') | Out-Null
    $m = Get-Manifest $p
    if ($null -eq $m) { return 'манифест не создан' }
    $m.Profiles[0].RegistryFiles = @('.portable\Registry\nothing.reg')
    Set-Manifest $p $m
    $r = Invoke-Cpl @('--verify-package', '--package', $p)
    if ($r.Code -eq 0) { return "verify не заметил пропавший reg (код 0): $($r.Text)" }
    ''
}

# 5. Относительный PortableRoot
Test-Case '5. относительный PortableRoot — манифест отклонён' {
    $root = Join-Path $WorkRoot 'neg-relative'
    $a = New-FakeApp -Root $root -Name 'RelApp'
    $p = Join-Path $root 'pkg'
    Invoke-Cpl @('--auto-folder', '--source', $a, '--destination', $p, '--name', 'RelApp', '--no-apply') | Out-Null
    $m = Get-Manifest $p
    $m.Profiles[0].PortableRoot = 'pkg\relative'
    Set-Manifest $p $m
    $r = Invoke-Cpl @('--apply-package', '--package', $p, '--plan')
    if ($r.Code -eq 0) { return "относительный PortableRoot принят (код 0): $($r.Text)" }
    ''
}

# 6. Инъекция в пути
Test-Case '6. кавычка и «|» в пути — манифест отклонён' {
    $root = Join-Path $WorkRoot 'neg-injection'
    $a = New-FakeApp -Root $root -Name 'InjApp'
    $p = Join-Path $root 'pkg'
    Invoke-Cpl @('--auto-folder', '--source', $a, '--destination', $p, '--name', 'InjApp', '--no-apply') | Out-Null
    $m = Get-Manifest $p
    $m.Profiles[0].Links[0].Source = 'C:\Temp\" & calc.exe & "'
    Set-Manifest $p $m
    $r = Invoke-Cpl @('--apply-package', '--package', $p, '--plan')
    if ($r.Code -eq 0) { return "путь с кавычкой принят (код 0): $($r.Text)" }
    ''
}

# 7. Пробелы, кириллица, & и скобки
Test-Case '7. пробелы, кириллица, & и [ ] в пути — работает' {
    $root = Join-Path $WorkRoot 'neg-charset\папка с пробелами & [скобки]'
    New-Item -ItemType Directory -Force -Path $root | Out-Null
    $a = New-FakeApp -Root $root -Name 'Программа'
    $p = Join-Path $root 'пакет'
    $r = Invoke-Cpl @('--auto-folder', '--source', $a, '--destination', $p, '--name', 'Программа')
    if ($r.Code -ne 0) { return "код выхода $($r.Code): $($r.Text)" }
    if (-not (Test-IsJunction $a)) { return 'junction не создан' }
    $v = Invoke-Cpl @('--verify-package', '--package', $p)
    if ($v.Code -ne 0) { return "verify дал код $($v.Code): $($v.Text)" }
    ''
}

# 8. Длинный путь
Test-Case '8. путь длиннее 260 символов — работает' {
    $deep = Join-Path $WorkRoot 'neg-long'
    foreach ($i in 1..12) { $deep = Join-Path $deep ('уровень-вложенности-' + $i.ToString('00')) }
    New-Item -ItemType Directory -Force -Path $deep | Out-Null
    if ($deep.Length -le 260) { return "путь получился короче 260 ($($deep.Length))" }
    $a = New-FakeApp -Root $deep -Name 'DeepApp'
    $p = Join-Path $WorkRoot 'neg-long-pkg'
    $r = Invoke-Cpl @('--auto-folder', '--source', $a, '--destination', $p, '--name', 'DeepApp')
    if ($r.Code -ne 0) { return "код выхода $($r.Code): $($r.Text)" }
    ''
}

# 9. Вложенный junction
Test-Case '9. вложенный junction внутри дерева — переносится, не рушит' {
    $root = Join-Path $WorkRoot 'neg-nested'
    $a = New-FakeApp -Root $root -Name 'NestedApp'
    $outside = Join-Path $root 'outside'
    New-Item -ItemType Directory -Force -Path $outside | Out-Null
    Set-Content -LiteralPath (Join-Path $outside 'external.txt') -Value 'outside data' -Encoding Ascii
    cmd.exe /c mklink /J "$(Join-Path $a 'linked')" "$outside" | Out-Null
    $p = Join-Path $root 'pkg'
    $r = Invoke-Cpl @('--auto-folder', '--source', $a, '--destination', $p, '--name', 'NestedApp')
    if ($r.Code -ne 0) { return "код выхода $($r.Code): $($r.Text)" }
    if (-not (Test-Path -LiteralPath (Join-Path $outside 'external.txt'))) { return 'данные за junction пропали' }
    ''
}

# 10. Self-update (Electron/Squirrel)
Test-Case '10. self-update приложение — бинарь не выносится, пакет собирается' {
    $root = Join-Path $WorkRoot 'neg-selfupdate'
    $a = New-FakeApp -Root $root -Name 'ElectronApp'
    New-Item -ItemType Directory -Force -Path (Join-Path $a 'app-1.2.3') | Out-Null
    Set-Content -LiteralPath (Join-Path $a 'app-1.2.3\ElectronApp.exe') -Value 'MZ fake' -Encoding Ascii
    Set-Content -LiteralPath (Join-Path $a 'Update.exe') -Value 'MZ squirrel' -Encoding Ascii
    $p = Join-Path $root 'pkg'
    $r = Invoke-Cpl @('--auto-folder', '--source', $a, '--destination', $p, '--name', 'ElectronApp')
    if ($r.Code -ne 0) { return "код выхода $($r.Code): $($r.Text)" }
    if (-not (Test-Path (Join-Path $p '.portable\manifest.json'))) { return 'пакет не собрался' }
    ''
}

# 11. Снимок с другой машины
Test-Case '11. снимок с ЧУЖОЙ машины — отклонён' {
    $root = Join-Path $WorkRoot 'neg-snapshot'
    New-Item -ItemType Directory -Force -Path $root | Out-Null
    $snap = Join-Path $root 'before-fs.json'
    $r = Invoke-Cpl @('--fs-snapshot', '--out', $snap)
    if ($r.Code -ne 0) { return "снимок не сделан: $($r.Text)" }

    $json = Get-Content -LiteralPath $snap -Raw -Encoding UTF8 | ConvertFrom-Json
    if (-not $json.PSObject.Properties.Name.Contains('MachineName')) {
        return 'в снимке нет MachineName — подделку не отловить'
    }

    $json.MachineName = 'CHUJAYA-MASHINA'
    $json | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $snap -Encoding UTF8

    $a = New-FakeApp -Root $root -Name 'SnapApp'
    $p = Join-Path $root 'pkg'
    Invoke-Cpl @('--auto-folder', '--source', $a, '--destination', $p, '--name', 'SnapApp', '--no-apply') | Out-Null
    $c = Invoke-Cpl @('--capture-delta', '--package', $p, '--snapshot', $snap, '--game', 'Fake Game')
    if ($c.Code -eq 0) { return "чужой снимок принят (код 0): $($c.Text)" }
    if ($c.Text -notmatch 'CHUJAYA') { return "в отказе не назван чужой снимок: $($c.Text)" }
    ''
}

# 15. Самообновляемая программа: пакет ПЕРЕНОСИМ и чинит себя после обновления.
#
# Главное свойство продукта — «взял, перенёс, работает». Для electron-builder программ оно
# было сломано: их бинари в пакет не брали (боялись, что апдейтер снесёт папку через
# junction), и на другой машине программы не оказывалось. Теперь бинари в пакете, а риск
# закрыт подпрограммой :absorb — она втягивает программу обратно, если пакет опустел.
Test-Case '15. self-update: пакет переносится и восстанавливается после обновления' {
    $lad = $env:LOCALAPPDATA
    $app = Join-Path $lad 'Programs\cpltest-selfupd'
    $upd = Join-Path $lad 'cpltest-selfupd-updater'
    $pkg = Join-Path $WorkRoot 'selfupd-pkg'

    foreach ($p in @($app, $upd)) {
        if (Test-Path $p) {
            $i = Get-Item -LiteralPath $p -Force
            if (($i.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { cmd /c rmdir "$p" 2>&1 | Out-Null }
            else { Remove-Item $p -Recurse -Force -ErrorAction SilentlyContinue }
        }
    }

    try {
        New-Item -ItemType Directory -Force -Path (Join-Path $app 'resources') | Out-Null
        New-Item -ItemType Directory -Force -Path $upd | Out-Null
        Set-Content -LiteralPath (Join-Path $app 'resources\app-update.yml') -Value 'provider: generic' -Encoding Ascii
        # Настоящий exe: на пустышке Windows показывает окно «16-Bit Application», и прогон ждёт человека.
        Copy-Item -LiteralPath "$env:SystemRoot\System32\hostname.exe" -Destination (Join-Path $app 'cpltest-selfupd.exe') -Force
        Set-Content -LiteralPath (Join-Path $app 'payload.dat') -Value 'v1' -Encoding Ascii

        New-Item -ItemType Directory -Force -Path $pkg | Out-Null
        $r = Invoke-Cpl @('--auto-folder', '--source', $app, '--destination', $pkg, '--name', 'cpltest-selfupd')
        if ($r.Code -ne 0) { return "пакет не собрался: $($r.Text)" }

        # Раскладка как на образе: Data\<тот же путь без C:\Users\<имя>>.
        $inPkg = Join-Path $pkg 'Data\AppData\Local\Programs\cpltest-selfupd'
        if (-not (Test-Path (Join-Path $inPkg 'cpltest-selfupd.exe'))) {
            return 'бинари не попали в пакет — портабл не перенесётся на другую машину'
        }

        # Перенос: сносим ссылку, как на чистой машине, и запускаем Run.bat.
        cmd /c rmdir "$app" 2>&1 | Out-Null
        if (Test-Path $app) { return 'не удалось снять ссылку для проверки переноса' }
        cmd /c "`"$pkg\Run.bat`" < nul > nul 2>&1"
        Start-Sleep -Seconds 2
        $link = Get-Item -LiteralPath $app -Force -ErrorAction SilentlyContinue
        if (-not $link -or ($link.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) {
            return 'Run.bat не восстановил ссылку на программу — переноса не выйдет'
        }

        # Обновление: апдейтер вычистил пакет через ссылку и поставил новую версию мимо него.
        cmd /c rmdir "$app" 2>&1 | Out-Null
        Remove-Item $inPkg -Recurse -Force -ErrorAction SilentlyContinue
        New-Item -ItemType Directory -Force -Path (Join-Path $app 'resources') | Out-Null
        Set-Content -LiteralPath (Join-Path $app 'resources\app-update.yml') -Value 'provider: generic' -Encoding Ascii
        Copy-Item -LiteralPath "$env:SystemRoot\System32\hostname.exe" -Destination (Join-Path $app 'cpltest-selfupd.exe') -Force
        Set-Content -LiteralPath (Join-Path $app 'payload.dat') -Value 'v2' -Encoding Ascii

        cmd /c "`"$pkg\Run.bat`" < nul > nul 2>&1"
        Start-Sleep -Seconds 3
        $back = Join-Path $inPkg 'payload.dat'
        if (-not (Test-Path $back)) { return 'после обновления программа НЕ вернулась в пакет (:absorb не сработал)' }
        if ((Get-Content $back -Raw).Trim() -ne 'v2') { return 'в пакет вернулась старая версия вместо новой' }
        ''
    }
    finally {
        foreach ($p in @($app, $upd)) {
            if (Test-Path $p) {
                $i = Get-Item -LiteralPath $p -Force -ErrorAction SilentlyContinue
                if ($i -and ($i.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { cmd /c rmdir "$p" 2>&1 | Out-Null }
                else { Remove-Item $p -Recurse -Force -ErrorAction SilentlyContinue }
            }
        }
    }
}

# 14. Способ А целиком: снимок ДО → «установка» → сборка по разнице.
# До 2026-08-29 этот путь жил только в окне («Шаг 1 → Шаг 2») и автотестом не проверялся
# вовсе — единственная дыра, найденная при сквозном прогоне. Фикстуру создаём в РЕАЛЬНОМ
# %LOCALAPPDATA%: снимок наблюдает Program Files/ProgramData/AppData, а папку во временном
# каталоге он бы просто не увидел, и сборка получилась бы пустой.
Test-Case '14. способ А: сборка пакета по разнице со снимком' {
    $root = Join-Path $WorkRoot 'snapshot-build'
    New-Item -ItemType Directory -Force -Path $root | Out-Null
    $snap = Join-Path $root 'before-fs.json'
    $installed = Join-Path $env:LOCALAPPDATA 'cpltest-SnapBuild'

    # На случай мусора от прошлого ПРОВАЛЬНОГО прогона: снимок должен быть сделан ДО того,
    # как папка появится, иначе она не будет «новой» и дельта окажется пустой.
    if (Test-Path $installed) { Remove-Item $installed -Recurse -Force -ErrorAction SilentlyContinue }

    try {
        $r = Invoke-Cpl @('--fs-snapshot', '--out', $snap)
        if ($r.Code -ne 0) { return "снимок не сделан: $($r.Text)" }

        # «Установка» между шагами: программа появляется под наблюдаемым корнем.
        New-Item -ItemType Directory -Force -Path (Join-Path $installed 'data') | Out-Null
        Set-Content -LiteralPath (Join-Path $installed 'SnapBuild.exe') -Value 'MZ fake' -Encoding Ascii
        Set-Content -LiteralPath (Join-Path $installed 'data\save.dat') -Value 'progress=42' -Encoding Ascii

        $p = Join-Path $root 'pkg'
        $b = Invoke-Cpl @('--build-from-snapshot', '--snapshot', $snap,
            '--destination', $p, '--name', 'SnapBuild', '--no-apply')
        if ($b.Code -ne 0) { return "сборка по снимку не прошла (код $($b.Code)): $($b.Text)" }

        $manifest = Join-Path $p '.portable\manifest.json'
        if (-not (Test-Path $manifest)) { return 'манифест не создан' }

        # Пакет должен знать про НАЙДЕННУЮ папку, а не про пустоту: главная проверка способа А.
        $json = Get-Content -LiteralPath $manifest -Raw -Encoding UTF8 | ConvertFrom-Json
        $links = @($json.Profiles[0].Links)
        if ($links.Count -eq 0) { return 'дельта пустая: новая папка не попала в пакет' }
        if (-not ($links.Source -match 'cpltest-SnapBuild')) {
            return "в пакет попало не то: $($links.Source -join ', ')"
        }

        # --no-apply обязан оставить систему нетронутой.
        $item = Get-Item -LiteralPath $installed -Force
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            return '--no-apply всё-таки поставил junction'
        }

        ''
    }
    finally {
        # Junction здесь быть не должно, но чистим через rmdir на всякий случай: рекурсивное
        # удаление ушло бы по ссылке и вынесло её цель.
        if (Test-Path $installed) {
            $i = Get-Item -LiteralPath $installed -Force -ErrorAction SilentlyContinue
            if ($i -and ($i.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                cmd /c rmdir "$installed" 2>&1 | Out-Null
            } else {
                Remove-Item $installed -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
    }
}

# 13. Команды про игры платформы
Test-Case '13. --scan-games и --sync-games работают на пакете без игр' {
    $root = Join-Path $WorkRoot 'neg-games'
    $a = New-FakeApp -Root $root -Name 'GameHost'
    $p = Join-Path $root 'pkg'
    $r = Invoke-Cpl @('--auto-folder', '--source', $a, '--destination', $p, '--name', 'GameHost', '--no-apply')
    if ($r.Code -ne 0) { return "пакет не собрался: $($r.Text)" }

    # Игр у этой «платформы» нет — обе команды обязаны отработать спокойно и без падений,
    # а не сыпать ошибками на пустом списке.
    $scan = Invoke-Cpl @('--scan-games', '--package', $p)
    if ($scan.Code -ne 0) { return "scan-games дал код $($scan.Code): $($scan.Text)" }
    if ($scan.Text -notmatch 'не найдено|Игр в платформе') { return "невнятный ответ scan-games: $($scan.Text)" }

    $sync = Invoke-Cpl @('--sync-games', '--package', $p)
    if ($sync.Code -ne 0) { return "sync-games дал код $($sync.Code): $($sync.Text)" }
    if ($sync.Text -notmatch 'уже полный|Добавлено игр') { return "невнятный ответ sync-games: $($sync.Text)" }
    ''
}

# 12. Два пакета на один путь
Test-Case '12. путь уже занят другим пакетом — применение отклонено' {
    $root = Join-Path $WorkRoot 'neg-owner'
    $a = New-FakeApp -Root $root -Name 'OwnedApp'
    $first = Join-Path $root 'pkg-first'
    $second = Join-Path $root 'pkg-second'

    # Первый пакет забирает путь себе — это норма.
    $r1 = Invoke-Cpl @('--auto-folder', '--source', $a, '--destination', $first, '--name', 'OwnedApp')
    if ($r1.Code -ne 0) { return "первый пакет не собрался: $($r1.Text)" }
    if (-not (Test-IsJunction $a)) { return 'первый пакет не поставил junction' }

    # Второй пакет собираем из ТОЙ ЖЕ папки (теперь это junction в первый пакет) и пробуем
    # применить: он обязан отказаться, а не молча перебить ссылку на себя.
    $r2 = Invoke-Cpl @('--auto-folder', '--source', $a, '--destination', $second, '--name', 'OwnedApp', '--no-apply')
    if ($r2.Code -ne 0) { return "второй пакет не собрался: $($r2.Text)" }

    $apply = Invoke-Cpl @('--apply-package', '--package', $second)
    if ($apply.Code -eq 0) { return "второй пакет перебил чужой путь без единого возражения: $($apply.Text)" }
    if ($apply.Text -notmatch 'path_owned_by_other_package|принадлежит пакету') {
        return "отказ есть, но причина не названа: $($apply.Text)"
    }

    # Данные первого пакета не должны пострадать от неудачной попытки.
    $target = Get-ChildItem -LiteralPath $first -Recurse -File -ErrorAction SilentlyContinue
    if ($target.Count -eq 0) { return 'данные первого пакета исчезли после отказа' }
    ''
}

# --- Сценарий 16: пересборка поверх собранного пакета не теряет правила ---
#
# «Программа обновилась — пересоберу» это штатный сценарий. Но после первого применения
# соседние папки уже стали junction, а обход их осознанно пропускает (junction — не источник
# для новой сборки). Второй проход находил ОДНУ папку вместо двух и перезаписывал манифест
# целиком: junction на диске оставались, а правил для них не было — «Вернуть как было» их
# уже не снимало, и данные оператор возвращал руками.
Test-Case '16. пересборка поверх пакета сохраняет правила прошлой сборки' {
    $main = Join-Path $env:LOCALAPPDATA 'cpltest-rebuild'
    $side = Join-Path $env:APPDATA     'cpltest-rebuild'
    $pkg  = Join-Path $WorkRoot 'rebuild-pkg'

    foreach ($p in @($main, $side)) {
        if (Test-Path $p) {
            $i = Get-Item -LiteralPath $p -Force
            if (($i.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { cmd /c rmdir "$p" 2>&1 | Out-Null }
            else { Remove-Item $p -Recurse -Force -ErrorAction SilentlyContinue }
        }
    }

    try {
        New-Item -ItemType Directory -Force -Path $main | Out-Null
        New-Item -ItemType Directory -Force -Path $side | Out-Null
        Copy-Item (Join-Path $env:WINDIR 'System32\notepad.exe') (Join-Path $main 'cpltest-rebuild.exe') -Force
        Set-Content -LiteralPath (Join-Path $side 'settings.ini') -Value 'account=zakat' -Encoding Ascii

        # Первая сборка с применением: обе папки уезжают в пакет и становятся junction.
        $r = Invoke-Cpl @('--auto-folder', '--source', $main, '--destination', $pkg, '--name', 'cpltest-rebuild')
        if ($r.Code -ne 0) { return "первая сборка не прошла: $($r.Text)" }

        $manifest = Join-Path $pkg '.portable\manifest.json'
        if (-not (Test-Path $manifest)) { return 'манифест первой сборки не создан' }
        $before = @((Get-Content $manifest -Raw -Encoding UTF8 | ConvertFrom-Json).Profiles[0].Links)
        if ($before.Count -lt 2) {
            return "ожидались правила и для Roaming-папки, а найдено: $(($before | ForEach-Object { $_.Source }) -join '; ')"
        }
        $sideRule = $before | Where-Object { $_.Source -match 'Roaming' }
        if (-not $sideRule) { return 'соседняя папка не попала в первую сборку — сценарий непригоден' }

        # Вторая сборка в ту же папку: соседняя папка теперь junction и обходом не видна.
        $r2 = Invoke-Cpl @('--auto-folder', '--source', $main, '--destination', $pkg, '--name', 'cpltest-rebuild')
        if ($r2.Code -ne 0) { return "пересборка не прошла: $($r2.Text)" }

        $after = @((Get-Content $manifest -Raw -Encoding UTF8 | ConvertFrom-Json).Profiles[0].Links)
        $sideAfter = $after | Where-Object { $_.Source -match 'Roaming' }
        if (-not $sideAfter) {
            return "пересборка потеряла правило для соседней папки — откат её junction станет невозможен (осталось: $(($after | ForEach-Object { $_.Source }) -join '; '))"
        }

        # Данные соседней папки обязаны остаться в пакете и читаться через ссылку.
        if (-not (Test-Path (Join-Path $side 'settings.ini'))) { return 'данные соседней папки не читаются через ссылку после пересборки' }
        ''
    }
    finally {
        Invoke-Cpl @('--restore-package', '--package', $pkg, '--apply') | Out-Null
        foreach ($p in @($main, $side)) {
            if (Test-Path $p) {
                $i = Get-Item -LiteralPath $p -Force -ErrorAction SilentlyContinue
                if ($i -and ($i.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { cmd /c rmdir "$p" 2>&1 | Out-Null }
                else { Remove-Item $p -Recurse -Force -ErrorAction SilentlyContinue }
            }
        }
    }
}

if ($Level -eq 'Full') {
    Write-Host "`n== Уровень Full: реальные программы ==" -ForegroundColor Cyan

    # Кандидаты этапа 4 (ops\ROADMAP.md). Берём только те, что реально стоят на этой машине,
    # и только НАСТОЯЩИЕ установки: папка, уже превращённая в junction, — это применённый
    # пакет, её цикл прогонять нельзя (перенос переносил бы сам себя).
    $candidates = @(
        @{ Name = '7-Zip';         Path = 'C:\Program Files\7-Zip';                                  Exe = '7z.exe';            Console = $true;  SelfUpdate = 'не обнаружено' }
        @{ Name = 'Notepad++';     Path = 'C:\Program Files\Notepad++';                              Exe = 'notepad++.exe';     Console = $false; SelfUpdate = $null }
        @{ Name = 'Obsidian';      Path = "$env:LOCALAPPDATA\Programs\Obsidian";                     Exe = 'Obsidian.exe';      Console = $false; SelfUpdate = 'electron-builder' }
        @{ Name = 'GitHubDesktop'; Path = "$env:LOCALAPPDATA\GitHubDesktop";                         Exe = 'GitHubDesktop.exe'; Console = $false; SelfUpdate = 'squirrel' }
        @{ Name = 'OpenTTD';       Path = 'C:\Program Files\OpenTTD';                                Exe = 'openttd.exe';       Console = $false; SelfUpdate = $null }
        @{ Name = 'VLC';           Path = 'C:\Program Files\VideoLAN\VLC';                           Exe = 'vlc.exe';           Console = $false; SelfUpdate = $null }
    )

    $liveApps = @()
    foreach ($c in $candidates) {
        if (-not (Test-Path -LiteralPath $c.Path)) {
            Write-Host ("  SKIP {0} — не установлена" -f $c.Name) -ForegroundColor DarkGray
            continue
        }

        if (Test-IsJunction $c.Path) {
            # .Target в PowerShell 5.1 — массив, при подстановке в строку даёт System.String[]
            $target = @((Get-Item -LiteralPath $c.Path -Force).Target) -join ', '
            Write-Host ("  SKIP {0} — уже junction в пакет ({1})" -f $c.Name, $target) -ForegroundColor DarkGray
            $script:AppliedPackages += [pscustomobject]@{ Name = $c.Name; Path = $c.Path; Target = $target }
            continue
        }

        $liveApps += $c
    }

    # ── A. Детекция на живых установках: только чтение, ничего не меняется ─────────
    foreach ($app in $liveApps) {
        Test-Case ("A. {0}: --preview на живой установке" -f $app.Name) {
            $r = Invoke-Cpl @('--preview', '--source', $app.Path, '--name', $app.Name)
            if ($r.Code -ne 0) { return "код выхода $($r.Code): $($r.Text)" }
            if ($r.Text -notmatch 'Что попадёт в портабл|portableRoot') { return "нет плана переноса: $($r.Text)" }
            if ($r.Text -match 'Итого папок данных: 0') { return 'не найдено ни одной папки данных' }
            if ($app.SelfUpdate -and $r.Text -notmatch [regex]::Escape($app.SelfUpdate)) {
                return "тип самообновления определён неверно (ждали «$($app.SelfUpdate)»): $($r.Text)"
            }
            ''
        }
    }

    # ── B. Полный цикл на КОПИИ живой установки ───────────────────────────────────
    # Копия, а не сама установка: перенос настоящей папки Program Files сломал бы рабочую
    # программу пользователя, если что-то пойдёт не так. Структура, объём, длина путей и
    # набор файлов при этом настоящие — ровно то, чего не показывает синтетика.
    # Реестр не трогаем совсем: --mode Links.
    foreach ($app in $liveApps) {
        $sizeMb = [int]((Get-ChildItem -LiteralPath $app.Path -Recurse -File -ErrorAction SilentlyContinue |
            Measure-Object -Property Length -Sum).Sum / 1MB)
        if ($sizeMb -gt $MaxCopyMb) {
            Write-Host ("  SKIP {0} — {1} МБ больше лимита -MaxCopyMb {2}" -f $app.Name, $sizeMb, $MaxCopyMb) -ForegroundColor DarkGray
            continue
        }

        Test-Case ("B. {0}: полный цикл на копии ({1} МБ)" -f $app.Name, $sizeMb) {
            $root = Join-Path $WorkRoot ("real-" + ($app.Name -replace '[^\w\-]', '_'))
            $copy = Join-Path $root $app.Name
            New-Item -ItemType Directory -Force -Path $copy | Out-Null
            robocopy $app.Path $copy /E /NFL /NDL /NJH /NJS /NP /R:1 /W:1 | Out-Null
            if ($LASTEXITCODE -ge 8) { return "не удалось скопировать установку (robocopy $LASTEXITCODE)" }

            $before = Get-TreeHash $copy
            if ($before.Count -eq 0) { return 'копия пуста' }

            $pkgHome = if ($PackageRoot) { $PackageRoot } else { $root }
            if (-not (Test-Path -LiteralPath $pkgHome)) { New-Item -ItemType Directory -Force -Path $pkgHome | Out-Null }
            $pkg = Join-Path $pkgHome ("full-" + ($app.Name -replace '[^\w\-]', '_'))
            $r = Invoke-Cpl @('--auto-folder', '--source', $copy, '--destination', $pkg, '--name', $app.Name, '--mode', 'Links')
            if ($r.Code -ne 0) { return "сборка: код $($r.Code): $($r.Text)" }
            if (-not (Test-IsJunction $copy)) { return 'на месте копии не появился junction' }

            $v = Invoke-Cpl @('--verify-package', '--package', $pkg)
            if ($v.Code -ne 0) { return "verify: код $($v.Code): $($v.Text)" }

            # Запуск из пакета — единственная настоящая проверка смысла: бинарь должен
            # работать, лёжа в пакете и вызываясь через junction.
            $exe = Join-Path $copy $app.Exe
            if (Test-Path -LiteralPath $exe) {
                $started = Start-ExeFromPackage -Exe $exe -IsConsole:$app.Console
                if ($started) { return $started }
            }
            else {
                $found = Get-ChildItem -LiteralPath $copy -Filter $app.Exe -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
                if ($found) {
                    $started = Start-ExeFromPackage -Exe $found.FullName -IsConsole:$app.Console
                    if ($started) { return $started }
                }
            }

            $d = Invoke-Cpl @('--diff-package', '--package', $pkg)
            if ($d.Code -notin @(0, 2)) { return "diff: неожиданный код $($d.Code): $($d.Text)" }

            $b = Invoke-Cpl @('--restore-package', '--package', $pkg, '--apply')
            if ($b.Code -ne 0) { return "откат: код $($b.Code): $($b.Text)" }
            if (Test-IsJunction $copy) { return 'после отката остался junction' }

            $after = Get-TreeHash $copy
            $diff = Compare-TreeHash $before $after
            if ($diff) { return "данные изменились после цикла: $diff" }
            ''
        }
    }

    # ── C. Уже применённые пакеты этой машины: живой пруф, что механизм работает ───
    foreach ($p in $script:AppliedPackages) {
        Test-Case ("C. {0}: применённый junction и вердикт совпадают с реальностью" -f $p.Name) {
            $files = @(Get-ChildItem -LiteralPath $p.Path -Recurse -File -ErrorAction SilentlyContinue | Select-Object -First 5)
            if ($files.Count -gt 0) {
                foreach ($f in $files) {
                    try { [void][IO.File]::ReadAllBytes($f.FullName) }
                    catch { return "файл не читается через junction: $($f.FullName) — $($_.Exception.Message)" }
                }

                return ''
            }

            # Через ссылку не видно файлов — это сломанный пакет на живой машине.
            # Проверяем не состояние машины (её чинить не наша забота), а ПОВЕДЕНИЕ:
            # программа обязана назвать такой пакет проблемным, а не «исправным».
            $pkgRoot = Find-PackageRoot $p.Target
            if (-not $pkgRoot) { return "через junction пусто, и корень пакета не найден: $($p.Target)" }
            $v = Invoke-Cpl @('--verify-package', '--package', $pkgRoot)
            if ($v.Code -eq 0) {
                return "через junction пусто, но verify называет пакет исправным: $pkgRoot"
            }

            if ($v.Text -notmatch 'link_target_missing|link_data_lost') {
                return "verify ругается, но не на пропавшие данные: $($v.Text)"
            }

            Write-Host ("       (пакет {0} реально сломан — данных нет; программа это видит)" -f $pkgRoot) -ForegroundColor DarkYellow
            ''
        }
    }

    if ($liveApps.Count -eq 0) {
        Write-Host "  Живых (не портабилизированных) установок из списка этапа 4 не найдено." -ForegroundColor Yellow
    }
}


if ($Level -eq 'Max') {
    Write-Host "`n== Уровень Max: скачать → поставить → полный цикл → удалить ==" -ForegroundColor Cyan

    # Каталог официальных дистрибутивов. Только вендорские адреса и только бесплатное ПО:
    # свободные программы и бесплатные клиенты платформ. Ничего «с торрентов» — такой пакет
    # нельзя ни проверить, ни легально раздать по клубу.
    $catalog = @(
        @{ Key = '7zip'; Name = '7-Zip'; Heavy = $false
           Url = @('https://www.7-zip.org/a/7z2409-x64.exe'); Silent = '/S'
           Dirs = @('C:\Program Files\7-Zip', 'C:\Program Files (x86)\7-Zip'); Exe = '7z.exe'; Console = $true
           Uninstaller = 'Uninstall.exe'; UninstallArgs = '/S' }

        @{ Key = 'npp'; Name = 'Notepad++'; Heavy = $false
           Url = @('https://github.com/notepad-plus-plus/notepad-plus-plus/releases/download/v8.7.1/npp.8.7.1.Installer.x64.exe'); Silent = '/S'
           Dirs = @('C:\Program Files\Notepad++', 'C:\Program Files (x86)\Notepad++'); Exe = 'notepad++.exe'; Console = $false
           Uninstaller = 'uninstall.exe'; UninstallArgs = '/S' }

        @{ Key = 'vlc'; Name = 'VLC'; Heavy = $false
           Url = @('https://download.videolan.org/pub/videolan/vlc/3.0.21/win64/vlc-3.0.21-win64.exe',
                   'https://get.videolan.org/vlc/3.0.21/win64/vlc-3.0.21-win64.exe'); Silent = '/S'
           Dirs = @('C:\Program Files\VideoLAN\VLC', 'C:\Program Files (x86)\VideoLAN\VLC'); Exe = 'vlc.exe'; Console = $false
           Uninstaller = 'uninstall.exe'; UninstallArgs = '/S' }

        @{ Key = 'openttd'; Name = 'OpenTTD'; Heavy = $false
           Url = @('https://cdn.openttd.org/openttd-releases/14.1/openttd-14.1-windows-win64.exe'); Silent = '/S'
           Dirs = @('C:\Program Files\OpenTTD', 'C:\Program Files (x86)\OpenTTD'); Exe = 'openttd.exe'; Console = $false
           Uninstaller = 'Uninstall.exe'; UninstallArgs = '/S' }

        @{ Key = 'gog'; Name = 'GOG Galaxy'; Heavy = $true
           # Веб-установщик: сам докачивает GalaxySetup (Inno) и запускает его БЕЗ наших ключей —
           # тихо не ставится ни с «/S», ни с «/VERYSILENT» (проверено 2026-12-14, висит на
           # окне мастера). Нужен офлайн-установщик в 04_Distributions.
           Url = @('https://webinstallers.gog-statics.com/download/GOG_Galaxy_2.0.exe'); Silent = '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-'
           Dirs = @('C:\Program Files\GOG Galaxy', 'C:\Program Files (x86)\GOG Galaxy'); Exe = 'GalaxyClient.exe'; Console = $false
           Uninstaller = 'unins000.exe'; UninstallArgs = '/VERYSILENT'
           StopProcesses = @('GalaxyClient', 'GalaxyClientService', 'GalaxyCommunication')
           StopServices = @('GalaxyCommunication') }

        @{ Key = 'ubisoft'; Name = 'Ubisoft Connect'; Heavy = $true
           Url = @('https://ubi.li/4vxt9'); Silent = '/S'
           Dirs = @('C:\Program Files (x86)\Ubisoft\Ubisoft Game Launcher', 'C:\Program Files\Ubisoft\Ubisoft Game Launcher'); Exe = 'UbisoftConnect.exe'; Console = $false
           StopProcesses = @('UbisoftConnect', 'UplayWebCore', 'UbisoftGameLauncher')
           Uninstaller = 'Uninstall.exe'; UninstallArgs = '/S' }

        @{ Key = 'epic'; Name = 'Epic Games Launcher'; Heavy = $true; Msi = $true
           Url = @('https://launcher-public-service-prod06.ol.epicgames.com/launcher/api/installer/download/EpicGamesLauncherInstaller.msi')
           Silent = '/qn'
           Dirs = @('C:\Program Files\Epic Games\Launcher', 'C:\Program Files (x86)\Epic Games\Launcher'); Exe = 'Portal\Binaries\Win64\EpicGamesLauncher.exe'; Console = $false
           StopProcesses = @('EpicGamesLauncher', 'EpicWebHelper')
           StopServices = @('EpicOnlineServices')
           Uninstaller = ''; UninstallArgs = '' }

        # Платформы: клиент ставится и запускается без аккаунта — этого хватает, чтобы
        # прогнать цикл. Игры внутрь платформы ставит человек руками (см. этап 5 плана).
        @{ Key = 'steam'; Name = 'Steam'; Heavy = $true
           Url = @('https://cdn.akamai.steamstatic.com/client/installer/SteamSetup.exe'); Silent = '/S'
           Dirs = @('C:\Program Files (x86)\Steam', 'C:\Program Files\Steam'); Exe = 'steam.exe'; Console = $false
           StopProcesses = @('steam', 'steamwebhelper', 'steamservice')
           StopServices = @('Steam Client Service')
           Uninstaller = 'uninstall.exe'; UninstallArgs = '/S' }
    )

    $wanted = if ($Apps.Count -gt 0) { $catalog | Where-Object { $Apps -contains $_.Key } }
              else { $catalog | Where-Object { -not $_.Heavy } }

    if (-not $wanted) {
        Write-Host "  Нечего гонять: проверьте -Apps (ключи: $(($catalog | ForEach-Object { $_.Key }) -join ', '))" -ForegroundColor Yellow
    }

    $downloads = Join-Path $WorkRoot 'downloads'
    New-Item -ItemType Directory -Force -Path $downloads | Out-Null

    foreach ($app in $wanted) {
        $installedByUs = $false

        # Фактическая папка установки: первая из кандидатов, где лежит exe; если программы
        # ещё нет — первая существующая; иначе первый кандидат (туда и поставим).
        $resolveDir = {
            $withExe = @($app.Dirs | Where-Object { Test-Path (Join-Path $_ $app.Exe) })
            if ($withExe.Count -gt 0) { return $withExe[0] }
            $existing = @($app.Dirs | Where-Object { Test-Path -LiteralPath $_ })
            if ($existing.Count -gt 0) { return $existing[0] }
            return $app.Dirs[0]
        }

        $appDir = & $resolveDir

        # ── скачивание ────────────────────────────────────────────────────────────
        $ext = if ($app.Msi) { 'msi' } else { 'exe' }
        $setup = Join-Path $downloads ("{0}-setup.{1}" -f $app.Key, $ext)
        $localCache = ''
        if (-not [string]::IsNullOrWhiteSpace($LocalDistr) -and (Test-Path -LiteralPath $LocalDistr)) {
            $localCache = Join-Path $LocalDistr ("{0}-setup.{1}" -f $app.Key, $ext)
        }

        if ($localCache -and (Test-Path -LiteralPath $localCache)) {
            Copy-Item -LiteralPath $localCache -Destination $setup -Force
            Write-Host ("  взят локальный дистрибутив: {0}" -f $localCache) -ForegroundColor DarkGray
        }

        if (-not (Test-Path -LiteralPath $setup)) {
            Test-Case ("M. {0}: скачивание с сайта вендора" -f $app.Name) {
                $attempts = @()
                foreach ($url in @($app.Url)) {
                    try {
                        $ProgressPreference = 'SilentlyContinue'
                        Invoke-WebRequest -Uri $url -OutFile $setup -TimeoutSec 900 -UseBasicParsing
                    }
                    catch {
                        $attempts += "$url — $($_.Exception.Message)"
                        continue
                    }

                    # Зеркала любят отдавать HTML-страницу вместо файла: скачается «успешно»,
                    # а на диске 40 КБ разметки. Проверяем сигнатуру MZ — это точно .exe.
                    if ($app.Msi -and (Test-Path -LiteralPath $setup) -and (Get-Item -LiteralPath $setup).Length -gt 1MB) {
                        $mb = [int]((Get-Item -LiteralPath $setup).Length / 1MB)
                        Write-Host ("       скачано {0} МБ с {1} (msi)" -f $mb, ([Uri]$url).Host) -ForegroundColor DarkGray
                        return ''
                    }

                    if (Test-IsExecutable -Path $setup) {
                        $mb = [int]((Get-Item -LiteralPath $setup).Length / 1MB)
                        Write-Host ("       скачано {0} МБ с {1}" -f $mb, ([Uri]$url).Host) -ForegroundColor DarkGray
                        return ''
                    }

                    $attempts += "$url — пришёл не исполняемый файл"
                    Remove-Item -LiteralPath $setup -Force -ErrorAction SilentlyContinue
                }

                return "ни одно зеркало не отдало установщик: " + ($attempts -join '; ')
            }
        }

        if (-not (Test-Path -LiteralPath $setup)) {
            Write-Host ("  SKIP {0} — дистрибутива нет, цикл невозможен" -f $app.Name) -ForegroundColor Yellow
            continue
        }

        # ── установка ─────────────────────────────────────────────────────────────
        $linkAbove = Get-LinkAbove $appDir
        if ($linkAbove -and -not $linkAbove.Alive) {
            Write-Host ("  SKIP {0} — {1} ведёт в недоступное место ({2}): пакет на отключённом диске. Установщик писал бы в никуда" -f $app.Name, $linkAbove.Path, $linkAbove.Target) -ForegroundColor Yellow
            continue
        }

        $alreadyThere = (Test-Path (Join-Path $appDir $app.Exe)) -and -not (Test-IsJunction $appDir)
        if ($alreadyThere -and -not $Live) {
            Write-Host ("  SKIP {0} — уже установлена НЕ тестом. Цикл переносил бы ваши рабочие данные; нужен -Live" -f $app.Name) -ForegroundColor Yellow
            continue
        }

        if ($alreadyThere) {
            $busy = @(Get-Process -EA SilentlyContinue | Where-Object {
                $path = $null
                try { $path = $_.Path } catch { }
                $path -and $path.StartsWith($appDir, [StringComparison]::OrdinalIgnoreCase)
            })
            if ($busy.Count -gt 0) {
                Write-Host ("  SKIP {0} — папку держат процессы: {1}" -f $app.Name, (($busy | ForEach-Object { $_.ProcessName }) -join ', ')) -ForegroundColor Yellow
                continue
            }

            Write-Host ("  {0} уже установлена, идём по -Live на настоящих данных" -f $app.Name) -ForegroundColor DarkYellow
        }
        elseif (Test-IsJunction $appDir) {
            Write-Host ("  SKIP {0} — путь уже отдан пакету, сначала откатите его" -f $app.Name) -ForegroundColor Yellow
            continue
        }
        else {
            Test-Case ("M. {0}: тихая установка" -f $app.Name) {
                $p = if ($app.Msi) {
                    Start-Process -FilePath 'msiexec.exe' -ArgumentList @('/i', "`"$setup`"", '/qn', '/norestart') -PassThru
                } else {
                    Start-Process -FilePath $setup -ArgumentList $app.Silent -PassThru
                }

                if (-not $p.WaitForExit(900000)) { $p.Kill(); return 'установщик не завершился за 15 минут' }

                # Squirrel/Electron-установщики запускают приложение сразу — гасим.
                Start-Sleep -Seconds 5
                Get-Process -Name ([IO.Path]::GetFileNameWithoutExtension($app.Exe)) -EA SilentlyContinue |
                    Stop-Process -Force -EA SilentlyContinue

                # Web-installer (GOG, Epic) отдаёт управление раньше, чем закончил: сам
                # клиент докачивает и распаковывает дочерний процесс. Ждём появления exe
                # в ЛЮБОМ из кандидатов и пока живы процессы установки.
                $deadline = (Get-Date).AddMinutes(12)
                while ((Get-Date) -lt $deadline) {
                    $appDir = & $resolveDir
                    if (Test-Path (Join-Path $appDir $app.Exe)) { break }
                    Start-Sleep -Seconds 10
                }

                $appDir = & $resolveDir
                if (-not (Test-Path (Join-Path $appDir $app.Exe))) {
                    return "после установки нет $($app.Exe) ни в одном из путей: $($app.Dirs -join ', ')"
                }

                Write-Host ("       поставлено в {0}" -f $appDir) -ForegroundColor DarkGray
                ''
            }

            $appDir = & $resolveDir
            if (-not (Test-Path (Join-Path $appDir $app.Exe))) { continue }
            $installedByUs = $true
        }

        # ── полный цикл на ЖИВОЙ установке ────────────────────────────────────────
        # Здесь можно то, чего нельзя в -Level Full: программу мы поставили сами, её не жалко.
        # Значит переносим настоящую папку, а не копию, и импортируем настоящий реестр.
        Test-Case ("M. {0}: живой цикл — пакет, junction, запуск, откат" -f $app.Name) {
            $pkgHome = if ($PackageRoot) { $PackageRoot } else { $WorkRoot }
            if (-not (Test-Path -LiteralPath $pkgHome)) { New-Item -ItemType Directory -Force -Path $pkgHome | Out-Null }
            $pkg = Join-Path $pkgHome ("max-" + $app.Key)
            Stop-AppProcesses -App $app -Dir $appDir
            $before = Get-TreeHash $appDir
            if ($before.Count -eq 0) { return 'установка пуста' }

            $r = Invoke-Cpl @('--auto-folder', '--source', $appDir, '--destination', $pkg, '--name', $app.Name)
            if ($r.Code -ne 0) { return "сборка: код $($r.Code): $($r.Text)" }
            if (-not (Test-IsJunction $appDir)) { return 'путь Windows не стал junction' }

            $v = Invoke-Cpl @('--verify-package', '--package', $pkg)
            if ($v.Code -ne 0) { return "verify: код $($v.Code): $($v.Text)" }

            $started = Start-ExeFromPackage -Exe (Join-Path $appDir $app.Exe) -IsConsole:$app.Console
            if ($started) { return "запуск из пакета: $started" }

            $b = Invoke-Cpl @('--restore-package', '--package', $pkg, '--apply')
            if ($b.Code -ne 0) { return "откат: код $($b.Code): $($b.Text)" }
            if (Test-IsJunction $appDir) { return 'после отката остался junction' }

            $after = Get-TreeHash $appDir
            $diff = Compare-TreeHash $before $after
            if ($diff) { return "данные изменились за цикл: $diff" }

            # После отката программа обязана работать с исходного пути — иначе оператор
            # получит «вернул как было», а запускать будет нечего.
            $startedBack = Start-ExeFromPackage -Exe (Join-Path $appDir $app.Exe) -IsConsole:$app.Console
            if ($startedBack) { return "после отката не запускается: $startedBack" }
            ''
        }

        # ── уборка: что поставили — то и снесли ───────────────────────────────────
        if ($installedByUs -and -not $KeepInstalled) {
            Test-Case ("M. {0}: удаление после теста" -f $app.Name) {
                Stop-AppProcesses -App $app -Dir $appDir
                $uninstaller = Join-Path $appDir $app.Uninstaller
                if (-not (Test-Path -LiteralPath $uninstaller)) {
                    return "деинсталлятор не найден: $uninstaller — программа осталась в системе"
                }

                $p = Start-Process -FilePath $uninstaller -ArgumentList $app.UninstallArgs -PassThru
                if (-not $p.WaitForExit(600000)) { $p.Kill(); return 'деинсталлятор завис' }
                Start-Sleep -Seconds 10
                if (Test-Path (Join-Path $appDir $app.Exe)) { return "после удаления exe на месте: $appDir" }
                ''
            }
        }
        elseif ($installedByUs) {
            Write-Host ("  {0} оставлена установленной (-KeepInstalled)" -f $app.Name) -ForegroundColor DarkGray
        }
    }
}

# ── Итог ──────────────────────────────────────────────────────────────────────────
$failed = @($script:Results | Where-Object { -not $_.Ok })
Write-Host "`n=== ИТОГ ===" -ForegroundColor Cyan
Write-Host ("Пройдено: {0} из {1}" -f ($script:Results.Count - $failed.Count), $script:Results.Count)
foreach ($f in $failed) { Write-Host ("  FAIL {0} — {1}" -f $f.Name, $f.Note) -ForegroundColor Red }

if ($failed.Count -eq 0) {
    Write-Host "Все сценарии прошли. Временная папка удалена." -ForegroundColor Green
    Remove-Item -LiteralPath $WorkRoot -Recurse -Force -ErrorAction SilentlyContinue
    exit 0
}

Write-Host "Есть провалы — временная папка оставлена для разбора: $WorkRoot" -ForegroundColor Yellow
exit 1
