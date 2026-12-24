using System.Buffers.Binary;
using System.Text;

namespace AccessRelayStudio.Core;

/// <summary>One downloadable file. The revision and SHA-256 fix its exact contents.</summary>
/// <param name="Site">Where to download it. Models installed before ModelScope was added have no site, and came from Hugging Face.</param>
internal sealed record AudioModelFile(string Repository, string Revision, string Path, long Bytes, string Sha256, string Site = AudioModelFile.HuggingFace)
{
    internal const string HuggingFace = "huggingface", ModelScope = "modelscope";

    public string Name => Path[(Path.LastIndexOf('/') + 1)..];
}

/// <summary>A model family that Studio has code to run.</summary>
/// <param name="Id">For voice engine models, the exact family name that audio.cpp writes inside its GGUF files.</param>
/// <param name="LoadedShare">The rough part of the file that stays in memory. Some files hold several models, and live voice loads one.</param>
internal sealed record AudioModelFamily(string Id, string Name, string Purpose, bool NeedsGpu, int OutputPrimeMilliseconds, string Description,
    double LoadedShare = 1);

internal sealed record AudioModelListing(string Id, string Name, string Family, string Summary, string License, AudioModelFile File,
    string? ScriptInstallPath = null);

/// <summary>The models Studio can run, and the exact files it offers for them.</summary>
internal static class AudioModelCatalog
{
    internal const string LiveVoice = "Live voice", ClipCleanup = "Clip cleanup";
    internal const string MusicRemoval = "mrx";

    /// <summary>The one list of what Studio can run. Search results, file checks and installs all follow it, so add a family here once its host can run it.</summary>
    internal static readonly AudioModelFamily[] Families =
    [
        new("meanvc2", "MeanVC2", LiveVoice, NeedsGpu: false, OutputPrimeMilliseconds: 200,
            "Streaming reference-voice model with 120 ms synthesis and 40 ms of lookahead."),
        new("miocodec", "MioCodec", LiveVoice, NeedsGpu: true, OutputPrimeMilliseconds: 20,
            "Reference-voice conversion in 160 ms blocks. Requires a Vulkan-capable GPU."),
        new("tone_color_vc", "Tone Color", LiveVoice, NeedsGpu: true, OutputPrimeMilliseconds: 40,
            "Small reference-voice model from OpenVoice, in 160 ms blocks. Keeps your own cadence and pitch movement."),
        new("seed_vc", "Seed-VC", LiveVoice, NeedsGpu: true, OutputPrimeMilliseconds: 60,
            "Reference-voice conversion in 160 ms blocks. Needs a fast GPU, so test its speed first.", LoadedShare: 0.35),
        new("chatterbox", "Chatterbox", LiveVoice, NeedsGpu: true, OutputPrimeMilliseconds: 60,
            "Reference-voice conversion in 160 ms blocks. Needs a fast GPU, so test its speed first.", LoadedShare: 0.35),
        new(MusicRemoval, "MRX", ClipCleanup, NeedsGpu: false, OutputPrimeMilliseconds: 0,
            "Separates speech from background music.")
    ];

    internal const string Conversions = "audio-cpp/audio.cpp-gguf";
    private const string MeanRevision = "a27679cead37af35763d022bf632cd024ffaf482";
    private const string MioRevision = "11e3c47bb075d56ca5ecce2a71efd10a912188a9";
    private const string WholeClipRevision = "11e3c47bb075d56ca5ecce2a71efd10a912188a9";
    private const string MeanLicense = "Apache-2.0, with speaker parts under CC BY-SA 3.0";

    internal static readonly AudioModelListing[] Listings =
    [
        new("meanvc2-q4", "MeanVC2 (4-bit)", "meanvc2", "Changes your live voice to match a saved voice. The smallest option, and it can run without a GPU.",
            MeanLicense, new(Conversions, MeanRevision, "MeanVC2-GGUF/meanvc2-120ms-40ms-q4_k.gguf", 342_368_032,
                "29e0b2f519c96242a72632a471eb18f3f3a0f82d699274a40a2974fb196538aa"), "MeanVC2/meanvc2-120ms-40ms-q4_k.gguf"),
        new("meanvc2-fp32", "MeanVC2 (Full precision)", "meanvc2", "The same voice model without compression. It needs more memory.",
            MeanLicense, new(Conversions, MeanRevision, "MeanVC2-GGUF/meanvc2-120ms-40ms-fp32.gguf", 1_629_326_784,
                "340d5dd63cdd9d44045cdc4b394cccf677ae870a9ce4ed18f0007c8788e65245"), "MeanVC2/FullPrecision/meanvc2-120ms-40ms-fp32.gguf"),
        new("miocodec-q8", "MioCodec V2 (8-bit)", "miocodec", "Changes your live voice to match a saved voice, with 44.1 kHz sound.",
            "MIT", new(Conversions, MioRevision, "MioCodec-25Hz-44.1kHz-v2-GGUF/miocodec-25hz-44khz-v2-q8_0.gguf", 299_068_928,
                "f785604da457327caf26e4f0fc14bd4b8aac20116d6612e9076a386071f3a05b"), "MioCodec/miocodec-25hz-44khz-v2-q8_0.gguf"),
        new("miocodec-f16", "MioCodec V2 (16-bit)", "miocodec", "The same voice model with less compression.",
            "MIT", new(Conversions, MioRevision, "MioCodec-25Hz-44.1kHz-v2-GGUF/miocodec-25hz-44khz-v2-f16.gguf", 452_912_544,
                "6b921c62f66839ca6849e53252987a76b44950f1f3e2e0c03bcd34526a4558f4")),
        new("tone-color-f16", "Tone Color (16-bit)", "tone_color_vc", "Changes your live voice to match a saved voice. A very small download from the OpenVoice project.",
            "MIT", new(Conversions, WholeClipRevision, "Tone-Color-VC-GGUF/tone-color-vc-f16.gguf", 65_644_736,
                "7dcaff0888e2cdc3468a5a402287edb4f04c461e38a0e7ce69bf73a5c227fe70")),
        new("seed-vc-q8", "Seed-VC (8-bit)", "seed_vc", "Changes your live voice to match a few seconds of a saved voice. Needs a fast graphics card.",
            "GPL-3.0", new(Conversions, WholeClipRevision, "SeedVC-MLX-GGUF/seed-vc-mlx-q8_0.gguf", 3_120_809_440,
                "17aaccb16e230a5b105187b7bccf3a67ec9899047cddac255c335c73091a88c8")),
        new("chatterbox-q8", "Chatterbox (8-bit)", "chatterbox", "Changes your live voice to match a few seconds of a saved voice. Needs a fast graphics card.",
            "MIT", new(Conversions, WholeClipRevision, "Chatterbox-GGUF/chatterbox-q8_0.gguf", 2_088_399_204,
                "45d71d8d248ba831014813bbbbba74c7d786dd9447c02090fe05c44344f69453")),
        new("mrx", "MRX music removal", MusicRemoval, "Removes background music from a clip before you save it as a voice.",
            "MIT", new("audiojs/mrx", "dedc823a0bea2ed085d19e8b7f32589d35169ee8", "mrx.int8.onnx", 31_287_081,
                "d876c92d224f5d8cd2207d528b23369da895a6de71fb24132416fcb16f9f8424"))
    ];

    internal static AudioModelFamily? Family(string? id) => Families.FirstOrDefault(family => family.Id == id);

    /// <summary>The families whose GGUF files Studio can run. Music removal uses one fixed file instead.</summary>
    internal static IEnumerable<AudioModelFamily> GgufFamilies => Families.Where(family => family.Id != MusicRemoval);
    internal static bool Runs(string? family) => GgufFamilies.Any(item => item.Id == family);
}

/// <summary>The shared native engine for voice models, published by the audio.cpp project.</summary>
internal static class AudioEnginePackage
{
    internal const string Version = "0.9.4";
    internal const string Library = "audiocpp.dll";
    internal const string Url = "https://github.com/0xShug0/audio.cpp/releases/download/v0.9.4/audio-v0.9.4-lib-windows-x64-vulkan-portable.zip";
    internal const string Sha256 = "04536d037f665527c2bb9b2e5fbaeeac53cafba82024cda7a427c49dae000a78";
    internal const string LibrarySha256 = "0789dcaaf524070a25d5266e1326e60aa6bbfcb58dfafdd8de2c99171bcb30fd";
    internal const long Bytes = 30_705_730, ExpandedBytes = 90_000_000;
}

internal sealed record PcHardware(string? GpuName, long GpuBytes, long GpuUsedBytes, long MemoryBytes, int Processors, long FreeDiskBytes, bool HasVulkan);

/// <param name="Level">good, tight or no.</param>
internal sealed record ModelFit(string Level, string Reason, long MemoryBytes);

internal static class ModelHardware
{
    private const long Gigabyte = 1L << 30;

    /// <summary>Video memory to leave for one model, so the Xbox stream, Vision and Windows keep the rest.</summary>
    internal static long GpuShare(long gpuBytes) => (long)((gpuBytes >= 15.5 * Gigabyte ? 8 : gpuBytes >= 7.5 * Gigabyte ? 3.5 : 1.5) * Gigabyte);

    /// <summary>An estimate. Weights stay in memory and the engine needs working space on top.</summary>
    internal static long EstimatedMemory(long fileBytes) => fileBytes + fileBytes / 4 + 300L * 1024 * 1024;

    internal static ModelFit Rate(AudioModelFamily family, long bytes, bool engineInstalled, bool installed, PcHardware pc)
    {
        long memory = EstimatedMemory((long)(bytes * family.LoadedShare));
        ModelFit Result(string level, string reason) => new(level, reason, memory);
        long disk = bytes + (engineInstalled || family.Id == AudioModelCatalog.MusicRemoval ? 0 : AudioEnginePackage.Bytes + AudioEnginePackage.ExpandedBytes);
        if (!installed && pc.FreeDiskBytes < disk + Gigabyte)
            return Result("no", $"Needs {Size(disk + Gigabyte)} of free disk space. This drive has {Size(pc.FreeDiskBytes)}.");
        if (pc.MemoryBytes < memory * 2)
            return Result("no", "This PC doesn't have enough memory for it.");
        if (family.Id == AudioModelCatalog.MusicRemoval)
            return Result("good", "Runs on your processor, only while you clean a clip.");
        if (!pc.HasVulkan)
            return Result("no", "Needs a graphics driver with Vulkan. Install the latest driver for your GPU.");
        bool gpu = pc.GpuBytes >= 2 * Gigabyte;
        if (!gpu)
            return family.NeedsGpu ? Result("no", "Needs a graphics card with at least 2 GB of its own memory.")
                : Result("tight", "No suitable graphics card was found, so it would use your processor. It can take a minute to start and may not keep up.");
        if (memory > pc.GpuBytes)
            return Result("no", $"Needs about {Size(memory)} of video memory. Your GPU has {Size(pc.GpuBytes)}.");
        if (memory > GpuShare(pc.GpuBytes))
            return Result("tight", $"Needs about {Size(memory)} of video memory, which leaves little for the stream and Vision.");
        if (pc.GpuUsedBytes > 0 && memory > pc.GpuBytes - pc.GpuUsedBytes)
            return Result("tight", $"Fits your GPU, but other apps are using {Size(pc.GpuUsedBytes)} of its memory now.");
        return Result("good", $"Needs about {Size(memory)} of your {Size(pc.GpuBytes)} of video memory.");
    }

    internal static string Size(long bytes) => bytes >= Gigabyte ? FormattableString.Invariant($"{bytes / (double)Gigabyte:0.#} GB")
        : FormattableString.Invariant($"{Math.Max(0, bytes) / (1024d * 1024):0} MB");
}

/// <param name="Family">The audio.cpp model family, or null when the file doesn't name one.</param>
/// <param name="AudioCpp">Whether audio.cpp's own converter made the file. Parts of larger models have no family.</param>
internal sealed record GgufModel(string? Family, bool AudioCpp);

/// <summary>Reads only the leading metadata of a GGUF file, from bytes that may stop at any point.</summary>
internal static class GgufHeader
{
    // audio.cpp writes both values before anything long, so the start of the file is enough.
    internal static GgufModel Read(ReadOnlySpan<byte> data) => new(Family(data), Value(data, "general.architecture"u8) == "audiocpp");

    /// <summary>The audio.cpp model family, or null for other formats and unreadable files.</summary>
    internal static string? Family(ReadOnlySpan<byte> data) => Value(data, "audiocpp.model_spec.family"u8);

    private static string? Value(ReadOnlySpan<byte> data, ReadOnlySpan<byte> wanted)
    {
        if (data.Length < 24 || !data[..4].SequenceEqual("GGUF"u8) || BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) is not (2 or 3))
            return null;
        ulong entries = BinaryPrimitives.ReadUInt64LittleEndian(data[16..]);
        int position = 24;
        for (ulong index = 0; index < entries; index++)
        {
            if (!Text(data, ref position, out var key) || data.Length - position < 4) return null;
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(data[position..]);
            position += 4;
            if (key.SequenceEqual(wanted))
                return type == 8 && Text(data, ref position, out var value) && value.Length <= 60 ? Encoding.UTF8.GetString(value) : null;
            if (!Skip(data, ref position, type)) return null;
        }
        return null;
    }

    private static bool Text(ReadOnlySpan<byte> data, ref int position, out ReadOnlySpan<byte> text)
    {
        text = default;
        if (data.Length - position < 8) return false;
        ulong length = BinaryPrimitives.ReadUInt64LittleEndian(data[position..]);
        position += 8;
        if (length > (ulong)(data.Length - position)) return false;
        text = data.Slice(position, (int)length);
        position += (int)length;
        return true;
    }

    private static int Width(uint type) => type switch { 0 or 1 or 7 => 1, 2 or 3 => 2, 4 or 5 or 6 => 4, 10 or 11 or 12 => 8, _ => 0 };

    private static bool Skip(ReadOnlySpan<byte> data, ref int position, uint type)
    {
        if (type == 8) return Text(data, ref position, out _);
        ulong count = 1;
        if (type == 9)
        {
            if (data.Length - position < 12) return false;
            type = BinaryPrimitives.ReadUInt32LittleEndian(data[position..]);
            count = BinaryPrimitives.ReadUInt64LittleEndian(data[(position + 4)..]);
            position += 12;
            if (type == 8)
            {
                for (ulong item = 0; item < count; item++)
                    if (!Text(data, ref position, out _)) return false;
                return true;
            }
        }
        int width = Width(type);
        if (width == 0 || count > (ulong)((data.Length - position) / width)) return false;
        position += (int)count * width;
        return true;
    }
}
