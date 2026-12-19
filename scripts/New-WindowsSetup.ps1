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
foreach ($item in 'InstalledPacks','TrainingResults','TrainingData','ControllerProfiles','NeuralVoice','Narration','CudaRuntime',
    'RemotePlay\GStreamer','WebCache','Fixtures','Diagnostics','Profiles','Preferences') {
    if (Test-Path -LiteralPath (Join-Path $source $item)) { throw 'Use a fresh publish, without installed add-ons, fixtures or user data.' }
}
foreach ($item in 'AccessRelayStudio.exe','AccessRelayStudio.dll','AccessRelayStudio.Runtime.dll','DesktopUi\index.html',
    'WebView2Loader.dll','Microsoft.WindowsAppRuntime.dll','Microsoft.UI.Xaml.dll','coreclr.dll','Mcp\AccessRelayStudio.Mcp.exe') {
    if (!(Test-Path -LiteralPath (Join-Path $source $item) -PathType Leaf)) { throw "Incomplete Windows release. Missing $item." }
}
$files = @(Get-ChildItem -LiteralPath $source -Force -Recurse)
if ($files | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }) { throw 'Do not package links.' }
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

$archive = Join-Path $output 'Studio.zip'
$zip = [IO.Compression.ZipFile]::Open($archive, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($file in $files | Where-Object { !$_.PSIsContainer } | Sort-Object FullName) {
        $relative = [IO.Path]::GetRelativePath($source, $file.FullName).Replace('\','/')
        if ($file.Extension -in '.pdb','.log','.key','.pfx','.user' -or
            $relative -in 'diagnostics-contact.txt','VirtualMicrophone/AccessRelay.VirtualMicUsbId.txt') { continue }
        $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $file.FullName, $relative,
            [IO.Compression.CompressionLevel]::Fastest)
    }
    foreach ($notice in 'LICENSE','THIRD-PARTY-NOTICES.md') {
        $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip,(Join-Path $repository $notice),"Notices/$notice")
    }
} finally { $zip.Dispose() }
$studioHash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
$project = Join-Path $repository 'tools\desktop\Setup\AccessRelayStudioSetup.csproj'
$build = Join-Path $cache ('build-' + [guid]::NewGuid().ToString('N'))
& dotnet build $project -c Release --nologo --artifacts-path $build -o "$build\installer" "-p:StudioHash=$studioHash" "-p:WebViewHash=$($hashes[$web])" "-p:VisualCppHash=$($hashes[$vc])" "-p:GStreamerHash=$($hashes[$gst])"
if ($LASTEXITCODE -ne 0) { throw 'Could not build Windows Setup.' }
Copy-Item -LiteralPath "$build\installer\AccessRelayStudioSetup.exe" -Destination $output
Copy-Item -LiteralPath "$build\installer\AccessRelayStudioSetup.exe.config" -Destination $output
Copy-Item -LiteralPath "$repository\docs\windows-setup.md" -Destination "$output\Readme.md"
Write-Output "Setup ready at $output\AccessRelayStudioSetup.exe"
