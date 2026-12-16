# Isolated Studio only. The driver supplies $studioProcess and its verified $hwnd.
function Wait-PlayerCondition([string]$Description, [scriptblock]$Test, [int]$Seconds = 15) {
    $until = [datetime]::UtcNow.AddSeconds($Seconds)
    while ([datetime]::UtcNow -lt $until) {
        if ($studioProcess.HasExited) { throw "Studio exited during $Description" }
        try {
            $result = & $Test
            if ($result) { return $result }
        } catch [System.Windows.Automation.ElementNotAvailableException] {}
        Start-Sleep -Milliseconds 100
    }
    throw "Timed out during $Description"
}
function Get-NativeElement([string]$Name) {
    $element = [System.Windows.Automation.AutomationElement]::FromHandle($hwnd)
    $condition = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty, $Name)
    $target = $element.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
    if ($target -and $target.Current.ProcessId -eq $studioProcess.Id -and !$target.Current.IsOffscreen) { return $target }
}
function Wait-NativeText([string]$Name) {
    $null = Wait-PlayerCondition $Name { Get-NativeElement $Name }
    Write-Output "PASS native status $Name"
}
function Wait-NativeButton([string]$Label) {
    return Wait-PlayerCondition $Label {
        $button = Get-NativeElement $Label
        if ($button -and $button.Current.IsEnabled -and $button.Current.IsKeyboardFocusable) { return $button }
    } 25
}
function Invoke-NativeButton([string]$Label) {
    $target = Wait-NativeButton $Label
    $target.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}
if (!('PlayerWindowProbe' -as [type])) {
    Add-Type -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
public static class PlayerWindowProbe {
    delegate bool EnumWindow(IntPtr w, IntPtr data);
    [DllImport("user32")] static extern bool EnumWindows(EnumWindow callback, IntPtr data);
    [DllImport("user32",CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr w, StringBuilder text, int max);
    [DllImport("user32")] static extern int GetWindowThreadProcessId(IntPtr w, out int pid);
    [DllImport("user32")] static extern bool IsWindowVisible(IntPtr w);
    [DllImport("user32")] static extern bool ShowWindowAsync(IntPtr w, int command);
    [DllImport("user32")] static extern bool PostMessageW(IntPtr w, uint msg, IntPtr key, IntPtr data);
    [DllImport("user32")] public static extern bool IsIconic(IntPtr w);
    static bool Player(IntPtr w, int host) {
        int pid;
        if (GetWindowThreadProcessId(w, out pid) == 0 || pid != host || !IsWindowVisible(w)) return false;
        var title = new StringBuilder(128);
        return GetWindowText(w, title, title.Capacity) != 0 && title.ToString() == "Xbox Remote Play — F9 to Stop All";
    }
    [DllImport("user32")] static extern IntPtr GetSystemMenu(IntPtr w, bool revert);
    [DllImport("user32",CharSet=CharSet.Unicode)] static extern int GetMenuString(IntPtr menu, uint item, StringBuilder text, int max, uint flags);
    [DllImport("user32")] static extern IntPtr GetForegroundWindow();
    public static bool Active(IntPtr w) => w == GetForegroundWindow();
    [StructLayout(LayoutKind.Sequential)]
    struct GuiInfo {
        public int Size, Flags;
        public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }
    [DllImport("user32")] static extern bool GetGUIThreadInfo(int id, ref GuiInfo info);
    [DllImport("user32")] static extern IntPtr GetAncestor(IntPtr w, uint kind);
    static bool VerificationHome(IntPtr w, int host) {
        if (GetWindowThreadProcessId(w, out int pid) == 0 || pid != host || !IsWindowVisible(w)) return false;
        var title = new StringBuilder(128);
        return GetWindowText(w, title, title.Capacity) != 0 && title.ToString().EndsWith("· Verification",StringComparison.Ordinal);
    }
    public static string StopFocused(IntPtr player, int host, bool home = false) {
        // Deliver only to the current focus recipient inside this verification window.
        // A global key could land in another program during a window switch.
        var g = new GuiInfo { Size = Marshal.SizeOf<GuiInfo>() };
        if (!(home ? VerificationHome(player,host) : Player(player,host)) || !Active(player) || !GetGUIThreadInfo(0,ref g) ||
            g.Active != player || g.Focus == IntPtr.Zero || GetAncestor(g.Focus,2) != player ||
            GetWindowThreadProcessId(g.Focus,out int pid)==0 || pid != host || !Active(player)) return null;
        if (!PostMessageW(g.Focus,0x100,(IntPtr)0x78,(IntPtr)1))
            throw new InvalidOperationException("F9 was rejected.");
        return g.Focus == player ? (home ? "Home" : "player") : "child";
    }
    public static bool Stop(IntPtr w, int host, bool byKey) {
        if (!Player(w,host)) return false;
        var label = new StringBuilder(128);
        if (GetMenuString(GetSystemMenu(w,false),0x6040,label,label.Capacity,0)==0 ||
            label.ToString().Replace("&","") != "Stop All\tF9") return false;
        return PostMessageW(w,byKey ? 0x100u : 0x112u,(IntPtr)(byKey ? 0x78 : 0x6040), IntPtr.Zero);
    }
    public static IntPtr[] Find(int host) {
        var result = new List<IntPtr>();
        EnumWindows((w,d) => { if (Player(w,host)) result.Add(w); return true; }, IntPtr.Zero);
        return result.ToArray();
    }
    public static bool Minimize(IntPtr w, int host) => Player(w,host) && ShowWindowAsync(w,6);
    public static bool Close(IntPtr w, int host) => Player(w,host) && PostMessageW(w,16,IntPtr.Zero,IntPtr.Zero);
}
"@
}
function Get-PlayerWindows {
    [PlayerWindowProbe]::Find($studioProcess.Id)
}
function Wait-OnePlayer {
    return Wait-PlayerCondition 'one owned player' {
        $players = @(Get-PlayerWindows)
        if ($players.Count -gt 1) { throw 'A duplicate player was visible.' }
        if ($players.Count -eq 1) { return $players[0] }
    }
}
function Wait-PlayerRetirement {
    $null = Wait-PlayerCondition 'player retired' { @(Get-PlayerWindows).Count -eq 0 } 35
    $null = Wait-NativeButton 'Connect'
}
