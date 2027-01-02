<#
  test-launchers.ps1 — регрессионный харнесс детекции лаунчеров/папок линкера.

  Создаёт СИНТЕТИЧЕСКИЕ «установленные приложения» по реальным паттернам прямо в
  настоящих %LOCALAPPDATA%/%APPDATA% (имена строго cpltest-*), гоняет линкер
  `--auto-folder --no-apply` (живую систему НЕ трогает — только читает фикстуры и пишет
  manifest во временную папку), проверяет получившийся план по манифесту и всё за собой
  убирает (даже при падении). Прав администратора не требует.

  Ловит реальные баги, найденные в июле 2026:
   - Electron self-update: папку бинарей %LOCALAPPDATA%\Programs\<app> НЕЛЬЗЯ junction'ить
     (автообновление сносит её и стирает данные внутри пакета).
   - Выбор лаунчера: GUI-exe должен побеждать консольный (7z.exe CLI vs 7zFM.exe GUI).

  Запуск:
    powershell -NoProfile -File tools\test-launchers.ps1
    powershell -NoProfile -File tools\test-launchers.ps1 -Exe "путь\к\ClubPortableLinker.exe"
#>
param(
    [string]$Exe = "$PSScriptRoot\..\bin\Release\net10.0-windows\ClubPortableLinker.exe"
)

$ErrorActionPreference = "Stop"
$script:failed = 0
$script:fixtures = New-Object System.Collections.Generic.List[string]

# Настоящие GUI/консольный exe из System32 для проверки выбора лаунчера по PE-субсистеме.
$GuiExe     = Join-Path $env:WINDIR "System32\notepad.exe"   # subsystem=2 (GUI)
$ConsoleExe = Join-Path $env:WINDIR "System32\where.exe"     # subsystem=3 (console)

function New-FixtureDir([string]$path) {
    New-Item -ItemType Directory -Force -Path $path | Out-Null
    # запоминаем ТОЛЬКО верхнеуровневые cpltest-папки для чистки
    $script:fixtures.Add($path) | Out-Null
    return $path
}

function Invoke-Cli([string[]]$cliArgs) {
    $o = [IO.Path]::GetTempFileName()
    $e = [IO.Path]::GetTempFileName()
    try {
        $p = Start-Process -FilePath $script:Exe -ArgumentList $cliArgs `
            -NoNewWindow -Wait -PassThru -RedirectStandardOutput $o -RedirectStandardError $e
        return [pscustomobject]@{
            Code = $p.ExitCode
            Text = (Get-Content -Raw -LiteralPath $o -ErrorAction SilentlyContinue) + "`n" +
                   (Get-Content -Raw -LiteralPath $e -ErrorAction SilentlyContinue)
        }
    }
    finally { Remove-Item -LiteralPath $o, $e -Force -ErrorAction SilentlyContinue }
}

# Собирает пакет во временную папку и возвращает профиль из манифеста (или бросает).
function Build-Plan([string]$name, [string]$source) {
    $dst = Join-Path ([IO.Path]::GetTempPath()) ("cpltest-out-" + [Guid]::NewGuid().ToString("N").Substring(0, 8))
    $script:fixtures.Add($dst) | Out-Null
    $r = Invoke-Cli @("--auto-folder", "--no-apply", "--source", $source, "--destination", $dst, "--name", $name)
    $mani = Join-Path $dst ".portable\manifest.json"
    if (-not (Test-Path -LiteralPath $mani)) { throw "манифест не создан (exit $($r.Code)): $($r.Text)" }
    return (Get-Content -Raw -LiteralPath $mani | ConvertFrom-Json).Profiles[0]
}

function Step($name, [scriptblock]$body) {
    Write-Host "== $name ==" -ForegroundColor Cyan
    try { & $body; Write-Host "   OK" -ForegroundColor Green }
    catch { $script:failed++; Write-Host "   FAIL: $($_.Exception.Message)" -ForegroundColor Red }
    finally {
        # Изоляция сценариев: чистим cpltest-* ПОСЛЕ каждого. Иначе общий токен «cpltest»
        # даёт кросс-матч фикстур (Squirrel-сценарий цеплял exe от cpltest-multi соседа).
        foreach ($f in $script:fixtures) { Remove-Item -LiteralPath $f -Recurse -Force -ErrorAction SilentlyContinue }
        $script:fixtures.Clear()
        $roots = @((Join-Path $env:LOCALAPPDATA "Programs"), $env:LOCALAPPDATA, $env:APPDATA,
                   (Join-Path ([Environment]::GetFolderPath('MyDocuments')) "My Games"))
        foreach ($r in $roots) {
            Get-ChildItem -LiteralPath $r -Directory -Filter "cpltest-*" -ErrorAction SilentlyContinue |
                Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

function Assert($cond, $msg) { if (-not $cond) { throw $msg } }

if (-not (Test-Path -LiteralPath $Exe)) {
    Write-Host "Не найден exe: $Exe. Сначала: dotnet build -c Release" -ForegroundColor Red
    exit 2
}
$Exe = (Resolve-Path -LiteralPath $Exe).Path
$LAD = $env:LOCALAPPDATA
$AD  = $env:APPDATA

try {
    # --- Сценарий 1: Electron self-update — бинари ИДУТ в пакет ---
    #
    # Раньше тест закреплял обратное: папку бинарей в пакет не брали, боясь, что апдейтер
    # снесёт её через junction вместе с содержимым пакета. Но без бинарей портабл не
    # переносится: на другой машине программы просто нет, и оператору приходится ставить
    # её руками — то есть смысл продукта («взял, перенёс, работает») терялся.
    #
    # Теперь бинари в пакете, а риск апдейта закрыт подпрограммой :absorb в Run.bat: если
    # пакет опустел, программа втягивается в него обратно с диска (и уже новой версии).
    Step "electron self-update: бинари в пакете, переносимость сохранена" {
        $app = "cpltest-electron-v2"
        $prog = New-FixtureDir (Join-Path $LAD "Programs\$app")
        Copy-Item $GuiExe (Join-Path $prog "cpltest-electron.exe") -Force
        New-FixtureDir (Join-Path $LAD "$app-updater")            | Out-Null   # сигнал: рядом апдейтер
        $cfg = New-FixtureDir (Join-Path $AD $app)
        Set-Content (Join-Path $cfg "config.json") '{"ok":1}'

        $prof = Build-Plan "CplElectron" $prog
        $sources = @($prof.Links | ForEach-Object { $_.Source })
        Assert ($sources -match 'Programs\\cpltest-electron-v2$') "бинари должны быть в пакете, иначе портабл не переносится: $($sources -join '; ')"
        Assert ($sources -match 'cpltest-electron-v2-updater$') "updater-папка должна быть в Links"
        Assert ([bool]($prof.Batches | Where-Object { $_.TargetExe -match 'cpltest-electron\.exe$' })) "лаунчер cpltest-electron.exe должен быть найден"
    }

    # --- Сценарий 2: выбор лаунчера — GUI побеждает консольный ---
    Step "выбор лаунчера: GUI-exe побеждает console-exe" {
        $app = "cpltest-gui-app"
        $dir = New-FixtureDir (Join-Path $LAD $app)
        Copy-Item $GuiExe     (Join-Path $dir "$app.exe")      -Force   # GUI (то, что запускают)
        Copy-Item $ConsoleExe (Join-Path $dir "$app-cli.exe")  -Force   # console-утилита рядом

        $prof = Build-Plan "CplGuiApp" $dir
        $launcher = ($prof.Batches | Select-Object -First 1).TargetExe
        Assert ($launcher -match "$app\.exe$") "ожидался GUI '$app.exe', выбран: $launcher"
        Assert ($launcher -notmatch "-cli\.exe$") "выбран консольный exe вместо GUI: $launcher"
    }

    # --- Сценарий 3: многопапочное приложение — все стандартные папки выносятся ---
    Step "многопапочное: Local + Roaming оба в плане" {
        $app = "cpltest-multi"
        $loc = New-FixtureDir (Join-Path $LAD $app)
        Copy-Item $GuiExe (Join-Path $loc "$app.exe") -Force
        Set-Content (Join-Path $loc "local.dat") "x"
        $roam = New-FixtureDir (Join-Path $AD $app)
        Set-Content (Join-Path $roam "roam.dat") "y"

        $prof = Build-Plan "CplMulti" $loc
        $sources = @($prof.Links | ForEach-Object { $_.Source })
        Assert ($sources -match "Local\\$app$")   "Local\$app должна быть в Links: $($sources -join '; ')"
        Assert ($sources -match "Roaming\\$app$") "Roaming\$app должна быть в Links: $($sources -join '; ')"
    }

    # --- Сценарий 4: reparse-точка (чужой собранный пакет) пропускается discovery ---
    Step "reparse-точка (junction чужого пакета) не тащится в план" {
        $app = "cpltest-reparse"
        $dir = New-FixtureDir (Join-Path $LAD $app)
        Copy-Item $GuiExe (Join-Path $dir "$app.exe") -Force
        $jTarget = Join-Path ([IO.Path]::GetTempPath()) ("cpltest-jt-" + [Guid]::NewGuid().ToString("N").Substring(0, 8))
        New-Item -ItemType Directory -Force -Path $jTarget | Out-Null
        Set-Content (Join-Path $jTarget "foreign.dat") "foreign"
        $junction = Join-Path $AD $app                     # junction с ТЕМ ЖЕ токеном
        New-Item -ItemType Junction -Path $junction -Target $jTarget | Out-Null
        try {
            $prof = Build-Plan "CplReparse" $dir
            $sources = @($prof.Links | ForEach-Object { $_.Source })
            Assert (-not ($sources -match "Roaming\\$app$")) "junction (reparse) не должен попадать в план: $($sources -join '; ')"
        }
        finally {
            try { [IO.Directory]::Delete($junction, $false) } catch {}   # снять ТОЛЬКО ссылку
            Remove-Item -LiteralPath $jTarget -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    # --- Сценарий 5: Squirrel — root-стаб побеждает версионный app-<версия> ---
    Step "Squirrel: root-стаб побеждает версионный app-<версия>" {
        $app = "cpltest-squirrel"
        $base = New-FixtureDir (Join-Path $LAD $app)
        $appver = Join-Path $base "app-1.2.3"
        New-Item -ItemType Directory -Force -Path $appver | Out-Null
        Copy-Item $GuiExe (Join-Path $appver "$app.exe") -Force   # версионный (меняется при апдейте)
        Copy-Item $GuiExe (Join-Path $base "$app.exe")   -Force   # root-стаб (стабильный)
        Copy-Item $GuiExe (Join-Path $base "Update.exe") -Force   # маркер Squirrel

        $prof = Build-Plan "CplSquirrel" $base
        $launcher = ($prof.Batches | Select-Object -First 1).TargetExe
        Assert ($launcher -notmatch "app-1\.2\.3") "выбран версионный exe (сломается при апдейте): $launcher"
        Assert ($launcher -match "$app\\$app\.exe$") "ожидался root-стаб $app\$app.exe: $launcher"
    }
}
finally {
    foreach ($f in $script:fixtures) { Remove-Item -LiteralPath $f -Recurse -Force -ErrorAction SilentlyContinue }
    # добить осиротевшие cpltest-* в реальных папках, если что-то осталось
    foreach ($root in @((Join-Path $LAD "Programs"), $LAD, $AD)) {
        Get-ChildItem -LiteralPath $root -Directory -Filter "cpltest-*" -ErrorAction SilentlyContinue |
            Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if ($script:failed -gt 0) { Write-Host "`nПРОВАЛЕНО сценариев: $($script:failed)" -ForegroundColor Red; exit 1 }
Write-Host "`nВсе сценарии детекции прошли." -ForegroundColor Green
exit 0
