using System.Globalization;

namespace AccessRelayStudio.RemotePlay;

internal enum XboxVideoResolution { Automatic, P720 = 720, P1080 = 1080, P1440 = 1440 }
internal enum XboxVideoFrameRate { Automatic, Fps60 = 60 }
internal enum XboxVideoDecoder { Automatic, Hardware, Software }

// A connection keeps the same snapshot for provisioning, retries and the player.
internal sealed record XboxVideoPreferences(
    XboxVideoResolution Resolution = XboxVideoResolution.Automatic,
    XboxVideoFrameRate FrameRate = XboxVideoFrameRate.Automatic,
    XboxVideoDecoder Decoder = XboxVideoDecoder.Automatic)
{
    internal bool Valid => Enum.IsDefined(Resolution) && Enum.IsDefined(FrameRate) && Enum.IsDefined(Decoder);

    // Automatic preserves the original client display declaration. Only a user
    // selection sends an explicit request to change the console's stream.
    internal VideoSize DisplaySize => Resolution switch
    {
        XboxVideoResolution.P720 => new(1280, 720),
        XboxVideoResolution.P1440 => new(2560, 1440),
        _ => new(1920, 1080)
    };

    internal DimensionsConfig Display
    {
        get
        {
            var (w, h) = DisplaySize;
            return new(w, h, w, h, 0, 0, w, h, true);
        }
    }

    internal VideoPreference? Video
    {
        get
        {
            var size = Resolution == XboxVideoResolution.Automatic ? null : DisplaySize;
            int? fps = FrameRate == XboxVideoFrameRate.Automatic ? null : (int)FrameRate;
            return size == null && fps == null ? null : new("VideoPreference", "VideoPreference", size, size, fps);
        }
    }

    internal ResolutionUpdate? Update => Resolution == XboxVideoResolution.Automatic ? null :
        new("userRequestedResolutionUpdate", DisplaySize.Height.ToString(CultureInfo.InvariantCulture));
}
