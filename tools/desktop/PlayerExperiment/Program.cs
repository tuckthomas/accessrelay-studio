using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AccessRelayStudio.Desktop;
using AccessRelayStudio.RemotePlay;

// No account, real console, input device, file picker or plugin host. The sole
// source is the same packaged H.264 test pattern and silent Opus as the UI tests.
if (args is not ["--loopback" or "--response", var output] || !Path.IsPathFullyQualified(output) ||
    !Directory.Exists(output) || Directory.EnumerateFileSystemEntries(output).Any()) return 2;
bool response = args[0] == "--response";
long entry = Stopwatch.GetTimestamp();
using var log = new StreamWriter(new FileStream(Path.Combine(output, "stages.csv"), FileMode.CreateNew, FileAccess.Write, FileShare.Read))
    { AutoFlush = true };
log.WriteLine("Stage,Ticks,Value");
void Mark(string stage, string? value = null) => log.WriteLine($"{stage},{Stopwatch.GetTimestamp()},{value}");
log.WriteLine($"entry,{entry},{(RuntimeFeature.IsDynamicCodeSupported ? "jit" : "aot")}");
nint window = 0;
try
{
    window = Native.CreateWindowEx(0x08000080, "STATIC",
        response ? "AccessRelay response verification" : "AccessRelay local player", 0x02CF0000,
        response ? 80 : -20000, response ? 80 : -20000, response ? 1280 : 640, response ? 760 : 400, 0, 0, Native.GetModuleHandle(null), 0);
    if (window == 0) throw new InvalidOperationException("Player window unavailable.");
    Native.ShowWindow(window, 4);
    Native.UpdateWindow(window);
    void Pump()
    {
        while (Native.PeekMessage(out var message, 0, 0, 0, 1))
        { Native.TranslateMessage(ref message); Native.DispatchMessage(ref message); }
        Thread.Sleep(2);
    }
    Pump();
    Mark("window");
    var wait = Stopwatch.StartNew();
    string connect = Path.Combine(output, "connect");
    while (!File.Exists(connect))
    {
        if (wait.Elapsed.TotalSeconds > 10) throw new TimeoutException("No test driver.");
        Pump();
    }
    Mark("connect");
    var task = Task.Run(Play);
    while (!task.IsCompleted) Pump();
    task.GetAwaiter().GetResult();
    Mark("released");
    return 0;
}
catch (Exception error)
{
    Mark("failed", error.GetType().Name);
    return 1;
}
finally
{
    if (window != 0) Native.DestroyWindow(window);
    Mark("closed");
}

async Task Play()
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(response ? 75 : 35));
    var ct = deadline.Token;
    if (response) GStreamerPeer.ArmLocalCues();
    using var peer = new GStreamerPeer(true, null, window, timing: response ? new GStreamerTiming() : null);
    Mark("receiver");
    using var sender = new LocalPlaybackSender(responseFolder: response ? output : null);
    Mark("sender");
    peer.AcceptAnswer(sender.Answer(peer.CreateOffer(ct), ct), ct);
    Mark("descriptions");
    peer.AddRemoteIce(await sender.ExchangeAsync(await peer.LocalIceAsync(ct), ct));
    Mark("candidates");
    while (!peer.AdvanceHandshake()) await Task.Delay(5, ct);
    Mark("handshake");
    XboxTransportStats stats;
    bool audio = false, video = false;
    do
    {
        peer.CheckTransport();
        stats = peer.ReadStats(ct);
        if (!audio && stats.DecodedAudioBuffers is > 0) { Mark("audio"); audio = true; }
        if (!video && stats.RenderedFrames is > 0) { Mark("video"); video = true; }
        if (!audio || !video) await Task.Delay(10, ct);
    } while (!audio || !video);
    Mark("playing", stats.VideoDecoder);
    if (response) await LocalPlaybackSender.ExerciseInputAsync(peer, output, ct);
    else await Task.Delay(1500, ct);
    peer.CheckTransport();
    var after = peer.ReadStats(ct);
    if (!sender.CompleteHandshake) throw new InvalidDataException("Wire configuration changed.");
    Mark("wire");
    if (after.Width != (response ? 1920 : 320) || after.Height != (response ? 1080 : 180) ||
        after.RenderedFrames is null || after.RenderedFrames <= stats.RenderedFrames ||
        after.DecodedAudioBuffers is null || after.DecodedAudioBuffers <= stats.DecodedAudioBuffers || peer.HasControllerOutput)
        throw new InvalidDataException("Video, audio or output state changed unexpectedly.");
    Mark("verified", after.RenderedFrames.ToString());
}

internal static class Native
{
    [StructLayout(LayoutKind.Sequential)] internal struct Message { internal nint Hwnd; internal uint Id; internal nint Wparam, Lparam; internal uint Time; internal int X, Y; internal uint Private; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] internal static extern nint GetModuleHandle(string? module);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern nint CreateWindowEx(uint exStyle, string name, string title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint data);
    [DllImport("user32.dll")] internal static extern bool PeekMessage(out Message message, nint hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] internal static extern bool TranslateMessage(ref Message message);
    [DllImport("user32.dll")] internal static extern nint DispatchMessage(ref Message message);
    [DllImport("user32.dll")] internal static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] internal static extern bool ShowWindow(nint hwnd, int command);
    [DllImport("user32.dll")] internal static extern bool UpdateWindow(nint hwnd);
}
