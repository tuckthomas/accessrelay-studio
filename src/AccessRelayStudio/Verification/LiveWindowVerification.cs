/// <summary>Checks that a whole-clip voice model can follow live speech without gaps, clicks or noise in silence.</summary>
internal static class LiveWindowVerification
{
    private const int Block = LiveWindow.Block, Rate = LiveWindow.Rate;

    internal static void Run()
    {
        SampleRates();
        foreach (int rate in new[] { 16000, 22050, 24000, 44100, 48000 }) FollowsSpeech(rate);
        HidesSeams();
        StaysSilent();
        RefusesShortResults();
    }

    private static void SampleRates()
    {
        foreach (int rate in new[] { 16000, 22050, 24000, 44100 })
        {
            float[] low = Resampler.Convert(Tone(1000, Rate), Rate, rate, 0, rate);
            float[] back = Resampler.Convert(low, rate, Rate, 1000, Rate - 2000);
            float[] tone = Tone(1000, Rate)[1000..^1000];
            Require(Level(back.Zip(tone, (a, b) => a - b)) < 0.003, $"A tone changed at {rate} Hz.");
        }
        // 15 kHz can't be stored at 16 kHz. It must vanish instead of turning into a 1 kHz whistle.
        float[] folded = Resampler.Convert(Tone(15000, Rate), Rate, 16000, 500, 15000);
        Require(Level(folded) < 0.003, "A high sound folded back into speech.");
    }

    /// <summary>A model that changes nothing must give back the same speech, a little later.</summary>
    private static void FollowsSpeech(int rate)
    {
        float[] speech = Tone(170, Block * 20);
        float[] heard = Play(speech, window => window.Source(rate), rate);
        const int from = Block * 6, count = Block * 10;
        double best = Enumerable.Range(0, Rate / 10).Min(delay => Level(Enumerable.Range(from, count).Select(at => heard[at] - speech[at - delay])));
        Require(best < 0.01, $"Speech changed at {rate} Hz, by {best:0.000}.");
    }

    /// <summary>A model that starts every result at a different point must still sound continuous.</summary>
    private static void HidesSeams()
    {
        int round = 0;
        float[] heard = Play(Tone(170, Block * 20), window =>
        {
            float[] source = window.Source(Rate);
            int shift = round++ * 131 % 280;
            return [.. new float[shift], .. source[..^shift]];
        }, Rate);
        const int cycle = Rate / 170;
        for (int at = Block * 4; at < Block * 18; at += cycle / 2)
        {
            float[] piece = heard[at..(at + cycle)];
            // Sounds that don't line up cancel each other where they are blended.
            Require(Level(piece) > 0.17, $"The sound dipped to {Level(piece):0.000} at a seam.");
            for (int index = 1; index < piece.Length; index++) Require(Math.Abs(piece[index] - piece[index - 1]) < 0.012, "A seam clicked.");
        }
    }

    private static void StaysSilent()
    {
        var window = new LiveWindow(5, 30);
        var random = new Random(3);
        float[] noise = [.. Enumerable.Range(0, Block).Select(_ => (float)(random.NextDouble() - 0.5) * 0.001f)];
        for (int block = 0; block < 8; block++) Require(!window.Push(noise) && window.Take(null, Rate).All(sample => sample == 0), "Room noise reached the model.");
        // Loud output in the quiet part of a block is a murmur, and must not be heard.
        float[] murmur = Tone(300, Block * 6);
        float[] word = Tone(170, Block);
        Require(window.Push(word), "The first word was treated as silence.");
        window.Take(murmur, Rate);
        window.Push(new float[Block]);
        window.Take(murmur, Rate);
        Require(!window.Push(new float[Block]), "Silence after a word was not noticed.");
        Require(window.Take(null, Rate)[2000..].All(sample => sample == 0), "Sound went on after the last word.");
        window.Push([float.NaN, float.PositiveInfinity, .. new float[Block - 2]]);
        Require(window.Source(16000).All(float.IsFinite), "A broken sample reached the model.");
    }

    private static void RefusesShortResults()
    {
        var window = new LiveWindow(5, 30);
        window.Push(Tone(170, Block));
        try { window.Take(new float[Block], Rate); }
        catch (InvalidOperationException) { return; }
        throw new Exception("A cut-off result was played.");
    }

    private static float[] Play(float[] speech, Func<LiveWindow, float[]> model, int rate)
    {
        var window = new LiveWindow(5, 30);
        var heard = new List<float>();
        for (int at = 0; at + Block <= speech.Length; at += Block)
        {
            bool speaking = window.Push(speech[at..(at + Block)]);
            float[] output = window.Take(speaking ? model(window) : null, rate);
            Require(output.Length == Block, "A block came back with the wrong length.");
            heard.AddRange(output);
        }
        return [.. heard];
    }

    private static float[] Tone(double pitch, int count) => [.. Enumerable.Range(0, count).Select(index => (float)(0.3 * Math.Sin(2 * Math.PI * pitch * index / Rate)))];
    private static double Level(IEnumerable<float> samples) => Math.Sqrt(samples.Average(sample => (double)sample * sample));
    private static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
}
