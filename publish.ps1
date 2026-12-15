# Builds a self-contained, single-file CaptionBridge.exe (no .NET install needed on the target PC).
# -Zip also packs the result as dist\CaptionBridge-<version>-portable-<runtime>.zip: unzip anywhere and run.
param([string]$Runtime = "win-x64", [string]$Output = "publish", [switch]$Zip)
$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot
dotnet test tests/CaptionBridge.Core.Tests -c Release --nologo
if ($LASTEXITCODE -ne 0) { throw "Tests failed" }
dotnet publish src/CaptionBridge.App -c Release -r $Runtime --self-contained true -p:PublishSingleFile=true -o $Output --nologo
if ($LASTEXITCODE -ne 0) { throw "Publish failed" }
dotnet publish src/TeamsUiaDump -c Release -r $Runtime --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o "$Output/tools" --nologo
if ($LASTEXITCODE -ne 0) { throw "Publish failed" }
Get-ChildItem $Output -Recurse -File | Where-Object { $_.Extension -ne ".pdb" } | Select-Object @{n="File";e={$_.FullName.Substring((Resolve-Path $Output).Path.Length + 1)}}, @{n="MB";e={[math]::Round($_.Length / 1MB, 1)}}

if ($Zip) {
    [xml]$proj = Get-Content src/CaptionBridge.App/CaptionBridge.App.csproj
    $version = ($proj.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1)
    $name = "CaptionBridge-$version-portable-$Runtime"
    $stage = Join-Path ([System.IO.Path]::GetTempPath()) "$name-$([guid]::NewGuid().ToString('N'))"
    $root = Join-Path $stage "CaptionBridge"
    New-Item -ItemType Directory -Force $root | Out-Null
    Copy-Item (Join-Path $Output "*") $root -Recurse -Exclude "*.pdb"
    Get-ChildItem $root -Recurse -Filter *.pdb | Remove-Item -Force
    New-Item -ItemType Directory -Force dist | Out-Null
    $zipPath = Join-Path (Resolve-Path dist) "$name.zip"
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
    Compress-Archive -Path $root -DestinationPath $zipPath -CompressionLevel Optimal
    Remove-Item $stage -Recurse -Force
    "Portable package: $zipPath ($([math]::Round((Get-Item $zipPath).Length / 1MB, 1)) MB)"
}
