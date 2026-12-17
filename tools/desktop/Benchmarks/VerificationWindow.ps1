# Match the test process and its own host window without putting test labels in the UI.
if (!('StudioWindowIdentity' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class StudioWindowIdentity {
    [DllImport("user32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
    public static extern IntPtr GetPropW(IntPtr hwnd, string name);
}
'@
}
function Test-StudioVerificationHost([Diagnostics.Process]$Process) {
    $hwnd = $Process.MainWindowHandle
    if (!$hwnd) { return $false }
    if ([StudioWindowIdentity]::GetPropW($hwnd, 'AccessRelayStudio.IsolatedHost').ToInt64() -eq $Process.Id) { return $true }
    # Comparison runs also target older test binaries with the original window title.
    return $Process.MainWindowTitle.EndsWith('· Verification', [StringComparison]::Ordinal)
}
