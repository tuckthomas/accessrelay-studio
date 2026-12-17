#Requires -Version 7.5
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$ArtifactsPath = 'artifacts/BenchmarkBuild'
)
$ErrorActionPreference = 'Stop'
$source = Join-Path (Split-Path -Parent $PSScriptRoot) 'tools/desktop/Benchmarks'
$target = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $target) { throw 'Use an empty new output path.' }
$files = 'BenchmarkPaths.ps1','Measure-Cold.ps1','Summarize-Cold.ps1','Summarize.ps1','MatchedEstimate.ps1',
    'Measure-LabsComparison.ps1','Compare-Labs.ps1'
foreach ($name in $files) {
    $tokens = $null
    $errors = $null
    $null = [Management.Automation.Language.Parser]::ParseFile((Join-Path $source $name), [ref]$tokens, [ref]$errors)
    if ($errors.Count) { throw "$name $($errors[0].Message)" }
}
& dotnet publish "$source/DesktopBenchmarks.csproj" -c Release -r win-x64 --self-contained true --artifacts-path $ArtifactsPath -p:PassiveMeasurements=true -o "$target/runner" --nologo
if ($LASTEXITCODE) { throw 'Could not build the measurement kit.' }
foreach ($name in $files) { Copy-Item -LiteralPath "$source/$name" -Destination $target }
Copy-Item -LiteralPath "$source/MeasurementKit.md" -Destination "$target/Readme.md"
Write-Output "Measurement kit available at $target"
