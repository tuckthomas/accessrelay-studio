[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$interfaceDirectory = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../src/AccessRelayStudio/DesktopUi'))
$pnpmScript = Join-Path $PSScriptRoot 'Invoke-StudioPnpm.ps1'
if (-not (Test-Path -LiteralPath (Join-Path $interfaceDirectory 'node_modules/.bin/vite.cmd'))) {
    & $pnpmScript --dir $interfaceDirectory install --frozen-lockfile
    if ($LASTEXITCODE -ne 0) { throw 'Desktop interface dependency installation failed.' }
}
& $pnpmScript --dir $interfaceDirectory build
if ($LASTEXITCODE -ne 0) { throw 'Desktop interface build failed. The existing installation was left unchanged.' }
if (-not (Test-Path -LiteralPath (Join-Path $interfaceDirectory 'dist/index.html') -PathType Leaf)) {
    throw 'The desktop interface build did not produce its entry point.'
}
