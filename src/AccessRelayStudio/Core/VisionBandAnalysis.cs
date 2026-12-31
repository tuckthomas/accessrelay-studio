namespace AccessRelayStudio.Core;

/// <summary>Optional full-resolution color tests for a live predictor. Channel values are in 0..255.</summary>
public readonly record struct VisionColorRules(double HueDegrees, double ToleranceDegrees, int MinimumPeak,
    int MinimumChroma, int NeutralFloor, int NeutralChromaLimit, int RedFloor, int RedMinusBlue,
    int GreenMinusBlue, int RedMinusGreenMin, int RedMinusGreenMax);

/// <summary>Borrowed for one observation. Eight pixels per word, padded at each row.
/// Each nibble contains hue (1), neutral (2), channel differences (4), and hue boundary
/// requiring an exact CPU comparison (8). Detail reads retain original BGRA coordinates.</summary>
public interface IVisionClassifiedFrame
{
    ReadOnlySpan<uint> Mask { get; }
    /// <summary>Hint for batching detail reads. Bounds use pixels, right and bottom exclusive.</summary>
    void QueueRegion(int left, int top, int right, int bottom) { }
    /// <summary>Original BGRA at a pixel index. Blue occupies the low byte.</summary>
    uint ReadPixel(int index);
}

/// <summary>Borrowed during one synchronous native call. Row-major BGRA and 64x64 tile states.
/// State 3 indicates a complete tile. An empty state table denotes a fully populated CPU buffer.
/// The owner must never move or replace either array during the call.</summary>
internal interface IVisionTileFrame : IVisionClassifiedFrame
{
    byte[] PixelStorage { get; }
    byte[] TileStates { get; }
    void EnsureTile(int tile);
}

/// <summary>Quadratic center line x + 4*bow*t*(1-t) + end*t, y + length*t. Units are pixels.</summary>
public readonly record struct VisionBand(double X, double Y, double Length, double Bow, double End, double Width);

/// <summary>Symmetric samples along the normal. Radii are fractions of the band width.</summary>
public readonly record struct VisionBandFilter(float Radius, float MinLuma, float MaxLuma, float MaxDifference,
    float MaxChroma, int RequiredRows, bool IncludeCenter = false, VisionBandBorder? Border = null);

/// <summary>Look for a contrasting exterior on both sides or a brighter rim followed by a drop.</summary>
public readonly record struct VisionBandBorder(float Near, float Far, float MinDifference, float MinChroma,
    float RimStart, float RimStep, int PeakSamples, int TotalSamples, float MaxPeakChroma, float Rise, float Fall);

/// <summary>Optional outer edge contrast and center weighting for an upper score bound.</summary>
public readonly record struct VisionBandContrast(float Rim, float Outside, float NeutralChroma, float NeutralFloor,
    float ChromaScale, float CenterRange, float RimRange, float NeutralWeight, float CenterWeight, float RimWeight);

/// <summary>Bright interior coverage between two normalized distances along a band.</summary>
public readonly record struct VisionBandFill(float Start, float Stop, float Inner, float Outer, float MinLuma, float MaxChroma,
    int MinimumLit, float EndAfter, float EndBefore);

/// <summary>Conservative bounds. Ambiguous pixels count as possible matches. Refine survivors with source pixels.</summary>
public readonly record struct VisionBandResult(int Support, int ContrastUnits, int BrightRows, int LastBrightRow)
{
    public double MaximumContrast => ContrastUnits / 4096d;
}

public interface IVisionBandFrame : IVisionClassifiedFrame
{
    /// <summary>One observation only. False requests the regular CPU search for the whole batch.</summary>
    bool TryMeasureBands(ReadOnlySpan<VisionBand> bands, ReadOnlySpan<float> positions,
        VisionBandFilter filter, VisionBandContrast? contrast, VisionBandFill? fill, Span<VisionBandResult> results);

    /// <summary>Compare each band edge at +/-wallRadius against its own exterior sample at +/-outsideRadius
    /// (luma difference &gt; minLumaDiff or chroma difference &gt; minChromaDiff). Returns conservative supported
    /// rows in Support, total rows in ContrastUnits, and optional bright-fill bounds.</summary>
    bool TryMeasureBandEdges(ReadOnlySpan<VisionBand> bands, float wallRadius, float outsideRadius,
        float minLumaDiff, float minChromaDiff, VisionBandFill? fill, Span<VisionBandResult> results) => false;
}
