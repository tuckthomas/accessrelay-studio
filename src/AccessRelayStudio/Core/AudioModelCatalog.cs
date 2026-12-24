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

/// <summary>How a family speaks typed text.</summary>
/// <param name="OwnVoice">It can speak without a saved voice.</param>
/// <param name="SavedVoices">It can copy a saved voice.</param>
/// <param name="NeedsWords">It copies a voice only when it also gets the words in that voice's clip.</param>
internal sealed record SpeechAbility(bool OwnVoice, bool SavedVoices, bool NeedsWords = false);

/// <summary>A model family that Studio has code to run.</summary>
/// <param name="Id">For voice engine models, the exact family name that audio.cpp writes inside its GGUF files.</param>
/// <param name="Speech">Set when it can speak typed text, whatever its main purpose is.</param>
/// <param name="LoadedShare">The rough part of the file that stays in memory. Some files hold several models, and live voice loads one.</param>
internal sealed record AudioModelFamily(string Id, string Name, string Purpose, bool NeedsGpu, int OutputPrimeMilliseconds, string Description,
    double LoadedShare = 1, SpeechAbility? Speech = null);

/// <param name="Origin">Where the model first appeared. Studio often downloads a later conversion.</param>
/// <param name="Extras">Other files that the model needs beside its main one, under their own names.</param>
internal sealed record AudioModelListing(string Id, string Name, string Family, string Summary, string License, AudioModelFile File,
    string? ScriptInstallPath = null, AudioModelFile[]? Extras = null, ModelOrigin? Origin = null)
{
    internal InstalledAudioModel ToInstall() => new(1, Id, Name, Family, License, File, Extras);
}

/// <param name="Repository">The maker's own page on Hugging Face.</param>
/// <param name="Published">The day that page was created, as year-month-day. The live check compares it.</param>
internal sealed record ModelOrigin(string Repository, string Published);

/// <summary>The models Studio can run, and the exact files it offers for them.</summary>
internal static class AudioModelCatalog
{
    internal const string LiveVoice = "Live voice", ClipCleanup = "Clip cleanup", TextToSpeech = "Text to speech", SpeechToText = "Speech to text";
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
        new("moss_tts_nano", "MOSS-TTS-Nano", TextToSpeech, NeedsGpu: false, OutputPrimeMilliseconds: 0,
            "Small and quick, in its own voice or a saved one.", Speech: new(OwnVoice: true, SavedVoices: true)),
        new("pocket_tts", "PocketTTS", TextToSpeech, NeedsGpu: false, OutputPrimeMilliseconds: 0,
            "Small and quick, in a saved voice.", Speech: new(OwnVoice: false, SavedVoices: true)),
        new("gradium_phonon", "Phonon", TextToSpeech, NeedsGpu: false, OutputPrimeMilliseconds: 0,
            "Very small and quick, in its own voice.", Speech: new(OwnVoice: true, SavedVoices: false)),
        new("soprano_tts", "Soprano", TextToSpeech, NeedsGpu: false, OutputPrimeMilliseconds: 0,
            "Small and quick, in its own voice.", Speech: new(OwnVoice: true, SavedVoices: false)),
        new("supertonic", "Supertonic", TextToSpeech, NeedsGpu: false, OutputPrimeMilliseconds: 0,
            "Small and quick, in its own voice.", Speech: new(OwnVoice: true, SavedVoices: false)),
        new("sopro_tts", "Sopro", TextToSpeech, NeedsGpu: false, OutputPrimeMilliseconds: 0,
            "Small and quick, in a saved voice.", Speech: new(OwnVoice: false, SavedVoices: true)),
        new("xtts_v2", "XTTS v2", TextToSpeech, NeedsGpu: false, OutputPrimeMilliseconds: 0,
            "Copies a saved voice.", Speech: new(OwnVoice: false, SavedVoices: true)),
        new("chatterbox_turbo", "Chatterbox Turbo", TextToSpeech, NeedsGpu: true, OutputPrimeMilliseconds: 0,
            "Natural speech in its own voice.", Speech: new(OwnVoice: true, SavedVoices: false)),
        new("voxcpm1", "VoxCPM", TextToSpeech, NeedsGpu: true, OutputPrimeMilliseconds: 0,
            "Its own voice, or a saved one with the words in its clip.", Speech: new(OwnVoice: true, SavedVoices: true, NeedsWords: true)),
        new("omnivoice", "OmniVoice", TextToSpeech, NeedsGpu: true, OutputPrimeMilliseconds: 0,
            "Its own voice, or a saved one with the words in its clip.", Speech: new(OwnVoice: true, SavedVoices: true, NeedsWords: true)),
        new("voxcpm2", "VoxCPM2", TextToSpeech, NeedsGpu: true, OutputPrimeMilliseconds: 0,
            "High quality, in its own voice or a saved one.", Speech: new(OwnVoice: true, SavedVoices: true)),
        new("qwen3_tts", "Qwen3-TTS", TextToSpeech, NeedsGpu: true, OutputPrimeMilliseconds: 0,
            "High quality, in a saved voice with the words in its clip.", Speech: new(OwnVoice: false, SavedVoices: true, NeedsWords: true)),
        new("higgs_audio_tts", "Higgs Audio v3", TextToSpeech, NeedsGpu: true, OutputPrimeMilliseconds: 0,
            "High quality, in its own voice, or a saved one with the words in its clip. Needs a large graphics card.", Speech: new(OwnVoice: true, SavedVoices: true, NeedsWords: true)),
        new("moss_tts_local", "MOSS-TTS-Local", TextToSpeech, NeedsGpu: true, OutputPrimeMilliseconds: 0,
            "High quality, in its own voice or a saved one. Needs a large graphics card.", Speech: new(OwnVoice: true, SavedVoices: true)),
        new("moonshine_asr", "Moonshine", SpeechToText, NeedsGpu: false, OutputPrimeMilliseconds: 0,
            "Writes down English speech."),
        new("parakeet_tdt", "Parakeet", SpeechToText, NeedsGpu: false, OutputPrimeMilliseconds: 0,
            "Writes down speech in 25 European languages."),
        new("qwen3_asr", "Qwen3-ASR", SpeechToText, NeedsGpu: false, OutputPrimeMilliseconds: 0,
            "Writes down speech in many languages, including Chinese, Japanese and Korean."),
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
                "29e0b2f519c96242a72632a471eb18f3f3a0f82d699274a40a2974fb196538aa"), "MeanVC2/meanvc2-120ms-40ms-q4_k.gguf",
            Origin: new("ASLP-lab/MeanVC2", "2026-07-30")),
        new("meanvc2-fp32", "MeanVC2 (Full precision)", "meanvc2", "The same voice model without compression. It needs more memory.",
            MeanLicense, new(Conversions, MeanRevision, "MeanVC2-GGUF/meanvc2-120ms-40ms-fp32.gguf", 1_629_326_784,
                "340d5dd63cdd9d44045cdc4b394cccf677ae870a9ce4ed18f0007c8788e65245"), "MeanVC2/FullPrecision/meanvc2-120ms-40ms-fp32.gguf",
            Origin: new("ASLP-lab/MeanVC2", "2026-07-30")),
        new("miocodec-q8", "MioCodec V2 (8-bit)", "miocodec", "Changes your live voice to match a saved voice, with 44.1 kHz sound.",
            "MIT", new(Conversions, MioRevision, "MioCodec-25Hz-44.1kHz-v2-GGUF/miocodec-25hz-44khz-v2-q8_0.gguf", 299_068_928,
                "f785604da457327caf26e4f0fc14bd4b8aac20116d6612e9076a386071f3a05b"), "MioCodec/miocodec-25hz-44khz-v2-q8_0.gguf",
            Origin: new("Aratako/MioCodec-25Hz-44.1kHz-v2", "2026-02-14")),
        new("miocodec-f16", "MioCodec V2 (16-bit)", "miocodec", "The same voice model with less compression.",
            "MIT", new(Conversions, MioRevision, "MioCodec-25Hz-44.1kHz-v2-GGUF/miocodec-25hz-44khz-v2-f16.gguf", 452_912_544,
                "6b921c62f66839ca6849e53252987a76b44950f1f3e2e0c03bcd34526a4558f4"),
            Origin: new("Aratako/MioCodec-25Hz-44.1kHz-v2", "2026-02-14")),
        new("tone-color-f16", "Tone Color (16-bit)", "tone_color_vc", "Changes your live voice to match a saved voice. A very small download from the OpenVoice project.",
            "MIT", new(Conversions, WholeClipRevision, "Tone-Color-VC-GGUF/tone-color-vc-f16.gguf", 65_644_736,
                "7dcaff0888e2cdc3468a5a402287edb4f04c461e38a0e7ce69bf73a5c227fe70"),
            Origin: new("myshell-ai/OpenVoiceV2", "2024-04-23")),
        new("seed-vc-q8", "Seed-VC (8-bit)", "seed_vc", "Changes your live voice to match a few seconds of a saved voice. Needs a fast graphics card.",
            "GPL-3.0", new(Conversions, WholeClipRevision, "SeedVC-MLX-GGUF/seed-vc-mlx-q8_0.gguf", 3_120_809_440,
                "17aaccb16e230a5b105187b7bccf3a67ec9899047cddac255c335c73091a88c8"),
            Origin: new("Plachta/Seed-VC", "2024-09-03")),
        new("chatterbox-q8", "Chatterbox (8-bit)", "chatterbox", "Changes your live voice to match a few seconds of a saved voice. Needs a fast graphics card.",
            "MIT", new(Conversions, WholeClipRevision, "Chatterbox-GGUF/chatterbox-q8_0.gguf", 2_088_399_204,
                "45d71d8d248ba831014813bbbbba74c7d786dd9447c02090fe05c44344f69453"),
            Origin: new("ResembleAI/chatterbox", "2025-04-24")),
        new("moss-tts-nano-q8", "MOSS-TTS-Nano (8-bit)", "moss_tts_nano", "Says what you type, in its own voice or a saved one. Small enough for most PCs.",
            "Apache-2.0", new(Conversions, WholeClipRevision, "MOSS-TTS-Nano-100M-GGUF/moss-tts-nano-100m-q8_0.gguf", 193_343_328, "823b0de64f01f1ee9a168356c1199be500d71ec2f769f0183b416c9e6dbc0abc"),
            Origin: new("OpenMOSS-Team/MOSS-TTS-Nano-100M", "2026-04-02")),
        new("pocket-tts-q8", "PocketTTS English (8-bit)", "pocket_tts", "Says what you type in one of your saved voices. A very small download.",
            "CC BY 4.0", new(Conversions, WholeClipRevision, "PocketTTS-GGUF/english/pocket-tts-english-q8_0.gguf", 127_867_968, "3f71cf6a51f93c2f2e554e98970a3f49fb9a98d0c64bed5a815e65be3d2ff588"),
            Origin: new("kyutai/pocket-tts", "2025-12-29")),
        new("phonon-q8", "Phonon English (8-bit)", "gradium_phonon", "Says what you type in its own voice. The smallest option.",
            "Apache-2.0", new("gradium/phonon-31m-en-audiocpp", "55e1eabdb970e2bc5e8e5578f80798f0487ea5fa", "phonon-31m-en-q8_0.gguf", 85_204_768, "0545ad0c500015477b4fbef004810d8d1ba6aca5ccc7cbcde1dc9c7ba9556b05"),
            Extras: [new("gradium/phonon-31m-en-audiocpp", "55e1eabdb970e2bc5e8e5578f80798f0487ea5fa", "default-voice.safetensors", 256_136, "f739e8c4c76ee7f92e7c94a82002748c8cd22e99582ac49f7b9b94cd63786e18")],
            Origin: new("gradium/phonon-31m-en", "2026-10-19")),
        new("soprano-q8", "Soprano (8-bit)", "soprano_tts", "Says what you type in its own voice. A very small download.",
            "Apache-2.0", new("WalkingCat/Soprano-1.1-80M-GGUF", "36c6f47cf91421b7f0cf3d862d28ae2e41aab3f2", "Soprano-1.1-80M-GGUF/soprano-1.1-80m-q8_0.gguf", 123_162_336, "4758ad908395dc73a1b973d9a29ce96941f4328594d1c6c1223e7b7710a6a131"),
            Origin: new("ekwek/Soprano-1.1-80M", "2026-01-14")),
        new("supertonic-3", "Supertonic 3", "supertonic", "Says what you type in its own voice.",
            "OpenRAIL-M, with use restrictions", new(Conversions, WholeClipRevision, "Supertonic-3-GGUF/supertonic-3-orig.gguf", 454_076_228, "ceede06706a11590dd055220152b44c37a5fb8ac33bb61e19a334e5258901b09"),
            Origin: new("Supertone/supertonic-3", "2026-05-06")),
        new("sopro-v2-turbo-f16", "Sopro V2 Turbo (16-bit)", "sopro_tts", "Says what you type in one of your saved voices. A small download.",
            "Apache-2.0", new("samuel-vitorino/sopro-v2-turbo", "c12d0dc7c4a33b3cb6ea3d11ceb70bc60c7c6312", "sopro-v2-turbo-f16.gguf", 317_653_216, "4cbf818ee5e86952ac125d1a0645e7d7b03fcbdfb8fc87ad2076597bd2a700ee"),
            Origin: new("samuel-vitorino/sopro-v2-turbo", "2026-08-25")),
        new("xtts-v2-q8", "XTTS v2 (8-bit)", "xtts_v2", "Says what you type in one of your saved voices.",
            "Coqui Public Model License, non-commercial use only", new("onicubag/xTTSv2-GGUF", "e7e11a2d65a7a1b1284a7dd6433d278a6b86f703", "q8_0/xtts-v2-gpt-q8_0.gguf", 491_865_632, "4ab27baa84418c974e3a8aadfba4f5af2cda5e912df8c7b4e40c9cfaf030328c"),
            Extras: [new("onicubag/xTTSv2-GGUF", "e7e11a2d65a7a1b1284a7dd6433d278a6b86f703", "q8_0/xtts-v2-vocoder-f16.gguf", 76_195_712, "974fa63a7331b17c76ac706b9eee66514da68ab2b3b4d0d53d53ebd9cf330a8f"),
                new("onicubag/xTTSv2-GGUF", "e7e11a2d65a7a1b1284a7dd6433d278a6b86f703", "q8_0/mel_norms.bin", 320, "c8d1452681391f3a4ea084d606b8f560f555fcb4f3ac9274839b75d12bd1af7e")],
            Origin: new("coqui/XTTS-v2", "2023-10-31")),
        new("chatterbox-turbo-q8", "Chatterbox Turbo (8-bit)", "chatterbox_turbo", "Says what you type in its own voice.",
            "MIT", new(Conversions, WholeClipRevision, "Chatterbox-Turbo-GGUF/chatterbox-turbo-q8_0.gguf", 699_102_368, "acf02bed2b9ac94e271a01f556526818161a28009120f2337b9e8e10035c42b6"),
            Origin: new("ResembleAI/chatterbox-turbo", "2025-12-02")),
        new("voxcpm-q8", "VoxCPM 0.5B (8-bit)", "voxcpm1", "Says what you type, in its own voice or a saved one.",
            "Apache-2.0", new(Conversions, WholeClipRevision, "VoxCPM1-GGUF/voxcpm-0.5b-q8_0-audiovae-f16.gguf", 847_888_768, "c5cd54e0b011a1f5c43cce41f7deb24d2dfbd74b635fcc6b5229b57a4ec37d11"),
            Origin: new("openbmb/VoxCPM-0.5B", "2025-09-16")),
        new("omnivoice-q8", "OmniVoice (8-bit)", "omnivoice", "Says what you type, in its own voice or a saved one.",
            "CC BY-NC, non-commercial use only", new(Conversions, WholeClipRevision, "OmniVoice-GGUF/omnivoice-q8_0.gguf", 1_350_296_096, "0e5a721edd1b08d9067ef66f40ded609a6b14f5a8445c703f9869736cabd350a"),
            Origin: new("k2-fsa/OmniVoice", "2026-03-30")),
        new("voxcpm2-q8", "VoxCPM2 (8-bit)", "voxcpm2", "Says what you type, in its own voice or a saved one, with 48 kHz sound.",
            "Apache-2.0", new(Conversions, WholeClipRevision, "VoxCPM2-GGUF/voxcpm2-q8_0.gguf", 2_955_007_488, "8df1faf274e1bdeedef1fd9ddd6aba6632536f66f2e080991d2352af35ceef72"),
            Origin: new("openbmb/VoxCPM2", "2026-04-03")),
        new("qwen3-tts-q8", "Qwen3-TTS 1.7B (8-bit)", "qwen3_tts", "Says what you type in one of your saved voices.",
            "Apache-2.0", new(Conversions, WholeClipRevision, "Qwen3-TTS-12Hz-1.7B-Base-GGUF/qwen3-tts-12hz-1.7b-base-q8_0_v2.gguf", 2_695_186_240, "92641a8022d521efd79a5db45e952589b3f2b781680f9abfcf26f075d37b86c6"),
            Origin: new("Qwen/Qwen3-TTS-12Hz-1.7B-Base", "2026-01-21")),
        new("higgs-audio-v3-q8", "Higgs Audio v3 (8-bit)", "higgs_audio_tts", "Says what you type, in its own voice or a saved one. A large model.",
            "Boson Higgs TTS 3 License, research and non-commercial use only", new(Conversions, WholeClipRevision, "Higgs-Audio-v3-TTS-4B-GGUF/higgs-audio-v3-tts-4b-q8_0.gguf", 5_095_359_136, "cfa5cc01adcd199dfcf1baf0f610aa474cda83418fd1802aa6defa82d956a0e4"),
            Origin: new("bosonai/higgs-tts-3-4b", "2026-06-04")),
        new("moss-tts-local-q8", "MOSS-TTS-Local v1.5 (8-bit)", "moss_tts_local", "Says what you type, in its own voice or a saved one. A very large model.",
            "Apache-2.0", new(Conversions, WholeClipRevision, "MOSS-TTS-Local-v1.5-GGUF/moss-tts-local-v1.5-q8_0.gguf", 7_512_224_256, "d465210814e60cc09224b33bf272bde519c871dda76997a8c17aed4878d1ba9a"),
            Origin: new("OpenMOSS-Team/MOSS-TTS-Local-Transformer-v1.5", "2026-06-04")),
        new("moonshine-tiny-q8", "Moonshine Tiny (8-bit)", "moonshine_asr", "Writes down the words in your saved voices’ clips. The smallest option, for English.",
            "MIT", new(Conversions, WholeClipRevision, "Moonshine-Streaming-GGUF/moonshine-streaming-tiny-q8_0.gguf", 60_409_088, "0f795f14924dbfe40d2ee0e220382c9b23cd9e89064c6ffb97e236d81f1d7020"),
            Origin: new("moonshine-ai/moonshine-streaming-tiny", "2026-01-06")),
        new("moonshine-medium-q8", "Moonshine Medium (8-bit)", "moonshine_asr", "Writes down the words in your saved voices’ clips. More accurate, for English.",
            "MIT", new(Conversions, WholeClipRevision, "Moonshine-Streaming-GGUF/moonshine-streaming-medium-q8_0.gguf", 315_584_864, "65922c50b8e66eeb70423a989b282959340088777498e15d12ffcba821335e37"),
            Origin: new("moonshine-ai/moonshine-streaming-medium", "2026-01-06")),
        new("parakeet-v3-q8", "Parakeet v3 (8-bit)", "parakeet_tdt", "Writes down the words in your saved voices’ clips, in English and 24 other European languages.",
            "CC BY 4.0", new(Conversions, WholeClipRevision, "Parakeet-TDT-0.6B-v3-GGUF/parakeet-tdt-0.6b-v3-q8_0.gguf", 915_735_472, "50d4acd0c99b71cd16a8521c3ffc14aa95fc7363b85df8e7cb5dae0c6c5c1b06"),
            Origin: new("nvidia/parakeet-tdt-0.6b-v3", "2025-08-04")),
        new("qwen3-asr-q8", "Qwen3-ASR 0.6B (8-bit)", "qwen3_asr", "Writes down the words in your saved voices’ clips, in many languages, including Chinese, Japanese and Korean.",
            "Apache-2.0", new(Conversions, WholeClipRevision, "Qwen3-ASR-0.6B-GGUF/qwen3-asr-0.6b-q8_0.gguf", 1_151_279_968, "5c53bbb9a6b2ade85c16c290c560658ca18b78a23c323378528f1f945683fcbe"),
            Origin: new("Qwen/Qwen3-ASR-0.6B", "2026-01-28")),
        new("mrx", "MRX music removal", MusicRemoval, "Removes background music from a clip before you save it as a voice.",
            "MIT", new("audiojs/mrx", "dedc823a0bea2ed085d19e8b7f32589d35169ee8", "mrx.int8.onnx", 31_287_081,
                "d876c92d224f5d8cd2207d528b23369da895a6de71fb24132416fcb16f9f8424"),
            Origin: new("audiojs/mrx", "2026-10-07"))
    ];

    internal static AudioModelFamily? Family(string? id) => Families.FirstOrDefault(family => family.Id == id);

    /// <summary>The families whose GGUF files Studio can run. Music removal uses one fixed file instead.</summary>
    internal static IEnumerable<AudioModelFamily> GgufFamilies => Families.Where(family => family.Id != MusicRemoval);
    /// <summary>Whether one GGUF file of this family is all that Studio needs.</summary>
    internal static bool Runs(string? family) => GgufFamilies.Any(item => item.Id == family) && !NeedsExtras(family);
    /// <summary>Whether the family needs files beside its main one. Only Studio's own listings say which, so other uploads can't be installed.</summary>
    internal static bool NeedsExtras(string? family) => Listings.Any(listing => listing.Family == family && listing.Extras is { Length: > 0 });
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
        if (family.Purpose == AudioModelCatalog.SpeechToText)
            return Result("good", "Runs on your processor, only while it writes down a clip.");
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
