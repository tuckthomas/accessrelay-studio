using System.Runtime.InteropServices;
using AccessRelayStudio.Core;
using AccessRelayStudio.Desktop;
using AccessRelayStudio.Vision;
using Windows.Graphics;

/// <summary>Checks the overlay over another app's window with real windows and pixels, but no game.</summary>
internal static class GameOverlayChecks
{
    internal static void Run()
    {
        CheckGeometry();
        CheckWindows();
        Console.WriteLine("Game overlay: geometry, stacking, following and drawing passed.");
    }

    private static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }

    [DllImport("user32.dll")] private static extern nint SendMessageW(nint hwnd, uint msg, nuint w, nint l);

    internal static void CheckCaptions()
    {
        foreach (int w in new[] { 380, 1000, 1920, 2560 })
        foreach (string position in new[] { "bottom", "top", "custom" })
        {
            int h = w * 9 / 16;
            var r = CaptionPlacement.Fit(w, h, new CaptionSettings { Position = position, X = 100, Y = 100 });
            Require(r.X >= 0 && r.Y >= 0 && r.X + r.Width <= w && r.Y + r.Height <= h, "Caption area clipped.");
            Require(position != "bottom" || r.X >= w * .34 || r.Y + r.Height <= h * .62, "Caption covers the speaker indicator.");
        }
        // Hidden, no activation, no synthetic input to any existing window.
        nint window = CreateWindowExW(0x08000020, "STATIC", "Caption test", 0, 0, 0, 320, 120, 0, 0, 0, 0);
        try
        {
            CaptionInput.Attach(window);
            Require(SendMessageW(window, 0x84, 0, 0) == -1 && SendMessageW(window, 0x21, 0, 0) == 3,
                "Caption window intercepted clicks or requested activation.");
        }
        finally { if (window != 0) DestroyWindow(window); }
        Console.WriteLine("PASS caption layout, hit testing and non-activation.");
    }

    private static void CheckGeometry()
    {
        Require(PictureFit.Center(1000, 1000, 1600, 900) == new PictureFit(0, 218.75, 1000, 562.5), "The picture was not centered.");
        Require(PictureFit.Center(1000, 1000, 0, 900) == default, "A missing picture produced a position.");
        var fit = PictureFit.Center(1600, 900, 800, 450);
        Require(OverlayGeometry.Outline(new VisionCrop(.25, .5, .5, .25), fit, 1600, 900, 2) == new OverlayOutline(398, 448, 1202, 677, 2),
            "The outline did not surround its region.");
        Require(OverlayGeometry.Outline(null, fit, 1600, 900, 2) == default &&
            OverlayGeometry.Outline(new VisionCrop(double.NaN, 0, 1, 1), fit, 1600, 900, 2) == default, "An invalid region was drawn.");

        var body = Enumerable.Range(0, 17).Select(i => new VisionKeypoint(i / 16d, .5, i == 0 ? .1 : 1)).ToArray();
        VisionScenePerson Person(int id, VisionSceneRole role, bool relevant) => new(id, role, relevant, new(new(0, 0, 1, 1), 1, body));
        List<BoneSegment> bones = [];
        List<JointDot> joints = [];
        var letterbox = PictureFit.Center(1000, 1000, 1600, 900);
        OverlayGeometry.AddGuides(letterbox, new(1600, 900, 1,
        [
            new(VisionGuideInk.Primary, [new(-.5, .5), new(1.5, .5)]),
            new(VisionGuideInk.Secondary, [new(0, 0), new(1, 0)], Estimated: true),
            new(VisionGuideInk.Accent, [new(0, 0), new(0, 1), new(1, 1), new(1, 0),
                new(.7, 0), new(.7, .75), new(.3, .75), new(.3, 0)], Fill: true),
            new(VisionGuideInk.Primary, [new(double.NaN, 0), new(0, 1)])
        ]), bones);
        Require(bones.Single(b => b.Tone == PoseTone.Player) == new BoneSegment(0, 500, 1000, 500),
            "Guide clipping ignored the fitted picture.");
        Require(bones.Count(b => b.Tone == PoseTone.Defender) > 1 &&
            bones.All(b => b.X1 >= 0 && b.X2 <= 1000 && b.Y1 >= 218.75 && b.Y2 <= 781.25),
            "Estimated lines must be dashed and clipped.");
        Require(bones.Count(b => b.Tone == PoseTone.Teammate && b.Y1 == 500 && (b.X2 <= 300 || b.X1 >= 700)) == 2,
            "A concave fill crossed the excluded area.");
        bones.Clear();
        OverlayGeometry.AddPose(fit, null, null, null,
            [Person(1, VisionSceneRole.Subject, true), Person(2, VisionSceneRole.Unknown, true), Person(3, VisionSceneRole.Teammate, false)], bones, joints);
        Require(joints.Count == 32 && bones.Count == 28 && joints.Count(j => j.Tone == PoseTone.Defender) == 16 &&
            joints.All(j => j.Tone != PoseTone.Teammate) && joints[^1].X == 1600, "Pose roles, confidence or positions are wrong.");
    }

    private static void CheckWindows()
    {
        const uint red = 0x000000FF, blue = 0x00FF0000;
        nint game = Window("Overlay check game", 100, 100), other = 0;
        try
        {
            var placement = new DesktopGameOverlayPlacement(game);
            using var outline = new DesktopGameOutlineWindow(_ => blue);
            Pump();
            var bounds = placement.Bounds ?? throw new Exception("The game window was not found.");
            DesktopGameOutlineWindow.Box[] boxes = [new(new(40, 60, 240, 160, 4), red)];
            BoneSegment[] bones = [new(60, 200, 260, 200)];
            Require(!outline.Update(bounds, 1, [], [], []) && !IsWindowVisible(outline.Window), "An empty overlay was shown.");
            Require(outline.Update(bounds, 1, boxes, bones, []) && IsWindowVisible(outline.Window), "The outlines were not shown.");
            placement.Stack([outline.Window]);
            Pump();
            Require(Above(outline.Window, game), "The outlines are not above the game.");
            Require(GetPixel(outline.Window, 41, 100) == red && GetPixel(outline.Window, 160, 200) == blue, "The outlines were not drawn.");
            Require(GetPixel(outline.Window, 140, 110) is not (red or blue), "The inside of a box was filled.");
            var point = new PointInt32(bounds.X + 41, bounds.Y + 100);
            Require(WindowFromPoint(point) != outline.Window, "The outlines would take the game's clicks.");

            SetWindowPos(game, 0, 180, 150, 0, 0, 0x15);
            Pump();
            var moved = placement.Bounds!.Value;
            outline.Update(moved, 1, boxes, bones, []);
            GetWindowRect(outline.Window, out var place);
            Require(moved.X != bounds.X && place.Left == moved.X && place.Top == moved.Y, "The outlines did not follow the game.");

            // Another app in front of the game must also be in front of its outlines.
            other = Window("Overlay check other app", 180, 150);
            SetForegroundWindow(other);
            Pump();
            if (GetForegroundWindow() == other)
            {
                placement.Stack([outline.Window]);
                Require(Above(other, outline.Window) && Above(outline.Window, game), "The outlines cover an unrelated app.");
            }
            ShowWindow(game, 6 /* SW_MINIMIZE */);
            Pump();
            Require(placement.Bounds is null && placement.TargetExists, "A minimized game still has a place on screen.");
        }
        finally
        {
            if (other != 0) DestroyWindow(other);
            DestroyWindow(game);
        }
        Require(!new DesktopGameOverlayPlacement(game).TargetExists, "A closed game window still exists.");
    }

    private static nint Window(string title, int x, int y)
    {
        nint window = CreateWindowExW(0, "STATIC", title, 0x10CF0000 /* visible, overlapped */, x, y, 480, 360, 0, 0, 0, 0);
        return window != 0 ? window : throw new Exception("The check could not open a window.");
    }

    private static uint GetPixel(nint window, int x, int y)
    {
        nint context = GetDC(window);
        try { return GetPixelColor(context, x, y); }
        finally { ReleaseDC(window, context); }
    }

    private static bool Above(nint upper, nint lower)
    {
        while ((lower = GetWindow(lower, 3)) != 0) if (lower == upper) return true;
        return false;
    }

    private static void Pump()
    {
        for (int i = 0; i < 20; i++)
        {
            while (PeekMessageW(out var message, 0, 0, 0, 1)) { TranslateMessage(ref message); DispatchMessageW(ref message); }
            Thread.Sleep(10);
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Message { public nint Window; public uint Id; public nuint Key; public nint Data; public uint Time; public int X, Y; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CreateWindowExW(uint exStyle, string name, string title, uint style, int x, int y,
        int width, int height, nint parent, nint menu, nint instance, nint data);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint window, int command);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Rect rect);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(PointInt32 point);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern nint GetDC(nint window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint window, nint context);
    [DllImport("gdi32.dll", EntryPoint = "GetPixel")] private static extern uint GetPixelColor(nint context, int x, int y);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern bool PeekMessageW(out Message message, nint window, uint first, uint last, uint remove);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Message message);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern nint DispatchMessageW(ref Message message);
}
