<#
  live_cycle_test.ps1 — разовый ручной прогон, НЕ часть постоянного набора тестов.
  Требует прав администратора (создаёт реальный junction + reg-ключ).
  Проверяет живой цикл Run.bat/Stop.bat: собираем пакет напрямую манифестом
  (junction на %ProgramData%\CplLiveTest + reg HKCU\Software\CplLiveTest) ->
  --apply-package -> ломаем оба -> запускаем сгенерированный Run.bat (должен
  восстановить) -> Stop.bat -> очистка. Все ссылки — junction (/D и /H вырезаны).
#>
param(
    [string]$Exe = "C:\Users\Администратор\Desktop\Work template\01_Source\Symbolics\ClubPortableLinker\publish\ClubPortableLinker.exe"
)

$ErrorActionPreference = "Stop"

function Invoke-Cli([string[]]$cliArgs) {
    $o = [IO.Path]::GetTempFileName()
    $e = [IO.Path]::GetTempFileName()
    try {
        $p = Start-Process -FilePath $Exe -ArgumentList $cliArgs `
            -NoNewWindow -Wait -PassThru -RedirectStandardOutput $o -RedirectStandardError $e
        $out = Get-Content -Raw -LiteralPath $o -ErrorAction SilentlyContinue
        $err = Get-Content -Raw -LiteralPath $e -ErrorAction SilentlyContinue
        return [pscustomobject]@{ Code = $p.ExitCode; Text = "$out`n$err" }
    }
    finally {
        Remove-Item -LiteralPath $o, $e -Force -ErrorAction SilentlyContinue
    }
}

$work = Join-Path $env:TEMP ("cpl-live-" + [Guid]::NewGuid().ToString("N").Substring(0, 8))
$dst = Join-Path $work "Portable\LiveApp"
$dataDir = Join-Path $dst "Data\LiveApp"
$pdTarget = Join-Path $env:ProgramData "CplLiveTest"
$regKeyPath = "HKCU:\Software\CplLiveTest"

# Собираем готовый пакет напрямую (без --pack): данные + app.exe + reg + манифест.
New-Item -ItemType Directory -Force -Path $dataDir | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $dst ".portable") | Out-Null
Set-Content -LiteralPath (Join-Path $dst "app.exe") -Value "MZ-stub" -Encoding ASCII
Set-Content -LiteralPath (Join-Path $dataDir "config.dat") -Value "data" -Encoding ASCII
@"
Windows Registry Editor Version 5.00

[HKEY_CURRENT_USER\Software\CplLiveTest]
"Installed"="1"
"@ | Set-Content -LiteralPath (Join-Path $dst "install.reg") -Encoding ASCII

# Junction: Source=%ProgramData%\CplLiveTest -> Target={portableRoot}\Data\LiveApp.
$srcJson = $pdTarget -replace '\\', '\\'
@"
{
  "Profiles": [
    {
      "Name": "LiveApp",
      "PortableRoot": "{configDir}",
      "Links": [
        {
          "Name": "CplLiveTest",
          "Source": "$srcJson",
          "Target": "{portableRoot}\\Data\\LiveApp",
          "Kind": "Junction",
          "MoveExisting": true,
          "OverwriteEmptySource": true,
          "ExistingSourceAction": "MoveToTargetOrBackup"
        }
      ],
      "RegistryFiles": [ "{portableRoot}\\install.reg" ],
      "Batches": [
        {
          "Name": "LiveApp",
          "Path": "{portableRoot}\\Run.bat",
          "TargetExe": "{portableRoot}\\app.exe",
          "Arguments": "%*",
          "WorkingDirectory": "{portableRoot}"
        }
      ],
      "Games": [],
      "KeepBackups": false
    }
  ]
}
"@ | Set-Content -LiteralPath (Join-Path $dst ".portable\manifest.json") -Encoding UTF8

try {
    Write-Host "== apply-package (реальный junction+reg) ==" -ForegroundColor Cyan
    if (Test-Path -LiteralPath $regKeyPath) { Remove-Item -LiteralPath $regKeyPath -Force -Recurse }
    if (Test-Path -LiteralPath $pdTarget) { [IO.Directory]::Delete($pdTarget, $true) }
    $r = Invoke-Cli @("--apply-package", "--package", $dst, "--profile", "LiveApp", "--apply")
    if ($r.Code -ne 0) { throw "apply-package exit $($r.Code): $($r.Text)" }
    if (-not (Test-Path -LiteralPath $pdTarget)) { throw "junction не создан: $pdTarget" }
    if (-not (Test-Path -LiteralPath $regKeyPath)) { throw "reg-ключ не создан: $regKeyPath" }
    Write-Host "   OK"

    Write-Host "== ломаем junction и reg ==" -ForegroundColor Cyan
    [IO.Directory]::Delete($pdTarget, $true)
    Remove-Item -LiteralPath $regKeyPath -Force -Recurse
    if (Test-Path -LiteralPath $pdTarget) { throw "junction не удалился" }
    if (Test-Path -LiteralPath $regKeyPath) { throw "reg-ключ не удалился" }
    Write-Host "   OK"

    Write-Host "== запуск Run.bat (self-heal) ==" -ForegroundColor Cyan
    $runBat = Join-Path $dst "Run.bat"
    if (-not (Test-Path -LiteralPath $runBat)) { throw "нет Run.bat в пакете" }
    $p = Start-Process -FilePath $runBat -NoNewWindow -Wait -PassThru
    if ($p.ExitCode -ne 0) { throw "Run.bat exit $($p.ExitCode)" }
    if (-not (Test-Path -LiteralPath $pdTarget)) { throw "Run.bat не восстановил junction" }
    if (-not (Test-Path -LiteralPath $regKeyPath)) { throw "Run.bat не восстановил reg" }
    Write-Host "   OK: junction и reg восстановлены"

    Write-Host "== запуск Stop.bat ==" -ForegroundColor Cyan
    $stopBat = Join-Path $dst "Stop.bat"
    if (-not (Test-Path -LiteralPath $stopBat)) { throw "нет Stop.bat в пакете" }
    $p = Start-Process -FilePath $stopBat -NoNewWindow -Wait -PassThru
    if ($p.ExitCode -ne 0) { throw "Stop.bat exit $($p.ExitCode)" }
    Write-Host "   OK"

    Write-Host "`nЖИВОЙ ЦИКЛ ПРОЙДЕН." -ForegroundColor Green
    exit 0
}
finally {
    Write-Host "== очистка следов ==" -ForegroundColor Cyan
    if (Test-Path -LiteralPath $pdTarget) { try { [IO.Directory]::Delete($pdTarget, $true) } catch {} }
    if (Test-Path -LiteralPath $regKeyPath) { try { Remove-Item -LiteralPath $regKeyPath -Force -Recurse } catch {} }
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
