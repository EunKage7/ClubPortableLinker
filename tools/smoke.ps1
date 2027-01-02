<#
  smoke.ps1 — быстрый дымовой тест CLI-конвейера БЕЗ прав администратора и
  без изменения реальной системы. Собирает синтетический пакет (готовый
  .portable\manifest.json с junction-ссылкой, reg и запуском) и прогоняет:
    --verify-package  ->  --plan --json  ->  --export-zip
  Проверяет коды возврата и артефакты. Падает с ненулевым кодом при любой
  проблеме — удобно для CI и проверки после правок движка.

  Пакет строим напрямую манифестом (а не через --auto-folder): тест остаётся
  самодостаточным и не зависит от того, что найдётся в реальных папках ОС.
  Все ссылки — только Junction (mklink /D и /H из движка вырезаны).

  Важно: бинарник — WinExe (GUI-подсистема), поэтому запускаем строго через
  Start-Process -Wait -PassThru с перенаправлением вывода в файлы. Иначе
  PowerShell не дожидается завершения и не получает код возврата.

  Запуск:
    powershell -NoProfile -File tools\smoke.ps1
    powershell -NoProfile -File tools\smoke.ps1 -Exe "путь\к\ClubPortableLinker.exe"
#>
param(
    [string]$Exe = "$PSScriptRoot\..\bin\Release\net10.0-windows\ClubPortableLinker.exe"
)

$ErrorActionPreference = "Stop"
$failed = 0

function Invoke-Cli([string[]]$cliArgs) {
    $o = [IO.Path]::GetTempFileName()
    $e = [IO.Path]::GetTempFileName()
    try {
        $p = Start-Process -FilePath $script:Exe -ArgumentList $cliArgs `
            -NoNewWindow -Wait -PassThru -RedirectStandardOutput $o -RedirectStandardError $e
        $out = Get-Content -Raw -LiteralPath $o -ErrorAction SilentlyContinue
        $err = Get-Content -Raw -LiteralPath $e -ErrorAction SilentlyContinue
        return [pscustomobject]@{ Code = $p.ExitCode; Text = "$out`n$err" }
    }
    finally {
        Remove-Item -LiteralPath $o, $e -Force -ErrorAction SilentlyContinue
    }
}

function Step($name, [scriptblock]$body) {
    Write-Host "== $name ==" -ForegroundColor Cyan
    try { & $body; Write-Host "   OK" -ForegroundColor Green }
    catch { $script:failed++; Write-Host "   FAIL: $($_.Exception.Message)" -ForegroundColor Red }
}

if (-not (Test-Path -LiteralPath $Exe)) {
    Write-Host "Не найден exe: $Exe. Сначала: dotnet build -c Release" -ForegroundColor Red
    exit 2
}
$Exe = (Resolve-Path -LiteralPath $Exe).Path

$work = Join-Path ([IO.Path]::GetTempPath()) ("cpl-smoke-" + [Guid]::NewGuid().ToString("N").Substring(0, 8))
$pkg = Join-Path $work "Portable\FooApp"
$src = Join-Path $work "SourceData"
$zip = Join-Path $work "FooApp-portable.zip"
$maniPath = Join-Path $pkg ".portable\manifest.json"

New-Item -ItemType Directory -Force -Path (Join-Path $pkg ".portable\Registry") | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $pkg "LinkedData")        | Out-Null
New-Item -ItemType Directory -Force -Path $src                                  | Out-Null

# Синтетический «собранный» пакет: junction-ссылка + reg + данные + запуск.
Set-Content -LiteralPath (Join-Path $pkg "app.exe") -Value "MZ-stub" -Encoding ASCII
Set-Content -LiteralPath (Join-Path $pkg "LinkedData\payload.dat") -Value "data" -Encoding ASCII
Set-Content -LiteralPath (Join-Path $src "config.dat") -Value "data" -Encoding ASCII
@'
Windows Registry Editor Version 5.00

[HKEY_CURRENT_USER\Software\FooAppSmoke]
"Installed"="1"
'@ | Set-Content -LiteralPath (Join-Path $pkg ".portable\Registry\foo.reg") -Encoding ASCII

# Путь источника ссылки — в JSON-строке, экранируем обратные слэши.
$srcJson = $src -replace '\\', '\\'
@"
{
  "Profiles": [
    {
      "Name": "FooApp",
      "PortableRoot": "{configDir}",
      "Links": [
        {
          "Name": "SourceData",
          "Source": "$srcJson",
          "Target": "{portableRoot}\\LinkedData",
          "Kind": "Junction",
          "MoveExisting": true,
          "OverwriteEmptySource": true,
          "ExistingSourceAction": "MoveToTargetOrBackup"
        }
      ],
      "RegistryFiles": [ "{portableRoot}\\.portable\\Registry\\foo.reg" ],
      "Batches": [
        {
          "Name": "FooApp",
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
"@ | Set-Content -LiteralPath $maniPath -Encoding UTF8

try {
    Step "manifest на месте" {
        if (-not (Test-Path -LiteralPath $maniPath)) { throw "нет manifest.json" }
    }

    Step "все ссылки Junction (mklink /D и /H вырезаны)" {
        $mani = Get-Content -Raw -LiteralPath $maniPath | ConvertFrom-Json
        $kinds = @($mani.Profiles[0].Links | ForEach-Object { "$($_.Kind)" } | Sort-Object -Unique)
        $got = $kinds -join ","
        if ($got -ne "Junction") {
            throw ("Link Kinds = " + $got + ", ожидалось только Junction")
        }
    }

    Step "verify-package (json валиден)" {
        $r = Invoke-Cli @("--verify-package", "--package", $pkg, "--json")
        # verify может вернуть 0 (ок) или 2 (есть ошибки) — проверяем валидность JSON.
        $null = $r.Text.Trim() | ConvertFrom-Json
    }

    Step "plan --json (1 junction-ссылка)" {
        $r = Invoke-Cli @("--plan", "--json", "--config", $pkg, "--profile", "FooApp")
        if ($r.Code -ne 0) { throw "exit $($r.Code): $($r.Text)" }
        $plan = $r.Text.Trim() | ConvertFrom-Json
        if ($plan.ProfileName -ne "FooApp") { throw "ProfileName=$($plan.ProfileName)" }
        if ($plan.LinkCount -ne 1) { throw "ожидалась 1 ссылка, получено LinkCount=$($plan.LinkCount)" }
    }

    Step "export-zip (--force, без _Replaced)" {
        $r = Invoke-Cli @("--export-zip", "--package", $pkg, "--out", $zip, "--force")
        if (-not (Test-Path -LiteralPath $zip)) { throw "zip не создан: $($r.Text)" }
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $archive = [IO.Compression.ZipFile]::OpenRead($zip)
        try {
            if ($archive.Entries.Count -eq 0) { throw "zip пуст" }
            if ($archive.Entries | Where-Object { $_.FullName -match "(^|/)_Replaced/" }) { throw "в zip попал _Replaced" }
            if ($archive.Entries | Where-Object { $_.FullName -match "(^|/)_Backups/" }) { throw "в zip попал _Backups" }
        }
        finally { $archive.Dispose() }
    }
}
finally {
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}

if ($failed -gt 0) { Write-Host "`nПРОВАЛЕНО шагов: $failed" -ForegroundColor Red; exit 1 }
Write-Host "`nВсе дымовые тесты прошли." -ForegroundColor Green
exit 0
