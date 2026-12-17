#Requires -Version 5.1
# Standalone first-launch reporting. A missing or failed attempt remains in the denominator.
[CmdletBinding()]
param([Parameter(Mandatory)][ValidatePattern('^[a-zA-Z0-9_-]{1,48}$')][string]$Batch)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/BenchmarkPaths.ps1"
. "$PSScriptRoot/MatchedEstimate.ps1"
$receipts = @(Get-ColdReceipts $Batch)
if (!$receipts.Count) { throw "No Windows boot receipts exist for $Batch." }
$root = [IO.Path]::GetFullPath('artifacts/benchmarks')
$folder = "$root/runs/$Batch"
$out = "$root/reports/$Batch"
$null = [IO.Directory]::CreateDirectory($out)
$runs = @()
if ((Test-Path -LiteralPath $folder -PathType Container) -and
    (Get-ChildItem -LiteralPath $folder -File -Filter '*.json' | Select-Object -First 1)) {
    & "$PSScriptRoot/Summarize.ps1" -Directory $folder -Csv "$out/cold-attempts.csv" | Out-Null
    $runs = @(Import-Csv -LiteralPath "$out/cold-attempts.csv")
}
$seen = @{}
foreach ($row in $runs) {
    Assert-ColdReceipt $row $receipts
    if ($row.Scenario -ne 'cold' -or $seen.ContainsKey($row.BootId) -or $row.XboxHelpers -or
        $row.AccessibleHome -ne 'True' -or $row.Passive -ne 'True' -or $row.Trace -ne 'False' -or
        $row.Resume -ne 'False' -or $row.KeyCount -ne '0' -or $row.InteractiveMs -or $row.KeyMs -or
        $row.IdleSamples -ne '0') { throw "Unmatched or duplicate trial at launch $($row.Order)." }
    $seen[$row.BootId] = $row
}
$attempts = foreach ($claim in $receipts | Sort-Object BootUtc) {
    $row = $seen[$claim.BootId]
    $valid = $row -and $row.Outcome -eq 'success' -and $row.Residual -eq '0' -and $row.ExitCode -eq '0' -and
        $row.Ambiguous -eq '0' -and $row.Unreadable -eq '0' -and $row.NonzeroExits -eq '0' -and
        $row.RecheckedAfterHostExit -eq 'True' -and $row.ShutdownMs -and
        [double]$row.VisibleMs -gt 0 -and [double]$row.ContentMs -ge [double]$row.VisibleMs -and
        [double]$row.AccessibleReadyMs -ge [double]$row.ContentMs -and
        (($row.App -eq 'Xbox' -and $row.RegisteredHost -and $row.HostImage -eq $row.RegisteredHost -and
          ($row.Channel -ne 'labs' -or ($row.LabsRevision -and $row.HostImage -eq 'XboxPcAppFeO.exe'))) -or
         ($row.App -in 'Studio','Native' -and $row.StudioFingerprint -match '^[0-9A-F]{64}$' -and
          ($row.App -ne 'Studio' -or $row.BrowserExitCode -eq '0')))
    [pscustomobject]@{
        Label=$claim.Label; Profile=$claim.Profile; Order=$claim.Order; BootUtc=$claim.BootUtc; Attempt=$claim.Attempt
        Outcome=if (!$row) { 'no-result' } elseif (!$valid -and $row.Outcome -eq 'success') { 'incomplete' } else { $row.Outcome }
        AgeOfBootSeconds=if ($row) { [math]::Round(([DateTimeOffset]::Parse($row.Utc) - [DateTimeOffset]::Parse($claim.BootUtc)).TotalSeconds, 1) }
        Build=$row.Build; App=$row.App; Channel=$row.Channel; StudioFingerprint=$row.StudioFingerprint
        LabsRevision=$row.LabsRevision; Observer=$row.Observer
        VisibleMs=$row.VisibleMs; ContentMs=$row.ContentMs; AccessibleReadyMs=$row.AccessibleReadyMs; ShutdownMs=$row.ShutdownMs
        Scored=$valid
    }
}
$attempts | Export-Csv -NoTypeInformation -LiteralPath "$out/cold-boots.csv"
$summary = foreach ($series in $attempts | Group-Object Label,Profile) {
    $usable = @($series.Group | Where-Object Scored)
    if (@($usable | Group-Object App,Build,Channel,StudioFingerprint,LabsRevision,Observer).Count -gt 1) {
        throw 'Build or observer changed under the same label. Use separate series.'
    }
    foreach ($metric in 'VisibleMs','ContentMs','AccessibleReadyMs','ShutdownMs') {
        $values = [double[]]@($usable | ForEach-Object { [double]$_.$metric })
        [array]::Sort($values)
        [pscustomobject]@{
            Label=$series.Group[0].Label; Profile=$series.Group[0].Profile; Metric=$metric
            Attempts=$series.Count; Completed=$values.Count; FailedOrIncomplete=($series.Count - $values.Count)
            Required=Get-TargetPairs 'cold'
            Median=if ($values.Count) { Get-PairMedian $values }
            P95=if ($values.Count) { $values[[math]::Ceiling(.95 * $values.Count) - 1] }
        }
    }
}
$summary | Export-Csv -NoTypeInformation -LiteralPath "$out/cold-summary.csv"
$summary
