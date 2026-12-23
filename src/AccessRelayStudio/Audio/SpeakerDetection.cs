using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace AccessRelayStudio.Audio;

internal readonly record struct SpeakerTurn(int StartMs, int EndMs, int Speaker);

/// <summary>Finds who speaks when. The worker owns its CPU runtime and exits after one request.
/// Studio ships the worker. The two model files are an optional 36 MB download.</summary>
internal sealed class SpeakerDetection
{
    internal const int SampleRate = 16_000;
    internal const int MaxMinutes = 60;
    private const int MaxTurns = 200_000;

    private sealed record ModelFile(string Name, string Url, long Bytes, string Sha256);
    private static readonly ModelFile[] Files =
    [
        // MIT, pyannote segmentation 3.0 converted to ONNX by the sherpa-onnx project.
        new("segmentation.onnx", "https://huggingface.co/csukuangfj/sherpa-onnx-pyannote-segmentation-3-0/resolve/9403a6902bb58e3d5ae8c7e77c3422de279db2e0/model.onnx",
            5_992_913, "220AD67CA923BEF2FA91F2390C786097BF305BCEB5E261D4AF67B38E938E1079"),
        // Apache 2.0, 3D-Speaker CAM++ trained on VoxCeleb.
        new("embedding.onnx", "https://github.com/k2-fsa/sherpa-onnx/releases/download/speaker-recongition-models/3dspeaker_speech_campplus_sv_en_voxceleb_16k.onnx",
            29_596_979, "98DAF9BCF1C8ABF3DB374FEC4C27A5EDA7C58705BB3F180D057B085A72A88BB5")
    ];

    private readonly string _host;
    private readonly string _models;

    internal SpeakerDetection(string? modelDirectory = null, string? host = null)
    {
        _models = Path.GetFullPath(modelDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AccessRelayStudio", "SpeakerDetection"));
        _host = host ?? Path.Combine(AppContext.BaseDirectory, "SpeakerHost", "AccessRelay.SpeakerHost.exe");
    }

    internal static long DownloadBytes => Files.Sum(file => file.Bytes);
    internal bool IsInstalled => Files.All(file => new FileInfo(Path.Combine(_models, file.Name)) is { Exists: true } info && info.Length == file.Bytes);

    internal bool HasFiles => Files.Any(file => File.Exists(Path.Combine(_models, file.Name)));

    internal void Remove()
    {
        foreach (var file in Files)
        {
            string path = Path.Combine(_models, file.Name);
            if (File.Exists(path)) File.Delete(path);
        }
    }

    internal async Task InstallAsync(HttpClient http, Action<int> progress, CancellationToken cancellation)
    {
        Directory.CreateDirectory(_models);
        long total = Files.Sum(file => file.Bytes), finished = 0;
        foreach (var file in Files)
        {
            string destination = Path.Combine(_models, file.Name);
            string partial = Path.Combine(_models, ".download-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (var response = await http.GetAsync(file.Url, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    await using var source = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
                    await using var target = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    var buffer = new byte[81920];
                    long received = 0;
                    int read;
                    while ((read = await source.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0)
                    {
                        received += read;
                        if (received > file.Bytes) break;
                        hash.AppendData(buffer, 0, read);
                        await target.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);
                        progress((int)(100 * (finished + received) / total));
                    }
                    if (received != file.Bytes || Convert.ToHexString(hash.GetHashAndReset()) != file.Sha256)
                        throw new InvalidDataException("The speaker detection download did not match the expected file. Try again.");
                }
                File.Move(partial, destination, overwrite: true);
                finished += file.Bytes;
            }
            finally
            {
                try { File.Delete(partial); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    internal async Task<SpeakerTurn[]> FindAsync(float[] samples, Action<int> progress, CancellationToken cancellation)
    {
        if (!IsInstalled) throw new InvalidOperationException("Get speaker detection in Marketplace first.");
        if (!File.Exists(_host)) throw new InvalidOperationException("Speaker detection is missing from this copy of Studio. Reinstall Studio.");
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
