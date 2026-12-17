# Build windows\build\{x64,arm64}\LouisaWiFi.exe and LouisaWiFi-windows-{arch}.zip for GitHub Releases.
# Needs only the .NET 10 SDK:  powershell -ExecutionPolicy Bypass -File windows\build.ps1
# Release builds set $env:VERSION=1.2.3 (from the git tag); $env:ARCHS="x64" builds one architecture.
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

$archs = if ($env:ARCHS) { $env:ARCHS -split '\s+' } else { 'x64', 'arm64' }
$extra = @()
if ($env:VERSION) { $extra += "-p:Version=$env:VERSION" }

if (Test-Path build) { Remove-Item -Recurse -Force build }
foreach ($arch in $archs) {
    dotnet publish src\LouisaWiFi.Windows\LouisaWiFi.Windows.csproj -c Release -r "win-$arch" --self-contained `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
        -p:DebugType=none $extra -o "build\$arch"
    if ($LASTEXITCODE) { exit $LASTEXITCODE }
    Compress-Archive "build\$arch\*" "build\LouisaWiFi-windows-$arch.zip"
}
Write-Host "Built $(($archs | ForEach-Object { "windows\build\LouisaWiFi-windows-$_.zip" }) -join ', ')"
