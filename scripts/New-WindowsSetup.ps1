#Requires -Version 7.5
# Package a fresh Release publish, never the Studio directory in use.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Release,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][string]$Prerequisites,
    [switch]$DownloadPrerequisites
)
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Build the Windows setup on Windows so the Microsoft signatures can be checked.' }
$source = (Get-Item -LiteralPath $Release).FullName.TrimEnd('\')
$output = [IO.Path]::GetFullPath($OutputDirectory).TrimEnd('\')
$cache = [IO.Path]::GetFullPath($Prerequisites).TrimEnd('\')
$repository = Split-Path -Parent $PSScriptRoot
if ((Test-Path -LiteralPath $output) -or $output.StartsWith("$source\", 'OrdinalIgnoreCase') -or
    $cache.StartsWith("$source\", 'OrdinalIgnoreCase') -or $cache -eq $source -or $cache -eq $output -or
    $cache.StartsWith("$output\", 'OrdinalIgnoreCase')) { throw 'Choose separate paths and a new output folder.' }
$web = 'MicrosoftEdgeWebView2RuntimeInstallerX64.exe'
$vc = 'vc_redist.x64.exe'
$gst = 'gstreamer-1.0-msvc-x86_64-1.26.10.msi'
$urls = @{
    $web = 'https://go.microsoft.com/fwlink/p/?LinkId=2124701'
    $vc = 'https://aka.ms/vc14/vc_redist.x64.exe'
    $gst = "https://gstreamer.freedesktop.org/data/pkg/windows/1.26.10/msvc/$gst"
}
$null = [IO.Directory]::CreateDirectory($cache)
$null = [IO.Directory]::CreateDirectory($output)
$archive = Join-Path $output 'Studio.zip'
& (Join-Path $PSScriptRoot 'New-StudioPayload.ps1') -Release $source -Archive $archive
$studioHash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
$hashes = @{}
foreach ($name in $web,$vc,$gst) {
    $file = Join-Path $cache $name
    if (!(Test-Path -LiteralPath $file) -and $DownloadPrerequisites) {
        $temporary = Join-Path $cache ([guid]::NewGuid().ToString('N') + '.download')
        & curl.exe --fail --proto '=https' --proto-redir '=https' --location --retry 2 --silent --show-error --output $temporary $urls[$name]
        if ($LASTEXITCODE) { throw "Could not download $name." }
        [IO.File]::Move($temporary, $file)
    }
    if (!(Test-Path -LiteralPath $file -PathType Leaf)) { throw "Provide $name in the prerequisites folder or use -DownloadPrerequisites." }
    $target = Join-Path $output $name
    Copy-Item -LiteralPath $file -Destination $target
    $hashes[$name] = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash
    if ($name -eq $gst) {
        if ($hashes[$name] -ne 'a863bf3faa49e9f33bd3cc42967b473482d4dc98655ed95cba1ac59f26fb0cfb') {
            throw 'The GStreamer package did not match the pinned release.'
        }
    } else {
        $signature = Get-AuthenticodeSignature -LiteralPath $target
        if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch '(^|, )CN=Microsoft Corporation(,|$)') {
            throw "Invalid Microsoft signature for $name."
        }
    }
}

$project = Join-Path $repository 'tools\desktop\Setup\AccessRelayStudioSetup.csproj'
$build = Join-Path $cache ('build-' + [guid]::NewGuid().ToString('N'))
& dotnet build $project -c Release --nologo --artifacts-path $build -o "$build\installer" "-p:StudioHash=$studioHash" "-p:WebViewHash=$($hashes[$web])" "-p:VisualCppHash=$($hashes[$vc])" "-p:GStreamerHash=$($hashes[$gst])"
if ($LASTEXITCODE -ne 0) { throw 'Could not build Windows Setup.' }
Copy-Item -LiteralPath "$build\installer\AccessRelayStudioSetup.exe" -Destination $output
Copy-Item -LiteralPath "$build\installer\AccessRelayStudioSetup.exe.config" -Destination $output
Copy-Item -LiteralPath "$repository\docs\setup\windows-setup.md" -Destination "$output\Readme.md"
Write-Output "Setup ready at $output\AccessRelayStudioSetup.exe"
