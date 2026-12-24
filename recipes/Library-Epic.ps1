# Новый лаунчер (eglv2): json, путь по умолчанию %USERPROFILE%\Epic Games.
$f = Join-Path $env:LOCALAPPDATA 'com.epicgames.eglv2\settings\app-settings.json'
$t = if (Test-Path -LiteralPath $f) { Read-Text $f }
if ($t) {
    $m = [regex]::Match($t, '("defaultInstallDir"\s*:\s*)(null|"((?:[^"\\]|\\.)*)")')
    if ($m.Success -and (Test-NeedsPath ($m.Groups[3].Value -replace '\\\\', '\'))) {
        $v = $m.Groups[2]
        Write-Text $f ($t.Substring(0, $v.Index) + '"' + ($Lib -replace '\\', '\\') + '"' + $t.Substring($v.Index + $v.Length))
    }
}
# Прежний лаунчер: ini.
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