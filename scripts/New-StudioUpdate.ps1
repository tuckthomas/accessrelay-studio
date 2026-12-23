#Requires -Version 7.5
# Create a release from a fresh Windows publish. Never generate, export or replace a private key here.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Release,
    [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Build and sign Windows updates on the release machine.' }
$root = (Get-Item -LiteralPath $Release).FullName.TrimEnd('\')
$output = [IO.Path]::GetFullPath($OutputDirectory).TrimEnd('\')
if ((Test-Path -LiteralPath $output) -or $output.StartsWith("$root\", 'OrdinalIgnoreCase')) { throw 'Choose a fresh output folder outside the app.' }
$version = (Get-Item -LiteralPath (Join-Path $root 'AccessRelayStudio.dll')).VersionInfo.ProductVersion.Split('+')[0]
if ($version -cnotmatch '^\d+\.\d+\.\d+(-beta\.\d+)?$' -or
    (Get-Item -LiteralPath (Join-Path $root 'AccessRelayStudio.exe')).VersionInfo.ProductVersion.Split('+')[0] -cne $version) {
    throw 'The Windows host and desktop library must have the same release version.'
}
& (Join-Path $PSScriptRoot '../tools/desktop/Benchmarks/Test-Release.ps1') -Directory $root
$changeLog = Join-Path $PSScriptRoot 'change-log.mjs'
& node $changeLog check (Join-Path $root 'DesktopUi/change-log.json')
if ($LASTEXITCODE) { throw 'The Change Log is not ready for this version.' }
$name = 'AccessRelay Studio Windows Update 1'
if (![System.Security.Cryptography.CngKey]::Exists($name)) { throw 'Use the Windows account that holds the Studio update signing key.' }
$key = [System.Security.Cryptography.CngKey]::Open($name)
try {
    $format = Get-Content -LiteralPath (Join-Path $PSScriptRoot '../src/AccessRelayStudio/Updates/StudioRelease.cs') -Raw
    $public = [Convert]::ToBase64String($key.Export([System.Security.Cryptography.CngKeyBlobFormat]::EccPublicBlob))
    if (!$format.Contains('const string Key = "' + $public + '";')) { throw 'The signing key does not match this release channel.' }
    $null = [IO.Directory]::CreateDirectory($output)
    $archive = Join-Path $output 'AccessRelayStudio-win-x64.zip'
    & (Join-Path $PSScriptRoot 'New-StudioPayload.ps1') -Release $root -Archive $archive
    $size = (Get-Item -LiteralPath $archive).Length
    if ($size -gt 2GB) { throw 'The Studio update is too large.' }
    $sha = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
    $body = "AccessRelayStudio-win-x64-v1`n$version`n$size`n$sha`n"
    $signer = [System.Security.Cryptography.ECDsaCng]::new($key)
    try {
        $signature = $signer.SignData([Text.Encoding]::ASCII.GetBytes($body),
            [System.Security.Cryptography.HashAlgorithmName]::SHA256,
            [System.Security.Cryptography.DSASignatureFormat]::IeeeP1363FixedFieldConcatenation)
    } finally { $signer.Dispose() }
    $descriptor = Join-Path $output 'AccessRelayStudio-win-x64.update'
    [IO.File]::WriteAllText($descriptor, $body + [Convert]::ToBase64String($signature) + "`n", [Text.Encoding]::ASCII)
    $notes = Join-Path $output 'release-notes.md'
    & node $changeLog github $version $sha $notes
    if ($LASTEXITCODE) { throw 'Could not write the release notes.' }
    [pscustomobject]@{ Tag = "studio-v$version"; Archive = $archive; Descriptor = $descriptor; Notes = $notes; Bytes = $size; Sha256 = $sha }
} finally { $key.Dispose() }
