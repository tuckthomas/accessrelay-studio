using System.Runtime.InteropServices;
using System.Text;
using SherpaOnnx;

// Private redirected pipes only. Offline detection uses the bundled models.
// Studio accepts an hour of recordings and adds a short gap after each one.
const int SampleRate = 16_000, MaxSamples = 62 * 60 * SampleRate;
const int Progress = 1, Result = 2;
if (!Console.IsInputRedirected || !Console.IsOutputRedirected) return 2;
try
{
    using var input = new BinaryReader(Console.OpenStandardInput(), Encoding.UTF8);
    using var output = new BinaryWriter(Console.OpenStandardOutput(), Encoding.UTF8);
    if (args is ["--studio-speaker-embed-v1", var path])
        return LiveEmbedding.Serve(input, output, path);
    if (args is not ["--studio-speakers-v1"]) return 2;
    int count = input.ReadInt32();
    if (count is < SampleRate or > MaxSamples) return 2;
    var pcm = new short[count];
    input.BaseStream.ReadExactly(MemoryMarshal.AsBytes(pcm.AsSpan()));
    var samples = Array.ConvertAll(pcm, sample => sample / 32768f);

    var config = new OfflineSpeakerDiarizationConfig();
    config.Segmentation.Pyannote.Model = "segmentation.onnx";
    config.Segmentation.NumThreads = config.Embedding.NumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
    config.Embedding.Model = "embedding.onnx";
    // An unknown number of people. Higher values join similar voices sooner.
    config.Clustering.NumClusters = -1;
    config.Clustering.Threshold = 0.75f;
    config.MinDurationOn = 0.3f;
    config.MinDurationOff = 0.5f;
    using var model = new OfflineSpeakerDiarization(config);
    if (model.SampleRate != SampleRate) return 3;

    int reported = -1;
    var turns = model.ProcessWithCallback(samples, (done, total, _) =>
    {
        int percent = total > 0 ? (int)(100L * done / total) : 0;
        if (percent == reported) return 0;
        reported = percent;
        output.Write(Progress);
        output.Write(percent);
        output.Flush();
        return 0;
    }, IntPtr.Zero);
    output.Write(Result);
    output.Write(turns.Length);
    foreach (var turn in turns)
    {
        output.Write((int)Math.Round(turn.Start * 1000));
        output.Write((int)Math.Round(turn.End * 1000));
        output.Write(turn.Speaker);
    }
    output.Flush();
    return 0;
}
catch (Exception error)
{
    // The exception type is enough to diagnose setup. Never echo audio or file names.
    Console.Error.WriteLine(error.GetType().Name);
    return 1;
}
