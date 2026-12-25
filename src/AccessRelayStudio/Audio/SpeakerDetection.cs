using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace AccessRelayStudio.Audio;

internal readonly record struct SpeakerTurn(int StartMs, int EndMs, int Speaker);

/// <summary>Finds who speaks when. The worker owns its CPU runtime and exits after one request.
/// Studio ships the worker and both models.</summary>
internal sealed class SpeakerDetection
{
    internal const int SampleRate = 16_000;
    internal const int MaxMinutes = 60;
    private const int MaxTurns = 200_000;

    private readonly string _host;
    private readonly string _models;

    internal SpeakerDetection(string? modelDirectory = null, string? host = null)
    {
        _models = Path.GetFullPath(modelDirectory ?? Path.Combine(AppContext.BaseDirectory, "Assets", "SpeakerDetection"));
        _host = host ?? Path.Combine(AppContext.BaseDirectory, "SpeakerHost", "AccessRelay.SpeakerHost.exe");
    }

    internal bool IsInstalled => File.Exists(_host)
        && new FileInfo(Path.Combine(_models, "segmentation.onnx")) is { Exists: true, Length: 5_992_913 }
        && new FileInfo(Path.Combine(_models, "embedding.onnx")) is { Exists: true, Length: 29_596_979 };

    internal async Task<SpeakerTurn[]> FindAsync(float[] samples, Action<int> progress, CancellationToken cancellation)
    {
        if (!IsInstalled) throw new InvalidOperationException("Speaker detection is missing from this copy of Studio. Reinstall Studio.");
        if (samples.Length < SampleRate || samples.Length > (MaxMinutes + 2) * 60 * SampleRate)
            throw new InvalidDataException($"Add between one second and {MaxMinutes} minutes of recordings.");

        var start = new ProcessStartInfo(_host)
        {
            WorkingDirectory = _models, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add("--studio-speakers-v1");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Windows could not start speaker detection.");
        void Terminate()
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        // Killing the worker ends both pipes, which also unblocks a synchronous native call.
        using var registration = cancellation.Register(Terminate);
        try
        {
            process.BeginErrorReadLine();
            return await Task.Run(() => Exchange(process, samples, progress), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or EndOfStreamException)
        {
            cancellation.ThrowIfCancellationRequested();
            throw new InvalidOperationException("Speaker detection stopped before it finished. Try fewer or shorter recordings.", error);
        }
        finally { Terminate(); }
    }

    private static SpeakerTurn[] Exchange(Process process, float[] samples, Action<int> progress)
    {
        using var input = new BinaryWriter(process.StandardInput.BaseStream, Encoding.UTF8);
        using var output = new BinaryReader(process.StandardOutput.BaseStream, Encoding.UTF8);
        input.Write(samples.Length);
        var block = new short[SampleRate];
        for (int at = 0; at < samples.Length; at += block.Length)
        {
            int count = Math.Min(block.Length, samples.Length - at);
            for (int index = 0; index < count; index++)
                block[index] = (short)(Math.Clamp(samples[at + index], -1f, 1f) * short.MaxValue);
            input.Write(MemoryMarshal.AsBytes(block.AsSpan(0, count)));
        }
        input.Flush();

        while (true)
        {
            switch (output.ReadInt32())
            {
                case 1: progress(Math.Clamp(output.ReadInt32(), 0, 100)); break;
                case 2:
                    int count = output.ReadInt32();
                    if (count is < 0 or > MaxTurns) throw new InvalidDataException("Speaker detection returned an invalid result.");
                    var turns = new SpeakerTurn[count];
                    for (int index = 0; index < count; index++)
                    {
                        turns[index] = new(output.ReadInt32(), output.ReadInt32(), output.ReadInt32());
                        if (turns[index].Speaker < 0) throw new InvalidDataException("Speaker detection returned an invalid result.");
                    }
                    return turns;
                default: throw new InvalidDataException("Speaker detection returned an invalid result.");
            }
        }
    }
}
