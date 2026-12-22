$f = Join-Path $env:APPDATA 'Battle.net\Battle.net.config'
if (-not (Test-Path -LiteralPath $f)) { exit 0 }
$t = Read-Text $f
if ($null -eq $t) { exit 0 }
$m = [regex]::Match($t, '("DefaultInstallPath"\s*:\s*")((?:[^"\\]|\\.)*)(")')
if (-not $m.Success) { exit 0 }
$cur = $m.Groups[2].Value -replace '\\/', '/' -replace '\\\\', '\'
if (-not (Test-NeedsPath $cur)) { exit 0 }
$want = ($Lib -replace '\\', '/') -replace '/', '\/'
$t = $t.Substring(0, $m.Groups[2].Index) + $want + $t.Substring($m.Groups[2].Index + $m.Groups[2].Length)
Write-Text $f $t