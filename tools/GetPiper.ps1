# Downloads Piper (offline neural text-to-speech, MIT licence) and one US English voice into tools\piper.
# The Learn English tab uses it to read words and sentences aloud; without it the app falls back to the
# (robotic) voices built into Windows. tools\piper is not committed; build and publish copy it next to the exe.
#   .\tools\GetPiper.ps1            # piper + en_US-lessac-medium
#   .\tools\GetPiper.ps1 -Voice en_US-amy-medium
param(
    [string]$Voice = 'en_US-lessac-medium',
    [string]$PiperRelease = '2023.11.14-2'
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'   # Invoke-WebRequest is very slow with the progress bar
$dest = Join-Path $PSScriptRoot 'piper'
$voices = Join-Path $dest 'voices'

if (-not (Test-Path (Join-Path $dest 'piper.exe'))) {
    $zip = Join-Path ([IO.Path]::GetTempPath()) "piper_windows_amd64-$PiperRelease.zip"
    $unpack = Join-Path ([IO.Path]::GetTempPath()) "piper-$PiperRelease-unpack"
    Write-Host "Downloading Piper $PiperRelease..."
    Invoke-WebRequest "https://github.com/rhasspy/piper/releases/download/$PiperRelease/piper_windows_amd64.zip" -OutFile $zip
    if (Test-Path $unpack) { Remove-Item $unpack -Recurse -Force }
    Expand-Archive $zip $unpack
    New-Item -ItemType Directory -Force $dest | Out-Null
    Copy-Item (Join-Path $unpack 'piper\*') $dest -Recurse -Force   # the zip holds a single piper\ folder
    Remove-Item $zip, $unpack -Recurse -Force
}

# Voice name: <lang>_<REGION>-<speaker>-<quality>, stored on Hugging Face as <lang>/<lang>_<REGION>/<speaker>/<quality>/.
$parts = $Voice -split '-'
if ($parts.Count -ne 3) { throw "Voice must look like en_US-lessac-medium, not '$Voice'." }
$lang = ($parts[0] -split '_')[0]
$base = "https://huggingface.co/rhasspy/piper-voices/resolve/main/$lang/$($parts[0])/$($parts[1])/$($parts[2])/$Voice"
New-Item -ItemType Directory -Force $voices | Out-Null
foreach ($ext in '.onnx.json', '.onnx') {
    $file = Join-Path $voices "$Voice$ext"
    if (Test-Path $file) { continue }
    Write-Host "Downloading $Voice$ext..."
    Invoke-WebRequest "$base$ext" -OutFile "$file.part"
    Move-Item "$file.part" $file -Force
}

$size = (Get-ChildItem $dest -Recurse -File | Measure-Object Length -Sum).Sum / 1MB
Write-Host ("Piper is ready in {0} ({1:N0} MB)." -f $dest, $size)
