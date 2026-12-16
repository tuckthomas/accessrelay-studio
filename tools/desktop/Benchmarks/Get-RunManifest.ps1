#Requires -Version 7.5
# Index the sanitized attempt tables. A projection of an attempt is not another launch.
[CmdletBinding()]
param([Parameter(Mandatory)][string[]]$Table)

$ErrorActionPreference = 'Stop'
$columns = 'Id','Utc','Label','App','Build','Channel','Profile','Scenario','Order','Trace','Outcome'
$index = @{}
$files = @(Get-Item -LiteralPath $Table | Sort-Object Name)
if (@($files | Group-Object Name | Where-Object Count -gt 1).Count) {
    throw 'Supply each CSV name only once.'
}
foreach ($file in $files) {
    if ($file.PSIsContainer -or $file.Extension -ne '.csv') { throw 'Expected CSV files.' }
    $header = Get-Content -LiteralPath $file.FullName -First 1
    # Skip per-second samples, stage durations, prior manifests and group statistics.
    if ($header -notmatch '"Id"' -or $header -notmatch '"Utc"' -or $header -notmatch '"Outcome"' -or
        $header -match '"SourceTable"') { continue }
    $attemptsName = $file.Name -replace '-(runs|failed)\.csv$','-attempts.csv'
    $subset = $attemptsName -ne $file.Name -and $attemptsName -in $files.Name
    $number = 0
    foreach ($row in (Import-Csv -LiteralPath $file.FullName)) {
        $number++
        if ($row.Id -notmatch '^\d{8}T\d{9}Z-[a-zA-Z0-9._-]+-\d{1,4}-[a-f0-9]{32}$' -or
            !$row.Label -or !$row.Scenario -or !$row.Outcome -or $row.Order -notmatch '^\d+$' -or
            $row.Utc -notmatch '^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?Z$') {
            throw "Review $($file.Name) row $number."
        }
        if ($index.ContainsKey($row.Id)) {
            $source = $index[$row.Id]
            $prefix = $source.SourceTable -replace '-attempts\.csv$',''
            $selected = $source.Selected -eq 'True' -and $file.Name -eq "$prefix-runs.csv"
            $failed = $source.Selected -eq 'False' -and $file.Name -eq "$prefix-failed.csv" -and $row.Outcome -ne 'success'
            if (!$subset -or $source.SourceTable -ne $attemptsName -or $source.Projection -or !($selected -or $failed)) {
                throw "Unexpected duplicate attempt in $($file.Name) row $number."
            }
            foreach ($column in $columns) {
                if ($source.$column -cne $row.$column) { throw "Conflicting $column in $($file.Name) row $number." }
            }
            $source.Projection = $file.Name
            continue
        }
        if ($subset) { throw "Unknown attempt in $($file.Name) row $number." }
        $record = $row | Select-Object -Property ($columns + @('Selected','SourceTable','DataRow','Projection'))
        $record.SourceTable = $file.Name
        $record.DataRow = $number
        $index[$row.Id] = $record
    }
    if (!$number) { throw "Empty run table in $($file.Name)." }
}
if (!$index.Count) { throw 'No desktop attempt tables found.' }
foreach ($item in $index.Values) {
    if ($item.SourceTable -like '*-attempts.csv' -and
        ($item.Selected -notin 'True','False' -or ($item.Selected -eq 'True' -and !$item.Projection))) {
        throw "Missing matrix selection or projection for $($item.SourceTable) row $($item.DataRow)."
    }
}
$index.Values | Sort-Object { [datetimeoffset]::Parse($_.Utc) },Id
