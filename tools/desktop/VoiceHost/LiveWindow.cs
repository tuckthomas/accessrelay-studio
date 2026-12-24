using System;

/// <summary>Lets a model that converts whole clips follow live speech. Each 160 ms block is converted together with the speech
/// before it, and only the newest part of the result is kept. Neighbouring results are lined up and blended to hide the seam.</summary>
internal sealed class LiveWindow
{
    internal const int Rate = 48000, Block = 7680;
    private const int Frame = Rate / 100, Overlap = Frame * 2, Search = Frame, Segment = Search + Block + Overlap;
    // Quieter than this is room noise, which these models turn into murmurs.
    private const double Quiet = 0.001, Speaking = 0.003;
    private readonly float[] _input, _tail = new float[Overlap];
    // One value for each frame of the segment, and one past its end.
    private readonly float[] _gains = new float[Segment / Frame + 1];
    private readonly int _start;

    /// <param name="contextBlocks">How many earlier blocks the model hears with the new one.</param>
    /// <param name="guardMs">The end of each result to discard, because the model has not heard what comes next.</param>
    internal LiveWindow(int contextBlocks, int guardMs)
    {
        _input = new float[(contextBlocks + 1) * Block];
        _start = _input.Length - guardMs * Rate / 1000 - Segment;
        if (_start < Frame || guardMs < 10) throw new ArgumentOutOfRangeException(nameof(contextBlocks));
    }

    internal void Reset() { Array.Clear(_input, 0, _input.Length); Array.Clear(_tail, 0, _tail.Length); }

    /// <summary>Adds a block. Returns false when the part to play next is silent, so the model can rest.</summary>
    internal bool Push(float[] block)
    {
        Array.Copy(_input, Block, _input, 0, _input.Length - Block);
        for (int index = 0; index < Block; index++) _input[_input.Length - Block + index] = Finite(block[index]);
        bool speech = false;
        for (int frame = 0; frame < _gains.Length; frame++)
        {
            double sum = 0;
            for (int index = _start + (frame - 1) * Frame; index < _start + (frame + 1) * Frame; index++) sum += (double)_input[index] * _input[index];
            _gains[frame] = (float)Math.Max(0, Math.Min(1, (Math.Sqrt(sum / (Frame * 2)) - Quiet) / (Speaking - Quiet)));
            speech |= _gains[frame] > 0;
        }
        return speech;
    }

    /// <summary>The speech for the model to convert.</summary>
    internal float[] Source(int modelRate) => Resampler.Convert(_input, Rate, modelRate, 0, (int)((long)_input.Length * modelRate / Rate));

    /// <summary>Takes the next 160 ms from the model's result. Without a result, the last sound fades out.</summary>
    internal float[] Take(float[]? result, int modelRate)
    {
        var next = new float[Segment];
        int offset = 0;
        if (result != null)
        {
            if ((long)result.Length * Rate < (long)(_start + Segment) * modelRate) throw new InvalidOperationException("The voice model returned too little audio.");
            next = Resampler.Convert(result, modelRate, Rate, _start, Segment);
            for (int index = 0; index < Segment; index++)
            {
                int frame = index / Frame;
                next[index] = Finite(next[index]) * (_gains[frame] + (_gains[frame + 1] - _gains[frame]) * (index % Frame) / Frame);
            }
            offset = Align(next);
        }
        var output = new float[Block];
        Array.Copy(next, offset, output, 0, Block);
        for (int index = 0; index < Overlap; index++)
        {
            float mix = (index + 1f) / (Overlap + 1);
            output[index] = output[index] * mix + _tail[index] * (1 - mix);
        }
        Array.Copy(next, offset + Block, _tail, 0, Overlap);
        return output;
    }

    /// <summary>Where the new result best continues the sound that was already played.</summary>
    private int Align(float[] next)
    {
        int best = 0;
        double highest = 0;
        for (int offset = 0; offset < Search; offset++)
        {
            double match = 0, power = 1e-8;
            for (int index = 0; index < Overlap; index++)
            {
                match += next[offset + index] * _tail[index];
                power += next[offset + index] * next[offset + index];
            }
            match /= Math.Sqrt(power);
            if (match > highest) { highest = match; best = offset; }
        }
        return best;
    }

    internal static float Finite(float sample) =>
        float.IsNaN(sample) || float.IsInfinity(sample) ? 0 : Math.Max(-1, Math.Min(1, sample));
}

/// <summary>Changes the sample rate without letting high sounds fold back into speech.</summary>
internal static class Resampler
{
    private const int ZeroCrossings = 16;
    private static readonly System.Collections.Generic.Dictionary<(int, int), float[][]> Filters = new System.Collections.Generic.Dictionary<(int, int), float[][]>();

    /// <summary>Reads count samples at the new rate, starting from sample start at the new rate.</summary>
    internal static float[] Convert(float[] input, int from, int to, int start, int count)
    {
        var output = new float[count];
        if (from == to) { Array.Copy(input, start, output, 0, Math.Min(count, input.Length - start)); return output; }
        int divisor = Divisor(from, to), step = from / divisor, phases = to / divisor;
        if (!Filters.TryGetValue((from, to), out var filters)) Filters[(from, to)] = filters = Build(step, phases);
        int half = filters[0].Length / 2;
        for (int index = 0; index < count; index++)
        {
            long position = (long)(start + index) * step;
            int center = (int)(position / phases);
            float[] filter = filters[position % phases];
            float sum = 0;
            for (int tap = Math.Max(0, half - 1 - center), last = Math.Min(filter.Length, input.Length - center + half - 1); tap < last; tap++)
                sum += input[center - half + 1 + tap] * filter[tap];
            output[index] = sum;
        }
        return output;
    }

    // One windowed sinc filter for each position between two input samples.
    private static float[][] Build(int step, int phases)
    {
        double cutoff = 0.95 * Math.Min(1, phases / (double)step);
        int half = (int)Math.Ceiling(ZeroCrossings / cutoff);
        var filters = new float[phases][];
        for (int phase = 0; phase < phases; phase++)
        {
            var filter = new double[half * 2];
            double total = 0;
            for (int tap = 0; tap < filter.Length; tap++)
            {
                double distance = tap - half + 1 - phase / (double)phases, angle = Math.PI * distance * cutoff;
                filter[tap] = (Math.Abs(angle) < 1e-9 ? 1 : Math.Sin(angle) / angle) * (0.5 + 0.5 * Math.Cos(Math.PI * distance / half));
                total += filter[tap];
            }
            filters[phase] = Array.ConvertAll(filter, value => (float)(value / total));
        }
        return filters;
    }

    private static int Divisor(int a, int b) { while (b != 0) (a, b) = (b, a % b); return a; }
}
