#Requires -Version 7.5
# Run on Windows with PowerShell 7.5+. No real installation or enrollment is modified.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../../scripts/StudioLocal.ps1')

function Assert-Rejected([scriptblock]$Action, [string]$Pattern) {
    try { & $Action }
    catch {
        if ($_.Exception.Message -match $Pattern) { return }
        throw
    }
    throw "Expected rejection matching $Pattern."
}

$parent = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../artifacts'))
$root = Join-Path $parent ('studio-test-' + [guid]::NewGuid().ToString('N'))
[void](New-Item -Path $root -ItemType Directory)
try {
    $source = Join-Path $root 'checkout'
    $install = Join-Path $root 'beta'
    $stage = Join-Path $root 'stage'
    foreach ($folder in $source, $install, $stage) { [void][IO.Directory]::CreateDirectory($folder) }
    & git -C $source init --quiet
    $file = Join-Path $source 'App.cs'
    Set-Content -LiteralPath $file 'original'
    & git -C $source add App.cs
    & git -C $source -c user.name=Test -c user.email=test@example.invalid -c commit.gpgSign=false commit --quiet -m fixture
    if ($LASTEXITCODE) { throw 'Could not create isolated source fixture.' }
    # A denied registry read can only target the verified beta under this checkout.
    $beta = Join-Path $source 'AccessRelayStudio-Beta'
    $cache = Join-Path $source 'artifacts/LocalStudio'
    [void][IO.Directory]::CreateDirectory($beta)
    [void][IO.Directory]::CreateDirectory($cache)
    Assert-Rejected { Get-StudioReceiptTarget $source } 'no trusted local build receipt'
    $record = @{
        Source = $source; Install = $beta; Hash = 'A' * 64; Commit = 'a' * 40
        Machine = [Environment]::MachineName; User = [Environment]::UserName; Files = @{}
    }
    foreach ($name in 'AccessRelayStudio.exe','AccessRelayStudio.dll','AccessRelayUpdater.exe') {
        $binary = Join-Path $beta $name
        Set-Content -LiteralPath $binary $name
        $record.Files[$name] = Get-StudioFileHash $binary
    }
    $receipt = Join-Path $cache 'installed.json'
    $record | ConvertTo-Json | Set-Content -LiteralPath $receipt
    if ((Get-StudioReceiptTarget $source).Install -ne $beta) { throw 'Did not recover the local target.' }
    Set-Content -LiteralPath $binary 'replacement'
    Assert-Rejected { Get-StudioReceiptTarget $source } 'verification failed'
    $next = $record.Files.Clone()
    $next[$name] = Get-StudioFileHash $binary
    [void](Get-StudioReceiptTarget $source $next)
    $record.Install = $install
    $record | ConvertTo-Json | Set-Content -LiteralPath $receipt
    Assert-Rejected { Get-StudioReceiptTarget $source $next } 'does not match'
    Write-Host 'Verified receipt recovery, binary replacement and target rejection.'

    $initial = Get-StudioSourceState $source
    Set-Content -LiteralPath $file 'staged'
    & git -C $source add App.cs
    $staged = Get-StudioSourceState $source
    Set-Content -LiteralPath $file 'modified'
    $first = Get-StudioSourceState $source
    Set-Content -LiteralPath $file 'modified again'
    $second = Get-StudioSourceState $source
    Set-Content -LiteralPath (Join-Path $source 'New component.tsx') 'new'
    $untracked = Get-StudioSourceState $source
    Remove-Item -LiteralPath $file
    $removed = Get-StudioSourceState $source
    $states = $initial, $staged, $first, $second, $untracked, $removed
    if (($states.Hash | Sort-Object -Unique).Count -ne $states.Count) { throw 'Missed a source change.' }
    Assert-Rejected { Assert-StudioUnchanged $source $untracked } 'changed during'
    Assert-Rejected { Confirm-StudioRestart "StudioUpdate-100-$([guid]::NewGuid().ToString('N'))" 101 } 'original Studio window'
    Write-Host 'Verified committed, staged, unstaged, repeated, new and deleted inputs.'

    $app = 'AccessRelayStudio.exe'
    Set-Content -LiteralPath (Join-Path $install $app) 'old host'
    $enrollment = @{ Install = $install; Source = $source }
    Assert-StudioTarget $enrollment $source $install @($stage)
    Assert-Rejected { Assert-StudioTarget $enrollment $stage $install @() } 'bound to'
    Assert-Rejected { Assert-StudioTarget $enrollment $source $stage @() } 'second beta'
    $run = Join-Path $root 'Run'
    [void](New-Item -Path $run -ItemType Junction -Target $install)
    try {
        Assert-StudioTarget $enrollment $source $run @()
        Assert-Rejected { Assert-StudioTarget $enrollment $source $install @("$run\DesktopUi") } 'direct output'
    } finally { Remove-Item -LiteralPath $run }
    foreach ($path in '..\other','C:\file','\root','InstalledPacks\pack.json','RemotePlay\GStreamer\plugin.dll',
        'VirtualMicrophone\AccessRelay.VirtualMicUsbId.txt','DialogueSeparation\model.onnx','NeuralVoice\Models\mine\model.gguf','Profiles\user') {
        Assert-Rejected { Get-StudioAppPath $install $path } 'unexpected local'
    }
    $link = Join-Path $install 'Assets'
    [void](New-Item -Path $link -ItemType Junction -Target $source)
    try { Assert-Rejected { Get-StudioAppPath $install 'Assets\logo.png' } 'linked' }
    finally { Remove-Item -LiteralPath $link }
    Write-Host 'Verified checkout, shortcut, alternate output, data and junction protections.'

    [void][IO.Directory]::CreateDirectory((Join-Path $stage 'DesktopUi/assets'))
    Set-Content -LiteralPath (Join-Path $stage 'DesktopUi/index.html') '<script src="./assets/app.js"></script><link href="./assets/style.css">'
    $entries = @{ 'DesktopUi\index.html' = 1; 'DesktopUi\preferences.html' = 1; 'DesktopUi\assets\style.css' = 1 }
    Assert-Rejected { Assert-StudioInterface $stage $entries } 'missing Studio asset'
    $entries['DesktopUi\assets\app.js'] = 1
    Assert-StudioInterface $stage $entries
    Write-Host 'Verified that stale entry-page references fail.'

    & {
        # Studio can report an exit while Windows still lists it and holds its files.
        $studio = [pscustomobject]@{ Windows = [Collections.ArrayList]@(2, 1); HasExited = $false; Closed = [Diagnostics.Stopwatch]::new() }
        $studio | Add-Member ScriptProperty MainWindowHandle { if ($this.Windows.Count) { [IntPtr]$this.Windows[0] } else { [IntPtr]::Zero } }
        $studio | Add-Member ScriptMethod Refresh {}
        $studio | Add-Member ScriptMethod CloseMainWindow {
            $this.Windows.RemoveAt(0)
            if (!$this.Windows.Count) { $this.HasExited = $true; $this.Closed.Start() }
            $true
        }
        $studio | Add-Member ScriptMethod WaitForExit { param($ms) Start-Sleep -Milliseconds 50; $this.Closed.ElapsedMilliseconds -ge 600 }
        if (!(Close-StudioApp $studio 10000) -or $studio.Closed.ElapsedMilliseconds -lt 600) { throw 'Studio was treated as closed too early.' }

        $probe = @{ Clock = [Diagnostics.Stopwatch]::StartNew(); Opened = 0 }
        function Get-StudioProcesses {
            if ($probe.Clock.ElapsedMilliseconds -lt 600) { [pscustomobject]@{ Id = 1; MainWindowHandle = [IntPtr]::Zero; Responding = $true } }
            elseif ($probe.Opened) { [pscustomobject]@{ Id = 2; MainWindowHandle = [IntPtr]1; Responding = $true } }
        }
        function Open-InstalledStudio { $probe.Opened++ }
        Start-InstalledStudio $install
        if ($probe.Opened -ne 1) { throw "Studio opened $($probe.Opened) times." }
    }
    $held = Join-Path $root 'held.exe'
    Set-Content -LiteralPath $held 'held'
    $busy = [IO.File]::Open($held, 'Open', 'ReadWrite', 'None')
    try { Assert-Rejected { Lock-StudioHost $held 300 } 'used by another process|being used' }
    finally { $busy.Dispose() }
    (Lock-StudioHost $held 300).Dispose()
    Write-Host 'Verified closing both windows, waiting for a full exit and reopening once.'

    $pipe = 'AccessRelay.Test.' + [guid]::NewGuid().ToString('N')
    if (Request-StudioAddOnUpdate 1 demo 1.0.0 abc 300 $pipe) { throw 'A Studio without the add-on pipe answered.' }
    $studio = Start-ThreadJob -ArgumentList $pipe {
        param($name)
        $server = [IO.Pipes.NamedPipeServerStream]::new($name, 'InOut')
        try {
            $server.WaitForConnection()
            $request = [IO.StreamReader]::new($server).ReadLine() | ConvertFrom-Json
            $answer = @{ state = 'updated'; message = "$($request.id) $($request.version) $($request.manifestSha256)" } | ConvertTo-Json -Compress
            $server.Write([Text.Encoding]::UTF8.GetBytes($answer + "`n"))
            [void]$server.ReadByte()
        } finally { $server.Dispose() }
    }
    $reply = Request-StudioAddOnUpdate 1 demo 1.0.0 abc 10000 $pipe
    Receive-Job $studio -Wait -AutoRemoveJob
    if ($reply.state -ne 'updated' -or $reply.message -ne 'demo 1.0.0 abc') { throw 'The add-on request was lost.' }
    Write-Host 'Verified asking an open Studio to switch add-ons, and an older Studio that cannot.'

    $library = Join-Path $install 'App.dll'
    $extra = Join-Path $install 'Added.dll'
    [void][IO.Directory]::CreateDirectory((Join-Path $install 'DesktopUi/assets'))
    $retired = Join-Path $install 'DesktopUi/assets/index-AAAAAAAA.js'
    Set-Content -LiteralPath $retired 'old'
    $inlined = foreach ($module in 'VisionPage','GameplayPreview','CaptureSourceControls') {
        $path = Join-Path $install "DesktopUi/assets/$module-AAAAAAAA.js"
        Set-Content -LiteralPath $path 'old capture module'
        $path
    }
    Set-Content -LiteralPath (Join-Path $stage 'DesktopUi/assets/index-BBBBBBBB.js') 'current'
    Set-Content -LiteralPath (Join-Path $install 'DesktopUi/assets/other-AAAAAAAA.js') 'unrelated'
    Set-Content -LiteralPath $library 'existing'
    foreach ($name in $app, 'App.dll', 'Added.dll', 'AccessRelayStudio.dll','AccessRelayStudio.Engine.dll',
        'AccessRelayStudio.Application.dll','AccessRelayStudio.Runtime.dll','AccessRelayUpdater.exe',
        'Assets\DialogueSeparation\mrx.int8.onnx','Assets\DialogueSeparation\MRX.LICENSE.txt',
        'Assets\SpeakerDetection\segmentation.onnx', 'Assets\SpeakerDetection\embedding.onnx', 'Assets\SpeakerDetection\README.md',
        'SpeakerHost\Notices\pyannote-segmentation.LICENSE.txt', 'SpeakerHost\Notices\3D-Speaker.LICENSE.txt',
        'SpeakerHost\AccessRelay.SpeakerHost.exe', 'SpeakerHost\sherpa-onnx-c-api.dll', 'SpeakerHost\onnxruntime.dll',
        'Mcp\AccessRelayStudio.Mcp.dll','Scene\Viewer\viewer.bundle.js','coreclr.dll','Microsoft.ui.xaml.dll',
        'DesktopUi\preferences.html','DesktopUi\assets\app.js','DesktopUi\assets\style.css','diagnostics-contact.txt') {
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName((Join-Path $stage $name)))
        Set-Content -LiteralPath (Join-Path $stage $name) 'new'
    }
    $payload = Get-StudioPayload $stage $install
    $files = $payload.Files
    $changes = $payload.Changes
    Assert-Rejected {
        Install-StudioPayload $install $stage (Join-Path $root 'fail') $payload { throw 'deliberate verification failure' }
    } 'deliberate verification failure'
    if ([IO.File]::Exists($extra) -or ![IO.File]::Exists($retired) -or (Get-StudioFileHash $library) -ne $changes['App.dll'] -or
        (Get-StudioFileHash (Join-Path $install $app)) -ne $changes[$app]) { throw 'Failed to restore original files.' }
    foreach ($path in $inlined) {
        if ((Get-Content -LiteralPath $path) -ne 'old capture module') { throw "Rollback lost $path." }
    }
    $busy = [IO.File]::Open($library,'Open','ReadWrite','None')
    try {
        Assert-Rejected { Install-StudioPayload $install $stage (Join-Path $root 'locked') $payload {} } 'used by another process|being used|access'
    } finally { $busy.Dispose() }
    if ([IO.File]::Exists($extra)) { throw 'A partial install survived a locked file.' }
    Install-StudioPayload $install $stage (Join-Path $root 'ok') $payload {}
    if ([IO.File]::Exists($retired) -or ![IO.File]::Exists((Join-Path $install 'DesktopUi/assets/other-AAAAAAAA.js'))) {
        throw 'Unexpected Vite asset retirement.'
    }
    foreach ($key in $files.Keys) {
        if ((Get-StudioFileHash (Join-Path $install $key)) -cne $files[$key]) { throw "Wrong contents for $key." }
    }
    Write-Host 'Verified rollback on locked files and verification failure, then a complete install.'
    if (Test-Path -LiteralPath (Join-Path $install 'diagnostics-contact.txt')) { throw 'Overwrote private configuration.' }
    $receipt = $files | ConvertTo-Json | ConvertFrom-Json -AsHashtable
    $interface = Join-Path $stage 'DesktopUi'
    Assert-StudioFiles $install $receipt $interface
    foreach ($path in $inlined) {
        if ([IO.File]::Exists($path)) { throw "Obsolete Capture module survived the install. Check $path." }
    }
    Set-Content -LiteralPath $inlined[0] 'stale'
    Assert-Rejected { Assert-StudioFiles $install $receipt $interface } 'obsolete Studio UI asset'
    Remove-Item -LiteralPath $inlined[0]
    Set-Content -LiteralPath (Join-Path $install 'DesktopUi/assets/app.js') 'stale'
    Assert-Rejected { Assert-StudioFiles $install $receipt $interface } 'differs from the build'
    Set-Content -LiteralPath (Join-Path $stage 'DesktopUi/assets/style.css') 'edited'
    Assert-Rejected { Assert-StudioFiles $stage $receipt $interface -Staged } 'stale Studio UI'
    Write-Host 'Verified Windows filename casing, private configuration, changed bundle and installed file drift.'

    # Exercise the real MSBuild item declarations without calling a publisher or using a real enrollment.
    $project = [xml](Get-Content -LiteralPath (Join-Path $PSScriptRoot '../../src/AccessRelayStudio/AccessRelayStudio.csproj') -Raw)
    $refresh = $project.SelectSingleNode("/Project/Target[@Name='SyncLocalStudio']/ItemGroup")
    $initial = $project.SelectSingleNode("/Project/ItemGroup/Content[@StudioUiBundle='true']")
    $dist = Join-Path $root 'DesktopUi/dist/assets'
    [void][IO.Directory]::CreateDirectory($dist)
    Set-Content -LiteralPath (Join-Path $dist 'new.js') 'new'
    $probe = Join-Path $root 'Bundle.proj'
    @"
<Project>
  <ItemGroup>
    <Content Include="Assets\logo.png" TargetPath="Assets\logo.png" />
    <Content Include="DesktopUi\dist\assets\old.js" StudioUiBundle="true" />
    $($initial.OuterXml)
  </ItemGroup>
  <Target Name="Refresh">$($refresh.OuterXml)</Target>
</Project>
"@ | Set-Content -LiteralPath $probe
    $result = & dotnet msbuild $probe -nologo -t:Refresh -getItem:Content
    if ($LASTEXITCODE) { throw 'Could not evaluate the Studio asset list.' }
    $items = ($result | ConvertFrom-Json).Items.Content
    if ($items.Count -ne 2 -or 'DesktopUi\assets\new.js' -notin $items.TargetPath -or 'Assets\logo.png' -notin $items.TargetPath) {
        throw 'The Windows build lost the new UI chunk or included stale or unrelated files.'
    }
    Write-Host 'Verified the native project picks up new Vite chunks and their output paths.'
} finally {
    if ([IO.Path]::GetDirectoryName($root) -eq $parent -and [IO.Path]::GetFileName($root) -cmatch '^studio-test-[a-f0-9]{32}$' -and
        (Resolve-StudioPath $root) -eq $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}
