using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using Microsoft.Win32.SafeHandles;

internal static partial class WindowsObserver
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Entry
    {
        public int Size, Usage, Pid;
        public nuint Heap;
        public int Module, Threads, Parent, Priority, Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
    }

    // PROCESS_MEMORY_COUNTERS_EX2 on Windows x64. PrivateUsage is commit, not working set.
    [StructLayout(LayoutKind.Sequential)]
    private struct Memory
    {
        public int Size, Faults;
        public long Peak, WorkingSet, PeakPaged, Paged, PeakNonPaged, NonPaged, Pagefile, PeakPagefile,
            PrivateUsage, PrivateWorkingSetSize, SharedCommit;
    }

    [DllImport("kernel32")] private static extern SafeFileHandle CreateToolhelp32Snapshot(int flags, int pid);
    [DllImport("kernel32")] private static extern bool Process32FirstW(SafeFileHandle snapshot, ref Entry entry);
    [DllImport("kernel32")] private static extern bool Process32NextW(SafeFileHandle snapshot, ref Entry entry);
    [DllImport("kernel32")] internal static extern SafeProcessHandle OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32")] internal static extern bool GetProcessTimes(SafeProcessHandle handle, out long created,
        out long exited, out long kernel, out long user);
    [DllImport("kernel32")] internal static extern bool GetExitCodeProcess(SafeProcessHandle handle, out int code);
    [DllImport("psapi")] private static extern bool GetProcessMemoryInfo(SafeProcessHandle handle, ref Memory data, int size);
    [DllImport("user32")] internal static extern bool IsWindowVisible(nint window);
    [DllImport("user32")] internal static extern bool IsIconic(nint window);
    [DllImport("user32")] private static extern nint GetForegroundWindow();
    internal static bool IsForeground(nint window) => window != 0 && GetForegroundWindow() == window;
    [DllImport("user32")] private static extern nint GetWindowLongPtrW(nint window, int index);
    [DllImport("user32")] private static extern bool GetLayeredWindowAttributes(nint window, out uint key, out byte alpha, out uint flags);
    internal static bool IsBackgroundWindow(nint window)
    {
        // WS_VISIBLE is needed for UI Automation. Check opacity and input isolation separately.
        const int required = 0x80000 /* WS_EX_LAYERED */ | 0x20 /* WS_EX_TRANSPARENT */ | 0x08000000 /* WS_EX_NOACTIVATE */;
        return !IsForeground(window) && (GetWindowLongPtrW(window, -20) & required) == required &&
            GetLayeredWindowAttributes(window, out _, out byte alpha, out uint flags) &&
            (flags & 2 /* LWA_ALPHA */) != 0 && alpha == 0;
    }
    [DllImport("user32")] private static extern int GetWindowThreadProcessId(nint window, out int pid);
    [DllImport("user32")] private static extern bool PostMessageW(nint window, int message, nint key, nint data);
    [DllImport("user32")] private static extern bool GetGUIThreadInfo(int thread, ref GuiInfo info);
    [DllImport("user32")] private static extern nint GetDC(nint window);
    [DllImport("user32")] private static extern int ReleaseDC(nint window, nint dc);
    [DllImport("gdi32")] private static extern uint GetPixel(nint dc, int x, int y);
    [DllImport("user32")] private static extern uint GetDpiForWindow(nint window);
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }

    // Sample the middle of Studio's 3 CSS pixel focus outline at a 3 px offset.
    // The light and dark tokens are in DesktopUi/src/tokens.css. COLORREF uses BGR.
    private static bool Outline(nint window, AutomationElement button)
    {
        var rect = button.Current.BoundingRectangle;
        int x = (int)Math.Floor(rect.Left - 4.5 * GetDpiForWindow(window) / 96);
        int y = (int)(rect.Top + rect.Height / 2);
        if (GetAncestor(WindowFromPoint(new() { X = x, Y = y }), 2) != window) return false;
        var dc = GetDC(0);
        try { return GetPixel(dc, x, y) is 0x556C27 or 0xC3F998; }
        finally { ReleaseDC(0, dc); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiInfo
    {
        public int Size, Flags;
        public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }

    internal record struct Row(int Pid, int Parent, string Name);
    internal static List<Row> Snapshot()
    {
        using var snapshot = CreateToolhelp32Snapshot(2, 0);
        Entry entry = new() { Size = Marshal.SizeOf<Entry>() };
        if (snapshot.IsInvalid || !Process32FirstW(snapshot, ref entry)) throw new InvalidOperationException("Process snapshot failed.");
        var rows = new List<Row>();
        do { rows.Add(new(entry.Pid, entry.Parent, entry.Name)); }
        while (Process32NextW(snapshot, ref entry));
        return rows;
    }

    internal static (long WorkingSet, long Commit)? ReadMemory(SafeProcessHandle handle)
    {
        Memory data = new() { Size = Marshal.SizeOf<Memory>() };
        return GetProcessMemoryInfo(handle, ref data, data.Size) ? (data.PrivateWorkingSetSize, data.PrivateUsage) : null;
    }

    internal static bool BelongsTo(nint window, int host)
    {
        GetWindowThreadProcessId(window, out var owner);
        return owner == host;
    }

    [DllImport("user32")] private static extern nint SendMessageTimeoutW(nint window, uint message, nuint key,
        nint data, uint flags, uint timeoutMs, out nuint result);

    // WM_NULL has no side effects. Ignore a window destroyed during the call.
    internal static bool? Responds(nint window, int host)
    {
        if (!BelongsTo(window, host)) return null;
        bool responded = SendMessageTimeoutW(window, 0, 0, 0, 3, 250, out _) != 0;
        return BelongsTo(window, host) ? responded : null;
    }

    internal static bool Close(nint window, int host) => BelongsTo(window, host) && PostMessageW(window, 0x10, 0, 0);

    internal static AutomationElement? Find(AutomationElement root, string name, bool focusable = false)
    {
        Condition match = new PropertyCondition(AutomationElement.NameProperty, name, PropertyConditionFlags.IgnoreCase);
        if (focusable) match = new AndCondition(match, new PropertyCondition(AutomationElement.IsKeyboardFocusableProperty, true));
        var item = root.FindFirst(TreeScope.Descendants, match);
        return item != null && !item.Current.IsOffscreen && !item.Current.BoundingRectangle.IsEmpty ? item : null;
    }

    [DllImport("user32")] private static extern uint SendInput(uint count, Input[] input, int size);
    [DllImport("user32")] private static extern short GetAsyncKeyState(int key);
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Input
    {
        [FieldOffset(0)] public int Type;
        [FieldOffset(8)] public ushort Key;
        [FieldOffset(12)] public int Flags;
        [FieldOffset(20)] public uint MouseFlags;
    }
    [DllImport("user32")] private static extern bool GetCursorPos(out Point position);
    [DllImport("user32")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32")] private static extern nint WindowFromPoint(Point position);
    [DllImport("user32")] private static extern nint GetAncestor(nint window, int flags);
    private static bool SelectWorkspace(nint window, int host, AutomationElement first)
    {
        var rect = first.Current.BoundingRectangle;
        var target = new Point { X = (int)(rect.Left + rect.Width / 2), Y = (int)(rect.Top + rect.Height / 2) };
        bool Safe() => BelongsTo(window, host) && GetForegroundWindow() == window && GetAncestor(WindowFromPoint(target), 2) == window
            && !new[] { 1, 2, 4, 16, 17, 18, 91, 92 }.Any(key => GetAsyncKeyState(key) < 0);
        bool AtTarget() => GetCursorPos(out var p) && p.X == target.X && p.Y == target.Y;
        if (first.Current.Name != "Dashboard" || !Safe() || !GetCursorPos(out var before) || !SetCursorPos(target.X, target.Y)) return false;
        try
        {
            return Safe() && AtTarget() && SendInput(2, [new() { MouseFlags = 2 }, new() { MouseFlags = 4 }], Marshal.SizeOf<Input>()) == 2;
        }
        finally { if (AtTarget()) SetCursorPos(before.X, before.Y); }
    }
    // Both shells can route keyboard input into their embedded browser.
    private static bool Navigate(nint window, Run run)
    {
        // Preserve why an input was withheld without recording a window, key or process identifier.
        bool Reject(string reason) { run.InputGuard = reason; return false; }
        GuiInfo info = new() { Size = Marshal.SizeOf<GuiInfo>() };
        int tid = GetWindowThreadProcessId(window, out int pid);
        if (!GetGUIThreadInfo(run.App == "Xbox" ? 0 : tid, ref info)) return Reject("thread");
        if (pid != run.Host || GetForegroundWindow() != window) return Reject("foreground");
        if (info.Focus == 0 || info.Active != window) return Reject("focus");
        if (!BelongsTo(info.Focus, run.Host) && !(run.App == "Xbox" && run.Browser != 0 &&
                BelongsTo(info.Focus, run.Browser) && GetAncestor(info.Focus, 2) == window))
            return Reject("owner");
        if (new[] { 9, 16, 17, 18, 40, 91, 92 }.Any(k => GetAsyncKeyState(k) < 0)) return Reject("busy");
        if (GetForegroundWindow() != window) return Reject("changed");
        return SendInput(2, [new() { Type = 1, Key = 9 }, new() { Type = 1, Key = 9, Flags = 2 }],
            Marshal.SizeOf<Input>()) == 2 || Reject("dispatch");
    }

    [DllImport("user32")] private static extern bool ShowWindowAsync(nint window, int command);

    private delegate bool EnumWindow(nint window, nint data);
    [DllImport("user32")] private static extern bool EnumWindows(EnumWindow callback, nint data);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint window, System.Text.StringBuilder text, int max);

    internal static void CheckPresentation(nint window, Run run, Func<string, Sample> take)
    {
        using var browser = Process.GetProcessById(run.Browser);
        nint handle = browser.MainWindowHandle;
        if (!BelongsTo(window, run.Host) || handle == 0 || !BelongsTo(handle, run.Browser))
            throw new InvalidOperationException("Missing verification window.");
        var root = AutomationElement.FromHandle(handle);
        nint Detached()
        {
            nint player = 0;
            EnumWindows((candidate, _) =>
            {
                if (candidate == window || !IsWindowVisible(candidate) || !BelongsTo(candidate, run.Host)) return true;
                var title = new System.Text.StringBuilder(128);
                if (GetWindowText(candidate, title, title.Capacity) != 0 && title.ToString() == "Capture — AccessRelay Studio")
                    player = candidate;
                return player == 0;
            }, 0);
            return player;
        }
        void Wait(string expected, Func<bool> ready)
        {
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed.TotalSeconds < 12 && BelongsTo(window, run.Host))
            {
                if (ready()) return;
                take("transition");
                Thread.Sleep(100);
            }
            throw new InvalidOperationException("Did not observe " + expected);
        }
        void Invoke(string label)
        {
            AutomationElement? button = null;
            Wait(label, () => (button = Find(root, label, true)) != null);
            if (root.Current.ProcessId != run.Browser ||
                !button!.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern))
                throw new InvalidOperationException("Cannot invoke " + label);
            ((InvokePattern)pattern).Invoke();
        }
        void Observe(string mode)
        {
            for (int i = 0; i < 8; i++)
            {
                take("transition");
                Thread.Sleep(250);
            }
            for (int i = 0; i <= 6; i++)
            {
                if (i != 0) Thread.Sleep(1000);
                var sample = take("mode-" + mode);
                if (sample.PrivateWs == null || sample.Visible != (mode != "minimized") ||
                    !BelongsTo(window, run.Host) || IsIconic(window) != (mode == "minimized"))
                    throw new InvalidOperationException("Lost the expected " + mode + " presentation.");
            }
        }
        Observe("visible");
        ShowWindowAsync(window, 6); // SW_MINIMIZE
        Wait("minimize", () => IsIconic(window));
        Observe("minimized");
        ShowWindowAsync(window, 9); // SW_RESTORE
        Wait("restore", () => !IsIconic(window) && IsWindowVisible(window));
        Observe("restored");
        Invoke("Capture");
        Invoke("Detach");
        Wait("player", () => Detached() != 0);
        Observe("detached");
        var player = Detached();
        if (player == 0 || !Close(player, run.Host))
            throw new InvalidOperationException("Could not close the verification player.");
        Wait("reattachment", () => Detached() == 0 && Find(root, "Detach", true) != null);
        Invoke("Dashboard");
        Wait("dashboard", () => Find(root, "Dashboard") != null);
        Observe("returned");
    }

    // Exercise the bundled Release interface without a debugger. Only navigation controls
    // on the verification host are eligible. Never select devices or start an output.
    internal static void CheckPages(nint window, Run run, Stopwatch elapsed, int soakMinutes)
    {
        using var host = Process.GetProcessById(run.Host);
        const string frame = "Interactive 3D controller. Select a control to edit its mapping.";
        AutomationElement? Browser()
        {
            if (run.Browser == 0) return null;
            using var child = Process.GetProcessById(run.Browser);
            return child.MainWindowHandle == 0 ? null : AutomationElement.FromHandle(child.MainWindowHandle);
        }
        void Record(string page, double time)
        {
            host.Refresh();
            run.Pages.Add(new(page, time, host.HandleCount, host.Threads.Count, elapsed.Elapsed.TotalMilliseconds));
        }
        bool Visit(string button, string marker, bool fromNative = false, bool toNative = false)
        {
            var root = fromNative ? AutomationElement.FromHandle(window) : Browser();
            if (root == null || !BelongsTo(window, run.Host)) { run.Failure = "owner-" + button; return false; }
            // Navigation uses UIA Invoke only, never desktop input. WebView can move the
            // foreground to its child during a transition. Confirm both root and host ownership.
            if (root.Current.ProcessId != (fromNative ? run.Host : run.Browser))
            { run.Failure = "root-owner-" + button; return false; }
            AutomationElement? action = null;
            for (int i = 0; i < 30 && action == null; i++)
            {
                action = Find(root, button, true);
                if (action == null) Thread.Sleep(60);
            }
            if (action == null) { run.Failure = "not-found-" + button; return false; }
            if (!action.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern)) { run.Failure = "no-invoke-" + button; return false; }
            var timer = Stopwatch.StartNew();
            ((InvokePattern)pattern).Invoke();
            while (timer.Elapsed.TotalSeconds < 15 && !host.HasExited)
            {
                try
                {
                    var view = toNative ? AutomationElement.FromHandle(window) : Browser();
                    if (view != null && Find(view, marker) != null &&
                        (button != "Dashboard" || Find(view, frame) == null) &&
                        (button != "Controller" || Find(view, "Reset rotation and zoom", true)?.Current.IsEnabled == true))
                    {
                        Record(button, timer.Elapsed.TotalMilliseconds);
                        return true;
                    }
                }
                catch (Exception e) when (e is COMException or ElementNotAvailableException or InvalidOperationException) { }
                Thread.Sleep(50);
            }
            run.Failure = "missing-" + button; return false;
        }

        if (run.App == "Native" && !Visit("Open Studio", "Dashboard", fromNative: true)) return;
        if (!Visit("Controller", frame) || !Visit("Capture", "Capture settings") ||
            !Visit("Audio & Captions", "Your microphone") ||
            !Visit("Add-ons", "Installed game add-ons, scripts, and controller packs.") || !Visit("Settings", "Studio settings") ||
            !Visit("Dashboard", "Dashboard")) return;
        for (int i = 1; i < 20; i++)
        {
            if (!Visit("Controller", frame)) return;
            Thread.Sleep(500);
            if (!Visit("Dashboard", "Dashboard")) return;
        }
        if (run.App == "Native")
        {
            if (!Visit("Player Home", "Xbox Remote Play", toNative: true) ||
                !Visit("Open Studio", "Dashboard", fromNative: true)) return;
        }
        if (host.WaitForExit(15000)) { run.Failure = "early-exit"; return; }
        Record("Settled", 15000);
        var soak = Stopwatch.StartNew();
        while (soak.Elapsed.TotalMinutes < soakMinutes)
        {
            if (!Visit("Player Home", "Xbox Remote Play", toNative: true)) return;
            if (host.WaitForExit(10000)) { run.Failure = "early-exit"; return; }
            if (!Visit("Open Studio", "Dashboard", fromNative: true) || !Visit("Controller", frame)) return;
            if (host.WaitForExit(10000)) { run.Failure = "early-exit"; return; }
            if (!Visit("Dashboard", "Dashboard")) return;
            if (host.WaitForExit(10000)) { run.Failure = "early-exit"; return; }
            Record("Settled", 10000);
        }
    }

    internal static void CheckHome(nint window, Stopwatch timer, Run run, string content, string from, string to)
    {
        nint browser = 0;
        nint initialWindow = run.WaitForForeground ? GetForegroundWindow() : 0;
        double? foregroundSince = null;
        while (timer.Elapsed.TotalSeconds < 30)
        {
            try
            {
                if (run.WaitForForeground)
                {
                    if (GetForegroundWindow() == window) foregroundSince ??= timer.Elapsed.TotalMilliseconds;
                    else foregroundSince = null;
                }
                if (browser == 0 && run.App == "Studio")
                {
                    if (run.Browser == 0) { Thread.Sleep(20); continue; }
                    using var child = Process.GetProcessById(run.Browser);
                    browser = child.MainWindowHandle;
                    if (browser == 0) { Thread.Sleep(20); continue; }
                }
                var root = AutomationElement.FromHandle(browser != 0 ? browser : window);
                if (Find(root, content) != null)
                {
                    run.ContentMs ??= timer.Elapsed.TotalMilliseconds;
                    if (run.AccessibleHome)
                    {
                        // Measure the providers, without moving focus or synthesizing any input.
                        // A keyboard response and actual screen-reader speech are separate outcomes.
                        if (Find(root, from, true)?.Current.IsEnabled == true &&
                            Find(root, to, true)?.Current.IsEnabled == true)
                        {
                            run.AccessibleReadyMs = timer.Elapsed.TotalMilliseconds;
                            return;
                        }
                        Thread.Sleep(25);
                        continue;
                    }
                    if (run.Passive) return;
                    var first = Find(root, from, true);
                    var next = Find(root, to, true);
                    if (first != null && next != null)
                    {
                        if (run.WaitForForeground && run.ForegroundWaitMs == null)
                        {
                            // A fast native window can expose both controls before initial
                            // activation. Never request activation, retry an input, or
                            // subtract the observer's wait from the interaction time.
                            double started = timer.Elapsed.TotalMilliseconds;
                            while (true)
                            {
                                double now = timer.Elapsed.TotalMilliseconds;
                                var current = GetForegroundWindow();
                                if (current == window) foregroundSince ??= now;
                                else foregroundSince = null;
                                run.ForegroundWaitMs = now - started;
                                if (!BelongsTo(window, run.Host) || now - started >= 3000 ||
                                    (current != window && current != 0 && current != initialWindow))
                                { run.Failure = "interrupted"; return; }
                                // A newly activated window can lose foreground for a few
                                // milliseconds during the handoff. Observe it before input.
                                if (now - foregroundSince >= 150) break;
                                Thread.Sleep(10);
                            }
                        }
                        if (run.FrameHelper != null)
                        {
                            ObserveFocus(window, timer, run, root, content, first, next);
                            return;
                        }
                        if (run.App == "Studio")
                        {
                            if (!SelectWorkspace(window, run.Host, first)) { run.Failure = "interrupted"; return; }
                        }
                        else if (GetForegroundWindow() == window && BelongsTo(window, run.Host))
                        {
                            if (!run.WaitForForeground || !first.Current.HasKeyboardFocus) first.SetFocus();
                        }
                        else { run.Failure = "interrupted"; return; }
                        for (int i = 0; i < 100 && !first.Current.HasKeyboardFocus; i++) Thread.Sleep(10);
                        if (!first.Current.HasKeyboardFocus) { run.Failure = "initial-focus"; return; }
                        run.KeyMs = timer.Elapsed.TotalMilliseconds;
                        if (!Navigate(window, run)) { run.Failure = "key-rejected"; return; }
                        run.KeyCount++;
                        while (timer.Elapsed.TotalMilliseconds - run.KeyMs < 2000)
                        {
                            if (next.Current.HasKeyboardFocus && !next.Current.IsOffscreen && GetForegroundWindow() == window
                                && (run.App != "Studio" || Outline(window, next)))
                            { run.InteractiveMs = timer.Elapsed.TotalMilliseconds; return; }
                            if (run.App == "Xbox" && run.KeyCount == 1 && timer.Elapsed.TotalMilliseconds - run.KeyMs >= 350
                                && first.Current.HasKeyboardFocus && !first.Current.IsOffscreen)
                            {
                                if (!Navigate(window, run)) { run.Failure = "key-rejected"; return; }
                                run.KeyCount++;
                            }
                            Thread.Sleep(10);
                        }
                        run.Failure = "focus-unchanged"; return;
                    }
                }
            }
            catch (Exception error) when (error is ElementNotAvailableException or InvalidOperationException or COMException)
            {
                if (run.KeyMs != null) { run.Failure = "focus-lost"; return; }
            }
            Thread.Sleep(25);
        }
        run.Failure = run.ContentMs == null ? "content-timeout" : "controls-timeout";
    }
}
