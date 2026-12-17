#Requires -Version 7.5
# Verify the three-build Studio matrix. Run outside the timed series.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string[]]$Directory,
    [Parameter(Mandatory)][string]$Prefix,
    [Parameter(Mandatory)][ValidateRange(1,100)][int]$Blocks,
    [string[]]$ReviewedEarlyExit = @(),
    [string[]]$ReviewedFocusFailure = @()
)
$ErrorActionPreference = 'Stop'
$files = @(Get-ChildItem -LiteralPath $Directory -Filter '*.json' -File | Sort-Object Name)
if (!$files.Count -or @($files | Group-Object BaseName | Where-Object Count -ne 1).Count) {
    throw 'Expected unique run IDs across all batches.'
}
$labels = @('shipping','full','native')
$orders = @('012','210','120','021','201','102')
$paths = @{}
$batchIds = @{}
foreach ($file in $files) {
    if (!$batchIds.ContainsKey($file.DirectoryName)) { $batchIds[$file.DirectoryName] = $batchIds.Count + 1 }
    $paths[$file.BaseName] = $file
}
# Preserve every attempt, including an interrupted block's successful launches.
$all = "$Prefix-attempts.csv"
$null = & "$PSScriptRoot/Summarize.ps1" -Directory $files.FullName -Csv $all -IdleCsv "$Prefix-idle.csv"
$rows = @(Import-Csv -LiteralPath $all)
if ($rows.Count -ne $files.Count -or @($rows | Group-Object Scenario,Profile,WaitForForeground).Count -ne 1) {
    throw 'Keep one profile, scenario and activation method per matrix.'
}
$scenario = $rows[0].Scenario
$profile = $rows[0].Profile
if ($scenario -notin 'warm','idle','setup','content' -or $profile -notin 'empty','one','all15' -or
    @($rows | Group-Object Label,Build).Count -ne 3) { throw 'Check build and fixture identities.' }
foreach ($r in $rows) {
    $i = [int]$r.Order - 1
    $block = [int][math]::Floor($i / 3)
    $slot = [int]::Parse($orders[$block % 6][$i % 3].ToString())
    # A stopped series can include the beginning of the next block. Keep all
    # of its attempts in the audit. The complete-block count below still
    # rejects omitted or extra successes, even if they appear at the end.
    if ($i -lt 0 -or $block -gt $Blocks -or $r.Label -ne $labels[$slot] -or
        $r.App -ne $(if ($slot -eq 2) { 'Native' } else { 'Studio' }) -or $r.Trace -ne 'False' -or $r.Resume -ne 'False') {
        throw "Unexpected run order, app or mode at attempt $($r.Order)."
    }
    $r | Add-Member -NotePropertyName Block -NotePropertyValue ($block + 1)
    $r | Add-Member -NotePropertyName Batch -NotePropertyValue $batchIds[$paths[$r.Id].DirectoryName]
    $r | Add-Member -NotePropertyName Selected -NotePropertyValue $false
}
if (@($rows | Where-Object { $_.Id -in $ReviewedEarlyExit -and $_.Outcome -eq 'early-exit' }).Count -ne $ReviewedEarlyExit.Count) {
    throw 'Every reviewed early exit must match one failed attempt by ID.'
}
if (@($rows | Where-Object { $_.Id -cin $ReviewedFocusFailure -and $_.Outcome -eq 'focus-unchanged' }).Count -ne $ReviewedFocusFailure.Count) {
    throw 'Every reviewed focus failure must match one failed attempt by ID.'
}
$expected = 1
foreach ($group in $rows | Group-Object Batch,Block) {
    $trials = @($group.Group | Sort-Object { [int]$_.Order })
    $last = $trials[-1]
    if ($last.Block -ne $expected -or $trials.Count -gt 3) { throw "Check the sequence near block $expected." }
    for ($j = 0; $j -lt $trials.Count; $j++) {
        $run = $trials[$j]
        if ([int]$run.Order -ne (3 * ($expected - 1) + $j + 1)) { throw "Review order at block $expected." }
        if ($j -eq $trials.Count - 1 -and $run.Outcome -eq 'early-exit' -and $run.Id -in $ReviewedEarlyExit -and
            $run.KeyCount -eq '0' -and !$run.InteractiveMs -and !$run.ShutdownMs) { continue }
        if ([int]$run.Unreadable -or [int]$run.Ambiguous -or
            [int]$run.NonzeroExits -or [int]$run.Residual -or $run.ExitCode -ne '0' -or
            ($run.Outcome -ne 'success' -and $j -ne $trials.Count - 1)) {
            throw "Review order, exit or ownership at block $expected."
        }
    }
    if ($last.Outcome -eq 'early-exit' -and $last.Id -in $ReviewedEarlyExit) {
        Write-Warning "Counted a reviewed launch failure in block $expected, batch $($last.Batch). Repeat this entire block for timings."
        continue
    }
    if ($last.Outcome -eq 'focus-unchanged' -and $last.Id -cin $ReviewedFocusFailure) {
        $failed = Get-Content -Raw -LiteralPath $paths[$last.Id].FullName | ConvertFrom-Json -DateKind String
        if ($scenario -ne 'warm' -or $failed.Outcome -ne 'focus-unchanged' -or $failed.InputGuard -or
            $failed.KeyCount -ne 1 -or $failed.ContentMs -le 0 -or $failed.KeyMs -lt $failed.ContentMs -or
            $null -ne $failed.InteractiveMs -or $failed.CloseMs -lt $failed.KeyMs -or
            $failed.HostExitMs -lt $failed.CloseMs -or $failed.ShutdownMs -le 0 -or
            $failed.Samples[-1].Count -ne 0 -or $failed.Samples[-1].Ms -lt ($failed.HostExitMs + 5000) -or
            @($failed.Processes | Where-Object Pid -eq $failed.Host).Count -ne 1 -or
            @($failed.Processes | Where-Object { $null -eq $_.ExitMs -or $_.ExitCode -ne 0 }).Count) {
            throw "Incomplete focus failure evidence in block $expected."
        }
        Write-Warning "Counted a failed keyboard interaction in block $expected, batch $($last.Batch). Repeat this entire block for timings."
        continue
    }
    if ($scenario -eq 'warm' -and $last.Outcome -in 'interrupted','key-rejected' -and $last.KeyCount -eq '0' -and
        $last.InputGuard -ne 'dispatch') {
        Write-Warning "Excluded interrupted block $expected in batch $($last.Batch). No navigation key was sent on the interruption."
        continue
    }
    if ($last.Outcome -ne 'success' -or $trials.Count -ne 3) { throw "Incomplete or failed block $expected." }
    foreach ($run in $trials) { $run.Selected = $true }
    $expected++
}
$rows | Export-Csv -NoTypeInformation -LiteralPath $all
if ($expected -ne $Blocks + 1) { throw "Expected $Blocks complete blocks, found $($expected - 1)." }
$selected = @($rows | Where-Object Selected | ForEach-Object { $paths[$_.Id].FullName })
$cycles = foreach ($label in $labels) {
    $app = if ($label -eq 'native') { 'Native' } else { 'Studio' }
    & "$PSScriptRoot/Verify-Cycles.ps1" -Directory $selected -Scenario $scenario -Label $label -App $app -Expected $Blocks -RequireKeyboard:($scenario -eq 'warm') |
        Select-Object @{N='Label';E={$label}},*
}
$cycles | Export-Csv -NoTypeInformation -LiteralPath "$Prefix-exit.csv"
$csv = "$Prefix-runs.csv"
& "$PSScriptRoot/Summarize.ps1" -Directory $selected -Csv $csv -IdleCsv "$Prefix-idle.csv" |
    Export-Csv -NoTypeInformation -LiteralPath "$Prefix-summary.csv"
if ($scenario -eq 'idle') {
    # One starting observation plus the 120 one-second intervals per run.
    $points = @(Import-Csv -LiteralPath "$Prefix-idle.csv" | Group-Object Id)
    if ($points.Count -ne $selected.Count -or @($points | Where-Object {
        $_.Count -ne 121 -or [double]$_.Group[0].ElapsedMs -ne 0 -or [double]$_.Group[-1].ElapsedMs -lt 119000
    }).Count) { throw 'Incomplete two-minute idle observation.' }
}
if ($Blocks -gt 1) {
    $estimates = foreach ($pair in @('01','02','12')) {
        & "$PSScriptRoot/Compare.ps1" -Csv $csv -Profile $profile -Scenario $scenario -BlockSize 3 -Control $labels[[int]::Parse($pair[0].ToString())] -Candidate $labels[[int]::Parse($pair[1].ToString())]
    }
    if (!$estimates -or @($estimates | Where-Object Pairs -ne $Blocks).Count) { throw 'Missing paired results.' }
    $estimates | Export-Csv -NoTypeInformation -LiteralPath "$Prefix-pairs.csv"
}
$cycles
