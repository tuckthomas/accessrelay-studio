using System.Runtime.InteropServices;
using SherpaOnnx;

internal static class LiveEmbedding
{
    private const int Rate = 16_000;

    // Keeping the model open prevents replacement between extraction and optional lazy diarization.
    internal static int Serve(BinaryReader input, BinaryWriter output, string model)
    {
        using var file = File.OpenRead(model);
        using var extractor = new SpeakerEmbeddingExtractor(new SpeakerEmbeddingExtractorConfig
            { Model = model, Provider = "cpu", NumThreads = 1 });
        if (extractor.Dim is < 1 or > 4096) return 3;
        OfflineSpeakerDiarization? diarizer = null;
        output.Write("READY\n"u8);
        output.Flush();
        try
        {
            while (true)
            {
                int count;
                try { count = input.ReadInt32(); }
                catch (EndOfStreamException) { return 0; }
                if (count is < 1 or > Rate * 12) return 2;
                bool split = input.ReadBoolean();
                var pcm = new short[count];
                input.BaseStream.ReadExactly(MemoryMarshal.AsBytes(pcm.AsSpan()));
                var samples = Array.ConvertAll(pcm, sample => sample / 32768f);
                var vector = Extract(extractor, samples);
                OfflineSpeakerDiarizationSegment[] turns = [];
                if (split && count >= Rate * 1.2 && File.Exists("segmentation.onnx"))
                {
                    diarizer ??= OpenDiarizer(model);
                    turns = diarizer.Process(samples);
                }
                output.Write(vector.Length);
                output.Write(MemoryMarshal.AsBytes(vector.AsSpan()));
                output.Write(turns.Length);
                foreach (var turn in turns)
                {
                    output.Write(Math.Clamp((int)Math.Round(turn.Start * 1000), 0, count / 16));
                    output.Write(Math.Clamp((int)Math.Round(turn.End * 1000), 0, count / 16));
                    output.Write(turn.Speaker);
                }
                output.Flush();
            }
        }
        finally { diarizer?.Dispose(); }
    }

    private static float[] Extract(SpeakerEmbeddingExtractor extractor, float[] samples)
    {
        if (samples.Length < 9600) return [];
        using var stream = extractor.CreateStream();
        stream.AcceptWaveform(Rate, samples);
        stream.InputFinished();
        if (!extractor.IsReady(stream)) return [];
        var embedding = extractor.Compute(stream);
        float norm = MathF.Sqrt(embedding.Sum(value => value * value));
        if (!float.IsFinite(norm) || norm < 1e-8f) return [];
        for (int i = 0; i < embedding.Length; i++) embedding[i] /= norm;
        return embedding;
    }

    private static OfflineSpeakerDiarization OpenDiarizer(string model)
    {
        var config = new OfflineSpeakerDiarizationConfig();
        config.Segmentation.Pyannote.Model = "segmentation.onnx";
        config.Segmentation.NumThreads = config.Embedding.NumThreads = 1;
        config.Embedding.Model = model;
        config.Clustering.NumClusters = -1;
        config.Clustering.Threshold = 0.75f;
        config.MinDurationOn = 0.25f;
        config.MinDurationOff = 0.2f;
        return new OfflineSpeakerDiarization(config);
    }
}
