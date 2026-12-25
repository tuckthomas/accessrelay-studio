using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AccessRelayStudio.Core;

internal static class WorkspaceAndLlmVerification
{
    internal static void Run()
    {
        SidebarManifestValidation();
        LlmCatalogAndHeader();
        LlmHardwareAndEngine();
        AiProviderConfigAndSecrets();
    }

    private static void SidebarManifestValidation()
    {
        string sha = new('a', 64);
        var valid = new GamePackManifest
        {
            SchemaVersion = 2,
            ApiVersion = 2,
            Id = "sample-workspace",
            Version = "1.0.0",
            Name = "Sample Workspace",
            Description = "Adds a custom sidebar workspace page.",
            License = "0BSD",
            Runtime = new("runtime/sample-workspace.dll", "SampleWorkspace.Factory", "ui/index.js", "", "",
                ContractVersion: 24, SidebarPage: new("sample", "Sample", "code", 80)),
            Assets =
            [
                new("runtime/sample-workspace.dll", GamePackAssetKind.Runtime, 1024, sha),
                new("ui/index.js", GamePackAssetKind.Ui, 512, sha)
            ]
        };
        valid.Validate();
        Check(InstalledGamePlugins.Supports(valid), "Contract 24 workspace manifest should be supported.");

        // Reject reserved built-in page IDs.
        Throws(() => (valid with { Runtime = valid.Runtime! with { SidebarPage = new("settings", "Settings", "code", 80) } }).Validate(),
            "Reserved sidebar page ID should be rejected.");
        // Reject contract < 24 with sidebarPage.
        Throws(() => (valid with { Runtime = valid.Runtime! with { ContractVersion = 23 } }).Validate(),
            "Sidebar page on contract 23 should be rejected.");
        // Reject sidebarPage on a game plugin.
        Throws(() => (valid with { GameId = "sample-game" }).Validate(),
            "Game plugin should not declare sidebarPage.");
        // Reject missing uiEntry asset.
        Throws(() => (valid with { Assets = [new("runtime/sample-workspace.dll", GamePackAssetKind.Runtime, 1024, sha)] }).Validate(),
            "Sidebar plugin without UI asset should be rejected.");
        // Reject workflow asset in non-game sidebar plugin.
        Throws(() => (valid with { Runtime = valid.Runtime! with { TrainingEntry = "training/run.py" } }).Validate(),
            "Sidebar plugin should not declare trainingEntry.");
        // Contract 21 audio source still passes without sidebarPage.
        var audio = new GamePackManifest
        {
            SchemaVersion = 2, ApiVersion = 2, Id = "sample-audio", Version = "1.0.0", Name = "Sample Audio",
            Description = "Supplies audio.", License = "0BSD",
            Runtime = new("runtime/sample-audio.dll", "SampleAudio.Factory", "", "", "", ContractVersion: 21),
            Assets = [new("runtime/sample-audio.dll", GamePackAssetKind.Runtime, 512, sha)]
        };
        audio.Validate();
        Check(InstalledGamePlugins.Supports(audio), "Contract 21 audio source should remain supported.");
    }

    private static void LlmCatalogAndHeader()
    {
        var llmListings = AudioModelCatalog.Listings.Where(l => AudioModelCatalog.IsLanguageModel(l.Family)).ToArray();
        Check(llmListings.Length >= 4, "Expected curated GGUF LLM listings.");
        Check(llmListings.Any(l => l.Name.Contains("Dolphin", StringComparison.OrdinalIgnoreCase) && l.Name.Contains("Uncensored", StringComparison.OrdinalIgnoreCase)),
            "Expected curated uncensored Dolphin GGUF listing.");
        foreach (var listing in llmListings)
        {
            Check(listing.File.Sha256.Length == 64 && listing.File.Bytes > 0 && listing.File.Revision.Length == 40,
                $"LLM listing {listing.Id} is missing pinned hash/revision/size.");
        }

        byte[] llamaGguf = MakeGguf("llama");
        var read = GgufHeader.Read(llamaGguf);
        Check(read.Family == AudioModelCatalog.LlmFamilyId && !read.AudioCpp && read.Architecture == "llama",
            "Llama GGUF header should be recognized as llama_cpp.");
        Check(GgufHeader.Family(llamaGguf) is null, "Audio family helper must ignore non-audiocpp GGUFs.");

        byte[] mmprojGguf = MakeGguf("qwen2", ("general.type", "mmproj"));
        Check(GgufHeader.Read(mmprojGguf).Family is null, "mmproj GGUF should not be classified as a runnable LLM.");
        Check(ModelSupport.IsAuxiliaryOrSplitGguf("model-00001-of-00004.gguf"), "Split GGUF should be filtered.");
        Check(ModelSupport.IsAuxiliaryOrSplitGguf("mmproj-f16.gguf"), "mmproj filename should be filtered.");
        Check(!ModelSupport.IsAuxiliaryOrSplitGguf("Qwen2.5-Coder-7B-Instruct-Q4_K_M.gguf"), "Standard quant GGUF should be accepted.");
        Check(ModelSupport.FromHeaders([read], true, llm: true).State == "yes", "LLM header should pass llm support check.");
        Check(ModelSupport.FromHeaders([read], true, llm: false).State == "no", "LLM header must fail audio support check.");
    }

    private static void LlmHardwareAndEngine()
    {
        const long gb = 1L << 30;
        var family = AudioModelCatalog.Family(AudioModelCatalog.LlmFamilyId)!;
        var strong = new PcHardware("Test GPU", 16 * gb, 1 * gb, 32 * gb, 16, 200 * gb, true);
        var coder7 = AudioModelCatalog.Listings.Single(l => l.Id == "qwen2-5-coder-7b-q4");
        Check(ModelHardware.Rate(family, coder7.File.Bytes, engineInstalled: false, installed: false, strong).Level == "good",
            "7B Q4 should fit well on 16 GB GPU.");
        var smallGpu = strong with { GpuBytes = 4 * gb };
        Check(ModelHardware.Rate(family, coder7.File.Bytes, engineInstalled: false, installed: false, smallGpu).Level == "tight",
            "7B Q4 should report split/tight on 4 GB GPU.");
        var lowDisk = strong with { FreeDiskBytes = 1 * gb };
        Check(ModelHardware.Rate(family, coder7.File.Bytes, engineInstalled: false, installed: false, lowDisk).Level == "no",
            "Low disk space should block LLM install.");
        Check(LlmEnginePackage.Sha256.Length == 64 && LlmEnginePackage.Bytes > 0, "LLM engine package metadata missing.");

        // Available GPU VRAM startup warnings.
        Check(ModelHardware.CheckAvailableGpuVramWarning(coder7.File.Bytes, strong) is null,
            "7B Q4 fitting comfortably in free VRAM should produce no warning.");
        Check(ModelHardware.CheckAvailableGpuVramWarning(coder7.File.Bytes, strong with { GpuBytes = 4 * gb }) is { Length: > 0 } exceedsTotal && exceedsTotal.Contains("exceeds"),
            "Model exceeding total GPU VRAM should warn.");
        Check(ModelHardware.CheckAvailableGpuVramWarning(coder7.File.Bytes, strong with { GpuBytes = 8 * gb, GpuUsedBytes = 4 * gb }) is { Length: > 0 } exceedsFree && exceedsFree.Contains("currently free") && exceedsFree.Contains("other apps"),
            "Model exceeding currently free GPU VRAM should warn about other apps.");
        Check(ModelHardware.CheckAvailableGpuVramWarning(coder7.File.Bytes, strong with { HasVulkan = false }) is { Length: > 0 } noGpu && noGpu.Contains("CPU"),
            "Missing Vulkan GPU should warn about CPU fallback.");

        string temp = Path.Combine(Path.GetTempPath(), "AccessRelay-llm-engine-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new InstalledAudioModels(temp);
            Check(!store.HasLlmEngine, "Fresh store should not report LLM engine installed.");
            string archive = store.PartialPath(new('3', 64));
            using (var zip = System.IO.Compression.ZipFile.Open(archive, System.IO.Compression.ZipArchiveMode.Create))
            using (var entry = zip.CreateEntry("llama-b13708/llama-server.exe").Open())
                entry.Write("stub"u8);
            store.AddLlmEngine(archive);
            Check(store.HasLlmEngine && File.Exists(store.LlmServerPath), "LLM engine archive extraction failed.");
        }
        finally { if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true); }
    }

    private static void AiProviderConfigAndSecrets()
    {
        string temp = Path.Combine(Path.GetTempPath(), "AccessRelay-ai-config-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new AiProviderStore(temp);
            var defaults = store.Load();
            Check(defaults.ActiveProviderId == AiProviderStore.DefaultLocalId && defaults.Providers.Length == 1,
                "Default AI provider should be local-gguf.");

            // Loopback HTTP allowed; remote HTTP rejected; HTTPS allowed.
            Check(AiProviderStore.ValidateBaseUrl(AiProviderKind.OpenAiCompatible, "http://127.0.0.1:11434/v1/") == "http://127.0.0.1:11434/v1",
                "Loopback HTTP endpoint should be allowed.");
            Throws(() => AiProviderStore.ValidateBaseUrl(AiProviderKind.OpenAiCompatible, "http://example.com/v1"),
                "Non-loopback HTTP endpoint should be rejected.");

            var openai = new AiProviderEntry("openai-main", "OpenAI", AiProviderKind.OpenAi, "https://api.openai.com/v1", "gpt-4o");
            store.Upsert(openai, makeActive: true);
            var reloaded = new AiProviderStore(temp).Load();
            Check(reloaded.ActiveProviderId == "openai-main" && reloaded.Providers.Length == 2,
                "Provider config did not persist.");

            if (OperatingSystem.IsWindows())
            {
                const string fakeSecret = "sk-test-secret-value-123456789";
                var secrets = new SecretStore(temp);
                secrets.SetSecret("openai-main", fakeSecret);
                Check(secrets.HasSecret("openai-main"), "Secret should be marked present.");
                Check(secrets.GetHint("openai-main") == "••••6789", "Secret hint mismatch.");
                Check(secrets.GetSecret("openai-main") == fakeSecret, "DPAPI round-trip failed.");

                string dpapiFile = Path.Combine(temp, "ai-providers.dpapi.json");
                string raw = File.ReadAllText(dpapiFile, Encoding.UTF8);
                Check(!raw.Contains(fakeSecret, StringComparison.Ordinal), "Plaintext API key leaked into DPAPI store file!");
                Check(!raw.Contains("sk-test-", StringComparison.Ordinal), "API key prefix leaked into DPAPI store file!");

                secrets.RemoveSecret("openai-main");
                Check(!secrets.HasSecret("openai-main") && secrets.GetSecret("openai-main") is null, "Secret removal failed.");
            }
        }
        finally { if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true); }
    }

    private static byte[] MakeGguf(string arch, params (string Key, string Value)[] extras)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        void Text(string value) { byte[] bytes = Encoding.UTF8.GetBytes(value); writer.Write((ulong)bytes.Length); writer.Write(bytes); }
        writer.Write("GGUF"u8);
        writer.Write(3u);
        writer.Write(0ul);
        writer.Write((ulong)(1 + extras.Length));
        Text("general.architecture"); writer.Write(8u); Text(arch);
        foreach (var (k, v) in extras) { Text(k); writer.Write(8u); Text(v); }
        return stream.ToArray();
    }

    private static void Check(bool condition, string message) { if (!condition) throw new InvalidDataException(message); }
    private static void Throws(Action action, string message)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new Exception(message);
    }
}
