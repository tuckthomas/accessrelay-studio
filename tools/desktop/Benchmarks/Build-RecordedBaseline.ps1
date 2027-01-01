#Requires -Version 7.5
# Compile the same passive measurements into the detached baseline verifier.
# Do not edit, check out or publish either frozen repository.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$FrozenStudio,
    [Parameter(Mandatory)][string]$FrozenMarketplace,
    [Parameter(Mandatory)][string]$ArtifactsPath
)

$ErrorActionPreference = 'Stop'
$studio = (Get-Item -LiteralPath $FrozenStudio).FullName
$marketplace = (Get-Item -LiteralPath $FrozenMarketplace).FullName
$candidate = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
$output = [IO.Path]::GetFullPath($ArtifactsPath)
if (Test-Path -LiteralPath $output) { throw 'Choose a new, private output directory.' }
foreach ($repo in $studio,$marketplace,$candidate) {
    if ($output.StartsWith($repo.TrimEnd('\','/') + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Keep benchmark outputs outside both source checkouts.'
    }
}

function Assert-FrozenRevision([string]$Repository, [string]$Revision) {
    $actual = git -C $Repository rev-parse HEAD
    if ($LASTEXITCODE -ne 0 -or $actual -ne $Revision) { throw "Unexpected revision at $Repository." }
    $status = git -C $Repository status --porcelain
    if ($LASTEXITCODE -ne 0 -or $status) { throw "Expected a clean checkout at $Repository." }
}

function Assert-BaselinePair {
    Assert-FrozenRevision $studio 'a009dfe49444ee32078e3dcfde00efa9dc413784'
    Assert-FrozenRevision $marketplace '710950712148b51c784783c645521f8378b3952a'
}

Assert-BaselinePair
$harness = Join-Path $candidate 'src/AccessRelayStudio/WindowsVerification'
$project = Join-Path $studio 'src/AccessRelayStudio/WindowsVerification'
$targets = Join-Path $output 'RecordedDecode.targets'
[void](New-Item -ItemType Directory -Path $output)
$entry = @'
using var decoderCoverage = VerificationTrace.Open();
if (args is ["--recorded-decode", var gameRoot, var packetTable, var decoderKind, var length, var ringMode, var resultsFile])
{
    XboxAbBenchmark.RecordedDecode(gameRoot, packetTable, decoderKind, length, ringMode, resultsFile);
    return;
}

'@
$original = [IO.File]::ReadAllText("$project/Program.cs")
$at = $original.IndexOf('// Allow optional --xbox-backend', [StringComparison]::Ordinal)
if ($at -lt 0) { throw 'Unknown frozen entry point.' }
[IO.File]::WriteAllText("$output/Entry.cs", $original.Insert($at, $entry + [Environment]::NewLine))

# Both branches use process creation FILETIME. Only the candidate exposes it through BenchmarkProcess.
$clock = [IO.File]::ReadAllText("$harness/VerificationTrace.cs")
$before = 'long birth = BenchmarkProcess.StartFileTimeUtc ?? throw new InvalidOperationException("No process creation time.");'
$after = 'using var process = Process.GetCurrentProcess(); long birth = process.StartTime.ToFileTimeUtc();'
if (!$clock.Contains($before)) { throw 'Unexpected verifier clock implementation.' }
[IO.File]::WriteAllText("$output/VerificationTrace.cs", $clock.Replace($before, $after))
[IO.File]::WriteAllText($targets, @'
<Project>
  <ItemGroup Condition="'$(MSBuildProjectName)' == 'WindowsVerification'">
    <Compile Remove="Program.cs" />
    <Compile Include="$(MSBuildThisFileDirectory)Entry.cs" />
    <Compile Include="$(MSBuildThisFileDirectory)VerificationTrace.cs" />
    <Compile Include="$(ReplayHarness)\RecordedDecoderChecks.cs" />
    <Compile Include="$(ReplayHarness)\RecordedPacketIndex.cs" />
    <Compile Include="$(ReplayHarness)\RecordedPixelChecks.cs" />
    <Compile Include="$(ReplayHarness)\..\Diagnostics\SystemPerformanceMonitor.cs" />
  </ItemGroup>
</Project>
'@)
dotnet build "$project/WindowsVerification.csproj" --artifacts-path $output -c Release -m:1 `
    -p:UseSharedCompilation=false "-p:CustomAfterMicrosoftCommonTargets=$targets" "-p:ReplayHarness=$harness"
if ($LASTEXITCODE -ne 0) { throw 'Failed to build the frozen verifier.' }
Assert-BaselinePair
Get-FileHash -LiteralPath "$output/bin/WindowsVerification/release/WindowsVerification.dll"
