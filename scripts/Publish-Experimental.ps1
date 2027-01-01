#Requires -Version 7.5
[CmdletBinding(DefaultParameterSetName='Publish')]
param(
    [Parameter(ParameterSetName='Preflight', Mandatory)][switch]$Preflight,
    [Parameter(ParameterSetName='Guard', Mandatory)][switch]$GuardOnly,
    [Parameter(ParameterSetName='Guard', Mandatory)][string]$BuildOutput,
    [Parameter(ParameterSetName='Guard', Mandatory)][string]$PublishOutput,
    [Parameter(ParameterSetName='Guard', Mandatory)][string]$MediaOutput
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'StudioLocal.ps1')
$source = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$project = Join-Path $source 'src\AccessRelayStudio'
$root = Join-Path $source 'artifacts\Experimental'
$work = Join-Path $root 'staging'
$stage = Join-Path $work 'App'
$live = Join-Path $root 'App'
$old = Join-Path $root 'previous'
$cache = Join-Path $root 'cache'
$lock = Join-Path $root 'publish.lock'
$marker = Join-Path $work '.studio-experimental'
$media = Join-Path $work 'media'
$enrollment = Get-StudioLocalEnrollment
if (!$IsWindows -or [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64') {
    throw 'Experimental Studio requires x64 Windows.'
}
if ($enrollment -and (!$enrollment.Source -or $source -eq (Resolve-StudioPath $enrollment.Source))) {
    throw 'Use a separate checkout for Experimental. This checkout delivers Stable.'
}
foreach ($path in $source,$root,$work,$marker,$stage,$media,$live,$old,$cache,(Join-Path $root 'Data'),$lock) {
    if ((Resolve-StudioPath $path) -ne $path) { throw "Unexpected redirection at $path." }
    if ($enrollment -and $path -ne $source) {
        $stable = [IO.Path]::TrimEndingDirectorySeparator((Resolve-StudioPath $enrollment.Install))
        if ($path -eq $stable -or $path.StartsWith($stable + '\', [StringComparison]::OrdinalIgnoreCase) -or
            $stable.StartsWith($path + '\', [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Experimental and Stable installation paths must be disjoint.'
        }
    }
}
if ($GuardOnly) {
    $output = [IO.Path]::TrimEndingDirectorySeparator((Resolve-StudioPath $BuildOutput))
    if ($env:STUDIO_EXPERIMENTAL_STAGE -ne $work -or ![IO.File]::Exists($marker) -or
        !$output.StartsWith($work + '\obj\', [StringComparison]::OrdinalIgnoreCase) -or
        [IO.Path]::TrimEndingDirectorySeparator((Resolve-StudioPath $MediaOutput)) -ne $media -or
        [IO.Path]::TrimEndingDirectorySeparator((Resolve-StudioPath $PublishOutput)) -ne $stage) {
        throw 'Use scripts/Publish-Experimental.ps1 to build this channel.'
    }
    return
}

# Windows ONNX Runtime is loaded by Studio. Sherpa brings a separate CPU runtime
# for isolated speaker jobs. Keep these pins aligned with the native ABI checks.
$ort = '1.31.1'
$sherpa = '2.0.4'
$driver = @('usbip.exe','usbip2_ude.cat','usbip2_ude.sys','usbip2_ude.inf','libusbip.dll','resources.dll','devnode.exe')
$models = @('DialogueSeparation\mrx.int8.onnx','SpeakerDetection\embedding.onnx','SpeakerDetection\segmentation.onnx')
$studioProject = [xml][IO.File]::ReadAllText((Join-Path $project 'AccessRelayStudio.csproj'))
$version = $studioProject.SelectSingleNode('/Project/PropertyGroup/Version').InnerText

function Assert-ExperimentalFile([string]$Directory, [string]$Relative, [long]$Minimum = 1) {
    $path = [IO.Path]::GetFullPath((Join-Path $Directory $Relative))
    if ((Resolve-StudioPath $path) -ne $path -or ![IO.File]::Exists($path) -or
        [IO.FileInfo]::new($path).Length -lt $Minimum) {
        throw "Missing, redirected or incomplete Experimental file $path."
    }
}

function Assert-ExperimentalInputs {
    # Only source files, metadata and small manifests. No toolchain, restore,
    # model hashing, process inspection or directory creation in -Preflight.
    foreach ($relative in 'Cargo.toml','Cargo.lock','transport\Cargo.toml','src\lib.rs','src\abi.rs',
        'src\bin\accessrelay_speech_host.rs','src\speech\host\mod.rs','src\captions\host\mod.rs',
        'src\speech\host\narration.rs','src\captions\host\sherpa.rs','src\vision\model\ort.rs') {
        Assert-ExperimentalFile (Join-Path $project 'RemotePlay\MediaEngine') $relative
    }
    foreach ($relative in 'Input\SDL\SDL3.dll','Input\SDL\SDL3-LICENSE.txt','Audio\VirtualMicHost\Cargo.toml',
        'Audio\VirtualMicHost\Cargo.lock','Audio\VirtualMicHost\src\main.rs','Audio\VirtualMicHost\src\xbox360.rs',
        'ControllerIsolation\Package\HidHide_1.5.230_x64.exe','ControllerIsolation\Package\HidHide-LICENSE.txt',
        'ControllerIsolation\HidHide\x64\HidHideCLI.exe','Assets\Lua-LICENSE.txt','Assets\XalNode-LICENSE.txt',
        'Assets\XboxPlayer-LICENSE.txt','Audio\DialogueSeparation\MRX.LICENSE.txt','DesktopUi\pnpm-lock.yaml',
        'DesktopUi\public\preferences.html','Viewer\pnpm-lock.yaml','Viewer\viewer.js') {
        Assert-ExperimentalFile $project $relative
    }
    foreach ($name in $driver) { Assert-ExperimentalFile $project "Audio\VirtualMicDriver\Package\$name" }
    foreach ($name in $models) { Assert-ExperimentalFile $project "Audio\$name" 1MB }
    foreach ($relative in 'LICENSE','THIRD-PARTY-NOTICES.md','RUST-NOTICES.txt','tools\desktop\VoiceTraining\studio_voice.py',
        'tools\desktop\SpeakerHost\Notices\3D-Speaker.LICENSE.txt','tools\desktop\SpeakerHost\Notices\pyannote-segmentation.LICENSE.txt',
        'tools\desktop\SpeakerHost\Notices\sherpa-onnx.LICENSE.txt','tools\desktop\SpeakerHost\Notices\onnxruntime.LICENSE.txt',
        'tools\desktop\SpeakerHost\Notices\onnxruntime.ThirdPartyNotices.txt') {
        Assert-ExperimentalFile $source $relative
    }
    $runtime = [xml][IO.File]::ReadAllText((Join-Path $source 'src\AccessRelayStudio.Runtime\AccessRelayStudio.Runtime.csproj'))
    $speaker = [xml][IO.File]::ReadAllText((Join-Path $source 'tools\desktop\SpeakerHost\AccessRelay.SpeakerHost.csproj'))
    if (!$version -or
        $studioProject.SelectSingleNode("//PackageReference[@Include='Microsoft.ML.OnnxRuntime.Gpu.Windows']").Version -ne $ort -or
        $runtime.SelectSingleNode("//PackageReference[@Include='Microsoft.ML.OnnxRuntime.Managed']").Version -ne $ort -or
        $speaker.SelectSingleNode("//PackageReference[@Include='org.k2fsa.sherpa.onnx']").Version -ne $sherpa) {
        throw 'The Studio, ONNX Runtime or Sherpa package version does not match the Experimental engine.'
    }
    $engine = Join-Path $project 'RemotePlay\MediaEngine'
    foreach ($file in (Join-Path $project 'Audio\VirtualMicHost\src\main.rs'),(Join-Path $engine 'src\audio\virtual_mic.rs')) {
        $protocol = [IO.File]::ReadAllText($file)
        if (!$protocol.Contains('"ACCESSRELAY_MIC_PROTOCOL"') -or !$protocol.Contains('"READY V2"')) {
            throw 'Experimental requires the matching V2 virtual microphone writer and helper.'
        }
    }
    foreach ($relative in 'src\speech\host\narration.rs','src\captions\host\sherpa.rs') {
        if (![IO.File]::ReadAllText((Join-Path $engine $relative)).Contains('b"' + $sherpa + '"')) {
            throw "Sherpa ABI version mismatch in $relative."
        }
    }
    $cargo = [IO.File]::ReadAllText((Join-Path $engine 'Cargo.toml'))
    $rust = [regex]::Match([IO.File]::ReadAllText((Join-Path $engine 'src\abi.rs')), 'AR_MEDIA_ABI_VERSION:\s*u32\s*=\s*(\d+)')
    $managed = [regex]::Match([IO.File]::ReadAllText((Join-Path $project 'RemotePlay\RustMediaEngineNative.cs')), 'const uint AbiVersion\s*=\s*(\d+)')
    if (!$rust.Success -or !$managed.Success -or $rust.Groups[1].Value -ne $managed.Groups[1].Value -or
        $cargo -notmatch '(?m)^ort-sys\s*=.*"api-31".*"disable-linking"' -or
        $cargo -notmatch '(?m)^required-features\s*=\s*\["experimental-speech-host"\]' -or
        ![IO.File]::ReadAllText((Join-Path $engine 'src\vision\model\ort.rs')).Contains('c"' + $ort + '"')) {
        throw 'Experimental media ABI, ONNX API or isolated host feature declarations disagree.'
    }
}

Assert-ExperimentalInputs
if ($Preflight) {
    Write-Host "Experimental $version source inputs and declarations are present. Toolchains and generated binaries were not checked."
    Write-Host 'The virtual microphone needs an independently configured identity in the installed Experimental app.'
    return
}

function Assert-ExperimentalIdle {
    $names = @('AccessRelayStudio','accessrelay_speech_host','AccessRelay.VirtualMicHost','AccessRelay.VirtualXboxHost',
        'AccessRelay.SpeakerHost','AccessRelay.VoiceHost','AccessRelay.NarrationHost','AccessRelayStudio.Mcp',
        'PlaySignal.MeanVC2Host','PlaySignal.MioCodecHost')
    foreach ($process in Get-Process -Name $names -ErrorAction SilentlyContinue) {
        if ($process.ProcessName -eq 'AccessRelayStudio' -or !$process.Path -or
            $process.Path.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Close Studio and its active Experimental helpers before publishing. No process was stopped.'
        }
    }
}

function Assert-ExperimentalIdentity([string]$Path) {
    foreach ($file in 'AccessRelayStudio.exe','AccessRelayStudio.dll') { Assert-ExperimentalFile $Path $file }
    if ([Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $Path 'AccessRelayStudio.dll')).ProductName -ne 'AccessRelay Studio Experimental') {
        throw 'Refusing to replace or remove a package from another channel.'
    }
}

function Assert-ExperimentalMatch([string]$Built, [string]$Packaged) {
    if (![IO.File]::Exists($Built) -or (Resolve-StudioPath $Built) -ne $Built -or
        ![IO.File]::Exists($Packaged) -or (Resolve-StudioPath $Packaged) -ne $Packaged -or
        (Get-StudioFileHash $Built) -cne (Get-StudioFileHash $Packaged)) {
        throw "The installed file does not match its selected build or package. Check $Packaged."
    }
}

function Assert-ExperimentalPackage([string]$Path) {
    Assert-ExperimentalIdentity $Path
    $product = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $Path 'AccessRelayStudio.dll'))
    if ($product.ProductVersion.Split('+')[0] -cne $version) { throw 'Experimental Studio version mismatch.' }
    foreach ($relative in 'AccessRelayStudio.Runtime.dll','AccessRelayStudio.Engine.dll','AccessRelayStudio.Application.dll',
        'AccessRelay.MediaEngine.dll','accessrelay_speech_host.exe','DesktopUi\index.html','DesktopUi\preferences.html',
        'Scene\Viewer\viewer.bundle.js','SDL3.dll','Assets\SDL3-LICENSE.txt','coreclr.dll','WebView2Loader.dll',
        'Microsoft.UI.Xaml.dll','Microsoft.WindowsAppRuntime.dll','Mcp\AccessRelayStudio.Mcp.exe','e_sqlite3.dll',
        'Microsoft.ML.OnnxRuntime.dll','onnxruntime.dll','onnxruntime_providers_shared.dll','onnxruntime_providers_cuda.dll',
        'Notices\LICENSE','Notices\THIRD-PARTY-NOTICES.md','Notices\RUST-NOTICES.txt','Notices\XalNode-LICENSE.txt','Notices\Lua-LICENSE.txt',
        'Notices\XboxPlayer-LICENSE.txt','DesktopUi\THIRD-PARTY-NOTICES.txt','Scene\Viewer\THIRD-PARTY-NOTICES.md',
        'ControllerIsolation\Package\HidHide_1.5.230_x64.exe','ControllerIsolation\Package\HidHide-LICENSE.txt',
        'ControllerIsolation\HidHide\x64\HidHideCLI.exe','Assets\DialogueSeparation\MRX.LICENSE.txt','Assets\DialogueSeparation\README.md',
        'Assets\DialogueSeparation\ONNX-RUNTIME-LICENSE.txt','Assets\DialogueSeparation\ONNX-RUNTIME-NOTICES.txt',
        'Assets\SpeakerDetection\README.md','SpeakerHost\AccessRelay.SpeakerHost.exe','SpeakerHost\sherpa-onnx-c-api.dll',
        'SpeakerHost\onnxruntime.dll','SpeakerHost\Notices\3D-Speaker.LICENSE.txt','SpeakerHost\Notices\pyannote-segmentation.LICENSE.txt',
        'SpeakerHost\Notices\sherpa-onnx.LICENSE.txt','SpeakerHost\Notices\onnxruntime.LICENSE.txt','SpeakerHost\Notices\onnxruntime.ThirdPartyNotices.txt',
        'VoiceTraining\studio_voice.py','VoiceTraining\requirements-windows.txt','VoiceTraining\RVC.LICENSE.txt',
        'VirtualController\AccessRelay.VirtualXboxHost.exe','VirtualMicrophone\AccessRelay.VirtualMicHost.exe',
        'VirtualMicrophone\PlaySignal.VirtualMicHost.LICENSE.txt','VirtualMicrophone\usbip-audio.LICENSE.txt',
        'VirtualMicrophone\windows-rs.LICENSE.txt','VirtualController\ViGEmBus.LICENSE.txt') {
        Assert-ExperimentalFile $Path $relative
    }
    foreach ($name in 'AccessRelayUpdater.exe','AccessRelay.VoiceHost.exe','access_relay_media_engine.dll','RemotePlay\MediaEngine\AccessRelay.MediaEngine.dll') {
        if ([IO.File]::Exists((Join-Path $Path $name))) { throw "Unexpected component in Experimental staging: $name." }
    }
    foreach ($name in $models) {
        Assert-ExperimentalMatch (Join-Path $project "Audio\$name") (Join-Path $Path "Assets\$name")
    }
    foreach ($name in $driver) {
        Assert-ExperimentalMatch (Join-Path $project "Audio\VirtualMicDriver\Package\$name") (Join-Path $Path "VirtualMicrophone\$name")
    }
    $release = 'x86_64-pc-windows-msvc\release'
    Assert-ExperimentalMatch (Join-Path $media "$release\access_relay_media_engine.dll") (Join-Path $Path 'AccessRelay.MediaEngine.dll')
    Assert-ExperimentalMatch (Join-Path $media "$release\accessrelay_speech_host.exe") (Join-Path $Path 'accessrelay_speech_host.exe')
    Assert-ExperimentalMatch (Join-Path $work "devices\$release\playsignal-virtual-mic-host.exe") (Join-Path $Path 'VirtualMicrophone\AccessRelay.VirtualMicHost.exe')
    Assert-ExperimentalMatch (Join-Path $work "devices\$release\accessrelay-virtual-xbox-host.exe") (Join-Path $Path 'VirtualController\AccessRelay.VirtualXboxHost.exe')
    Assert-ExperimentalMatch (Join-Path $project 'Input\SDL\SDL3.dll') (Join-Path $Path 'SDL3.dll')
    $gpu = Join-Path $env:NUGET_PACKAGES "microsoft.ml.onnxruntime.gpu.windows\$ort\runtimes\win-x64\native"
    foreach ($name in 'onnxruntime.dll','onnxruntime_providers_shared.dll','onnxruntime_providers_cuda.dll') {
        Assert-ExperimentalMatch (Join-Path $gpu $name) (Join-Path $Path $name)
    }
    $cpu = Join-Path $env:NUGET_PACKAGES "org.k2fsa.sherpa.onnx.runtime.win-x64\$sherpa"
    $package = Join-Path $cpu "org.k2fsa.sherpa.onnx.runtime.win-x64.$sherpa.nupkg"
    # Same CPU package as Publish-NarrationPack.ps1.
    if ((Get-StudioFileHash $package) -cne '0BE6EC94FF038281433A58A7F88D28F44EFD33F6B2E7D72D2200E02DF3F7D40D') {
        throw 'Unexpected Sherpa CPU runtime package.'
    }
    foreach ($name in 'onnxruntime.dll','sherpa-onnx-c-api.dll') {
        Assert-ExperimentalMatch (Join-Path $cpu "runtimes\win-x64\native\$name") (Join-Path $Path "SpeakerHost\$name")
    }
    $uiFiles = @{}
    foreach ($file in [IO.Directory]::EnumerateFiles((Join-Path $Path 'DesktopUi'), '*', [IO.SearchOption]::AllDirectories)) {
        $uiFiles[[IO.Path]::GetRelativePath($Path,$file)] = $true
    }
    Assert-StudioInterface $Path $uiFiles
}

# Optional installs and a few legacy tools still use app-relative paths.
# Everything else a person configures belongs to the sibling Data directory.
# Move only local Experimental entries, without reading identity or profile data.
$retain = @('NeuralVoice','Narration','CudaRuntime','CaptureModels','DialogueSeparation','RemotePlay\GStreamer',
    'TrainingPython','TrainingData','TrainingResults','TrainingSettings.json','MarketplaceCache','Diagnostics',
    'InstalledPacks','GamePacks','Plugins','VoiceProfiles','ControllerProfiles','Profiles','Preferences','WebCache',
    'VirtualMicrophone\AccessRelay.VirtualMicUsbId.txt','diagnostics-contact.txt')
function Move-ExperimentalAssets([string]$From, [string]$To) {
    if (($From -ne $old -or $To -ne $live) -and ($From -ne $live -or $To -ne $old)) {
        throw 'Unexpected asset transfer.'
    }
    foreach ($relative in $retain) {
        $inputPath = [IO.Path]::GetFullPath((Join-Path $From $relative))
        $outputPath = [IO.Path]::GetFullPath((Join-Path $To $relative))
        if (!(Test-Path -LiteralPath $inputPath)) { continue }
        if ((Resolve-StudioPath $inputPath) -ne $inputPath -or (Resolve-StudioPath $outputPath) -ne $outputPath -or
            (Test-Path -LiteralPath $outputPath)) { throw "Refusing to overwrite or redirect $relative." }
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($outputPath))
        if ([IO.Directory]::Exists($inputPath)) { [IO.Directory]::Move($inputPath,$outputPath) }
        else { [IO.File]::Move($inputPath,$outputPath) }
    }
}

function Assert-OptionalNarration([string]$Installed, [string]$Package) {
    $pack = Join-Path $Installed 'Narration'
    if (![IO.Directory]::Exists($pack)) { return }
    foreach ($file in 'onnxruntime.dll','sherpa-onnx-c-api.dll') {
        Assert-ExperimentalMatch (Join-Path $Package "SpeakerHost\$file") (Join-Path $pack $file)
    }
    foreach ($file in 'English\model.fp32.onnx','English\tokens.txt','English\voices.bin','English\lexicon-en-us.txt',
        'English\LICENSE','Notices\cmudict.LICENSE.txt','Notices\sherpa-onnx.LICENSE.txt','Notices\onnxruntime.LICENSE.txt') {
        Assert-ExperimentalFile $pack $file
    }
    if ([IO.Directory]::Exists((Join-Path $pack 'Profiles'))) {
        foreach ($file in 'decoder.int8.onnx','encoder.onnx','lm_flow.int8.onnx','lm_main.int8.onnx',
            'text_conditioner.onnx','token_scores.json','vocab.json','LICENSE') {
            Assert-ExperimentalFile $pack "Profiles\$file"
        }
    }
}

function Assert-ExperimentalTree([string]$Path) {
    if ($Path -notin $work,$stage,$old -or (Resolve-StudioPath $Path) -ne $Path) { throw 'Unexpected Experimental scratch path.' }
    if (Get-ChildItem -LiteralPath $Path -Recurse -Force -Attributes ReparsePoint | Select-Object -First 1) {
        throw "Refusing to activate or remove a linked tree at $Path."
    }
}

function Remove-ExperimentalOutput([string]$Path) {
    if ($Path -notin $work,$old) { throw 'Unexpected Experimental scratch directory.' }
    if (!(Test-Path -LiteralPath $Path)) { return }
    if ($Path -eq $old) {
        Assert-ExperimentalIdentity $old
        Assert-ExperimentalIdentity $live
        foreach ($relative in $retain) {
            if (Test-Path -LiteralPath (Join-Path $old $relative)) { throw "Retained asset still in previous installation: $relative." }
        }
    } elseif (![IO.File]::Exists($marker) -or [IO.File]::ReadAllText($marker) -cne 'scratch') {
        throw 'Unknown staging directory.'
    }
    Assert-ExperimentalTree $Path
    if ($Path -eq $old -and [IO.File]::Exists($marker)) {
        # Move a fully retired package under the marked scratch tree first.
        # Interrupted deletion must leave no partially deleted rollback package.
        $retired = Join-Path $work 'retired'
        if ((Resolve-StudioPath $retired) -ne $retired -or (Test-Path -LiteralPath $retired) -or
            [IO.File]::ReadAllText($marker) -cne 'scratch') { throw 'Unexpected retirement path.' }
        [IO.Directory]::Move($Path,$retired)
        return
    }
    Remove-Item -LiteralPath $Path -Recurse -Force
}

function Install-ExperimentalApp {
    Assert-ExperimentalIdle
    if ((Resolve-StudioPath $live) -ne $live -or (Resolve-StudioPath $old) -ne $old -or
        (Resolve-StudioPath $stage) -ne $stage -or (Test-Path -LiteralPath $old)) { throw 'Experimental paths changed during publish.' }
    foreach ($relative in $retain) {
        if (Test-Path -LiteralPath (Join-Path $stage $relative)) { throw "User-owned asset found in the staged app: $relative." }
    }
    if (Test-Path -LiteralPath $live) {
        Assert-ExperimentalIdentity $live
        Assert-OptionalNarration $live $stage
        [IO.Directory]::Move($live,$old)
    }
    try {
        [IO.Directory]::Move($stage,$live)
        if (Test-Path -LiteralPath $old) { Move-ExperimentalAssets $old $live }
        Assert-ExperimentalIdentity $live
    } catch {
        if (Test-Path -LiteralPath $old) {
            if (Test-Path -LiteralPath $live) {
                Move-ExperimentalAssets $live $old
                [IO.Directory]::Move($live,$stage)
            }
            [IO.Directory]::Move($old,$live)
        }
        throw
    }
    Remove-ExperimentalOutput $old
}

Assert-ExperimentalIdle
[void][IO.Directory]::CreateDirectory($root)
$lease = [IO.File]::Open($lock, 'OpenOrCreate', 'ReadWrite', 'None')
try {
    Assert-ExperimentalIdle
    if (Test-Path -LiteralPath $old) {
        Assert-ExperimentalIdentity $old
        if (!(Test-Path -LiteralPath $live)) { [IO.Directory]::Move($old,$live) }
        else {
            # A previous run activated a validated package but was interrupted
            # before completing the optional asset transfers.
            Assert-ExperimentalIdentity $live
            Move-ExperimentalAssets $old $live
            Remove-ExperimentalOutput $old
        }
    }
    if (Test-Path -LiteralPath $live) { Assert-ExperimentalIdentity $live }
    Remove-ExperimentalOutput $work
    [void][IO.Directory]::CreateDirectory($work)
    [IO.File]::WriteAllText($marker, 'scratch')
    $previous = @{}
    try {
        # One shared dependency cache for this channel. Every compiler output
        # and temporary file belongs to the one replaceable staging tree.
        $settings = @{
            STUDIO_LOCAL_STAGE = '1'
            STUDIO_EXPERIMENTAL_STAGE = $work
            TEMP = Join-Path $work 'temp'
            TMP = Join-Path $work 'temp'
            DOTNET_CLI_HOME = Join-Path $cache 'dotnet'
            DOTNET_CLI_TELEMETRY_OPTOUT = '1'
            NUGET_PACKAGES = Join-Path $cache 'packages'
            NUGET_HTTP_CACHE_PATH = Join-Path $work 'nuget-http'
            NUGET_SCRATCH = Join-Path $work 'nuget-temp'
            CARGO_HOME = Join-Path $cache 'cargo'
            CARGO_BUILD_JOBS = '1'
            CARGO_TARGET_DIR = $media
            COREPACK_HOME = Join-Path $cache 'corepack'
            XDG_CACHE_HOME = Join-Path $cache 'xdg'
            npm_config_store_dir = Join-Path $cache 'pnpm-store'
            npm_config_cache = Join-Path $cache 'node'
        }
        foreach ($entry in $settings.GetEnumerator()) {
            if ([IO.Path]::IsPathFullyQualified($entry.Value)) {
                if ((Resolve-StudioPath $entry.Value) -ne $entry.Value) { throw "Redirected dependency path for $($entry.Key)." }
                [void][IO.Directory]::CreateDirectory($entry.Value)
            }
            $previous[$entry.Key] = [Environment]::GetEnvironmentVariable($entry.Key)
            [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value)
        }
        $before = Get-StudioSourceState $source
        $pnpm = Join-Path $PSScriptRoot 'Invoke-StudioPnpm.ps1'
        $viewer = Join-Path $project 'Viewer'
        foreach ($folder in (Join-Path $project 'DesktopUi'),$viewer) {
            & $pnpm --dir $folder install --frozen-lockfile
            if ($LASTEXITCODE) { throw "Cannot restore $folder." }
        }
        & (Join-Path $PSScriptRoot 'Build-DesktopUi.ps1')
        & dotnet publish (Join-Path $project 'AccessRelayStudio.csproj') -c Release -m:1 --artifacts-path (Join-Path $work 'obj') -o $stage -p:StudioExperimental=true -p:StudioLocalStage=true -p:UseSharedCompilation=false
        if ($LASTEXITCODE) { throw 'Experimental publish failed.' }
        & $pnpm --dir $viewer run bundle "--outfile=$(Join-Path $stage 'Scene/Viewer/viewer.bundle.js')"
        if ($LASTEXITCODE) { throw 'Viewer bundle failed.' }
        & (Join-Path $PSScriptRoot 'Build-VirtualDevices.ps1') -LocalStageDirectory $stage -TargetDirectory (Join-Path $work 'devices')
        Assert-ExperimentalTree $stage
        Assert-ExperimentalPackage $stage
        if ((Get-StudioSourceState $source).Hash -cne $before.Hash) { throw 'Studio sources changed during publish. Retry the Experimental publisher.' }
        Install-ExperimentalApp
        Write-Host "Experimental $version is ready in $live. Its profiles and add-ons live in the sibling Data directory."
    } finally {
        foreach ($entry in $previous.GetEnumerator()) { [Environment]::SetEnvironmentVariable($entry.Key,$entry.Value) }
        Remove-ExperimentalOutput $work
    }
} finally { $lease.Dispose() }
