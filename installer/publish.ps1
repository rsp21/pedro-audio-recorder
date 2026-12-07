# Builds the agent install package and puts it on the shared drive.
#   powershell -ExecutionPolicy Bypass -File installer\publish.ps1 [-Share "\\172.17.0.56\RSPShared\browser-extensions\RSP Supply Transcriber Setup"]
# Agents run "Install RSP Supply Transcriber.cmd" from there (again to update).
# The C++ capture core is built by build_gui.bat (needs Visual Studio); this reuses build\pedro-audio-recorder-core.exe.
param([string]$Share = '\\172.17.0.56\RSPShared\browser-extensions\RSP Supply Transcriber Setup')
$ErrorActionPreference = 'Stop'
$Root = Split-Path $PSScriptRoot -Parent
$Stage = Join-Path $env:TEMP ('rsp-supply-transcriber-package-' + [Guid]::NewGuid().ToString('N'))
$App = Join-Path $Stage 'app'

New-Item -ItemType Directory -Force -Path $App | Out-Null

# Self-contained: the agent PC needs no .NET runtime. App and helper share one runtime folder.
dotnet publish (Join-Path $Root 'app\RSPAudioRecorder.csproj') -c Release -r win-x64 --self-contained true -o $App -nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'Publishing the app failed.' }
dotnet publish (Join-Path $Root 'launcher\RSPTranscriberLauncher.csproj') -c Release -r win-x64 --self-contained true -o $App -nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'Publishing the launcher failed.' }
Copy-Item (Join-Path $Root 'build\pedro-audio-recorder-core.exe') $App
Get-ChildItem $App -Filter *.pdb | Remove-Item

foreach ($f in 'install.ps1', 'Install RSP Supply Transcriber.cmd', 'Install silently (IT).cmd', 'Uninstall RSP Supply Transcriber.cmd', 'README.txt') {
    Copy-Item (Join-Path $PSScriptRoot $f) $Stage
}
$binary = Get-Item (Join-Path $App 'RSP Supply Transcriber.dll')
$version = ($binary.VersionInfo.ProductVersion -split '\+', 2)[0]
$built = $binary.LastWriteTime.ToString('yyyy-MM-dd HH:mm')
Set-Content -Path (Join-Path $Stage 'version.txt') -Value @(
    "RSP Supply Transcriber $version built $built",
    "Installer packaged $(Get-Date -Format 'yyyy-MM-dd HH:mm')"
) -Encoding ascii

New-Item -ItemType Directory -Force -Path $Share | Out-Null
& robocopy $Stage $Share /E /R:3 /W:2 /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) { throw "Copying to $Share failed (robocopy $LASTEXITCODE)." }
foreach ($oldWorker in 'live_transcriber.py', 'live_captions_worker.py') {
    $oldPath = Join-Path (Join-Path $Share 'app') $oldWorker
    if (Test-Path -LiteralPath $oldPath) { Remove-Item -LiteralPath $oldPath }
}
Write-Host "Package published to $Share ($version, built $built)"
