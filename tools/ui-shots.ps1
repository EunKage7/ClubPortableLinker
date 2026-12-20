#requires -Version 5.1
<#
    Визуальный тест интерфейса (ops\ROADMAP.md, этап 1).

    Раньше скрипт кликал по вкладкам координатами мыши и снимал окно снаружи — при смене
    раскладки клики уходили мимо, а «влезает ли текст» приходилось определять глазами по
    картинке. Теперь вся работа внутри процесса (`--ui-selftest`): вкладки переключаются
    по индексу, тексты ЗАМЕРЯЮТСЯ, а скрипт только гоняет прогоны и печатает сводку.

    Запуск:  powershell -ExecutionPolicy Bypass -File tools\ui-shots.ps1
#>
param(
    [string]$Exe = "$PSScriptRoot\..\bin\Release\net10.0-windows\ClubPortableLinker.exe",
    # Отдельная папка: прогон НЕ должен затирать архивы этапов (stage1/stage2) —
    # один запуск с дефолтом уже стёр снимки «до» этапа 1.
    [string]$Out = "$PSScriptRoot\..\ops\test-reports\latest",
    [double[]]$Scales = @(1.0, 1.25, 1.5)
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path $Exe)) {
    throw "Не найден exe: $Exe. Сначала: dotnet build -c Release"
}

New-Item -ItemType Directory -Force -Path $Out | Out-Null
Get-Process ClubPortableLinker -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue

$total = 0
foreach ($scale in $Scales) {
    $tag = if ($scale -eq 1.0) { 'font100' } else { 'font' + [int]($scale * 100) }
    Write-Host "`n=== прогон $tag ===" -ForegroundColor Cyan

    # Исходники нужны проверке ТЕКСТОВ сообщений: она сверяет названия в кавычках с тем,
    # что реально нарисовано в окне. Гоняем её один раз, на основном масштабе — от размера
    # шрифта тексты не зависят.
    $cliArgs = @('--ui-selftest', $Out)
    if ($scale -eq 1.0) {
        $cliArgs += @('--sources', (Resolve-Path (Join-Path $PSScriptRoot '..')).Path)
    }

    if ($scale -ne 1.0) {
        $cliArgs += @('--scale', $scale.ToString([Globalization.CultureInfo]::InvariantCulture))
    }

    # cpl.cmd рядом с exe дожидается GUI-процесса и отдаёт его код выхода; напрямую
    # PowerShell не ждёт GUI-приложение и уходит дальше с пустым выводом.
    & $Exe @cliArgs 2>&1 | ForEach-Object { Write-Host "  $_" }

    $report = Join-Path $Out "selftest-$tag.md"
    if (Test-Path $report) {
        $rows = (Select-String -Path $report -Pattern '^\| (обрезан|вылез|кнопка|палитра)' -AllMatches).Count
        $total += $rows
        Write-Host ("  расхождений: {0} → {1}" -f $rows, (Split-Path $report -Leaf))
    }
}

$shots = @(Get-ChildItem -Path $Out -Filter '*.png' -ErrorAction SilentlyContinue)
Write-Host "`nИТОГО: расхождений $total, снимков $($shots.Count) в $Out" -ForegroundColor Yellow
if ($total -gt 0) { exit 1 }
