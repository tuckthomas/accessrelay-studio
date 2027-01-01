using System.Diagnostics;
using System.Drawing.Imaging;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

// Drags a real file from one window into Studio's Create a reference voice dialog, as a person would from File Explorer.
// Moves the mouse, so run it on a test machine. Studio runs with its own empty data folder.
// Pass AccessRelayStudio.exe and a folder for the screenshots.
if (args is not [var studio, var evidence, .. var mode]) throw new ArgumentException("Pass AccessRelayStudio.exe and a folder for the screenshots.");
if (Environment.IsPrivilegedProcess && mode is []) return RunAsNormalUser();
Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
Directory.CreateDirectory(evidence);
string data = Directory.CreateTempSubdirectory("AccessRelay-drop-").FullName, clip = Path.Combine(data, "dropped clip.wav");
WriteTone(clip);
int port = Random.Shared.Next(18500, 32000);
using var app = new Process { StartInfo = new ProcessStartInfo(Path.GetFullPath(studio), ["--ui-verification-data", data, "--ui-interactive", "--ui-offline", "--ui-debug-port", port.ToString()])
    { WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(studio))! } };
bool started = false;
Console.WriteLine("Running as administrator: " + Environment.IsPrivilegedProcess + ".");
try
{
    // Opening Studio mid-drag can steal focus from the plain-window control test.
    CheckDrag();
    started = app.Start();
    if (!started) throw new InvalidOperationException("Studio did not start.");
    using var page = await Page.ConnectAsync(port, app);
    nint window = app.MainWindowHandle;
    Native.MoveWindow(window, 200, 0, 1000, 720, true);
    Native.SetForegroundWindow(window);
    await page.ClickAsync("aside button", "Audio & Captions");
    await page.ClickAsync("[role=tab]", "Your voices");
    await page.ClickAsync("button", "Create reference voice");
    await page.WaitAsync("document.querySelector('dialog[open]')?.innerText.includes('Browse files')", "the dialog");
    await Task.Delay(2000);
    if (Native.HasFileDialog(app.Id)) throw new Exception("The file browser opened by itself.");
    Console.WriteLine("PASS the dialog opened without the file browser.");
    Shot("before");

    await page.WaitAsync("(window.dropLog = {}, ['dragenter', 'dragover', 'dragleave', 'drop'].forEach(type => window.addEventListener(type, event => dropLog[type + ' ' + [...event.dataTransfer.types]] = (dropLog[type + ' ' + [...event.dataTransfer.types]] ?? 0) + 1, true)), true)", "its events");
    Native.GetWindowRect(window, out var area);
    var target = new Point((area.Left + area.Right) / 2, (area.Top + area.Bottom) / 2);
    Console.WriteLine($"Dropping at {target}, on {Native.Describe(target)}. Studio is process {app.Id}, at {area.Left},{area.Top} to {area.Right},{area.Bottom}.");
    foreach (string line in Native.DropTargets(app.Id)) Console.WriteLine("Accepts drops: " + line);
    Drag(clip, target);
    Console.WriteLine("The page saw " + await page.ReadAsync("JSON.stringify(dropLog)"));
    await page.WaitAsync("document.querySelector('dialog[open]')?.innerText.includes('dropped clip')", "the dropped clip");
    Console.WriteLine("PASS a file dropped from another window opened as the clip.");
}
catch { Console.WriteLine("The page said: " + (Page.Last ?? "nothing")); throw; }
finally
{
    Shot("after");
    if (started && !app.HasExited) { app.Kill(entireProcessTree: true); app.WaitForExit(); }
    try { Directory.Delete(data, recursive: true); } catch (IOException) { }
}

return 0;

// Windows blocks drops into a WinUI app that runs as administrator, and test machines run everything that way.
int RunAsNormalUser()
{
    // The normal user can write here, but not always beside the build.
    string work = Directory.CreateTempSubdirectory("AccessRelay-drop-run-").FullName, log = Path.Combine(work, "log.txt"), script = Path.Combine(work, "run.cmd");
    File.WriteAllLines(script, ["@echo off", $"\"{Environment.ProcessPath}\" \"{Path.GetFullPath(studio)}\" \"{work}\" --normal-user > \"{log}\" 2>&1"]);
    using (var child = NormalUser.Start($"cmd.exe /c \"{script}\"", work))
        if (!child.WaitForExit(TimeSpan.FromMinutes(5))) child.Kill(entireProcessTree: true);
    string text = File.Exists(log) ? File.ReadAllText(log) : "The check didn't start.";
    Console.WriteLine(text);
    Directory.CreateDirectory(evidence);
    foreach (string image in Directory.GetFiles(work, "*.png")) File.Copy(image, Path.Combine(evidence, Path.GetFileName(image)), overwrite: true);
    return text.Contains("PASS a file dropped", StringComparison.Ordinal) ? 0 : 1;
}

// Shows that the simulated drag itself works, by dropping the file on a plain window first.
void CheckDrag()
{
    string? got = null;
    using var ready = new ManualResetEventSlim();
    Form? plain = null;
    var thread = new Thread(() =>
    {
        plain = new Form { StartPosition = FormStartPosition.Manual, Bounds = new(400, 200, 300, 300), TopMost = true, AllowDrop = true };
        plain.DragEnter += (_, args) => args.Effect = DragDropEffects.Copy;
        plain.DragDrop += (_, args) => got = (args.Data?.GetData(DataFormats.FileDrop) as string[])?[0];
        plain.Shown += (_, _) => ready.Set();
        Application.Run(plain);
    });
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    ready.Wait();
    Drag(clip, new Point(550, 350));
    Thread.Sleep(500);
    plain!.Invoke(plain.Close);
    thread.Join();
    if (got != clip) throw new Exception("The simulated drag doesn't work on this machine.");
    Console.WriteLine("The simulated drag works on a plain window.");
}

void Shot(string name)
{
    var screen = Screen.PrimaryScreen!.Bounds;
    using var image = new Bitmap(screen.Width, screen.Height);
    using (var canvas = Graphics.FromImage(image)) canvas.CopyFromScreen(screen.Location, Point.Empty, screen.Size);
    image.Save(Path.Combine(evidence, name + ".png"), ImageFormat.Png);
}

static void Drag(string file, Point target)
{
    var thread = new Thread(() =>
    {
        using var source = new Form { FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual, Bounds = new(20, 200, 120, 120), TopMost = true, BackColor = Color.Orange };
        source.MouseDown += (_, _) =>
        {
            var effect = source.DoDragDrop(new DataObject(DataFormats.FileDrop, new[] { file }), DragDropEffects.Copy);
            Console.WriteLine("Windows reported the drop as " + effect + ".");
            source.Close();
        };
        source.Shown += (_, _) => Task.Run(() =>
        {
            Native.SetCursorPos(80, 260); Thread.Sleep(400);
            Native.mouse_event(Native.LeftDown, 0, 0, 0, 0); Thread.Sleep(400);
            for (int step = 1; step <= 40; step++)
            {
                Native.SetCursorPos(80 + (target.X - 80) * step / 40, 260 + (target.Y - 260) * step / 40);
                Native.mouse_event(Native.Move, 0, 0, 0, 0); Thread.Sleep(30);
            }
            // Keep moving a little, because a drop target answers movement.
            for (int step = 0; step < 20; step++) { Native.mouse_event(Native.Move, step % 2 == 0 ? 2 : -2, 0, 0, 0); Thread.Sleep(50); }
            Native.mouse_event(Native.LeftUp, 0, 0, 0, 0);
        });
        Application.Run(source);
    });
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    if (!thread.Join(TimeSpan.FromSeconds(30))) throw new TimeoutException("The drag didn't finish.");
}

static void WriteTone(string path)
{
    const int rate = 16000, count = rate * 3;
    using var file = new BinaryWriter(File.Create(path));
    file.Write("RIFF"u8); file.Write(36 + count * 2); file.Write("WAVEfmt "u8); file.Write(16); file.Write((short)1); file.Write((short)1);
    file.Write(rate); file.Write(rate * 2); file.Write((short)2); file.Write((short)16); file.Write("data"u8); file.Write(count * 2);
    for (int index = 0; index < count; index++) file.Write((short)(8000 * Math.Sin(index * 2 * Math.PI * 220 / rate)));
}

/// <summary>Studio's page, over the debugging port that only its verification mode opens.</summary>
internal sealed class Page(ClientWebSocket socket) : IDisposable
{
    private int _id;
    internal static string? Last { get; private set; }

    internal static async Task<Page> ConnectAsync(int port, Process app)
    {
        using var http = new HttpClient();
        for (var clock = Stopwatch.StartNew(); clock.Elapsed < TimeSpan.FromSeconds(90); await Task.Delay(500))
        {
            app.Refresh();
            if (app.HasExited) throw new Exception("Studio closed with code " + app.ExitCode + ".");
            try
            {
                using var list = JsonDocument.Parse(await http.GetStringAsync($"http://127.0.0.1:{port}/json/list"));
                foreach (var item in list.RootElement.EnumerateArray())
                {
                    if (item.GetProperty("type").GetString() != "page" || !item.GetProperty("url").GetString()!.StartsWith("https://", StringComparison.Ordinal)) continue;
                    var socket = new ClientWebSocket();
                    await socket.ConnectAsync(new(item.GetProperty("webSocketDebuggerUrl").GetString()!), default);
                    return new(socket);
                }
            }
            catch (HttpRequestException) { }
        }
        throw new TimeoutException("Studio's page didn't open.");
    }

    internal Task ClickAsync(string selector, string text) => WaitAsync(
        $"(() => {{ const item = [...document.querySelectorAll({JsonSerializer.Serialize(selector)})].find(item => !item.disabled && [item.innerText, item.getAttribute('aria-label'), item.title].some(name => name?.trim().startsWith({JsonSerializer.Serialize(text)}))); item?.focus(); item?.dispatchEvent(new MouseEvent('mousedown', {{ bubbles: true, button: 0 }})); item?.click(); return !!item; }})()", text);

    internal async Task WaitAsync(string expression, string what)
    {
        for (var clock = Stopwatch.StartNew(); clock.Elapsed < TimeSpan.FromSeconds(45); await Task.Delay(300))
            if (await EvaluateAsync(expression) is { ValueKind: JsonValueKind.True }) return;
        Last = (await EvaluateAsync("(document.querySelector('dialog[open]') ?? document.body).innerText")).ToString();
        throw new TimeoutException("Studio didn't show " + what + ".");
    }

    internal async Task<string> ReadAsync(string expression) => (await EvaluateAsync(expression)).ToString();

    private async Task<JsonElement> EvaluateAsync(string expression)
    {
        int id = ++_id;
        await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { id, method = "Runtime.evaluate", @params = new { expression, returnByValue = true } }),
            WebSocketMessageType.Text, true, default);
        byte[] buffer = new byte[64 * 1024];
        while (true)
        {
            using var message = new MemoryStream();
            WebSocketReceiveResult part;
            do { part = await socket.ReceiveAsync(buffer, default); message.Write(buffer, 0, part.Count); } while (!part.EndOfMessage);
            using var reply = JsonDocument.Parse(Encoding.UTF8.GetString(message.ToArray()));
            if (!reply.RootElement.TryGetProperty("id", out var answered) || answered.GetInt32() != id) continue;
            return reply.RootElement.GetProperty("result").GetProperty("result").TryGetProperty("value", out var value) ? value.Clone() : default;
        }
    }

    public void Dispose() => socket.Dispose();
}

internal static partial class Native
{
    internal const uint Move = 1, LeftDown = 2, LeftUp = 4;
    internal struct Rect { public int Left, Top, Right, Bottom; }
    private delegate bool Visit(nint window, nint state);

    [DllImport("user32")] internal static extern bool MoveWindow(nint window, int x, int y, int width, int height, bool repaint);
    [DllImport("user32")] internal static extern bool SetForegroundWindow(nint window);
    [DllImport("user32")] internal static extern bool GetWindowRect(nint window, out Rect area);
    [DllImport("user32")] internal static extern bool SetCursorPos(int x, int y);
    [DllImport("user32")] internal static extern void mouse_event(uint flags, int x, int y, int data, nint extra);
    [DllImport("user32")] private static extern bool EnumWindows(Visit visit, nint state);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint window, out int process);
    [DllImport("user32")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint window, StringBuilder name, int length);

    [DllImport("user32")] private static extern bool EnumChildWindows(nint parent, Visit visit, nint state);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern nint GetProp(nint window, string name);

    /// <summary>The windows of a process that registered for drops with OLE.</summary>
    internal static List<string> DropTargets(int process)
    {
        var found = new List<string>();
        bool Look(nint window, nint state)
        {
            var name = new StringBuilder(128);
            _ = GetClassName(window, name, name.Capacity);
            if (GetProp(window, "OleDropTargetInterface") != 0) { GetWindowRect(window, out var area); found.Add($"{name} at {area.Left},{area.Top} to {area.Right},{area.Bottom}"); }
            return true;
        }
        EnumWindows((window, state) =>
        {
            _ = GetWindowThreadProcessId(window, out int owner);
            if (owner == process) { Look(window, 0); EnumChildWindows(window, Look, 0); }
            return true;
        }, 0);
        return found;
    }

    internal static string Describe(Point point)
    {
        nint window = WindowFromPoint(point);
        var name = new StringBuilder(128);
        _ = GetClassName(window, name, name.Capacity);
        _ = GetWindowThreadProcessId(window, out int owner);
        return $"{name} of process {owner}";
    }

    internal static bool HasFileDialog(int process)
    {
        bool found = false;
        EnumWindows((window, _) =>
        {
            var name = new StringBuilder(64);
            if (GetWindowThreadProcessId(window, out int owner) != 0 && owner == process && IsWindowVisible(window)
                && GetClassName(window, name, name.Capacity) > 0 && name.ToString() == "#32770") found = true;
            return !found;
        }, 0);
        return found;
    }
}
