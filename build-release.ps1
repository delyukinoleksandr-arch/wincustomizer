param(
    [string]$Version = "0.1.0"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$dotnet = if (Get-Command dotnet -ErrorAction SilentlyContinue) { "dotnet" } else { "$env:USERPROFILE\.dotnet\dotnet.exe" }
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    $env:DOTNET_ROOT = "$env:USERPROFILE\.dotnet"
}

$publishDir = Join-Path $root "WindowsCustomizer"
$releasesDir = Join-Path $root "releases"
$zipName = "WindowsCustomizer-v$Version-win-x64.zip"
$zipPath = Join-Path $releasesDir $zipName

Write-Host "Publishing Release v$Version..."
& $dotnet publish (Join-Path $root "src\WindowsCustomizer.App\WindowsCustomizer.App.csproj") `
    -c Release -p:Platform=x64 -r win-x64 -p:Version=$Version -o $publishDir

New-Item -ItemType Directory -Force -Path $releasesDir | Out-Null
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }

Write-Host "Creating archive $zipName..."
Compress-Archive -Path (Join-Path $publishDir "*") -DestinationPath $zipPath -CompressionLevel Optimal

$hash = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -Path "$zipPath.sha256" -Value "$hash  $zipName" -Encoding ASCII

Write-Host ""
Write-Host "DONE!"
Write-Host "Archive : $zipPath"
Write-Host "SHA-256 : $hash"
