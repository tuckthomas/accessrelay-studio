using System.Runtime.InteropServices;
using AccessRelayStudio.RemotePlay;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace AccessRelayStudio.Audio;

/// <summary>Plays finished 48 kHz mono speech to one destination. No microphone is opened.</summary>
internal static class SpeechPlayback
{
    private const int BlockMilliseconds = 20;
    private const int BlockSamples = VoiceSignal.SampleRate * BlockMilliseconds / 1000;
    // How far ahead of the clock to deliver audio, so a late timer is not heard.
    private const int LeadMilliseconds = 120;
    private static readonly TimeSpan ChatLimit = TimeSpan.FromSeconds(12);

    internal static async Task PlayAsync(float[] samples, string outputId, CancellationToken cancellation)
    {
        using var devices = new MMDeviceEnumerator();
        using var device = devices.GetDevice(outputId);
        if (device.DataFlow != DataFlow.Render) throw new InvalidOperationException("Choose headphones or speakers first.");
        try
        {
            using var output = new WasapiOut(device, AudioClientShareMode.Shared, true, 30);
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            output.PlaybackStopped += (_, args) =>
            {
                if (args.Exception is { } error) finished.TrySetException(error);
                else finished.TrySetResult();
            };
            output.Init(new CaptionAudioMonitor(new SpeechModelVoice.Samples(samples, VoiceSignal.SampleRate)).ToWaveProvider());
            output.Play();
            await finished.Task.WaitAsync(cancellation).ConfigureAwait(false);
        }
        catch (COMException error) { throw new InvalidOperationException(VoiceSession.DescribeAudioError(error), error); }
    }

    /// <summary>Sends speech to the console's chat. The first speech of a session has to open chat audio, which takes a moment.</summary>
    internal static async Task SendToXboxAsync(float[] samples, XboxVoiceRoute route, CancellationToken cancellation)
    {
        route.Begin();
        var silence = new float[BlockSamples];
        long started = Environment.TickCount64;
        while (route.State != XboxVoiceState.Sending)
        {
            if (route.State == XboxVoiceState.NoPlayer) throw new InvalidOperationException("Connect Studio’s Xbox player in Capture first.");
            if (route.State == XboxVoiceState.Refused) throw new InvalidOperationException("The Xbox did not accept your voice. Reconnect the Xbox player, then try again.");
            if (Environment.TickCount64 - started > ChatLimit.TotalMilliseconds) throw new TimeoutException("The Xbox did not open chat audio in time. Try again.");
            route.Send(silence, LeadMilliseconds);
            await Task.Delay(BlockMilliseconds, cancellation).ConfigureAwait(false);
        }
        await PaceAsync(samples, block => route.Send(block, LeadMilliseconds), cancellation).ConfigureAwait(false);
        if (route.State != XboxVoiceState.Sending) throw new InvalidOperationException("The Xbox player disconnected before the message finished.");
    }

    /// <summary>Speaks through the virtual microphone, which exists only while it speaks.</summary>
    internal static async Task SendToVirtualMicAsync(float[] samples, CancellationToken cancellation)
    {
        using var pipe = await VirtualMicPipe.OpenAsync(cancellation, LeadMilliseconds).ConfigureAwait(false);
        var signal = new VoiceSignal(new(VoicePreset.Clean, 0, 0, false), 900, 0);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pipe.Start(signal, error => failed.TrySetException(error));
        // An app needs a moment to notice the microphone again.
        await PaceAsync(new float[VoiceSignal.SampleRate / 2], block => signal.Write(block), cancellation).ConfigureAwait(false);
        await PaceAsync(samples, block =>
        {
            if (failed.Task.IsFaulted) throw new InvalidOperationException("The virtual microphone stopped.", failed.Task.Exception);
            signal.Write(block);
        }, cancellation).ConfigureAwait(false);
        await PaceAsync(new float[VoiceSignal.SampleRate / 4], block => signal.Write(block), cancellation).ConfigureAwait(false);
    }

    /// <summary>Delivers blocks as fast as they are heard, a little early, and returns when the last one has been heard.</summary>
    internal static async Task PaceAsync(float[] samples, Action<float[]> write, CancellationToken cancellation)
    {
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        for (int position = 0; position < samples.Length; position += BlockSamples)
        {
            var block = new float[BlockSamples];
            Array.Copy(samples, position, block, 0, Math.Min(BlockSamples, samples.Length - position));
            write(block);
            double ahead = (position + BlockSamples) * 1000.0 / VoiceSignal.SampleRate - System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (ahead > LeadMilliseconds) await Task.Delay((int)(ahead - LeadMilliseconds) + 1, cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
        }
        double left = samples.Length * 1000.0 / VoiceSignal.SampleRate - System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (left > 0) await Task.Delay((int)left + 1, cancellation).ConfigureAwait(false);
    }
}
