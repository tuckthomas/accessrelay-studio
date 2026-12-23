#Requires -Version 7.5
# Install, self-update, upgrade and remove Studio with both installers.
# This changes the current Windows account, so it only runs on a disposable build machine.
[CmdletBinding()]
param(
    # Folders with the signed .zip and .update pair.
    [Parameter(Mandatory)][string]$PreviousPackage,
    [Parameter(Mandatory)][string]$Package,
    # Folders with the installers built from each pair.
    [Parameter(Mandatory)][string]$PreviousInstallers,
    [Parameter(Mandatory)][string]$Installers
)
$ErrorActionPreference = 'Stop'
if (!$env:GITHUB_ACTIONS) { throw 'Run this check on a disposable GitHub runner.' }
$app = Join-Path $env:LOCALAPPDATA 'Programs\AccessRelay Studio\App'
$shortcut = Join-Path ([Environment]::GetFolderPath('Programs')) 'AccessRelay Studio.lnk'
$setup = 'AccessRelayStudio-Setup-win-x64'
$zipName = 'AccessRelayStudio-win-x64.zip'
$silent = '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART'
$logs = Join-Path $env:RUNNER_TEMP 'installer-logs'
$null = [IO.Directory]::CreateDirectory($logs)
$userFiles = 'InstalledPacks\keep.txt', 'Diagnostics\VisionRecordings\clip.txt', 'TrainingSettings.json',
    'VirtualMicrophone\AccessRelay.VirtualMicUsbId.txt', 'ShotFeedbackHistory.jsonl',
    # Models that the person downloaded, their engine, and a download still in progress.
    'NeuralVoice\Models\mine\model.gguf', 'NeuralVoice\Models\mine\model.json', 'NeuralVoice\Engine\0.9.4\audiocpp.dll',
    'NeuralVoice\.downloads\mine.partial', 'DialogueSeparation\mrx.int8.onnx'

function Assert([bool]$Condition, [string]$Message) { if (!$Condition) { throw $Message } }
function Invoke-Program([string]$File, [string]$Arguments) {
    $process = Start-Process -FilePath $File -ArgumentList $Arguments -PassThru
    $null = $process.Handle
    if (!$process.WaitForExit(600000)) { throw "$File did not finish." }
    return $process.ExitCode
}
function Invoke-Msi([string]$Arguments, [string]$Log) {
    Invoke-Program (Join-Path $env:SystemRoot 'System32\msiexec.exe') "$Arguments /qn /norestart /l*v ""$logs\$Log.log"""
}
function Get-Entries {
    @(Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*', 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*' |
        Where-Object { $_.PSObject.Properties['DisplayName'] -and $_.DisplayName -like 'AccessRelay Studio*' })
}
# Every packaged file must match the signed ZIP byte for byte.
function Assert-Installed([string]$From) {
    $zip = [IO.Compression.ZipFile]::OpenRead((Join-Path $From $zipName))
    try {
        foreach ($entry in $zip.Entries) {
            $path = Join-Path $app $entry.FullName
            Assert (Test-Path -LiteralPath $path -PathType Leaf) "Missing $($entry.FullName)."
            $stream = $entry.Open()
            try { $expected = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) } finally { $stream.Dispose() }
            Assert ((Get-FileHash -LiteralPath $path).Hash -eq $expected) "Wrong contents in $($entry.FullName)."
        }
    } finally { $zip.Dispose() }
    $target = (New-Object -ComObject WScript.Shell).CreateShortcut($shortcut).TargetPath
    Assert ($target -eq (Join-Path $app 'AccessRelayStudio.exe')) "The Start menu shortcut opens $target."
    Assert ((Get-Entries).Count -eq 1) "Expected one entry in Windows Settings, found $((Get-Entries).Count)."
}
# Repeat what StudioUpdateService does after it downloads a release and Studio closes.
function Update-Installed {
    $cache = Join-Path $app '.studio-update'
    $null = [IO.Directory]::CreateDirectory($cache)
    Copy-Item -LiteralPath (Join-Path $app 'AccessRelayUpdater.exe') -Destination $cache
    Copy-Item -LiteralPath (Join-Path $Package $zipName), (Join-Path $Package 'AccessRelayStudio-win-x64.update') -Destination $cache
    $code = Invoke-Program (Join-Path $cache 'AccessRelayUpdater.exe') '0'
    if ($code) { Get-Content (Join-Path $cache 'apply-failed.txt') -ErrorAction Ignore | Write-Host }
    Assert ($code -eq 0) "Studio's updater returned $code."
}
function Add-UserFiles {
    foreach ($name in $userFiles) {
        $path = Join-Path $app $name
        $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
        Set-Content -LiteralPath $path -Value 'mine'
    }
}
function Assert-UserFiles {
    foreach ($name in $userFiles) {
        $path = Join-Path $app $name
        Assert (Test-Path -LiteralPath $path -PathType Leaf) "Lost the user's $name."
        Assert ((Get-Content -LiteralPath $path -Raw).Trim() -eq 'mine') "Changed the user's $name."
    }
}
function Assert-Removed {
    # The uninstaller deletes its own file moments after it reports success.
    for ($i = 0; $i -lt 30 -and (Test-Path -LiteralPath "$app\unins000.exe"); $i++) { Start-Sleep -Seconds 1 }
    Assert (!(Test-Path -LiteralPath $shortcut)) 'The Start menu shortcut is still there.'
    Assert ((Get-Entries).Count -eq 0) 'An entry is still in Windows Settings.'
    $left = @(Get-ChildItem -LiteralPath $app -Recurse -File | ForEach-Object { [IO.Path]::GetRelativePath($app, $_.FullName) })
    $extra = @($left | Where-Object { $_ -notin $userFiles })
    Assert ($extra.Count -eq 0) "Files left behind: $($extra -join ', ')"
    Assert-UserFiles
    Remove-Item -LiteralPath $app -Recurse
}

trap {
    # Show the end of the newest setup log next to the failure.
    Get-ChildItem -LiteralPath $logs | Sort-Object LastWriteTime | Select-Object -Last 1 | ForEach-Object {
        Write-Host "Last lines of $($_.Name)"
        Get-Content -LiteralPath $_.FullName -Tail 60 | Write-Host
    }
    break
}

Assert (!(Test-Path -LiteralPath $app)) 'Studio is already installed here.'
$oldExe, $newExe = "$PreviousInstallers\$setup.exe", "$Installers\$setup.exe"
$oldMsi, $newMsi = "$PreviousInstallers\$setup.msi", "$Installers\$setup.msi"

Write-Host 'EXE: install the previous release'
Assert ((Invoke-Program $oldExe "$silent /MERGETASKS=""!remoteplay"" /LOG=""$logs\exe-old.log""") -eq 0) 'The EXE failed to install.'
Assert-Installed $PreviousPackage
Add-UserFiles
Write-Host "EXE: update with Studio's own updater"
Update-Installed
Assert-Installed $Package
Assert-UserFiles
Write-Host 'EXE: refuse to replace a newer build'
Assert ((Invoke-Program $oldExe "$silent /LOG=""$logs\exe-downgrade.log""") -ne 0) 'An older EXE replaced a newer build.'
Assert-Installed $Package
Assert-UserFiles
Write-Host 'EXE: stop while Studio is open'
$open = [IO.File]::Open((Join-Path $app 'AccessRelayStudio.exe'), 'Open', 'Read', 'Read')
try { Assert ((Invoke-Program $newExe "$silent /MERGETASKS=""!remoteplay"" /LOG=""$logs\exe-open.log""") -eq 7) 'The EXE ran while Studio was open.' }
finally { $open.Dispose() }
Write-Host 'EXE: reinstall over the update, with GStreamer'
Assert ((Invoke-Program $newExe "$silent /MERGETASKS=""remoteplay"" /LOG=""$logs\exe-new.log""") -eq 0) 'The EXE failed to reinstall.'
Assert-Installed $Package
Assert-UserFiles
$media = 'gstreamer\1.0\msvc_x86_64\bin\gstwebrtc-1.0-0.dll'
Assert ((Test-Path "$env:ProgramFiles\$media") -or (Test-Path "$env:SystemDrive\$media")) 'GStreamer was not installed.'
Write-Host 'EXE: uninstall'
Assert ((Invoke-Program "$app\unins000.exe" $silent) -eq 0) 'The EXE failed to uninstall.'
Assert-Removed

Write-Host 'MSI: install the previous release'
Assert ((Invoke-Msi "/i ""$oldMsi""" 'msi-old') -eq 0) 'The MSI failed to install.'
Assert-Installed $PreviousPackage
Add-UserFiles
Write-Host "MSI: update with Studio's own updater"
Update-Installed
Assert-Installed $Package
Assert-UserFiles
Write-Host 'MSI: repair keeps the newer build'
Assert ((Invoke-Msi "/fa ""$oldMsi""" 'msi-repair') -eq 0) 'The MSI failed to repair.'
Assert-Installed $Package
Assert-UserFiles
Write-Host 'MSI: upgrade to the new MSI'
Assert ((Invoke-Msi "/i ""$newMsi""" 'msi-new') -eq 0) 'The MSI failed to upgrade.'
Assert-Installed $Package
Assert-UserFiles
Write-Host 'MSI: uninstall'
Assert ((Invoke-Msi "/x ""$newMsi""" 'msi-remove') -eq 0) 'The MSI failed to uninstall.'
Assert-Removed

Write-Host 'MSI: take over a copy installed by the EXE'
Assert ((Invoke-Program $newExe "$silent /LOG=""$logs\exe-before-msi.log""") -eq 0) 'The EXE failed to install.'
Assert ((Invoke-Msi "/i ""$newMsi""" 'msi-over-exe') -eq 0) 'The MSI failed to install over the EXE.'
Assert-Installed $Package
Add-UserFiles
Assert ((Invoke-Msi "/x ""$newMsi""" 'msi-over-exe-remove') -eq 0) 'The MSI failed to uninstall.'
Assert-Removed
Write-Host 'PASS both installers, self-updates, upgrades, downgrade refusal and uninstall.'
