namespace AccessRelayStudio.RemotePlay;

internal sealed record XboxVideoOption(string Value, string Label, Func<XboxVideoPreferences, XboxVideoPreferences> Set);

/// <summary>Every video setting a person can choose. The player menus and assistant suggestions share these names and values.</summary>
internal sealed record XboxVideoChoice(string Id, string Title, string Hint, params XboxVideoOption[] Options)
{
    internal XboxVideoOption Selected(XboxVideoPreferences saved) => Options.Single(option => option.Set(saved) == saved);

    internal static readonly XboxVideoChoice Resolution = new("resolution", "Preferred resolution",
        "Automatic lets Xbox choose. The console can send a different resolution from the one you request.",
        new("automatic", "Automatic", p => p with { Resolution = XboxVideoResolution.Automatic }),
        new("720p", "720p", p => p with { Resolution = XboxVideoResolution.P720 }),
        new("1080p", "1080p", p => p with { Resolution = XboxVideoResolution.P1080 }),
        new("1440p", "1440p", p => p with { Resolution = XboxVideoResolution.P1440 }));
    internal static readonly XboxVideoChoice FrameRate = new("frameRate", "Preferred frame rate",
        "Automatic lets Xbox choose. Select 60 FPS to request up to 60 frames per second.",
        new("automatic", "Automatic", p => p with { FrameRate = XboxVideoFrameRate.Automatic }),
        new("60fps", "60 FPS", p => p with { FrameRate = XboxVideoFrameRate.Fps60 }));
    internal static readonly XboxVideoChoice Decoder = new("decoder", "Video decoder",
        "Hardware uses a video chip. Software uses the CPU. If your choice is unavailable, Studio tries another compatible decoder.",
        new("automatic", "Automatic", p => p with { Decoder = XboxVideoDecoder.Automatic }),
        new("hardware", "Hardware", p => p with { Decoder = XboxVideoDecoder.Hardware }),
        new("software", "Software", p => p with { Decoder = XboxVideoDecoder.Software }));
    internal static readonly XboxVideoChoice StreamBuffer = new("streamBuffer", "Stream buffer",
        "A longer buffer gives late or resent video more time to arrive on weak Wi-Fi, but you see the picture later. Try 40 ms if the picture stutters or freezes. Try 15 ms only on a wired network.",
        new("15ms", "15 ms", p => p with { StreamBuffer = XboxStreamBuffer.Low }),
        new("25ms", "25 ms (default)", p => p with { StreamBuffer = XboxStreamBuffer.Standard }),
        new("40ms", "40 ms", p => p with { StreamBuffer = XboxStreamBuffer.High }),
        new("60ms", "60 ms", p => p with { StreamBuffer = XboxStreamBuffer.Highest }));
    internal static readonly XboxVideoChoice AudioBuffer = new("audioBuffer", "Audio buffer",
        "Choose Smoother if game audio crackles or cuts out. Sound plays slightly later.",
        new("standard", "Low delay (default)", p => p with { AudioBuffer = XboxAudioBuffer.Standard }),
        new("smoother", "Smoother", p => p with { AudioBuffer = XboxAudioBuffer.Smooth }));

    internal static readonly XboxVideoChoice[] All = [Resolution, FrameRate, Decoder, StreamBuffer, AudioBuffer];

    internal static bool Matches(XboxVideoPreferences saved, IReadOnlyDictionary<string, string> values) =>
        values.All(value => All.FirstOrDefault(choice => choice.Id == value.Key)?.Selected(saved).Value == value.Value);

    /// <summary>Applies every named choice, or returns null if any name or value is unknown.</summary>
    internal static XboxVideoPreferences? With(XboxVideoPreferences saved, IReadOnlyDictionary<string, string> values)
    {
        foreach (var (id, value) in values)
        {
            if (All.FirstOrDefault(choice => choice.Id == id)?.Options.FirstOrDefault(option => option.Value == value) is not { } option) return null;
            saved = option.Set(saved);
        }
        return saved;
    }
}
