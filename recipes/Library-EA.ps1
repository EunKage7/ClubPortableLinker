$f = Join-Path $env:ProgramData 'EA Desktop\machine.ini'
if (-not (Test-Path -LiteralPath $f)) { exit 0 }
$want = $Lib + '\'
$t = Read-Text $f
if ($null -eq $t) { exit 0 }
$m = [regex]::Match($t, '(?m)^(machine\.downloadinplacedir=)([^\r\n]*)')
if ($m.Success) {
    if (-not (Test-NeedsPath $m.Groups[2].Value)) { exit 0 }
    $t = $t.Substring(0, $m.Groups[2].Index) + $want + $t.Substring($m.Groups[2].Index + $m.Groups[2].Length)
} else {
    if ($t.Length -gt 0 -and -not $t.EndsWith("`n")) { $t += "`r`n" }
    $t += 'machine.downloadinplacedir=' + $want + "`r`n"
}
Write-Text $f $t