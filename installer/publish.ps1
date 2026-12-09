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

$models = Join-Path $App 'diarization'
New-Item -ItemType Directory -Path $models | Out-Null
function Save-VerifiedModel($url, $path, $hash) {
    & curl.exe --fail --silent --show-error --location --retry 2 $url --output $path
    if ($LASTEXITCODE -ne 0 -or (Get-FileHash -LiteralPath $path).Hash -ne $hash) {
        throw 'The speaker diarization model download could not be verified.'
    }
}
$assets = 'https://github.com/k2-fsa/sherpa-onnx/releases/download'
$segmentation = Join-Path $Stage 'segmentation.tar.bz2'
Save-VerifiedModel "$assets/speaker-segmentation-models/sherpa-onnx-pyannote-segmentation-3-0.tar.bz2" $segmentation '24615EE884C897D9D2BA09BB4D30DA6BB1B15E685065962DB5B02E76E4996488'
& tar.exe -xf $segmentation -C $models --strip-components 1 sherpa-onnx-pyannote-segmentation-3-0/model.onnx sherpa-onnx-pyannote-segmentation-3-0/LICENSE
if ($LASTEXITCODE -ne 0) { throw 'Extracting the speaker segmentation model failed.' }
Remove-Item -LiteralPath $segmentation
Rename-Item -LiteralPath (Join-Path $models 'model.onnx') -NewName 'segmentation.onnx'
Rename-Item -LiteralPath (Join-Path $models 'LICENSE') -NewName 'pyannote-LICENSE.txt'
Save-VerifiedModel "$assets/speaker-recongition-models/3dspeaker_speech_eres2net_base_sv_zh-cn_3dspeaker_16k.onnx" (Join-Path $models 'embedding.onnx') 'F1EE61BE04000B50392A63442E5DD9FEAEA7E81DDDD494D3647CF1C3D88A1498'
Save-VerifiedModel 'https://raw.githubusercontent.com/k2-fsa/sherpa-onnx/v1.13.8/LICENSE' (Join-Path $models 'sherpa-onnx-LICENSE.txt') 'CFC7749B96F63BD31C3C42B5C471BF756814053E847C10F3EB003417BC523D30'
Save-VerifiedModel 'https://raw.githubusercontent.com/modelscope/3D-Speaker/065629c313eaf1a01c65c640c46d77e61e9607b4/LICENSE' (Join-Path $models '3D-Speaker-LICENSE.txt') 'C71D239DF91726FC519C6EB72D318EC65820627232B2F796219E87DCF35D0AB4'
Set-Content -LiteralPath (Join-Path $models 'NOTICE.txt') -Encoding ascii -Value @(
    'pyannote/segmentation-3.0: https://huggingface.co/pyannote/segmentation-3.0'
    '3D-Speaker ERes2Net Base / ModelScope: https://github.com/modelscope/3D-Speaker'
    'Sherpa-ONNX: https://github.com/k2-fsa/sherpa-onnx'
)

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
