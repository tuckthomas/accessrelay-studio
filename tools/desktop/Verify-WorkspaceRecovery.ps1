#Requires -Version 7.5
# Run only a private copy. Leave the supplied binaries and the user's profile intact.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Publication,
    [string]$EvidenceRoot = (Join-Path $env:TEMP 'AccessRelay-WorkspaceRecovery')
)
$ErrorActionPreference = 'Stop'
$source = Get-Item -LiteralPath $Publication -Force
if ($source.LinkType -or !(Test-Path -LiteralPath (Join-Path $source.FullName 'AccessRelayStudio.exe'))) {
    throw 'Pass an ordinary Studio Release directory.'
}
$fixture = (New-Item -ItemType Directory -Path (Join-Path $EvidenceRoot ([guid]::NewGuid().ToString('N')))).FullName
$build = (New-Item -ItemType Directory -Path (Join-Path $fixture 'Run')).FullName
# Copy only program files. Profiles, diagnostics, plugins and user data stay out.
foreach ($item in Get-ChildItem -LiteralPath $source.FullName) {
    if ($item.PSIsContainer) {
        if ($item.Name -notin 'DesktopUi','Assets','Microsoft.UI.Xaml','en-us') { continue }
        if ($item.LinkType -or @(Get-ChildItem -LiteralPath $item.FullName -Recurse -Force -Attributes ReparsePoint).Count) {
            throw 'Unexpected linked program directory.'
        }
    } elseif ($item.Extension -notin '.dll','.winmd','.pri' -and
        $item.Name -notin 'AccessRelayStudio.exe','AccessRelayStudio.deps.json','AccessRelayStudio.runtimeconfig.json') { continue }
    if ($item.LinkType) { throw 'Unexpected linked program file.' }
    Copy-Item -LiteralPath $item.FullName -Destination $build -Recurse
}
$assets = Join-Path $build 'DesktopUi/assets'
$voice = @(Get-ChildItem -LiteralPath $assets -Filter 'VoicePage-*.js' -File)
if ($voice.Count -ne 1 -or $voice[0].Name -notmatch '^VoicePage-[\w-]+\.js$' -or
    $voice[0].DirectoryName -ne [IO.Path]::GetFullPath($assets) -or $voice[0].LinkType) { throw 'Expected a single Voice module.' }
$held = [IO.Path]::GetFullPath((Join-Path $fixture $voice[0].Name))
if ([IO.Path]::GetDirectoryName($held) -ne $fixture -or (Test-Path -LiteralPath $held)) { throw 'Check staging location.' }
Move-Item -LiteralPath $voice[0].FullName -Destination $held
$port = Get-Random -Minimum 18500 -Maximum 32000
if (Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction SilentlyContinue) { throw 'Port is busy.' }
$flags = @('--ui-verification-data', ('"' + $fixture + '"'), '--ui-offline', '--ui-debug-port', $port)
$process = Start-Process -WindowStyle Hidden -FilePath "$build/AccessRelayStudio.exe" -WorkingDirectory $build -ArgumentList $flags -PassThru
$null = $process.Handle
try {
    $deadline = [datetime]::UtcNow.AddSeconds(30)
    do {
        if ($process.HasExited -or [datetime]::UtcNow -gt $deadline) { throw 'Isolated host did not start.' }
        Start-Sleep -Milliseconds 250
        $listeners = @(Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction SilentlyContinue)
    } until ($listeners.Count)
    $child = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($process.Id) AND Name='msedgewebview2.exe'")
    if ($child.Count -ne 1 -or @($listeners | Where-Object {
        $_.LocalAddress -notin '127.0.0.1','::1' -or $_.OwningProcess -ne $child[0].ProcessId
    }).Count) { throw 'Unexpected listener owner.' }
    $browserId = $child[0].ProcessId
    node (Join-Path $PSScriptRoot 'Verify-DesktopWorkspaces.cjs') --endpoint "http://127.0.0.1:$port" --data-root $fixture --isolated-browser $browserId --recovery-accessibility --withheld-voice $voice[0].Name
    if ($LASTEXITCODE) { throw 'Workspace recovery failed.' }
    if ((Get-FileHash -LiteralPath $held).Hash -ne (Get-FileHash -LiteralPath $voice[0].FullName).Hash) { throw 'Workspace code was not restored.' }
} finally {
    if (!$process.HasExited) { $null = $process.CloseMainWindow() }
    if (!$process.WaitForExit(15000) -or $process.ExitCode) { throw 'Review the isolated workspace process.' }
    if (Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction SilentlyContinue) { throw 'Check remaining listener.' }
    if ($browserId -and (Get-Process -Id $browserId -ErrorAction SilentlyContinue)) { throw 'Check remaining verification browser.' }
}
