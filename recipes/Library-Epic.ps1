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