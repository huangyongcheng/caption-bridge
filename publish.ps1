# Builds a self-contained, single-file CaptionBridge.exe (no .NET install needed on the target PC).
param([string]$Runtime = "win-x64", [string]$Output = "publish")
$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot
dotnet test tests/CaptionBridge.Core.Tests -c Release --nologo
if ($LASTEXITCODE -ne 0) { throw "Tests failed" }
dotnet publish src/CaptionBridge.App -c Release -r $Runtime --self-contained true -p:PublishSingleFile=true -o $Output --nologo
if ($LASTEXITCODE -ne 0) { throw "Publish failed" }
dotnet publish src/TeamsUiaDump -c Release -r $Runtime --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o "$Output/tools" --nologo
if ($LASTEXITCODE -ne 0) { throw "Publish failed" }
Get-ChildItem $Output -Recurse -File | Where-Object { $_.Extension -ne ".pdb" } | Select-Object @{n="File";e={$_.FullName.Substring((Resolve-Path $Output).Path.Length + 1)}}, @{n="MB";e={[math]::Round($_.Length / 1MB, 1)}}
