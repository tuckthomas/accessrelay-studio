# Studio launched from a shortcut may have Node and Corepack's cached pnpm, but no pnpm shim on PATH.
$ErrorActionPreference = 'Stop'
$pnpm = Get-Command pnpm -CommandType Application,ExternalScript -ErrorAction SilentlyContinue | Select-Object -First 1
if ($pnpm) {
    & $pnpm.Source @args
    return
}

$homePath = if ($env:COREPACK_HOME) { $env:COREPACK_HOME } else { Join-Path $env:LOCALAPPDATA 'node/corepack' }
$cache = Join-Path $homePath 'v1/pnpm'
$entry = Get-ChildItem -LiteralPath $cache -Directory -Filter '11.*' -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -cmatch '^11\.\d+\.\d+$' } |
    Sort-Object { [version]$_.Name } -Descending |
    ForEach-Object { Join-Path $_.FullName 'bin/pnpm.mjs' } |
    Where-Object { [IO.File]::Exists($_) } | Select-Object -First 1
if (!$entry) { throw 'Building the desktop interface requires Node.js and pnpm 11 on the development PC.' }
& node $entry @args
