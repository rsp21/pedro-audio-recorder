# RSP Supply Transcriber: installs (or updates) for the signed-in Windows user. No admin rights needed.
# Run "Install RSP Supply Transcriber.cmd" from the shared folder. Safe to run again to update.
#
#   1. Copies the app to %LOCALAPPDATA%\Programs\RSP Supply Transcriber (self-contained, no .NET install).
#   2. Python for live transcription: uses Python 3.10-3.13 if installed, else installs Python 3.13 for
#      this user from python.org. Requires Windows speech recognition with the English (US) V10 pack
#      for this user; without it nothing is installed. Whisper is not used (forbidden since 2026-12-01).
#   3. Desktop and Start menu shortcuts; starts the app (it then starts with Windows and links itself
#      to the RSP Supply browser extension).
#   -Quiet: for remote installs (IT): nothing appears on the agent's screen; the app starts hidden.
param([switch]$Quiet, [switch]$NoStart)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$AppName   = 'RSP Supply Transcriber'
$Source    = Join-Path $PSScriptRoot 'app'
$Dest      = Join-Path $env:LOCALAPPDATA "Programs\$AppName"
$DataDir   = Join-Path $env:LOCALAPPDATA $AppName
$Venv      = Join-Path $DataDir 'python-env'
$VenvPy    = Join-Path $Venv 'Scripts\python.exe'
$Exe       = Join-Path $Dest "$AppName.exe"
$RegKey    = 'HKCU:\Software\RSP\AudioRecorder'
$PythonVersion = '3.13.17'
$PythonUrl = "https://www.python.org/ftp/python/$PythonVersion/python-$PythonVersion-amd64.exe"
$CaptionWorker = Join-Path $Source 'live_captions_worker.py'
$Log       = Join-Path $env:TEMP 'rsp-supply-transcriber-install.log'

Start-Transcript -Path $Log -Force | Out-Null
function Step($text) { Write-Host ''; Write-Host "== $text" -ForegroundColor Cyan }

function Install-SpeechPackage($locale, $download, $scratch) {
    $name = "MicrosoftWindows.Speech.$locale.1"
    if (Get-AppxPackage -Name $name | Where-Object Architecture -eq X64) { return }
    try {
        Add-AppxPackage -MainPackage "${name}_cw5n1h2txyewy" -RegisterByFamilyName -ErrorAction Stop
        return
    } catch {
        Write-Host "$locale is not available to register from Windows package storage."
    }
    if (-not $download) { return }
    try {
        $zip = Join-Path $scratch "$locale.zip"
        $packageDir = Join-Path $scratch $locale
        Invoke-WebRequest -Uri $download -OutFile $zip -UseBasicParsing -TimeoutSec 120
        Expand-Archive -LiteralPath $zip -DestinationPath $packageDir
        $package = @(Get-ChildItem -LiteralPath $packageDir -Recurse -Filter '*.msix')
        if ($package.Count -ne 1) { throw "Expected one signed Microsoft MSIX for $locale." }
        Add-AppxPackage -Path $package[0].FullName -ErrorAction Stop
    } catch {
        Write-Warning "Windows speech pack $locale could not be installed. $($_.Exception.Message)"
    }
}

$scratch = Join-Path $env:TEMP ('rsp-transcriber-' + [Guid]::NewGuid().ToString('N'))
try {
    foreach ($required in "$AppName.exe", 'pedro-audio-recorder-core.exe', 'live_transcriber.py', 'live_captions_worker.py') {
        if (-not (Test-Path -LiteralPath (Join-Path $Source $required))) { throw "The installer is missing $required." }
    }
    if ($env:PROCESSOR_ARCHITECTURE -ne 'AMD64' -or [Environment]::OSVersion.Version.Build -lt 19045) {
        throw 'This installer requires x64 Windows 10 22H2 or Windows 11.'
    }
    New-Item -ItemType Directory -Force -Path $Dest, $DataDir, $scratch | Out-Null

    $runtimeDll = Join-Path $env:SystemRoot 'System32\msvcp140.dll'
    if (-not (Test-Path -LiteralPath $runtimeDll)) {
        Step 'Installing the Microsoft Visual C++ x64 Runtime'
        $runtimeSetup = Join-Path $scratch 'vc_redist.x64.exe'
        Invoke-WebRequest -Uri 'https://aka.ms/vc14/vc_redist.x64.exe' -OutFile $runtimeSetup -UseBasicParsing -TimeoutSec 120
        $sig = Get-AuthenticodeSignature -LiteralPath $runtimeSetup
        if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notmatch 'CN=Microsoft Corporation(?:,|$)') {
            throw 'The downloaded Visual C++ runtime installer is not signed by Microsoft.'
        }
        $runtimeInstall = Start-Process -FilePath $runtimeSetup -PassThru -Wait -WindowStyle Hidden -ArgumentList '/install', '/quiet', '/norestart'
        if ($runtimeInstall.ExitCode -notin 0, 1638, 3010 -or -not (Test-Path -LiteralPath $runtimeDll)) {
            throw "Installing the Visual C++ runtime failed ($($runtimeInstall.ExitCode))."
        }
    }

    Step 'Python for live transcription'
    function Test-Python($cmd, $argsList) {
        try {
            & $cmd @argsList -I -c 'import sys; sys.exit(not (sys.maxsize > 2**32 and (3, 10) <= sys.version_info < (3, 14)))' 2>$null
            if ($LASTEXITCODE -eq 0) { return $true }
        } catch { }
        return $false
    }
    $basePy = $null
    if ((Test-Path -LiteralPath $VenvPy) -and (Test-Python $VenvPy @())) { $basePy = 'existing' }
    else {
        foreach ($ver in '3.13', '3.12', '3.11', '3.10') {
            if ((Get-Command py -ErrorAction SilentlyContinue) -and (Test-Python 'py' @("-$ver"))) { $basePy = @('py', "-$ver"); break }
        }
        if (-not $basePy) {
            $own = Join-Path $env:LOCALAPPDATA 'Programs\Python\Python313\python.exe'
            if ((Test-Path -LiteralPath $own) -and (Test-Python $own @())) { $basePy = @($own) }
        }
        if (-not $basePy) {
            Write-Host 'Installing Python 3.13 for this user (python.org)...'
            $setup = Join-Path $scratch "python-$PythonVersion-amd64.exe"
            Invoke-WebRequest -Uri $PythonUrl -OutFile $setup -UseBasicParsing -TimeoutSec 120
            $sig = Get-AuthenticodeSignature $setup
            if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notmatch 'Python Software Foundation') {
                throw 'The downloaded Python installer is not signed by the Python Software Foundation.'
            }
            $pythonInstall = Start-Process -FilePath $setup -PassThru -Wait -WindowStyle Hidden -ArgumentList '/quiet', 'InstallAllUsers=0', 'PrependPath=0', 'Include_launcher=0', 'Include_test=0', 'Include_doc=0', 'Include_tcltk=0', 'Shortcuts=0', 'AssociateFiles=0'
            if ($pythonInstall.ExitCode -ne 0) { throw "Installing Python failed ($($pythonInstall.ExitCode))." }
            $own = Join-Path $env:LOCALAPPDATA 'Programs\Python\Python313\python.exe'
            if (-not (Test-Path $own)) { throw 'Python did not install.' }
            $basePy = @($own)
        }
        Write-Host "Creating the transcription environment in $Venv"
        $cmd = $basePy[0]; $rest = @($basePy | Select-Object -Skip 1)
        & $cmd @rest -m venv $Venv
        if ($LASTEXITCODE -ne 0 -or -not (Test-Python $VenvPy @())) { throw 'Could not create the Python environment.' }
    }

    Step 'Preparing the transcription environment'
    # numpy is all the Windows speech worker needs (resampling and PCM conversion).
    & $VenvPy -I -m pip --isolated install --only-binary=:all: --disable-pip-version-check -q 'numpy<2.4'
    if ($LASTEXITCODE -ne 0) { throw 'Installing the transcription dependencies failed.' }

    # 2026-12-01 (Pedro): Whisper is forbidden. Nothing of it is installed, and the Transcriber is only
    # installed where Windows speech recognition with the English (US) V10 pack works for this user.
    Step 'Checking Windows speech recognition (English V10 is required)'
    & $VenvPy -I $CaptionWorker --check-backend
    if ($LASTEXITCODE -ne 0) {
        throw 'This Windows build is not supported for Windows speech recognition. RSP Supply Transcriber was not installed.'
    }
    $downloads = [ordered]@{
        'en-US' = $null  # Microsoft's public English MSIX is V9. Use V10 from Windows package storage.
        'es-MX' = 'https://download.microsoft.com/download/4421a9f9-bcf4-4410-9938-0e3c668ed75b/MicrosoftWindows.Speech.es-MX.1_1.0.12.0_x64__cw5n1h2txyewy.msix_Windows10_PreinstallKit.zip'
        'zh-CN' = 'https://download.microsoft.com/download/4421a9f9-bcf4-4410-9938-0e3c668ed75b/MicrosoftWindows.Speech.zh-CN.1_1.0.22.0_x64__cw5n1h2txyewy.msix_Windows10_PreinstallKit.zip'
    }
    foreach ($locale in $downloads.Keys) {
        Install-SpeechPackage $locale $downloads[$locale] $scratch
        & $VenvPy -I $CaptionWorker --check-model --locale $locale
        if ($LASTEXITCODE -eq 0) { Write-Host "$locale will use Windows speech recognition." }
        elseif ($locale -eq 'en-US') {
            throw 'The Windows English (US) V10 speech pack is not available to this Windows user. RSP Supply Transcriber was not installed.'
        }
        else { Write-Host "$locale is not available on this PC (no Windows speech pack)." }
    }
    # Remove what earlier versions of this installer put there for Whisper.
    try { & $VenvPy -I -m pip uninstall -y -q faster-whisper ctranslate2 onnxruntime tokenizers huggingface-hub av 2>$null | Out-Null } catch { }
    Remove-Item -LiteralPath (Join-Path $DataDir 'models') -Recurse -Force -ErrorAction SilentlyContinue

    Step 'Closing RSP Supply Transcriber if it is running'
    if (Test-Path -LiteralPath $Exe) { Start-Process -FilePath $Exe -ArgumentList '--quit' -Wait -WindowStyle Hidden -ErrorAction SilentlyContinue }
    $running = @(Get-Process -Name $AppName, "$AppName Launcher", 'pedro-audio-recorder-core' -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -and (Split-Path $_.Path -Parent) -eq $Dest })
    foreach ($process in $running) {
        if (-not $process.WaitForExit(25000)) { throw 'The previous installation is in use. Close it and run setup again.' }
    }

    Step "Copying the app to $Dest"
    & robocopy $Source $Dest /E /R:3 /W:2 /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Copying the app failed (robocopy $LASTEXITCODE)." }

    New-Item -Path $RegKey -Force | Out-Null
    Set-ItemProperty -Path $RegKey -Name 'PythonPath' -Value $VenvPy
    Remove-ItemProperty -Path $RegKey -Name 'OfflineModelPath' -ErrorAction SilentlyContinue

    Step 'Shortcuts'
    $shell = New-Object -ComObject WScript.Shell
    foreach ($dir in [Environment]::GetFolderPath('Desktop'), (Join-Path ([Environment]::GetFolderPath('StartMenu')) 'Programs')) {
        $lnk = $shell.CreateShortcut((Join-Path $dir "$AppName.lnk"))
        $lnk.TargetPath = $Exe
        $lnk.WorkingDirectory = $Dest
        $lnk.IconLocation = "$Exe,0"
        $lnk.Description = 'Live call transcripts, Suggest and follow-up emails for RSP Supply'
        $lnk.Save()
    }

    if (-not $NoStart) {
        Step 'Starting RSP Supply Transcriber'
        if ($Quiet) { Start-Process -FilePath $Exe -ArgumentList '--background' -WorkingDirectory $Dest -WindowStyle Hidden }
        else { Start-Process -FilePath $Exe -WorkingDirectory $Dest }
    }

    Write-Host ''
    Write-Host 'RSP Supply Transcriber is installed.' -ForegroundColor Green
    Write-Host 'It starts with Windows. If the RSP Supply browser extension was installed after this,'
    Write-Host 'restart the Transcriber once (Settings > Quit, then the desktop shortcut).'
    Write-Host "Setup log: $Log"
    $code = 0
} catch {
    Write-Host ''
    Write-Host "Installation failed: $($_.Exception.Message)" -ForegroundColor Red
    Write-Host "Send this log to the developers: $Log"
    $code = 1
} finally {
    if (Test-Path -LiteralPath $scratch) {
        $resolvedScratch = (Resolve-Path -LiteralPath $scratch).ProviderPath
        $tempRoot = (Resolve-Path -LiteralPath $env:TEMP).ProviderPath
        if ((Split-Path $resolvedScratch -Parent) -eq $tempRoot) {
            Remove-Item -LiteralPath $resolvedScratch -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
    Stop-Transcript | Out-Null
}
exit $code
