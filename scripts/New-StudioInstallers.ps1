#Requires -Version 7.5
# Turn a signed release pair (.zip and .update) into the EXE and MSI installers.
# The installers carry the exact files that Studio's updater delivers.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Package,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][string]$Prerequisites,
    # Quick compression for test builds.
    [switch]$Fast
)
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Build the installers on Windows.' }
$repository = Split-Path -Parent $PSScriptRoot
$installer = Join-Path $repository 'tools\desktop\Installer'
$output = [IO.Path]::GetFullPath($OutputDirectory).TrimEnd('\')
$cache = [IO.Path]::GetFullPath($Prerequisites).TrimEnd('\')
if (Test-Path -LiteralPath $output) { throw 'Choose a new output folder.' }
$iscc = Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'
if (!(Test-Path -LiteralPath $iscc)) { throw 'Install Inno Setup 6.5 or newer.' }
if (!$env:WIX -or !(Test-Path -LiteralPath (Join-Path $env:WIX 'bin\candle.exe'))) { throw 'Install WiX Toolset 3.14.' }

# Check the pair the way Studio does before packaging any of it.
$archive = Join-Path $Package 'AccessRelayStudio-win-x64.zip'
$lines = [IO.File]::ReadAllText((Join-Path $Package 'AccessRelayStudio-win-x64.update')).Split("`n")
$format = Get-Content -LiteralPath (Join-Path $repository 'src/AccessRelayStudio/Updates/StudioRelease.cs') -Raw
if ($format -notmatch 'const string Key = "([A-Za-z0-9+/=]+)"') { throw 'The update public key was not found.' }
$key = [Security.Cryptography.CngKey]::Import([Convert]::FromBase64String($Matches[1]), [Security.Cryptography.CngKeyBlobFormat]::EccPublicBlob)
$verifier = [Security.Cryptography.ECDsaCng]::new($key)
try {
    if ($lines.Count -ne 6 -or $lines[0] -cne 'AccessRelayStudio-win-x64-v1' -or
        !$verifier.VerifyData([Text.Encoding]::ASCII.GetBytes(($lines[0..3] -join "`n") + "`n"), [Convert]::FromBase64String($lines[4]),
            [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.DSASignatureFormat]::IeeeP1363FixedFieldConcatenation)) {
        throw 'The release signature is invalid.'
    }
} finally { $verifier.Dispose(); $key.Dispose() }
if ((Get-Item -LiteralPath $archive).Length -ne [long]$lines[2] -or
    (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $lines[3]) { throw 'The ZIP does not match its signed description.' }
$version = $lines[1]
if ($version -cnotmatch '^(\d+)\.(\d+)\.(\d+)(?:-beta\.(\d+))?$') { throw 'Unexpected Studio version.' }
$major, $minor, $patch = [int]$Matches[1], [int]$Matches[2], [int]$Matches[3]
# MSI compares three numbers only. Fold the beta into the third, with the stable build last.
$beta = if ($Matches[4]) { [int]$Matches[4] } else { 999 }
if ($major -gt 255 -or $minor -gt 255 -or $patch -gt 64 -or ($Matches[4] -and $beta -gt 998)) { throw 'This version does not fit in an MSI.' }
$msiVersion = "$major.$minor.$($patch * 1000 + $beta)"

$work = Join-Path $output 'work'
$payload = Join-Path $work 'payload'
$null = [IO.Directory]::CreateDirectory($payload)
$null = [IO.Directory]::CreateDirectory($cache)
[IO.Compression.ZipFile]::ExtractToDirectory($archive, $payload)
# User data, a private USB identity or downloaded models can share these three folders.
Get-ChildItem -LiteralPath $payload -Directory | Where-Object Name -notin 'VirtualMicrophone','DialogueSeparation','RemotePlay' |
    ForEach-Object { "Type: filesandordirs; Name: ""{app}\$($_.Name)""" } | Set-Content -LiteralPath (Join-Path $work 'cleanup.iss')

foreach ($item in @(
    @{ Name = 'vc_redist.x64.exe'; Url = 'https://aka.ms/vc14/vc_redist.x64.exe' },
    @{ Name = 'MicrosoftEdgeWebview2Setup.exe'; Url = 'https://go.microsoft.com/fwlink/p/?LinkId=2124703' }
)) {
    $file = Join-Path $cache $item.Name
    if (!(Test-Path -LiteralPath $file)) {
        & curl.exe --fail --proto '=https' --proto-redir '=https' --location --retry 3 --silent --show-error --output "$file.download" $item.Url
        if ($LASTEXITCODE) { throw "Could not download $($item.Name)." }
        Move-Item -LiteralPath "$file.download" -Destination $file
    }
    $signature = Get-AuthenticodeSignature -LiteralPath $file
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch '(^|, )CN=Microsoft Corporation(,|$)') {
        throw "Invalid Microsoft signature for $($item.Name)."
    }
}
# Install-XboxRemotePlay.ps1 owns the pinned GStreamer release.
$media = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'Install-XboxRemotePlay.ps1') -Raw
if ($media -notmatch "package = '([^']+\.msi)'") { throw 'The GStreamer package is not pinned.' }
$mediaName = $Matches[1]
if ($media -notmatch 'uri = "(https://[^"]+/)\$package"') { throw 'The GStreamer address was not found.' }
$mediaUrl = $Matches[1] + $mediaName
if ($media -notmatch "expected = '([0-9a-f]{64})'") { throw 'The GStreamer checksum was not found.' }
$mediaHash = $Matches[1]

$name = 'AccessRelayStudio-Setup-win-x64'
$compression = if ($Fast) { 'zip/1' } else { 'lzma2/max' }
& $iscc /Qp "/DVersion=$version" "/DFileVersion=$major.$minor.$patch.$beta" "/DPayload=$payload" "/DPrerequisites=$cache" `
    "/DCleanup=$work\cleanup.iss" "/DRepository=$repository" "/DCompression=$compression" "/DOutput=$output" "/DBaseName=$name" `
    "/DMediaUrl=$mediaUrl" "/DMediaHash=$mediaHash" (Join-Path $installer 'Studio.iss')
if ($LASTEXITCODE) { throw 'Could not build the EXE installer.' }

$license = Join-Path $work 'license.rtf'
$text = (Get-Content -LiteralPath (Join-Path $repository 'LICENSE') -Raw) -replace '([\\{}])', '\$1' -replace '\r?\n', "\par`n"
Set-Content -LiteralPath $license -Value "{\rtf1\ansi\deff0{\fonttbl{\f0 Segoe UI;}}\fs18 $text}" -Encoding ascii
& (Join-Path $env:WIX 'bin\candle.exe') -nologo -arch x64 -ext WixUtilExtension "-dVersion=$version" "-dMsiVersion=$msiVersion" `
    "-dSetup=$output\$name.exe" "-dRepository=$repository" "-dLicense=$license" -out "$work\Studio.wixobj" (Join-Path $installer 'Studio.wxs')
if ($LASTEXITCODE) { throw 'Could not compile the MSI installer.' }
& (Join-Path $env:WIX 'bin\light.exe') -nologo -spdb -ext WixUtilExtension -ext WixUIExtension -cultures:en-us `
    -out "$output\$name.msi" "$work\Studio.wixobj"
if ($LASTEXITCODE) { throw 'Could not build the MSI installer.' }
Remove-Item -LiteralPath $work -Recurse
Get-Item -LiteralPath "$output\$name.exe", "$output\$name.msi" | Select-Object Name, Length
