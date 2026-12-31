using AccessRelayStudio.Core;
using AccessRelayStudio.Vision;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.UI;

namespace AccessRelayStudio.Desktop;

public sealed partial class DesktopXboxPlayer
{
    internal Func<Task>? ToggleCaptions { private get; init; }
    internal Func<bool>? ReadCaptions { private get; init; }
    private CaptionLayer? _captionLayer;
    private void RefreshCaptionButton()
    {
        string action = ReadCaptions?.Invoke() == true ? "Stop live captions" : "Start live captions";
        if (Equals(CaptionsToggle.Content, action)) return;
        CaptionsToggle.Content = action;
        AutomationProperties.SetName(CaptionsToggle, action);
    }

    internal void PresentCaptions(LiveCaption[] lines, VisionCrop? preview, CaptionSettings settings)
    {
        if (_closing) return;
        RefreshCaptionButton();
        var origin = new PointInt32();
        if (lines.Length == 0 && preview == null || !AppWindow.IsVisible || _disconnected ||
            _connection is not { VideoStarted: true, Stopping: false } || !ClientToScreen(_frame, ref origin))
        {
            _captionLayer?.Conceal();
            return;
        }
        var size = AppWindow.ClientSize;
        var stats = _connection.Stats;
        var fit = stats is { Width: > 0, Height: > 0 }
            ? PictureFit.Center(size.Width, size.Height, stats.Width, stats.Height)
            : new PictureFit(0, 0, size.Width, size.Height);
        var bounds = new RectInt32(origin.X + (int)fit.X, origin.Y + (int)fit.Y, (int)fit.Width, (int)fit.Height);
        // A separate owned window covers the child HWND and composed video equally.
        (_captionLayer ??= new(_frame)).Update(bounds, lines, preview, settings);
    }
}

internal sealed partial class DesktopGameOverlay
{
    private CaptionLayer? _captionLayer;
    internal void PresentCaptions(LiveCaption[] lines, VisionCrop? preview, CaptionSettings settings)
    {
        if (_closed) return;
        if (!_visible || lines.Length == 0 && preview == null || _placement.Bounds is not { } bounds)
        {
            _captionLayer?.Conceal();
            return;
        }
        (_captionLayer ??= new(0)).Update(bounds, lines, preview, settings);
    }
}

internal sealed class CaptionLayer(nint owner) : ICaptionOverlay
{
    private readonly DesktopGameNoticeWindow _window = new(owner);
    private IReadOnlyList<LiveCaption>? _shown;
    private VisionCrop? _preview;
    private CaptionSettings _settings = new();
    private RectInt32 _bounds;
    internal nint Handle => _window.Handle;
    internal void Destroy() => _window.Destroy();
    internal void Conceal()
    {
        if (_shown == null) return;
        _shown = null;
        _window.Hide();
        _window.ClearCaptionText();
    }
    internal void Update(RectInt32 bounds, LiveCaption[] lines, VisionCrop? preview, CaptionSettings settings)
    {
        if (bounds.Width < 80 || bounds.Height < 60) { Conceal(); return; }
        if (ReferenceEquals(lines, _shown) && _preview == preview && _bounds.Equals(bounds) && _settings == settings) return;
        _bounds = bounds;
        _settings = settings;
        Present(lines, preview);
    }
    public void Present(IReadOnlyList<LiveCaption> visible, VisionCrop? preview)
    {
        _shown = visible;
        _preview = preview;
        _window.ShowCaptionText(_bounds, visible, preview, _settings);
    }
}

public sealed partial class DesktopGameNoticeWindow
{
    private Canvas? _captionCanvas;
    internal void ClearCaptionText() => _captionCanvas?.Children.Clear();

    private static Color CaptionColor(string name) => name switch
    {
        "Black" => Colors.Black, "Navy" => Colors.Navy, "Yellow" => Colors.Yellow,
        "Cyan" => Colors.Cyan, _ => Colors.White
    };

    internal void ShowCaptionText(RectInt32 game, IReadOnlyList<LiveCaption> lines, VisionCrop? preview, CaptionSettings s)
    {
        if (_closing) return;
        if (_captionCanvas == null)
        {
            CaptionInput.Attach(Handle);
            _captionCanvas = new Canvas { IsHitTestVisible = false };
            NoticeRoot.Children.Add(_captionCanvas);
        }
        var canvas = _captionCanvas;
        canvas.Children.Clear();
        if (!AppWindow.IsVisible) AppWindow.Move(new(game.X + game.Width / 2, game.Y + game.Height / 2));
        double scale = Math.Max(96u, GetDpiForWindow(Handle)) / 96d;
        double w = game.Width / scale, h = game.Height / scale;
        var (x, y, width, height, font, step) = CaptionPlacement.Fit(w, h, s);
        RectInt32 rect = preview == null ? new(game.X + (int)(x * scale), game.Y + (int)(y * scale),
            (int)Math.Ceiling(width * scale), (int)Math.Ceiling(height * scale)) : game;
        if (preview is { } r)
        {
            var border = new Border { BorderBrush = new SolidColorBrush(Colors.Cyan), BorderThickness = new Thickness(3),
                Width = w * r.Width, Height = h * r.Height };
            Canvas.SetLeft(border, w * r.Left);
            Canvas.SetTop(border, h * r.Top);
            canvas.Children.Add(border);
        }
        else x = y = 0;

        int remaining = s.Lines;
        foreach (var line in lines.Reverse())
        {
            if (remaining == 0) break;
            string prefix = $"[{line.Speaker}]: ";
            string text = line.Text + (line.Final ? "" : " …");
            Color ink = CaptionColor(s.Ink);
            Color accent = !s.Accents ? ink : s.Background == "White"
                ? (line.Speaker.GetHashCode() & 1) == 0 ? Colors.DarkBlue : Colors.DarkMagenta
                : (line.Speaker.GetHashCode() & 1) == 0 ? Colors.Cyan : Colors.Yellow;
            TextBlock Block(Color body, Color name)
            {
                var block = new TextBlock { FontFamily = new FontFamily(s.Font), FontSize = font, Opacity = s.TextOpacity / 100d,
                    FontWeight = s.Bold ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal,
                    FontStyle = line.Final ? Windows.UI.Text.FontStyle.Normal : Windows.UI.Text.FontStyle.Italic,
                    TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Left,
                    LineHeight = step, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                    Foreground = new SolidColorBrush(body), Width = Math.Max(1, width - 24), IsTextScaleFactorEnabled = false };
                block.Inlines.Add(new Run { Text = prefix, Foreground = new SolidColorBrush(name) });
                block.Inlines.Add(new Run { Text = text });
                return block;
            }
            var main = Block(ink, accent);
            int Measure()
            {
                main.Measure(new Windows.Foundation.Size(main.Width, double.PositiveInfinity));
                return Math.Max(1, (int)Math.Ceiling(main.DesiredSize.Height / step));
            }
            // Keep the name and newest words on screen for long, still-growing phrases.
            int rows = Measure();
            if (rows > remaining)
            {
                string full = text;
                int lo = 0, hi = full.Length;
                while (lo < hi)
                {
                    int mid = (lo + hi) / 2;
                    ((Run)main.Inlines[1]).Text = "… " + full[mid..];
                    if (Measure() > remaining) lo = mid + 1; else hi = mid;
                }
                int space = full.IndexOf(' ', lo);
                if (space >= lo && space - lo < 16 && space + 1 < full.Length) lo = space + 1;
                if (lo < full.Length && char.IsLowSurrogate(full[lo])) lo++;
                ((Run)main.Inlines[1]).Text = text = "… " + full[lo..];
                rows = Math.Min(remaining, Measure());
            }
            remaining -= rows;
            var cell = new Grid { Width = width, Height = step * rows + 4,
                Background = new SolidColorBrush(CaptionColor(s.Background)) { Opacity = s.Opacity / 100d } };
            if (s.Outline)
            {
                Color edge = s.Ink == "Black" ? Colors.White : Colors.Black;
                foreach (var (dx, dy) in new[] { (-1, 0), (1, 0), (0, -1), (0, 1) })
                {
                    var shadow = Block(edge, edge);
                    shadow.RenderTransform = new TranslateTransform { X = dx, Y = dy };
                    cell.Children.Add(shadow);
                }
            }
            cell.Children.Add(main);
            Canvas.SetLeft(cell, x);
            Canvas.SetTop(cell, y + 4 + remaining * step);
            canvas.Children.Add(cell);
        }
        AppWindow.MoveAndResize(rect);
        if (!AppWindow.IsVisible) AppWindow.Show(false);
    }
}
