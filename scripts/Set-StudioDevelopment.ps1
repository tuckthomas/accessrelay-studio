#Requires -Version 7.5
# Enroll only this Windows account, computer and Studio installation.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Directory,
    [Parameter(Mandatory)][ValidateSet('Local','Enable','Disable')][string]$Action
)
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Development updates require the Windows desktop app.' }
$install = Get-Item -LiteralPath $Directory
if (!$install.PSIsContainer) { throw 'Specify the installation directory.' }
$root = [IO.Path]::TrimEndingDirectorySeparator(($install.ResolveLinkTarget($true) ?? $install).FullName)
$settings = 'Software\AccessRelay Studio\DevelopmentUpdates'
if ($Action -eq 'Disable') {
    $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($settings, $true)
    if ($key) {
        try {
            if ($key.GetValue('Directory') -ieq $root -and $key.GetValue('Machine') -ieq [Environment]::MachineName) {
                $key.DeleteValue('Directory', $false)
                $key.DeleteValue('SourceDirectory', $false)
                $key.DeleteValue('Machine', $false)
                $key.DeleteValue('Paused', $false)
                $key.DeleteValue('Channel', $false)
            }
        } finally { $key.Dispose() }
    }
    Write-Output 'This installation will follow GitHub Releases the next time Studio opens.'
    return
}
foreach ($name in 'AccessRelayStudio.dll','AccessRelayStudio.exe','AccessRelayUpdater.exe') {
    $file = Get-Item -LiteralPath (Join-Path $root $name)
    if (($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $file.VersionInfo.ProductVersion -cnotmatch '\+[0-9a-f]{40}$') {
        throw "Expected a versioned Windows installation. Check $name."
    }
}
if ($Action -eq 'Local') {
    $source = (Get-Item -LiteralPath (Join-Path $PSScriptRoot '..')).FullName
    if (!(Test-Path -LiteralPath (Join-Path $source '.git'))) {
        throw 'Enroll Local from the Studio working tree that should supply builds.'
    }
    $key = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey($settings)
    try {
        # Older development builds understand the pause flag.
        $key.SetValue('Paused', 1, [Microsoft.Win32.RegistryValueKind]::DWord)
        $key.SetValue('Channel', 'Local')
        $key.SetValue('Machine', [Environment]::MachineName)
        $key.SetValue('Directory', $root)
        $key.SetValue('SourceDirectory', $source)
    } finally { $key.Dispose() }
    Write-Output "Local builds from $source will update $root on this PC."
    return
}
$cli = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'GitHub CLI\gh.exe'
if (!(Test-Path -LiteralPath $cli -PathType Leaf)) { throw 'Install the official GitHub CLI for Windows in Program Files.' }
$help = & $cli attestation verify --help
if ($LASTEXITCODE -or !($help -match 'source-digest')) {
    throw 'Update GitHub CLI to a version with attestation verification by source revision.'
}
& $cli api --hostname github.com 'repos/tuckthomas/accessrelay-studio/actions/workflows/build.yml' --silent
if ($LASTEXITCODE) { throw 'Sign into GitHub CLI for github.com and check Actions access.' }
$key = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey($settings)
try {
    $key.SetValue('Machine', [Environment]::MachineName)
    $key.DeleteValue('Channel', $false)
    $key.DeleteValue('SourceDirectory', $false)
    $key.SetValue('Paused', 0, [Microsoft.Win32.RegistryValueKind]::DWord)
    $key.SetValue('Directory', $root)
} finally { $key.Dispose() }
Write-Output "Development updates enabled for $root on this PC. Open Studio to check main."
