namespace AccessRelayStudio.RemotePlay;

internal enum XboxVoiceState { NoPlayer, Connecting, Sending, Refused }

/// <summary>Sends processed speech through whichever Xbox player session is open. The session can come and go while Voice runs.</summary>
internal sealed class XboxVoiceRoute(Func<XboxRemoteConnection?> connection)
{
    internal XboxVoiceState State => connection()?.VoiceState ?? XboxVoiceState.NoPlayer;

    /// <summary>Lets a session that refused the voice earlier try again.</summary>
    internal void Begin()
    {
        // Experimental requests chat from a native lease, including controller-triggered clips.
        if (!RustEngineAudio.Enabled) connection()?.RetryVoice();
    }

    // Called on an audio thread.
    internal void Send(ReadOnlySpan<float> samples, int leadMilliseconds) => connection()?.SendVoice(samples, leadMilliseconds);

    internal static string Describe(XboxVoiceState state) => state switch
    {
        XboxVoiceState.Sending => "Voice is on. Sending your processed voice to the Xbox.",
        XboxVoiceState.Connecting => "Voice is on. Connecting it to the Xbox…",
        XboxVoiceState.Refused => "The Xbox did not accept your voice. Stop voice and start it again, or reconnect the Xbox player.",
        _ => "Voice is on, but Studio’s Xbox player is not connected. Your voice will be sent when it connects."
    };

    // The console answers for its own side: "sendonly" and "inactive" mean that it will not listen.
    internal static string AudioDirection(string answer)
    {
        var section = answer.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .SkipWhile(line => !line.StartsWith("m=audio ", StringComparison.Ordinal)).ToArray();
        if (section.Length == 0 || section[0].StartsWith("m=audio 0 ", StringComparison.Ordinal)) return "rejected";
        return section.Skip(1).TakeWhile(line => !line.StartsWith("m=", StringComparison.Ordinal))
            .FirstOrDefault(line => line is "a=sendrecv" or "a=recvonly" or "a=sendonly" or "a=inactive")?[2..] ?? "sendrecv";
    }

    internal static bool Accepts(string direction) => direction is "sendrecv" or "recvonly";
}
