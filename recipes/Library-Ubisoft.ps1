$f = Join-Path $env:LOCALAPPDATA 'Ubisoft Game Launcher\settings.yaml'
if (-not (Test-Path -LiteralPath $f)) { exit 0 }
$want = ($Lib -replace '\\', '/') + '/'
$t = Read-Text $f
if ($null -eq $t) { exit 0 }
$m = [regex]::Match($t, '(?m)^(\s*game_installation_path:[ \t]*)([^\r\n]*)')
if ($m.Success) {
    if (-not (Test-NeedsPath $m.Groups[2].Value)) { exit 0 }
    $t = $t.Substring(0, $m.Groups[2].Index) + $want + $t.Substring($m.Groups[2].Index + $m.Groups[2].Length)
} else {
    $misc = [regex]::Match($t, '(?m)^misc:[ \t]*\r?\n')
    if (-not $misc.Success) { exit 0 }
    $at = $misc.Index + $misc.Length
    $t = $t.Substring(0, $at) + '  game_installation_path: ' + $want + "`r`n" + $t.Substring($at)
}
Write-Text $f $t