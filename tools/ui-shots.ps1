#requires -Version 5.1
<#
    Снимки всех разделов окна (--wpf-shot): окно строится за пределами экрана, ничего не меняет.
    Запуск:  powershell -ExecutionPolicy Bypass -File tools\ui-shots.ps1
#>
param(
    [string]$Exe = "$PSScriptRoot\..\bin\Release\net10.0-windows\ClubPortableLinker.exe",
    [string]$Out = "$PSScriptRoot\..\ops\test-reports\latest",
    [int[]]$Widths = @(1440, 1080)
)

$ErrorActionPreference = 'Stop'
if (-not (Test-Path -LiteralPath $Exe)) { throw "Не найден exe: $Exe. Сначала: dotnet build -c Release" }
New-Item -ItemType Directory -Force -Path $Out | Out-Null
$Out = (Resolve-Path -LiteralPath $Out).Path

$sections = 'library', 'drawer', 'drawer-games', 'drawer-actions', 'create', 'folder', 'installer', 'apply', 'health', 'launchers', 'games', 'journal', 'guide', 'toast', 'command:почин', 'about'
$failed = 0
foreach ($width in $Widths) {
    foreach ($section in $sections) {
        $file = Join-Path $Out "$($section -replace ':.*')-$width.png"
        Remove-Item -LiteralPath $file -ErrorAction SilentlyContinue
        # GUI-приложение: PowerShell сам его не ждёт, поэтому Start-Process -Wait.
        $p = Start-Process -FilePath $Exe -ArgumentList '--wpf-shot', "`"$file`"", $section, $width -Wait -PassThru
        $ok = $p.ExitCode -eq 0 -and (Test-Path -LiteralPath $file)
        if (-not $ok) { $failed++ }
        Write-Host ("{0} {1} ({2})" -f $(if ($ok) { 'OK  ' } else { 'FAIL' }), $section, $width)
    }
}

Write-Host "`nИТОГО: не снято $failed, снимки в $Out" -ForegroundColor Yellow
if ($failed) { exit 1 }
