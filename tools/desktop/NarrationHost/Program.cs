using System.Runtime.InteropServices;
using System.Text;
using SherpaOnnx;

// A private, local pipe, one model and one voice per process. No device
// access, file paths from the caller, HTTP server or connection to another app.
if (args is not ["--studio-narration-v1"] || !Console.IsInputRedirected || !Console.IsOutputRedirected) return 2;
try
{
    using var input = new BinaryReader(Console.OpenStandardInput(), Encoding.UTF8);
    using var output = new BinaryWriter(Console.OpenStandardOutput(), Encoding.UTF8);
    int rate = input.ReadInt32(), count = input.ReadInt32();
    var config = new OfflineTtsConfig();
    config.Model.Provider = "cpu";
    config.Model.NumThreads = 2;
    var generation = new OfflineTtsGenerationConfig();
    EnglishPronunciation? pronunciation = null;
    if (rate == 0)
    {
        if (count is not (0 or 3)) return 2;
        config.Model.Kitten = new OfflineTtsKittenModelConfig
        {
            Model = "English/model.fp32.onnx", Voices = "English/voices.bin", Tokens = "English/tokens.txt"
        };
        generation.Sid = count;
        generation.Speed = 1.05f;
        pronunciation = new("English/lexicon-en-us.txt");
    }
    else
    {
        if (rate is < 8000 or > 48000 || count < rate || count > rate * 10) return 2;
        var pcm = new short[count];
        input.BaseStream.ReadExactly(MemoryMarshal.AsBytes(pcm.AsSpan()));
        config.Model.Pocket = new OfflineTtsPocketModelConfig
        {
            LmFlow = "Profiles/lm_flow.int8.onnx",
            LmMain = "Profiles/lm_main.int8.onnx",
            Encoder = "Profiles/encoder.onnx",
            Decoder = "Profiles/decoder.int8.onnx",
            TextConditioner = "Profiles/text_conditioner.onnx",
            VocabJson = "Profiles/vocab.json",
            TokenScoresJson = "Profiles/token_scores.json",
            VoiceEmbeddingCacheCapacity = 1
        };
        generation.ReferenceAudio = Array.ConvertAll(pcm, sample => sample / 32768f);
        generation.ReferenceSampleRate = rate;
        generation.NumSteps = 4;
        generation.Extra["seed"] = "17";
        generation.Extra["temperature"] = "0.65";
        generation.Extra["max_frames"] = "300";
    }
    using var model = new OfflineTts(config);
    if (model.SampleRate != 24_000) return 3;
    output.Write(model.SampleRate);
    output.Flush();

    // The reader can interrupt the decoder while a phrase is being generated.
    // Studio waits for the zero-length end marker before sending another phrase.
    int interrupted = 0;
    Task speech = Task.CompletedTask;
    while (true)
    {
        int length;
        try { length = input.ReadInt32(); }
        catch (EndOfStreamException) { break; }
        if (length == 0) { Volatile.Write(ref interrupted, 1); continue; }
        if (length is < 0 or > 1024) return 2;
        var bytes = new byte[length];
        input.BaseStream.ReadExactly(bytes);
        var text = English.Normalize(Encoding.UTF8.GetString(bytes));
        await speech;
        Volatile.Write(ref interrupted, 0);
        speech = Task.Run(() =>
        {
            try
            {
                if (text.Length == 0) throw new InvalidDataException();
                if (pronunciation != null) generation.PhonemeCodepoints = pronunciation.Encode(text);
                var audio = model.GenerateWithConfig(text, generation, (data, samples, _, _) =>
                {
                    if (Volatile.Read(ref interrupted) != 0) return 0;
                    if (samples <= 0) return 1;
                    try
                    {
                        var values = new float[samples];
                        Marshal.Copy(data, values, 0, samples);
                        var chunk = Array.ConvertAll(values, value => (short)(Math.Clamp(value, -1f, 1f) * 32767));
                        output.Write(chunk.Length);
                        output.Write(MemoryMarshal.AsBytes(chunk.AsSpan()));
                        output.Flush();
                        return 1;
                    }
                    catch (IOException) { return 0; }
                });
                audio.Dispose();
                output.Write(0);
                output.Flush();
            }
            catch (Exception)
            {
                // No text, audio, or profile information in diagnostics.
                output.Write(-1);
                output.Flush();
            }
        });
    }
    Volatile.Write(ref interrupted, 1);
    await speech;
    return 0;
}
catch (Exception) { return 1; }
