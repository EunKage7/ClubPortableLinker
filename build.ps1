param(
    [string]$Output = "$PSScriptRoot\publish",
    [switch]$Zip
)

$ErrorActionPreference = "Stop"

# No compression + ReadyToRun: window opens in 490 ms instead of 730, CLI answers in 63 ms instead of 190.
# The exe grows from 63 to 156 MB. Compression together with ReadyToRun is slower than either of them.
dotnet publish "$PSScriptRoot\ClubPortableLinker.csproj" `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:EnableCompressionInSingleFile=false `
    -p:PublishReadyToRun=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=none `
    -o $Output

$pdb = Join-Path $Output "ClubPortableLinker.pdb"
if (Test-Path -LiteralPath $pdb) {
    Remove-Item -LiteralPath $pdb -Force
}

if ($Zip) {
    $zipPath = Join-Path (Split-Path -Parent $Output) "ClubPortableLinker-win-x64.zip"
    if (Test-Path -LiteralPath $zipPath) {
        Remove-Item -LiteralPath $zipPath -Force
    }

    Compress-Archive -Path (Join-Path $Output "*") -DestinationPath $zipPath -Force
    Write-Host "ZIP: $zipPath"
}

Write-Host "Publish: $Output"

