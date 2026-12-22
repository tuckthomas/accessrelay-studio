#Requires -Version 7.5
# Build optional offline packs. This script never runs as part of Studio startup or setup.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][string]$Cache,
    [switch]$IncludeSavedVoices,
    [switch]$Download
)
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Build the Windows x64 voice worker on Windows.' }
$root = Split-Path -Parent $PSScriptRoot
$output = [IO.Path]::GetFullPath($OutputDirectory).TrimEnd('\')
$cachePath = [IO.Path]::GetFullPath($Cache).TrimEnd('\')
if ((Test-Path -LiteralPath $output) -or $output -eq $cachePath -or $cachePath.StartsWith("$output\", 'OrdinalIgnoreCase')) {
    throw 'Choose a new output directory and a separate download cache.'
}
$null = [IO.Directory]::CreateDirectory($cachePath)
function Get-VerifiedAsset([string]$Name, [string]$Url, [string]$Hash) {
    $file = Join-Path $cachePath $Name
    if (!(Test-Path -LiteralPath $file -PathType Leaf)) {
        if (!$Download) { throw "Missing $Name. Supply the cached file or use -Download." }
        $temp = Join-Path $cachePath ([guid]::NewGuid().ToString('N') + '.part')
        try {
            & curl.exe --fail --proto '=https' --proto-redir '=https' --location --retry 2 --silent --show-error --output $temp $Url
            if ($LASTEXITCODE -or (Get-FileHash -LiteralPath $temp).Hash -ne $Hash) { throw "Could not verify $Name." }
            [IO.File]::Move($temp, $file)
        } finally { if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Force } }
    }
    if ((Get-FileHash -LiteralPath $file).Hash -ne $Hash) { throw "SHA-256 mismatch for $Name." }
    return $file
}
function Copy-RuntimeFile([string]$Package, [string]$Entry, [string]$Destination) {
    $archive = [IO.Compression.ZipFile]::OpenRead($Package)
    try {
        $item = $archive.GetEntry($Entry)
        if (!$item) { throw "Missing $Entry." }
        [IO.Compression.ZipFileExtensions]::ExtractToFile($item, (Join-Path $Destination $item.Name))
    } finally { $archive.Dispose() }
}
function Expand-Model([string]$Archive, [string]$Model, [string[]]$Files, [string]$Destination) {
    $null = [IO.Directory]::CreateDirectory($Destination)
    $entries = $Files | ForEach-Object { "$Model/$_" }
    & tar.exe -xjf $Archive -C $Destination --strip-components 1 @entries
    if ($LASTEXITCODE) { throw "Could not unpack $Model." }
    foreach ($name in $Files) {
        if (!(Test-Path -LiteralPath (Join-Path $Destination $name) -PathType Leaf)) { throw "Missing $name in $Model." }
    }
}

$nuget = 'https://api.nuget.org/v3-flatcontainer'
$modelUrl = 'https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models'
$raw = 'https://raw.githubusercontent.com'
$managed = 'org.k2fsa.sherpa.onnx'
$native = 'org.k2fsa.sherpa.onnx.runtime.win-x64'
$kitten = 'kitten-nano-en-v0_8-fp32'
$pocket = 'sherpa-onnx-pocket-tts-int8-2026-01-26'
$binding = Get-VerifiedAsset "$managed.2.0.4.nupkg" "$nuget/$managed/2.0.4/$managed.2.0.4.nupkg" '899D99B2D6DAC47490771872C9317238077FD2A931B2DF705D82620EE820687D'
$runtime = Get-VerifiedAsset "$native.2.0.4.nupkg" "$nuget/$native/2.0.4/$native.2.0.4.nupkg" '0BE6EC94FF038281433A58A7F88D28F44EFD33F6B2E7D72D2200E02DF3F7D40D'
$stockModel = Get-VerifiedAsset "$kitten.tar.bz2" "$modelUrl/$kitten.tar.bz2" '16092117BFE591DDCD58D078E1454603B8E1CAEA46F85653B2C2EFAE76BD883E'
$lexicon = Get-VerifiedAsset 'lexicon-en-us.txt' "$modelUrl/lexicon-en-us.txt" '8B67AE549A465EEE78F92ECB74644AD90C3C58CE65F19C68BAF85878A10EF73A'
if ($IncludeSavedVoices) {
    $savedModel = Get-VerifiedAsset 'pocket.tar.bz2' "$modelUrl/$pocket.tar.bz2" 'F4DA7C7BD465F7B91E89191487FE90504396A51D6F0BCF94D0787633E2657293'
}
$licenses = @(
    Get-VerifiedAsset 'cmudict.LICENSE.txt' "$raw/cmusphinx/cmudict/74790861f652b15e4ac49015a90074ad62a27690/LICENSE" 'BD4CE8E44170A5F9F481310CA85C51DE3C4F851A65E679B40E603B143BD3542A'
    Get-VerifiedAsset 'sherpa-onnx.LICENSE.txt' "$raw/k2-fsa/sherpa-onnx/4d40f91e0ddedf4bc7937aee5a2ca5862785a745/LICENSE" 'CFC7749B96F63BD31C3C42B5C471BF756814053E847C10F3EB003417BC523D30'
    Get-VerifiedAsset 'onnxruntime.LICENSE.txt' "$raw/microsoft/onnxruntime/v1.28.2/LICENSE" '2F07C72751AED99790B8A4869CF2311DF85A860B22DED05FA22803587A48922C'
    Get-VerifiedAsset 'onnxruntime.ThirdPartyNotices.txt' "$raw/microsoft/onnxruntime/v1.28.2/ThirdPartyNotices.txt" '0E07B95F3A8D6230037707C5C4A2B554D12C4CB67369669AC255635528FFCEE2'
)

# A new build directory prevents stale .deps.json files during trimmed publishes.
$stage = Join-Path $cachePath ('studio-narration-' + [guid]::NewGuid().ToString('N'))
$libs = Join-Path $stage 'libs'
$build = Join-Path $stage 'build'
$pack = Join-Path $stage 'stock\Narration'
$addon = Join-Path $stage 'saved\Narration'
$null = [IO.Directory]::CreateDirectory($libs)
try {
    Copy-RuntimeFile $binding 'lib/net10.0/sherpa-onnx.dll' $libs
    foreach ($name in 'sherpa-onnx-c-api.dll','onnxruntime.dll') {
        Copy-RuntimeFile $runtime "runtimes/win-x64/native/$name" $libs
    }
    $project = Join-Path $root 'tools\desktop\NarrationHost\AccessRelay.NarrationHost.csproj'
    & dotnet publish $project -c Release --artifacts-path $build -o $pack "-p:SherpaDirectory=$libs" --nologo
    if ($LASTEXITCODE) { throw 'The optional narration worker did not publish.' }
    $notices = [IO.Directory]::CreateDirectory((Join-Path $pack 'Notices')).FullName
    Copy-Item -LiteralPath $licenses -Destination $notices
    Copy-Item -LiteralPath "$root\LICENSE" -Destination "$notices\AccessRelay-LICENSE.txt"
    Copy-Item -LiteralPath "$root\docs\voice\narration.md" -Destination $pack
    $assets = Get-Content -LiteralPath "$build\obj\AccessRelay.NarrationHost\project.assets.json" -Raw | ConvertFrom-Json -AsHashtable
    $config = Get-Content -LiteralPath "$pack\AccessRelay.NarrationHost.runtimeconfig.json" -Raw | ConvertFrom-Json
    $version = ($config.runtimeOptions.includedFrameworks | Where-Object name -EQ 'Microsoft.NETCore.App').version
    $dotnet = Join-Path $assets.project.restore.packagesPath "microsoft.netcore.app.runtime.win-x64\$version"
    foreach ($name in 'LICENSE.TXT','THIRD-PARTY-NOTICES.TXT') {
        Copy-Item -LiteralPath (Join-Path $dotnet $name) -Destination "$notices\dotnet.$name"
    }
    Expand-Model $stockModel $kitten @('model.fp32.onnx','tokens.txt','voices.bin','LICENSE','README.md') "$pack\English"
    Copy-Item -LiteralPath $lexicon -Destination "$pack\English"
    if ($IncludeSavedVoices) {
        Expand-Model $savedModel $pocket @('decoder.int8.onnx','encoder.onnx','lm_flow.int8.onnx','lm_main.int8.onnx',
            'text_conditioner.onnx','token_scores.json','vocab.json','LICENSE','README.md') "$addon\Profiles"
        Copy-Item -LiteralPath "$root\docs\voice\narration.md" -Destination "$addon\Profiles\narration.md"
    }
    $null = [IO.Directory]::CreateDirectory($output)
    [IO.Compression.ZipFile]::CreateFromDirectory($pack, "$output\Narration-English-x64.zip", 'Optimal', $true)
    if ($IncludeSavedVoices) {
        [IO.Compression.ZipFile]::CreateFromDirectory($addon, "$output\Narration-SavedVoices-x64.zip", 'Optimal', $true)
    }
    Get-ChildItem -LiteralPath $output -Filter '*.zip' -File | ForEach-Object {
        "$((Get-FileHash -LiteralPath $_.FullName).Hash)  $($_.Name)"
    } | Set-Content -LiteralPath "$output\SHA256SUMS.txt" -Encoding ascii
    Write-Output "Optional voice packs ready in $output"
} finally {
    $actual = (Resolve-Path -LiteralPath $stage).ProviderPath
    if ($actual -eq $stage -and (Split-Path $actual -Parent) -eq $cachePath -and
        (Split-Path $actual -Leaf) -match '^studio-narration-[0-9a-f]{32}$' -and
        !((Get-Item -LiteralPath $actual).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $actual -Recurse -Force
    }
}
