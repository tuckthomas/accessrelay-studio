# Local builds use the working copy on disk. HEAD alone cannot identify uncommitted input.
function Get-StudioLocalEnrollment([switch]$AllowReceipt, $StagedFiles) {
    if (!$IsWindows) { return }
    try {
        $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\AccessRelay Studio\DevelopmentUpdates')
    } catch [System.Security.SecurityException], [UnauthorizedAccessException] {
        if (!$AllowReceipt) { throw }
        $source = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
        return Get-StudioReceiptTarget $source $StagedFiles
    }
    if (!$key) { return }
    try {
        if ($key.GetValue('Channel') -cne 'Local' -or $key.GetValue('Machine') -ne [Environment]::MachineName) { return }
        $install = $key.GetValue('Directory')
        $source = $key.GetValue('SourceDirectory')
        if (!$install -or ![IO.Path]::IsPathFullyQualified($install)) { throw 'The Local Studio installation is missing.' }
        # Older enrollments used the default installation directly inside the checkout.
        if (!$source -and [IO.Path]::GetFileName($install) -eq 'AccessRelayStudio-Beta') {
            $source = [IO.Path]::GetDirectoryName($install)
        }
        [pscustomobject]@{ Install = $install; Source = $source }
    } finally { $key.Dispose() }
}

# Only a denied registry read can use the preceding verified local publish.
# Never infer enrollment from a missing key or accept an arbitrary install path.
function Get-StudioReceiptTarget([string]$Source, $StagedFiles) {
    $receipt = Join-Path $Source 'artifacts/LocalStudio/installed.json'
    $install = Join-Path $Source 'AccessRelayStudio-Beta'
    if (![IO.File]::Exists($receipt) -or (Resolve-StudioPath $receipt) -ne $receipt -or
        (Resolve-StudioPath $install) -ne $install) {
        throw 'Registry access denied and no trusted local build receipt is available.'
    }
    $record = Get-Content -LiteralPath $receipt -Raw | ConvertFrom-Json -AsHashtable
    if ($record.Source -ne $Source -or $record.Install -ne $install -or
        ($record.Machine -and $record.Machine -ne [Environment]::MachineName) -or
        ($record.User -and $record.User -ne [Environment]::UserName) -or
        $record.Commit -cnotmatch '^[0-9a-f]{40}$' -or $record.Hash -cnotmatch '^[0-9A-F]{64}$') {
        throw 'The local build receipt does not match this checkout and installation.'
    }
    # During the transactional check the new files are live but the receipt is
    # still the old one until all post-install checks succeed.
    $expected = $StagedFiles ?? $record.Files
    foreach ($name in 'AccessRelayStudio.exe','AccessRelayStudio.dll','AccessRelayUpdater.exe') {
        $path = Get-StudioAppPath $install $name
        if (![IO.File]::Exists($path) -or (Get-StudioFileHash $path) -cne $expected[$name]) {
            throw "Local build receipt verification failed for $name."
        }
    }
    [pscustomobject]@{ Install = $install; Source = $Source }
}

function Resolve-StudioPath([string]$Path) {
    # Resolve junctions in ancestors too, including Run\DesktopUi and not-yet-created output folders.
    $full = [IO.Path]::GetFullPath($Path)
    $root = [IO.Path]::GetPathRoot($full)
    $current = $root
    foreach ($part in $full.Substring($root.Length).Split('\', [StringSplitOptions]::RemoveEmptyEntries)) {
        $current = [IO.Path]::Combine($current, $part)
        if ([IO.Directory]::Exists($current)) {
            $target = [IO.Directory]::ResolveLinkTarget($current, $true)
            if ($target) { $current = $target.FullName }
        } elseif ([IO.File]::Exists($current)) {
            $target = [IO.File]::ResolveLinkTarget($current, $true)
            if ($target) { $current = $target.FullName }
        }
    }
    return $current
}

function Assert-StudioTarget($Enrollment, [string]$Source, [string]$RequestedInstall, [string[]]$Outputs) {
    if (!$Enrollment.Source -or $Enrollment.Source -ne $Source) {
        throw "Local Studio is bound to '$($Enrollment.Source)'. Publish from that working tree with scripts/Publish-Beta.ps1 -Local."
    }
    $root = $Enrollment.Install
    if ((Resolve-StudioPath $root) -ne $root -or ![IO.File]::Exists((Join-Path $root 'AccessRelayStudio.exe'))) {
        throw "The enrolled Studio installation is missing or redirected. Check $root."
    }
    if ($RequestedInstall -and (Resolve-StudioPath $RequestedInstall) -ne $root) {
        throw "Local builds must update $root. A second beta cannot replace the enrolled installation."
    }
    foreach ($output in $Outputs) {
        if (!$output) { continue }
        $path = Resolve-StudioPath $output
        if ($path -eq $root -or $path.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Direct output into the live installation is unsafe. Use scripts/Publish-Beta.ps1 -Local.'
        }
    }
}

function Get-StudioFileHash([string]$Path) {
    $stream = [IO.File]::Open($Path, 'Open', 'Read', [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete)
    try { [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) }
    finally { $stream.Dispose() }
}

function Get-StudioSourceState([string]$Source) {
    $commit = & git -C $Source rev-parse --verify HEAD
    if ($LASTEXITCODE -or $commit -cnotmatch '^[0-9a-f]{40}$') { throw 'Cannot identify the Studio checkout.' }
    $list = & git -C $Source ls-files -z --cached --others --exclude-standard
    if ($LASTEXITCODE -or !$list) { throw 'Cannot enumerate the Studio working tree.' }
    $paths = ($list -join [char]10).Split([char]0, [StringSplitOptions]::RemoveEmptyEntries)
    [Array]::Sort($paths, [StringComparer]::Ordinal)
    $state = [Text.StringBuilder]::new($commit)
    foreach ($name in $paths) {
        $path = [IO.Path]::Combine($Source, $name)
        $hash = if ([IO.File]::Exists($path)) { Get-StudioFileHash $path } else { 'deleted' }
        [void]$state.Append([char]0).Append($name).Append([char]0).Append($hash)
    }
    $digest = [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($state.ToString()))
    [pscustomobject]@{ Commit = $commit; Hash = [Convert]::ToHexString($digest); Count = $paths.Count }
}

function Assert-StudioUnchanged([string]$Source, $Before) {
    if ((Get-StudioSourceState $Source).Hash -cne $Before.Hash) {
        throw 'Studio sources changed during the build. Run scripts/Publish-Beta.ps1 -Local again.'
    }
}

# User data, private configuration and optional runtimes are outside the local app payload.
function Get-StudioAppPath([string]$Root, [string]$Name) {
    if (!$Name -or $Name -match '[:/]|(^|\\)\.{1,2}(\\|$)|(^|\\)($|\\)|[. ](\\|$)' -or
        $Name -match '^(\.studio-update|InstalledPacks|MarketplaceCache|GamePacks|Plugins|TrainingResults|TrainingData|TrainingPython|CaptureModels|ControllerProfiles|VoiceProfiles|CudaRuntime|NeuralVoice|Narration|Preferences|Profiles|Diagnostics|WebCache|diagnostics-contact\.txt)(\\|$)' -or
        $Name -eq 'VirtualMicrophone\AccessRelay.VirtualMicUsbId.txt' -or $Name -like 'RemotePlay\GStreamer\*' -or
        ($Name -like 'DialogueSeparation\*' -and $Name -notmatch '\.(md|txt)$')) {
        throw "Unexpected local application path '$Name'."
    }
    $path = $Root
    foreach ($part in $Name.Split('\')) {
        $path = [IO.Path]::Combine($path, $part)
        if (([IO.File]::Exists($path) -or [IO.Directory]::Exists($path)) -and
            ([IO.File]::GetAttributes($path) -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Refusing to update a linked application path '$Name'."
        }
    }
    return $path
}

function Get-StudioRetiredChunks([string]$Directory, $Files) {
    $assets = Get-StudioAppPath $Directory 'DesktopUi\assets'
    if (![IO.Directory]::Exists($assets)) { return }
    $chunk = '^DesktopUi\\assets\\([a-zA-Z0-9_.-]+)-[a-zA-Z0-9_-]{8}\.(js|css)$'
    # These Studio modules now ship inside index. Preserve all unknown files and modules.
    $modules = @('VisionPage.js','GameplayPreview.js','CaptureSourceControls.js')
    foreach ($name in $Files.Keys) {
        if ($name -cmatch $chunk) { $modules += "$($Matches[1]).$($Matches[2])" }
    }
    foreach ($path in [IO.Directory]::EnumerateFiles($assets)) {
        $name = [IO.Path]::GetRelativePath($Directory, $path)
        if (!$Files.Contains($name) -and $name -cmatch $chunk -and "$($Matches[1]).$($Matches[2])" -cin $modules) {
            $name
        }
    }
}

function Assert-StudioInterface([string]$Directory, $Files) {
    foreach ($page in 'index.html','preferences.html') {
        if (!$Files.Contains("DesktopUi\$page")) { throw "Missing bundled Studio page $page." }
    }
    $html = [IO.File]::ReadAllText((Join-Path $Directory 'DesktopUi/index.html'))
    $assets = [regex]::Matches($html, '(?:src|href)=["''](?:\./)?(assets/[^"''?#]+)["'']')
    foreach ($asset in $assets) {
        $name = 'DesktopUi\' + $asset.Groups[1].Value.Replace('/','\')
        if (!$Files.Contains($name)) { throw "Missing Studio asset $name." }
    }
    if (!($assets.Value -match '\.js["'']$') -or !($assets.Value -match '\.css["'']$')) {
        throw 'The Studio entry page does not reference a production script and stylesheet.'
    }
    foreach ($name in Get-StudioRetiredChunks $Directory $Files) {
        throw "Obsolete Studio UI asset $name."
    }
}

function Assert-StudioFiles([string]$Directory, $Files, [string]$Interface, [switch]$Staged) {
    # ConvertFrom-Json -AsHashtable preserves case-sensitive keys. Match Windows paths consistently.
    $Files = [hashtable]::new($Files, [StringComparer]::OrdinalIgnoreCase)
    foreach ($required in 'AccessRelayStudio.exe','AccessRelayStudio.dll','AccessRelayStudio.Engine.dll',
        'AccessRelayStudio.Application.dll','AccessRelayStudio.Runtime.dll','AccessRelayUpdater.exe',
        'Assets\DialogueSeparation\mrx.int8.onnx','Assets\DialogueSeparation\MRX.LICENSE.txt',
        'Assets\SpeakerDetection\segmentation.onnx', 'Assets\SpeakerDetection\embedding.onnx', 'Assets\SpeakerDetection\README.md',
        'SpeakerHost\Notices\pyannote-segmentation.LICENSE.txt', 'SpeakerHost\Notices\3D-Speaker.LICENSE.txt',
        'SpeakerHost\AccessRelay.SpeakerHost.exe', 'SpeakerHost\sherpa-onnx-c-api.dll', 'SpeakerHost\onnxruntime.dll',
        'Mcp\AccessRelayStudio.Mcp.dll','Scene\Viewer\viewer.bundle.js','coreclr.dll','Microsoft.UI.Xaml.dll') {
        if (!$Files.Contains($required)) { throw "Incomplete Studio build. Missing $required." }
    }
    if (!$Staged) {
        foreach ($entry in $Files.GetEnumerator()) {
            $file = Get-StudioAppPath $Directory $entry.Key
            if (![IO.File]::Exists($file) -or (Get-StudioFileHash $file) -cne $entry.Value) {
                throw "Studio file differs from the build. Check $($entry.Key)."
            }
        }
    }
    Assert-StudioInterface $Directory $Files
    if ($Interface) {
        $bundle = @([IO.Directory]::EnumerateFiles($Interface, '*', [IO.SearchOption]::AllDirectories))
        if (!$bundle.Count -or $bundle.Count -ne @($Files.Keys -like 'DesktopUi\*').Count) { throw 'Studio UI bundle changed.' }
        foreach ($file in $bundle) {
            $name = 'DesktopUi\' + [IO.Path]::GetRelativePath($Interface, $file)
            if ((Get-StudioFileHash $file) -cne $Files[$name]) { throw "Stale Studio UI asset $name." }
        }
    }
}

function Assert-StudioCompilerInputs([string]$Source, [string]$Stage) {
    # Portable PDBs record the bytes actually read by the compiler, including linked
    # sources and XAML. A matching Git revision cannot prove this for a dirty tree.
    $total = 0
    foreach ($module in 'AccessRelayStudio','AccessRelayStudio.Application','AccessRelayStudio.Engine',
        'AccessRelayStudio.Runtime','Mcp\AccessRelayStudio.Mcp','AccessRelayUpdater') {
        $stream = [IO.File]::OpenRead((Join-Path $Stage "$module.pdb"))
        $provider = $null
        try {
            $provider = [Reflection.Metadata.MetadataReaderProvider]::FromPortablePdbStream($stream)
            $reader = $provider.GetMetadataReader()
            $count = 0
            foreach ($handle in $reader.Documents) {
                $doc = $reader.GetDocument($handle)
                $path = $reader.GetString($doc.Name)
                if (!$path.StartsWith("$Source\src\", [StringComparison]::OrdinalIgnoreCase) -and
                    !$path.StartsWith("$Source\tools\", [StringComparison]::OrdinalIgnoreCase)) { continue }
                if ([Convert]::ToHexString($reader.GetBlobBytes($doc.Hash)) -cne (Get-StudioFileHash $path)) {
                    throw "The compiled source differs from the working copy. Check $path."
                }
                $count++
            }
            if (!$count) { throw "No working-tree compiler inputs found for $module." }
            $total += $count
        } finally {
            if ($provider) { $provider.Dispose() }
            $stream.Dispose()
        }
    }
    Write-Host "Verified $total compiled source documents against the working tree."
}

# A self-contained SDK publish can lag the patched runtime on this PC. Only the
# runtime pack's own files qualify, never Studio assemblies or its dependencies.
function Get-StudioRuntimeFiles([string]$Stage, [string]$Install) {
    foreach ($prefix in '', 'Mcp\') {
        $core = $prefix + 'System.Private.CoreLib.dll'
        $current = Get-StudioAppPath $Install $core
        if (![IO.File]::Exists($current)) { continue }
        $have = [version]([Diagnostics.FileVersionInfo]::GetVersionInfo($current).ProductVersion.Split('-')[0])
        $next = [version]([Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $Stage $core)).ProductVersion.Split('-')[0])
        if ($have.Major -ne $next.Major -or $have.Minor -ne $next.Minor -or $have -le $next) { continue }
        $deps = if ($prefix) { 'Mcp\AccessRelayStudio.Mcp.deps.json' } else { 'AccessRelayStudio.deps.json' }
        $manifest = Get-Content -LiteralPath (Join-Path $Stage $deps) -Raw | ConvertFrom-Json -AsHashtable
        $pack = $manifest.targets[$manifest.runtimeTarget.name]["runtimepack.Microsoft.NETCore.App.Runtime.win-x64/$next"]
        if (!$pack.runtime.Contains('System.Private.CoreLib.dll') -or !$pack.native.Contains('coreclr.dll')) {
            throw "Cannot identify the .NET $next runtime pack for $deps."
        }
        foreach ($name in @($pack.runtime.Keys) + @($pack.native.Keys)) {
            if ($name -match '[/\\]|^AccessRelay') { throw 'Unexpected file in the .NET runtime pack.' }
            $prefix + $name
        }
    }
}

function Get-StudioPayload([string]$Stage, [string]$Install) {
    $retained = @(Get-StudioRuntimeFiles $Stage $Install)
    $files = [ordered]@{}
    $changes = [ordered]@{}
    if (Get-ChildItem -LiteralPath $Stage -Force -Recurse -Attributes ReparsePoint) {
        throw 'The local publish contains an unexpected link.'
    }
    foreach ($file in [IO.Directory]::EnumerateFiles($Stage, '*', [IO.SearchOption]::AllDirectories)) {
        $name = [IO.Path]::GetRelativePath($Stage, $file)
        if ($name -in 'diagnostics-contact.txt','VirtualMicrophone\AccessRelay.VirtualMicUsbId.txt') { continue }
        $dest = Get-StudioAppPath $Install $name
        if ([IO.Directory]::Exists($dest)) { throw "A folder occupies $name." }
        $old = if ([IO.File]::Exists($dest)) { Get-StudioFileHash $dest }
        if ($name -in $retained) {
            if (!$old) { throw "The newer installed .NET runtime is missing $name." }
            $files[$name] = $old
        } else {
            $files[$name] = Get-StudioFileHash $file
            if ($files[$name] -cne $old) { $changes[$name] = $old }
        }
    }
    foreach ($name in Get-StudioRetiredChunks $Install $files) {
        $changes[$name] = Get-StudioFileHash (Get-StudioAppPath $Install $name)
    }
    [pscustomobject]@{ Files = $files; Changes = $changes; Retained = $retained.Count }
}

function Get-StudioProcesses([string]$Install) {
    foreach ($app in Get-Process -Name AccessRelayStudio -ErrorAction SilentlyContinue) {
        if ($app.Path -and (Resolve-StudioPath ([IO.Path]::GetDirectoryName($app.Path))) -eq $Install) { $app }
    }
}

function Open-InstalledStudio([string]$Install) {
    $launch = Join-Path $Install 'AccessRelayStudio.exe'
    $pin = Join-Path ([Environment]::GetFolderPath('ApplicationData')) 'Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar\AccessRelay Studio.lnk'
    if ([IO.File]::Exists($pin)) {
        $link = (New-Object -ComObject WScript.Shell).CreateShortcut($pin)
        if (!$link.Arguments -and $link.TargetPath -and (Resolve-StudioPath $link.TargetPath) -eq $launch) { $launch = $pin }
    }
    Start-Process -FilePath $launch -WorkingDirectory $Install -WindowStyle Normal
}

function Start-InstalledStudio([string]$Install) {
    $launched = $false
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $opened = @(Get-StudioProcesses $Install)
        # The old process can stay listed while Windows finishes closing it. Open Studio once it is gone.
        if (!$opened.Count -and !$launched) {
            Open-InstalledStudio $Install
            $launched = $true
            $timer.Restart()
        }
        if ($opened.Count -eq 1 -and $opened[0].MainWindowHandle -ne [IntPtr]::Zero -and $opened[0].Responding) {
            Write-Host "Reopened the enrolled Studio installation (PID $($opened[0].Id))."
            return
        }
        Start-Sleep -Milliseconds 250
    } while ($timer.Elapsed.TotalSeconds -lt 30)
    throw "The installed Studio app did not reopen normally. Check $Install."
}

function Close-StudioApp($App, [int]$TimeoutMs = 30000) {
    # Windows reports the frontmost Studio window as the main one. With the Xbox player open that
    # can be the player, which closes on its own. Ask each window that takes its place, once.
    $asked = [Collections.Generic.HashSet[IntPtr]]::new()
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        # HasExited can turn true before Windows releases the program files. Only WaitForExit is final.
        if ($App.WaitForExit(500)) { return $true }
        $App.Refresh()
        $window = $App.MainWindowHandle
        if ($window -ne [IntPtr]::Zero -and $asked.Add($window)) { [void]$App.CloseMainWindow() }
    } while ($timer.ElapsedMilliseconds -lt $TimeoutMs)
    $App.WaitForExit(500)
}

function Lock-StudioHost([string]$Path, [int]$TimeoutMs = 15000, [switch]$RequestClose) {
    # A restricted publisher may see the file lock but not the desktop process.
    # Signal only the enrolled app and only while actually waiting for replacement.
    $request = $null
    try {
        try { return [IO.File]::Open($Path, 'Open', 'ReadWrite', 'None') }
        catch [IO.IOException] {
            if (($_.Exception.HResult -band 0xffff) -ne 32) { throw }
        }
        if ($RequestClose -and $env:STUDIO_LOCAL_REQUIRE_CLOSED -ne '1') {
            $signal = Join-Path ([IO.Path]::GetDirectoryName($Path)) '.studio-update/close.request'
            $request = [IO.FileStream]::new($signal, 'CreateNew', 'Write', 'None', 1, [IO.FileOptions]::DeleteOnClose)
            Write-Host 'Requested a background shutdown of idle Studio for local replacement.'
        }
        return Wait-StudioHostLock $Path $TimeoutMs
    } finally {
        if ($request) { $request.Dispose() }
    }
}

function Wait-StudioHostLock([string]$Path, [int]$TimeoutMs) {
    # Windows or a virus scanner can hold the program briefly after Studio exits.
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($true) {
        try { return [IO.File]::Open($Path, 'Open', 'ReadWrite', 'None') }
        catch [IO.IOException] {
            if (($_.Exception.HResult -band 0xffff) -ne 32 -or $timer.ElapsedMilliseconds -ge $TimeoutMs) { throw }
        }
        Start-Sleep -Milliseconds 250
    }
}

function Confirm-StudioRestart([string]$Pipe, [int]$ProcessId) {
    if ($Pipe -cnotmatch "^StudioUpdate-$ProcessId-[0-9a-f]{32}$") {
        throw 'The original Studio window has closed. Leave the new session running.'
    }
    $client = [IO.Pipes.NamedPipeClientStream]::new('.', $Pipe, 'In', 'Asynchronous')
    try {
        $client.Connect(5000)
        $reply = [byte[]]::new(1)
        $read = $client.ReadAsync($reply, 0, 1).WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()
        if ($read -ne 1 -or $reply[0] -ne 1) { throw 'Studio is busy. No installed files were changed.' }
    } finally { $client.Dispose() }
}

# Asks an open Studio to switch to an add-on build already in InstalledPacks. Returns its reply, or
# nothing when this Studio is too old to switch while open.
function Request-StudioAddOnUpdate([int]$ProcessId, [string]$Id, [string]$Version, [string]$ManifestSha256,
    [int]$ConnectMs = 10000, [string]$Pipe = "AccessRelayStudio.AddOns.$ProcessId") {
    $client = [IO.Pipes.NamedPipeClientStream]::new('.', $Pipe, 'InOut', 'Asynchronous')
    try {
        try { $client.Connect($ConnectMs) } catch [TimeoutException] { return }
        $line = @{ id = $Id; version = $Version; manifestSha256 = $ManifestSha256 } | ConvertTo-Json -Compress
        $bytes = [Text.Encoding]::UTF8.GetBytes($line + "`n")
        $null = $client.WriteAsync($bytes, 0, $bytes.Length).WaitAsync([TimeSpan]::FromSeconds(10)).GetAwaiter().GetResult()
        $reader = [IO.StreamReader]::new($client)
        $reply = $reader.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(120)).GetAwaiter().GetResult()
        if (!$reply) { throw 'Studio closed before it answered.' }
        $reply | ConvertFrom-Json
    } finally { $client.Dispose() }
}

function Install-StudioPayload([string]$Install, [string]$Stage, [string]$Work, $Payload, [scriptblock]$Verify, [string]$RestartPipe) {
    # Prepare replacements on the target volume before asking the app to close.
    $names = @($Payload.Changes.Keys | Sort-Object {
        if ($_ -eq 'AccessRelayStudio.exe') { 2 } elseif ($_ -eq 'DesktopUi\index.html') { 1 } else { 0 }
    })
    foreach ($name in $names) {
        if (!$Payload.Files.Contains($name)) { continue }
        $pending = Join-Path $Work "new\$name"
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($pending))
        [IO.File]::Copy((Join-Path $Stage $name), $pending)
        if ((Get-StudioFileHash $pending) -cne $Payload.Files[$name]) { throw "Staged file changed. Check $name." }
    }
    $restart = $false
    $installed = $false
    $undo = [Collections.Generic.Stack[object]]::new()
    $lease = $null
    try {
        if ($names.Count) {
            $apps = @(Get-StudioProcesses $Install)
            if ($apps.Count -gt 1) { throw 'Multiple instances of the enrolled Studio app are running.' }
            if ($apps.Count -and $env:STUDIO_LOCAL_REQUIRE_CLOSED -eq '1') {
                throw 'Studio reopened during the build. No installed files were changed.'
            }
            if ($apps.Count) {
                $app = $apps[0]
                $null = $app.Handle
                if ($RestartPipe) { Confirm-StudioRestart $RestartPipe $app.Id }
                if (!(Close-StudioApp $app)) {
                    throw 'Studio is still open. Save or discard any unsaved work, close Studio, then run this again. No installed files were changed.'
                }
                $restart = $true
            }
            $lease = Lock-StudioHost (Join-Path $Install 'AccessRelayStudio.exe') -TimeoutMs 45000 `
                -RequestClose:(!$apps.Count -and !$RestartPipe)
            foreach ($name in $names) {
                $dest = Get-StudioAppPath $Install $name
                $pending = Join-Path $Work "new\$name"
                [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($dest))
                # The host is the last file swapped. Keep it exclusively locked during all dependency changes.
                if ($name -eq 'AccessRelayStudio.exe') { $lease.Dispose() }
                $backup = $null
                if ($Payload.Changes[$name]) {
                    if ((Get-StudioFileHash $dest) -cne $Payload.Changes[$name]) { throw "Installed file changed during staging. Check $name." }
                    $backup = Join-Path $Work "old\$name"
                    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($backup))
                    if ($Payload.Files.Contains($name)) { [IO.File]::Replace($pending, $dest, $backup) }
                    else { [IO.File]::Move($dest, $backup) }
                } else {
                    [IO.File]::Move($pending, $dest)
                }
                $undo.Push(@{ Target = $dest; Backup = $backup })
            }
            $lease.Dispose()
        }
        & $Verify
        $installed = $true
    } catch {
        if ($lease) { $lease.Dispose() }
        $failed = $false
        while ($undo.Count) {
            $entry = $undo.Pop()
            try {
                if ($entry.Backup) { [IO.File]::Move($entry.Backup, $entry.Target, $true) }
                else { [IO.File]::Delete($entry.Target) }
            } catch {
                $failed = $true
                Write-Warning "Could not restore $($entry.Target). $($_.Exception.Message)"
            }
        }
        if ($failed) {
            $restart = $false
            throw "Could not restore every application file. Recovery files are in $Work."
        }
        throw
    } finally {
        if ($lease) { $lease.Dispose() }
        if ($restart) {
            try { Start-InstalledStudio $Install }
            catch {
                # A reopening error must not replace the reason the install failed.
                if ($installed) { throw }
                Write-Warning $_.Exception.Message
            }
        }
    }
}
