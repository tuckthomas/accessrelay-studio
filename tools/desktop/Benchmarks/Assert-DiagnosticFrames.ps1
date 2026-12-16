function Assert-DiagnosticFrames([string]$Manifest) {
    $doc = Get-Content -Raw -LiteralPath $Manifest | ConvertFrom-Json
    $folder = Split-Path -Parent $Manifest
    if (!$doc.finalized -or $doc.failed -or $doc.storedFrames -lt 2 -or $doc.frames.Count -ne $doc.observedFrames -or
        $doc.storedFrames + $doc.droppedFrames -ne $doc.observedFrames -or (Test-Path -LiteralPath ($Manifest + '.tmp'))) {
        throw 'Close did not finalize the diagnostic recording.'
    }
    $images = @($doc.frames | Where-Object file)
    if ($images.Count -ne $doc.storedFrames) { throw 'Stored frame count mismatch.' }
    if (@($images.file | Sort-Object -Unique).Count -ne $images.Count -or
        ($images | Measure-Object compressedBytes -Sum).Sum -ne $doc.compressedBytes) {
        throw 'Repeated frame name or inconsistent recording size.'
    }
    $buffer = [byte[]]::new(65536)
    foreach ($frame in $images) {
        if ($frame.file -notmatch '^frame-[0-9]+\.bgra\.gz$') { throw 'Unexpected frame name.' }
        $file = Get-Item -LiteralPath (Join-Path $folder $frame.file)
        if ($file.LinkType -or $file.Length -ne $frame.compressedBytes -or $frame.width -le 0 -or
            $frame.height -le 0 -or $frame.stride -lt 4*$frame.width) { throw 'Invalid recording image or byte count.' }
        $stream = [IO.File]::Open($file.FullName, 'Open', 'Read', 'None')
        try {
            $gzip = [IO.Compression.GZipStream]::new($stream, [IO.Compression.CompressionMode]::Decompress)
            try {
                $n = 0L
                while (($received = $gzip.Read($buffer, 0, $buffer.Length)) -gt 0) { $n += $received }
                if ($n -ne ([long]$frame.stride * $frame.height)) { throw 'Incomplete diagnostic frame.' }
            } finally { $gzip.Dispose() }
        } finally { $stream.Dispose() }
    }
    Write-Output "PASS finalized $($doc.observedFrames) observations, $($doc.storedFrames) complete images and $($doc.droppedFrames) explicitly skipped images."
}
