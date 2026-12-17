# The portable kit and the source tree use the same scripts.
function ConvertFrom-BenchmarkJson([string]$Json) {
    if ($PSVersionTable.PSVersion -ge [version]'7.5') { return ($Json | ConvertFrom-Json -DateKind String) }
    $record = $Json | ConvertFrom-Json
    if ($record.Utc -is [datetime]) { $record.Utc = $record.Utc.ToUniversalTime().ToString('O') }
    return $record
}

function Get-ObserverDigest([string]$Text) {
    $algorithm = [Security.Cryptography.SHA256]::Create()
    try { [BitConverter]::ToString($algorithm.ComputeHash([Text.Encoding]::UTF8.GetBytes($Text))).Replace('-', '') }
    finally { $algorithm.Dispose() }
}

function Get-BenchmarkRunner {
    $portable = Join-Path $PSScriptRoot 'runner/DesktopBenchmarks.exe'
    if (Test-Path -LiteralPath $portable -PathType Leaf) { return $portable }
    (Resolve-Path -LiteralPath "$PSScriptRoot/bin/Release/net10.0-windows10.0.26100.0/DesktopBenchmarks.exe").Path
}

function Get-LaunchProduct([int]$Order) {
    # Pair 1 is Xbox then Studio. Pair 2 reverses the order, and so on.
    if ($Order % 4 -in 0,1) { 'Xbox' } else { 'Studio' }
}

function Get-TargetPairs([string]$Scenario) {
    switch ($Scenario) {
        'cold' { 20 }
        'warm' { 30 }
        'idle' { 5 }
        default { throw 'Choose cold, warm or idle.' }
    }
}

function Get-ColdReceipts([string]$Batch) {
    $root = [IO.Path]::GetFullPath('artifacts/benchmarks/boots')
    if (!(Test-Path -LiteralPath $root -PathType Container)) { return }
    foreach ($file in Get-ChildItem -LiteralPath $root -File -Filter '*.csv') {
        $lines = @(Import-Csv -LiteralPath $file.FullName)
        if ($lines.Count -ne 1) { throw 'Incomplete cold receipt. Retain it and review the interrupted trial.' }
        $row = $lines[0]
        if ($row.Batch -ne $Batch) { continue }
        $boot = [DateTimeOffset]::Parse($row.BootUtc).UtcDateTime
        if ($file.BaseName -ne $boot.Ticks.ToString() -or $row.Attempt -notmatch '^[0-9a-f]{32}$' -or
            $row.FirstLaunch -ne 'True' -or !$row.EventRecordId -or [DateTimeOffset]::Parse($row.LaunchRequestUtc).UtcDateTime -lt $boot) {
            throw "Invalid boot receipt in $Batch."
        }
        $row | Add-Member -NotePropertyName BootId -NotePropertyValue $file.BaseName -PassThru
    }
}

function Assert-ColdReceipt($Run, [object[]]$Receipts) {
    $match = @($Receipts | Where-Object { $_.Attempt -eq $Run.Attempt -and $_.BootId -eq $Run.BootId })
    if ($match.Count -ne 1 -or $match[0].Label -ne $Run.Label -or $match[0].Order -ne $Run.Order -or
        $match[0].Profile -ne $Run.Profile) { throw "Unmatched first-launch result at position $($Run.Order)." }
    $elapsed = [DateTimeOffset]::Parse($Run.Utc) - [DateTimeOffset]::Parse($match[0].LaunchRequestUtc)
    if ($elapsed.TotalSeconds -lt 0 -or $elapsed.TotalSeconds -gt 60) { throw 'Boot claim and launch times do not match.' }
}
