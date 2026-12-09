# RSP Supply Transcriber: installs or updates for the signed-in Windows user.
# Run "Install RSP Supply Transcriber.cmd" from the shared folder. Safe to run again to update.
#
#   1. Copies the app to %LOCALAPPDATA%\Programs\RSP Supply Transcriber (self-contained, no .NET install).
#   2. Verifies Windows speech recognition and the signed-in user's English (US) V10 pack.
#   3. Desktop and Start menu shortcuts; starts the app (it then starts with Windows and links itself
#      to the RSP Supply browser extension).
#   -Quiet: for remote installs (IT): nothing appears on the agent's screen; the app starts hidden.
param([switch]$Quiet, [switch]$NoStart, [switch]$CheckOnly, [string]$EnglishPackSource)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$AppName   = 'RSP Supply Transcriber'
$Source    = Join-Path $PSScriptRoot 'app'
$Dest      = Join-Path $env:LOCALAPPDATA "Programs\$AppName"
$Exe       = Join-Path $Dest "$AppName.exe"
$RegKey    = 'HKCU:\Software\RSP\AudioRecorder'
$Log       = Join-Path $env:TEMP 'rsp-supply-transcriber-install.log'
$MicrosoftPublisher = 'CN=Microsoft Windows, O=Microsoft Corporation, L=Redmond, S=Washington, C=US'
$SpeechPacks = Join-Path $PSScriptRoot 'speech-packs'

Start-Transcript -Path $Log -Force | Out-Null
function Step($text) { Write-Host ''; Write-Host "== $text" -ForegroundColor Cyan }

function Test-WindowsSpeech($check, $locale) {
    $report = Join-Path $scratch "$locale-speech-check.txt"
    if (Test-Path -LiteralPath $report) { Remove-Item -LiteralPath $report }
    $arguments = '--speech-worker {0} --locale {1} --report "{2}"' -f $check, $locale, $report
    $probe = Start-Process -FilePath (Join-Path $candidate "$AppName.exe") -ArgumentList $arguments -WindowStyle Hidden -PassThru
    if (-not $probe.WaitForExit(25000)) {
        $probe.Kill()
        $probe.WaitForExit()
        Write-Warning 'The Windows speech check timed out.'
        return $false
    }
    if (Test-Path -LiteralPath $report) { Write-Host (Get-Content -LiteralPath $report -Raw) }
    if ($probe.ExitCode -ne 0 -and -not (Test-Path -LiteralPath $report)) {
        Write-Warning "Windows speech check exited with code $($probe.ExitCode)."
    }
    return $probe.ExitCode -eq 0
}

function Get-X64Package($name) {
    Get-AppxPackage -Name $name | Where-Object Architecture -eq X64 | Sort-Object Version -Descending | Select-Object -First 1
}

function Test-EnglishV10 {
    $pack = Get-X64Package 'MicrosoftWindows.Speech.en-US.1'
    if (-not $pack -or $pack.PublisherId -ne 'cw5n1h2txyewy') { return $false }
    $config = Join-Path $pack.InstallLocation 'lp.config'
    return (Test-Path -LiteralPath $config) -and
        [bool](Select-String -LiteralPath $config -Pattern '^\s*name\s*=\s*Microsoft Speech Recognizer en-US FP Model V10\s*$' -Quiet)
}

function Register-StagedPackage($family) {
    try {
        Add-AppxPackage -MainPackage $family -RegisterByFamilyName -ErrorAction Stop
    } catch {
        Write-Host "$family is unavailable for registration from Windows package storage."
    }
}

function Install-EnglishV10 {
    if (Test-EnglishV10) { return }
    Register-StagedPackage 'MicrosoftWindows.Speech.en-US.1_cw5n1h2txyewy'
    if (Test-EnglishV10) { return }

    $source = $EnglishPackSource
    if (-not $source) {
        $localPack = Join-Path $SpeechPacks 'English-US-V10.msix'
        if (Test-Path -LiteralPath $localPack) { $source = $localPack }
    }
    if ($source) {
        $stagePack = Join-Path $scratch 'English-US-V10.msix'
        if ($source -match '^https://') {
            Write-Host 'Downloading the English (US) speech pack from the configured source.'
            Invoke-WebRequest -Uri $source -OutFile $stagePack -UseBasicParsing -TimeoutSec 180
        } else {
            Copy-Item -LiteralPath $source -Destination $stagePack
        }
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $archive = [IO.Compression.ZipFile]::OpenRead($stagePack)
        try {
            $manifest = [IO.StreamReader]::new($archive.GetEntry('AppxManifest.xml').Open())
            try { [xml]$xml = $manifest.ReadToEnd() } finally { $manifest.Dispose() }
            $identity = $xml.Package.Identity
            if ($identity.Name -ne 'MicrosoftWindows.Speech.en-US.1' -or
                $identity.ProcessorArchitecture -ne 'x64' -or $identity.Publisher -ne $MicrosoftPublisher) {
                throw 'The supplied speech package must be the Microsoft x64 English (US) Windows package.'
            }
            $config = [IO.StreamReader]::new($archive.GetEntry('lp.config').Open())
            try {
                if ($config.ReadToEnd() -notmatch '(?im)^\s*name\s*=\s*Microsoft Speech Recognizer en-US FP Model V10\s*$') {
                    throw 'The supplied English (US) MSIX does not contain V10.'
                }
            } finally { $config.Dispose() }
        } finally { $archive.Dispose() }
        # Windows validates the package signature and publisher during deployment.
        Add-AppxPackage -Path $stagePack -ErrorAction Stop
        if (Test-EnglishV10) { return }
        throw 'Windows did not register English (US) V10 for this user.'
    }

    if ($Quiet -or -not [Environment]::UserInteractive -or (Get-Process -Id $PID).SessionId -eq 0) {
        throw 'English (US) V10 is missing. Run the visible installer in the recording user''s desktop session or provide an IT-managed Microsoft V10 MSIX.'
    }
    $captions = Join-Path $env:SystemRoot 'System32\LiveCaptions.exe'
    if (-not (Test-Path -LiteralPath $captions)) { throw 'Windows Live Captions setup is unavailable.' }
    Write-Host 'Windows Live Captions will open. Select English (United States) and approve the download if Windows asks.'
    Start-Process -FilePath $captions
    $deadline = (Get-Date).AddMinutes(4)
    do {
        if (Test-EnglishV10) { return }
        Start-Sleep -Seconds 4
    } while ((Get-Date) -lt $deadline)
    throw 'Windows did not deliver English (US) V10 within four minutes. Confirm the download in Live Captions and run setup again, or provide a Microsoft V10 MSIX.'
}

function Install-SpeechPackage($locale, $download) {
    $name = "MicrosoftWindows.Speech.$locale.1"
    if (Get-X64Package $name) { return }
    Register-StagedPackage ('{0}_cw5n1h2txyewy' -f $name)
    if (Get-X64Package $name) { return }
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
$candidate = Join-Path $scratch 'app'
$code = 1
try {
    foreach ($required in "$AppName.exe", 'pedro-audio-recorder-core.exe') {
        if (-not (Test-Path -LiteralPath (Join-Path $Source $required))) { throw "The installer is missing $required." }
    }
    if ($env:PROCESSOR_ARCHITECTURE -ne 'AMD64' -or [Environment]::OSVersion.Version.Build -lt 22621) {
        $code = 20
        throw 'This installer requires x64 Windows 11 version 22H2 or later.'
    }
    New-Item -ItemType Directory -Force -Path $scratch | Out-Null
    & robocopy $Source $candidate /E /XF '*.py' /R:3 /W:2 /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Staging the installer files failed (robocopy $LASTEXITCODE)." }

    Step 'Checking Windows Live Captions compatibility'
    if (-not (Test-WindowsSpeech '--check-backend' 'en-US')) {
        $code = 20
        throw 'This Windows Live Captions backend is unsupported. Setup did not change the installed application.'
    }

    $code = 21
    $runtimeDll = Join-Path $env:SystemRoot 'System32\msvcp140.dll'
    if ($CheckOnly) {
        if (-not (Test-Path -LiteralPath $runtimeDll)) { throw 'The x64 Microsoft Visual C++ runtime needs installation.' }
        if (-not (Get-X64Package 'Microsoft.VCLibs.140.00')) { throw 'The x64 Microsoft.VCLibs.140.00 framework needs registration.' }
        if (-not (Test-EnglishV10)) {
            $code = 22
            throw 'This Windows user needs the English (US) V10 speech pack.'
        }
        if (-not (Test-WindowsSpeech '--check-model' 'en-US')) {
            $code = 23
            throw 'The installed English (US) V10 pack failed the recognition check.'
        }
        Write-Host 'Ready. Windows English (US) V10 passed the recognition check. No application was installed.'
        exit 0
    }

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

    if (-not (Get-X64Package 'Microsoft.VCLibs.140.00')) {
        Step 'Registering the Windows x64 Visual C++ app framework'
        Register-StagedPackage 'Microsoft.VCLibs.140.00_8wekyb3d8bbwe'
        if (-not (Get-X64Package 'Microsoft.VCLibs.140.00')) {
            $framework = Join-Path $SpeechPacks 'VCLibs-x64.appx'
            if (Test-Path -LiteralPath $framework) {
                Add-Type -AssemblyName System.IO.Compression.FileSystem
                $archive = [IO.Compression.ZipFile]::OpenRead($framework)
                try {
                    $manifest = [IO.StreamReader]::new($archive.GetEntry('AppxManifest.xml').Open())
                    try { [xml]$xml = $manifest.ReadToEnd() } finally { $manifest.Dispose() }
                    $identity = $xml.Package.Identity
                    if ($identity.Name -ne 'Microsoft.VCLibs.140.00' -or $identity.ProcessorArchitecture -ne 'x64' -or
                        $identity.Publisher -ne 'CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US') {
                        throw 'The supplied framework must be Microsoft.VCLibs.140.00 for x64.'
                    }
                } finally { $archive.Dispose() }
                Add-AppxPackage -Path $framework -ErrorAction Stop
            }
        }
        if (-not (Get-X64Package 'Microsoft.VCLibs.140.00')) {
            throw 'The Windows x64 Microsoft.VCLibs.140.00 framework is unavailable. Ask IT to provide the Microsoft framework package.'
        }
    }

    Step 'Preparing Windows English (US) V10'
    $code = 22
    Install-EnglishV10
    if (-not (Test-WindowsSpeech '--check-model' 'en-US')) {
        $code = 23
        throw 'The installed English (US) V10 pack failed the recognition check. Setup kept any existing installation.'
    }
    Write-Host 'English (US) V10 passed the recognition check.'

    Step 'Preparing additional Windows speech packs'
    $code = 1
    $downloads = [ordered]@{
        'es-MX' = 'https://download.microsoft.com/download/4421a9f9-bcf4-4410-9938-0e3c668ed75b/MicrosoftWindows.Speech.es-MX.1_1.0.12.0_x64__cw5n1h2txyewy.msix_Windows10_PreinstallKit.zip'
        'zh-CN' = 'https://download.microsoft.com/download/4421a9f9-bcf4-4410-9938-0e3c668ed75b/MicrosoftWindows.Speech.zh-CN.1_1.0.22.0_x64__cw5n1h2txyewy.msix_Windows10_PreinstallKit.zip'
    }
    foreach ($locale in $downloads.Keys) {
        Install-SpeechPackage $locale $downloads[$locale]
        if (Test-WindowsSpeech '--check-model' $locale) { Write-Host "$locale will use Windows speech recognition." }
        else { Write-Host "$locale is not available on this PC (no Windows speech pack)." }
    }

    Step 'Closing RSP Supply Transcriber if it is running'
    $capturePath = Join-Path $Dest 'pedro-audio-recorder-core.exe'
    if (Get-Process -Name 'pedro-audio-recorder-core' -ErrorAction SilentlyContinue | Where-Object Path -eq $capturePath) {
        throw 'The installed Transcriber is recording. Finish the recording and run setup again.'
    }
    if (Test-Path -LiteralPath $Exe) { Start-Process -FilePath $Exe -ArgumentList '--quit' -Wait -WindowStyle Hidden -ErrorAction SilentlyContinue }
    $running = @(Get-Process -Name $AppName, "$AppName Launcher", 'pedro-audio-recorder-core' -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -and (Split-Path $_.Path -Parent) -eq $Dest })
    foreach ($process in $running) {
        if (-not $process.WaitForExit(25000)) { throw 'The previous installation is in use. Close it and run setup again.' }
    }

    Step "Copying the app to $Dest"
    & robocopy $candidate $Dest /E /R:3 /W:2 /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Copying the app failed (robocopy $LASTEXITCODE)." }

    if (-not (Test-Path -LiteralPath $RegKey)) { New-Item -Path $RegKey | Out-Null }
    Remove-ItemProperty -Path $RegKey -Name 'PythonPath', 'OfflineModelPath' -ErrorAction SilentlyContinue
    foreach ($oldWorker in 'live_transcriber.py', 'live_captions_worker.py') {
        $oldPath = Join-Path $Dest $oldWorker
        if (Test-Path -LiteralPath $oldPath) { Remove-Item -LiteralPath $oldPath }
    }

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
    Write-Host "Setup exit code: $code"
    Write-Host "Send this log to the developers: $Log"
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
