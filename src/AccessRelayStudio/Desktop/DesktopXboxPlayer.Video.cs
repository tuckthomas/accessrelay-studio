using AccessRelayStudio.RemotePlay;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace AccessRelayStudio.Desktop;

public sealed partial class DesktopXboxPlayer
{
    private XboxVideoPreferences _savedVideo = new();
    private Func<XboxVideoPreferences, bool>? _saveVideo;
    private Button[] ChoiceButtons => [Choice0, Choice1, Choice2, Choice3];
    private sealed record VideoMenu(Button Picker, TextBlock Value, string Title, string Hint,
        (string Label, XboxVideoPreferences Settings)[] Options);
    private VideoMenu? _videoMenu;

    // Take each edit from the saved preferences, including any other changes made
    // since connecting. The running connection owns a separate immutable snapshot.
    private VideoMenu[] VideoMenus() =>
    [
        new(ResolutionPicker, ResolutionValue, "Preferred resolution",
            "Automatic lets Xbox choose. The console can send a different resolution from the one you request.",
            [("Automatic", _savedVideo with { Resolution = XboxVideoResolution.Automatic }),
             ("720p", _savedVideo with { Resolution = XboxVideoResolution.P720 }),
             ("1080p", _savedVideo with { Resolution = XboxVideoResolution.P1080 }),
             ("1440p", _savedVideo with { Resolution = XboxVideoResolution.P1440 })]),
        new(RatePicker, RateValue, "Preferred frame rate",
            "Automatic lets Xbox choose. Select 60 FPS to request up to 60 frames per second.",
            [("Automatic", _savedVideo with { FrameRate = XboxVideoFrameRate.Automatic }),
             ("60 FPS", _savedVideo with { FrameRate = XboxVideoFrameRate.Fps60 })]),
        new(DecoderPicker, DecoderValue, "Video decoder",
            "Hardware uses a video chip. Software uses the CPU. If your choice is unavailable, Studio tries another compatible decoder.",
            [("Automatic", _savedVideo with { Decoder = XboxVideoDecoder.Automatic }),
             ("Hardware", _savedVideo with { Decoder = XboxVideoDecoder.Hardware }),
             ("Software", _savedVideo with { Decoder = XboxVideoDecoder.Software })]),
        new(StreamBufferPicker, StreamBufferValue, "Stream buffer",
            "A longer buffer gives late or resent video more time to arrive on weak Wi-Fi, but you see the picture later. Try 40 ms if the picture stutters or freezes. Try 15 ms only on a wired network.",
            [("15 ms", _savedVideo with { StreamBuffer = XboxStreamBuffer.Low }),
             ("25 ms (default)", _savedVideo with { StreamBuffer = XboxStreamBuffer.Standard }),
             ("40 ms", _savedVideo with { StreamBuffer = XboxStreamBuffer.High }),
             ("60 ms", _savedVideo with { StreamBuffer = XboxStreamBuffer.Highest })]),
        new(AudioBufferPicker, AudioBufferValue, "Audio buffer",
            "Choose Smoother if game audio crackles or cuts out. Sound plays slightly later.",
            [("Low delay (default)", _savedVideo with { AudioBuffer = XboxAudioBuffer.Standard }),
             ("Smoother", _savedVideo with { AudioBuffer = XboxAudioBuffer.Smooth })])
    ];

    private void RefreshVideoSettings()
    {
        foreach (var menu in VideoMenus())
        {
            string label = menu.Options.Single(o => o.Settings == _savedVideo).Label;
            menu.Value.Text = label;
            AutomationProperties.SetName(menu.Picker, $"{menu.Title}, {label}");
        }
        string hint = _savedVideo == _connection?.Video
            ? "Changes apply the next time you connect."
            : "Saved for your next connection. The current stream is unchanged.";
        DesktopAnnouncement.Update(VideoHint, ContentScroller, hint);
        DesktopAnnouncement.Update(AdvancedHint, AdvancedScroller, hint);
    }

    private Panel VideoMenuParent => _videoMenu?.Picker is { } picker &&
        (picker == StreamBufferPicker || picker == AudioBufferPicker) ? Panel.Advanced : Panel.Settings;

    private void ShowVideoChoices(Button picker, bool keyboard)
    {
        var menu = _videoMenu = VideoMenus().Single(m => m.Picker == picker);
        var buttons = ChoiceButtons;
        Button selected = buttons[0];
        for (int i = 0; i < buttons.Length; ++i)
        {
            var button = buttons[i];
            button.Visibility = VisibilityFor(i < menu.Options.Length);
            if (i >= menu.Options.Length) continue;
            var (label, value) = menu.Options[i];
            bool current = value == _savedVideo;
            if (current) selected = button;
            button.Content = current ? label + "  ·  Selected" : label;
            AutomationProperties.SetName(button, $"{menu.Title}, {label}" + (current ? ", selected" : ""));
        }
        ChoiceHint.Text = menu.Hint;
        ShowPanel(Panel.VideoChoices, keyboard, selected);
    }

    private void SelectVideoOption(Button button, bool keyboard)
    {
        int index = Array.IndexOf(ChoiceButtons, button);
        if (_videoMenu is not { } menu || index < 0 || index >= menu.Options.Length) return;
        var next = menu.Options[index].Settings;
        if (next != _savedVideo && _saveVideo?.Invoke(next) != true)
        {
            ShowNotice("Could not save the video preference. Your previous choice is still selected.");
            return;
        }
        _savedVideo = next;
        Back(keyboard);
    }

    private void RefreshVideoStats(XboxTransportStats? stats)
    {
        const string missing = "—";
        StreamSize.Text = stats is { Width: > 0, Height: > 0 } ? $"{stats.Width} × {stats.Height}" : missing;
        StreamFps.Text = stats?.DecodedFps is double fps ? $"{fps:0.00} FPS" : missing;
        StreamBitrate.Text = stats?.VideoMbps is double rate ? $"{rate:0.00} Mbps" : missing;
        StreamCodec.Text = stats?.VideoCodec ?? missing;
        StreamDecoder.Text = stats?.VideoDecoder switch
        {
            null or "" => missing,
            string name when name.StartsWith("d3d12h264", StringComparison.Ordinal) => "D3D12 hardware",
            string name when name.StartsWith("d3d11h264", StringComparison.Ordinal) => "D3D11 hardware",
            "avdec_h264" => "FFmpeg software",
            "openh264dec" => "OpenH264 software",
            "nvh264dec" or "nvh264sldec" => "NVIDIA hardware",
            "qsvh264dec" => "Intel hardware",
            string name => name
        };
        StreamDecodeTime.Text = stats?.DecodeMs is double decode ? $"{decode:0.00} ms" : missing;
        StreamRoundTrip.Text = stats?.RttMs is double roundTrip ? $"{roundTrip:0.##} ms" : missing;
    }
}
