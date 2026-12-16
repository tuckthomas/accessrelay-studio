const assert = require('node:assert/strict');
const { execFileSync } = require('node:child_process');
module.exports = function verifyListener(port, child) {
  assert(/^\d{4,5}$/.test(port) && /^[1-9]\d*$/.test(child));
  execFileSync('pwsh', ['-NoProfile', '-NonInteractive', '-Command',
    '$ErrorActionPreference="Stop";$r=@(Get-NetTCPConnection -State Listen -LocalPort ' + port + ');' +
    'if (!$r.Count -or @($r|Where-Object {$_.LocalAddress -notin "127.0.0.1","::1" -or $_.OwningProcess -ne ' + child +
    '}).Count){throw "The isolated browser does not own the loopback listener."}'], { windowsHide: true, timeout: 6000 });
};
