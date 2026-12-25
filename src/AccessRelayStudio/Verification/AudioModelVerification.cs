using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AccessRelayStudio.Core;

/// <summary>Checks model listings, hardware advice, downloads and installs against scripted model sites.</summary>
internal static class AudioModelVerification
{
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";

    internal static void Run() => RunAsync().GetAwaiter().GetResult();

    private static async Task RunAsync()
    {
        Listings();
        Hardware();
        Headers();
        string root = Path.Combine(Path.GetTempPath(), "AccessRelay-model-check-" + Guid.NewGuid().ToString("N"));
        try
        {
            await SearchAndFiles();
            await ModelScope();
            Descriptions();
            ClipLengths();
            await UploadClipLength();
            await Details();
            await Downloads(root);
            Installs(root);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    /// <summary>Uses the real services: searches Hugging Face, checks a repository's files and installs one listed model.</summary>
    internal static async Task RunLiveAsync(string root, string listingId)
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
        var client = new ModelHubClient(http);
        foreach (var site in ModelSite.All)
        {
            foreach (var (id, _, _) in ModelHubClient.Categories)
            {
                var found = await client.SearchAsync(site, id, "", 30, default);
                Require(found.Length > 0, $"{site.Name} returned no models for {id}");
                Console.WriteLine($"{site.Name}, {id}: {found.Length} models, first {found[0].Id}, {found.Count(model => model.Support.State == "yes")} can run");
                // As the page does, finish what the search had no time for.
                Console.WriteLine($"  {found.Count(model => model.Support.State == "unknown")} left to check after the search");
                foreach (var batch in found.Where(model => model.Support.State == "unknown").ToArray().Chunk(6))
                    foreach (var (model, support) in await Task.WhenAll(batch.Select(async model => (model, await client.SupportAsync(site, model.Id, default)))))
                        found[Array.IndexOf(found, model)] = model with { Support = support };
                foreach (var model in found) Console.WriteLine($"  {model.Id}: {model.Support.State} {model.Support.Reason}");
                Require(id != "voice" || found.Any(model => model.Support.State == "yes"), $"{site.Name} listed no voice model that Studio can run.");
                Require(found.Count(model => model.Support.State == "unknown") <= 3, $"{site.Name} left too many {id} models unchecked.");
            }
            // Both sites carry the collection that Studio's own list uses, but ModelScope's copy lacks some of its newer models.
            foreach (var group in AudioModelCatalog.Listings.GroupBy(item => item.File.Repository))
            {
                // The other models come from their makers' own uploads, which are on one site.
                if (group.Key != AudioModelCatalog.Conversions && group.First().File.Site != site.Id) continue;
                var files = await client.FilesAsync(site, group.Key, default, AudioModelCatalog.IsLanguageModel(group.First().Family) ? "llm" : "");
                foreach (var listing in group)
                {
                    var file = files.Files.FirstOrDefault(item => item.File.Path == listing.File.Path);
                    if (file is null && site.Id != listing.File.Site) { Console.WriteLine($"{listing.Id} isn't on {site.Name}"); continue; }
                    Require(file is not null && file.File.Bytes == listing.File.Bytes && file.File.Sha256 == listing.File.Sha256 && file.Family == listing.Family,
                        $"{listing.Id} no longer matches {site.Name}: {file}");
                    Console.WriteLine($"{listing.Id} on {site.Name}: size, SHA-256 and family match");
                }
            }
        }
        foreach (var origin in AudioModelCatalog.Listings.Select(item => item.Origin!).Distinct())
        {
            var made = (await client.DetailsAsync(ModelSite.HuggingFace, origin.Repository, default)).Created;
            Require($"{made:yyyy-MM-dd}" == origin.Published, $"{origin.Repository} was published on {made:yyyy-MM-dd}, not {origin.Published}.");
        }
        // Prints what each maker's files say today, and fails when they stop agreeing with Studio's list.
        foreach (var group in AudioModelCatalog.Listings.Where(item => AudioModelCatalog.Family(item.Family)!.CopiesVoices).GroupBy(item => (item.Origin!.Repository, item.Family)))
        {
            var says = await client.ClipLengthAsync(ModelSite.HuggingFace, group.Key.Repository, default);
            var known = AudioModelCatalog.Family(group.Key.Family)!.Clip;
            Console.WriteLine($"{group.Key.Repository}: files say {says?.Text ?? "nothing"} Studio says {(known ?? ClipLength.Unknown).Text}");
            Require((says?.Min is null || says.Min == known?.Min) && (says?.Max is null || says.Max == known?.Max) && (says?.Uses is null || says.Uses == known?.Uses),
                $"{group.Key.Repository} now asks for a different voice clip: {says}");
        }
        foreach (var site in ModelSite.All)
            foreach (var (sort, _, scope) in ModelHubClient.Sorts.Where(item => site == ModelSite.HuggingFace || item.ModelScope is not null))
            {
                var sorted = await client.SearchAsync(site, "speech", "", 10, default, sort);
                Console.WriteLine($"{site.Name} by {sort}: " + string.Join(", ", sorted.Select(model => $"{model.Id} {model.Created:yyyy-MM-dd}/{model.Updated:yyyy-MM-dd}")));
                var days = sorted.Select(model => sort == "newest" ? model.Created : model.Updated).ToArray();
                Require(sorted.Length > 0 && sorted.All(model => model.Updated is not null) && (sort == "downloads" || days.SequenceEqual(days.OrderDescending())), $"{site.Name} did not sort by {sort}.");
            }
        // Hugging Face's own test upload holds files that its scan flags.
        var flagged = await client.DetailsAsync(ModelSite.HuggingFace, "mcpotato/42-eicar-street", default);
        Require(flagged.Scan.Issues.Any(issue => issue is { Path: "eicar_test_file", Level: "unsafe" }), "Hugging Face's unsafe files were missed: " + flagged);
        foreach (var site in ModelSite.All)
        {
            var details = await client.DetailsAsync(site, AudioModelCatalog.Conversions, default);
            Require(details.Description is not null && (site == ModelSite.HuggingFace) == (details.Scan.State != "none"), $"{site.Name} details were misread: {details}");
            Console.WriteLine($"{site.Name}: scan {details.Scan.State} with {details.Scan.Issues.Length} issues. {details.Description}");
            foreach (var model in (await client.SearchAsync(site, "voice", "", 12, default)).Take(12))
                Console.WriteLine($"  {model.Id}: {(await client.DetailsAsync(site, model.Id, default)).Description ?? "(no description)"}");
        }
        // A small file at its exact commit, stopped partway and then continued.
        var small = new AudioModelFile("iic/speech_eres2net_sv_en_voxceleb_16k", "d218897d786c80ad5c936d8d8aae0564ec9097a8", "pretrained_eres2net.ckpt",
            26_725_867, "d8941f5952e31820173c8854562cb6d7897aaa58cd65c18f30d5a2e52d30847d", AudioModelFile.ModelScope);
        string partial = new InstalledAudioModels(root).PartialPath(small.Sha256);
        using (var stop = new CancellationTokenSource())
        {
            try { await client.DownloadAsync(small, partial, bytes => { if (bytes > 1_000_000) stop.Cancel(); }, stop.Token); }
            catch (OperationCanceledException) { }
        }
        long kept = new FileInfo(partial).Length, first = -1;
        Require(kept > 0 && kept < small.Bytes, "The ModelScope download did not stop partway.");
        await client.DownloadAsync(small, partial, bytes => { if (first < 0 && bytes > kept) first = bytes; }, default);
        Require(first > kept && first < kept + 1_000_000, "The ModelScope download started again instead of continuing.");
        File.Delete(partial);
        Console.WriteLine($"ModelScope: continued a download from {kept:N0} bytes and verified it");
        var chosen = AudioModelCatalog.Listings.Single(item => item.Id == listingId);
        var installed = new InstalledAudioModels(root);
        await installed.InstallAsync(client, chosen.ToInstall(), (_, _, _) => { }, default);
        Require(installed.HasEngine && installed.Read().Any(model => model.Id == chosen.Id), "The model did not install.");
        Console.WriteLine($"SUCCESS: installed {chosen.Name} and its engine in {root}");
    }

    private static void Listings()
    {
        Require(AudioModelCatalog.Family("mrx") is null && AudioModelCatalog.Listings.All(item => item.Id != "mrx"),
            "Built-in speech cleanup must not be offered as a Marketplace download.");
        Require(AudioModelCatalog.Listings.Select(item => item.Id).Distinct().Count() == AudioModelCatalog.Listings.Length, "Listing ids repeat.");
        foreach (var listing in AudioModelCatalog.Listings)
        {
            Require(InstalledAudioModels.IsValidId(listing.Id), listing.Id + " is not a valid install folder id.");
            Require(AudioModelCatalog.Family(listing.Family) is not null, listing.Id + " has no family.");
            Require(listing.Origin is { } origin && ModelHubClient.ValidRepository(origin.Repository) && DateOnly.TryParseExact(origin.Published, "yyyy-MM-dd", out _), listing.Id + " has no date.");
            Require(listing.File.Sha256.Length == 64 && listing.File.Bytes > 0 && listing.License.Length > 0, listing.Id + " is incomplete.");
            foreach (var extra in listing.Extras ?? []) Require(extra.Sha256.Length == 64 && extra.Bytes > 0 && ModelHubClient.FileUrl(extra).Length > 0, listing.Id + " has an incomplete extra file.");
            Require(ModelHubClient.FileUrl(listing.File).StartsWith(ModelSite.HuggingFace.Home + listing.File.Repository + "/resolve/" + listing.File.Revision + "/", StringComparison.Ordinal), listing.Id + " has a bad address.");
        }
        foreach (string repository in new[] { "../a", "a/..", "a", "a/b/c", "a/b?x", "" })
            Require(!ModelHubClient.ValidRepository(repository), "Accepted repository " + repository);
        Throws(() => ModelHubClient.FileUrl(new("a/b", Commit, "../x.gguf", 1, new('0', 64))));
        Throws(() => ModelHubClient.FileUrl(new("a/b", "main", "x.gguf", 1, new('0', 64))));
    }

    private static void Hardware()
    {
        const long gb = 1L << 30;
        var small = AudioModelCatalog.Listings.Single(item => item.Id == "meanvc2-q4");
        var large = AudioModelCatalog.Listings.Single(item => item.Id == "meanvc2-fp32");
        var mio = AudioModelCatalog.Listings.Single(item => item.Id == "miocodec-q8");
        var strong = new PcHardware("GPU", 24 * gb, 2 * gb, 64 * gb, 16, 500 * gb, true);
        string Level(AudioModelListing listing, PcHardware pc) =>
            ModelHardware.Rate(AudioModelCatalog.Family(listing.Family)!, listing.File.Bytes, true, false, pc).Level;
        Require(Level(small, strong) == "good" && Level(large, strong) == "good" && Level(mio, strong) == "good", "A strong PC was refused.");
        var modest = strong with { GpuBytes = 6 * gb };
        Require(Level(small, modest) == "good" && Level(large, modest) == "tight", "A 6 GB card got the wrong advice.");
        Require(Level(small, modest with { GpuUsedBytes = 6 * gb - 1 }) == "tight", "Memory in use was ignored.");
        var none = strong with { GpuBytes = 0, GpuName = null };
        Require(Level(small, none) == "tight" && Level(mio, none) == "no", "A PC without a GPU got the wrong advice.");
        Require(Level(small, strong with { HasVulkan = false }) == "no" && Level(small, strong with { FreeDiskBytes = gb }) == "no", "A missing driver or full disk was ignored.");
    }

    private static byte[] Gguf(string? family, int padding = 0)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        void Text(string value) { byte[] bytes = Encoding.UTF8.GetBytes(value); writer.Write((ulong)bytes.Length); writer.Write(bytes); }
        writer.Write("GGUF"u8); writer.Write(3u); writer.Write(0ul); writer.Write(family is null ? 3ul : 4ul);
        Text("general.architecture"); writer.Write(8u); Text(family is null ? "other" : "audiocpp");
        Text("numbers"); writer.Write(9u); writer.Write(4u); writer.Write(3ul); writer.Write(new byte[12]);
        Text("names"); writer.Write(9u); writer.Write(8u); writer.Write(2ul); Text("a"); Text("b");
        if (family is not null) { Text("audiocpp.model_spec.family"); writer.Write(8u); Text(family); }
        writer.Write(new byte[padding]);
        return stream.ToArray();
    }

    private static void Headers()
    {
        byte[] file = Gguf("meanvc2");
        Require(ModelSupport.FromHeaders([new(null, true)], true) is { State: "no" } part && part.Reason.Contains("larger model") && GgufHeader.Read(file) is { AudioCpp: true, Family: "meanvc2" }, "Parts of a model were misread.");
        string split = AudioModelCatalog.Listings.First(listing => listing.Extras is { Length: > 0 }).Family;
        Require(ModelSupport.FromHeaders([new(split, true)], true) is { State: "no" } several && several.Reason.Contains("several files"), "A model without its extra files was offered.");
        Require(GgufHeader.Family(file) == "meanvc2" && GgufHeader.Family(Gguf(null)) is null, "GGUF family was misread.");
        // Every truncation must end quietly.
        for (int length = 0; length < file.Length; length++) Require(GgufHeader.Family(file.AsSpan(0, length)) is null, "Read past a short file.");
        var random = new Random(1);
        for (int round = 0; round < 20_000; round++)
        {
            byte[] broken = (byte[])file.Clone();
            for (int change = 0; change < 4; change++) broken[random.Next(8, broken.Length)] = (byte)random.Next(256);
            _ = GgufHeader.Family(broken);
        }
    }

    private static async Task SearchAndFiles()
    {
        byte[] runnable = Gguf("meanvc2", 500), other = Gguf("something", 500);
        bool failing = false;
        string Lfs(string path, byte[] data) => JsonSerializer.Serialize(new { type = "file", path, size = data.Length, lfs = new { oid = Hash(data), size = data.Length } });
        string info = $$$"""{"id":"maker/voices","sha":"{{{Commit}}}","createdAt":"2026-07-30T16:30:48.000Z","lastModified":"2026-08-01T00:00:00.000Z","downloads":12,"likes":3,"gated":false,"pipeline_tag":"voice-conversion","tags":["audio","license:mit"],"siblings":[{"rfilename":"sub/meanvc2-a.gguf"},{"rfilename":"sub/meanvc2-b.gguf"},{"rfilename":"readme.md"}]}""";
        using var hub = new Hub(request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            if (url.Contains("api/models?")) return Json("[" + info + ",{\"bad\":1}]");
            if (url.EndsWith("api/models/maker/voices")) return Json(info);
            if (url.EndsWith("/tree/" + Commit + "/sub")) return Json("[" + Lfs("sub/meanvc2-a.gguf", runnable) + "," + Lfs("sub/meanvc2-b.gguf", other) + "]");
            if (url.Contains("huggingface.co/maker/voices/resolve/")) return Redirect("https://cdn.hf.co/" + (url.EndsWith("a.gguf") ? "a" : "b"));
            return failing ? new(HttpStatusCode.BadGateway) : Bytes(request, url.EndsWith("/a") ? runnable : other);
        });
        var client = new ModelHubClient(hub.Http);
        var found = await client.SearchAsync(ModelSite.HuggingFace, "voice", "my & voice", 30, default);
        Require(found is [{ Id: "maker/voices", Downloads: 12, License: "mit", Support.State: "yes", Gated: false, Created: { Year: 2026, Month: 7, Day: 30 }, Updated: { Month: 8, Day: 1 } }], "Search results were misread.");
        Require(hub.Requests[0].Contains("search=my%20%26%20voice") && hub.Requests[0].Contains("filter=voice-conversion"), "The search was not escaped.");
        var files = await client.FilesAsync(ModelSite.HuggingFace, "maker/voices", default);
        Require(files is { Model.Support.State: "yes", Files: [{ Family: "meanvc2", File.Path: "sub/meanvc2-a.gguf" }] }, "Model files were not checked.");
        // The contents decide, whatever the names say.
        async Task<ModelSupport> Support(string names, ModelHubClient asked)
        {
            info = $$$"""{"id":"maker/voices","sha":"{{{Commit}}}","gated":false,"siblings":[{{{string.Join(",", names.Split(' ').Select(name => $"{{\"rfilename\":\"{name}\"}}"))}}}]}""";
            return (await asked.SearchAsync(ModelSite.HuggingFace, "voice", "", 30, default)).Single().Support;
        }
        Require((await Support("plain-a.gguf", client)).State == "yes", "A runnable model without a known name was missed.");
        Require(await Support("meanvc2-b.gguf", client) is { State: "no", Reason: "Studio doesn’t support the something model family yet." }, "A file name was trusted.");
        Require(await Support("meanvc2.safetensors config.json", client) is { State: "no" } plain && plain.Reason.Contains("Safetensors"), "The file format was not explained.");
        Require(await client.SupportAsync(ModelSite.HuggingFace, "maker/voices", default) is { State: "no" }, "One upload could not be checked by itself.");
        int before = hub.Requests.Count;
        Require((await Support("plain-a.gguf", client)).State == "yes" && hub.Requests.Count == before + 1, "A checked file was read again.");
        failing = true;
        Require((await Support("meanvc2-a.gguf", new(hub.Http))).State == "unknown", "An unread file was given an answer.");
        await ThrowsAsync(() => client.SearchAsync(ModelSite.HuggingFace, "unknown", "", 30, default));
        await ThrowsAsync(() => client.SearchAsync(ModelSite.HuggingFace, "voice", "", 30, default, "unknown"));
        await ThrowsAsync(() => client.SearchAsync(ModelSite.ModelScope, "voice", "", 30, default, "newest"));
        _ = await client.SearchAsync(ModelSite.HuggingFace, "speech", "", 30, default, "newest");
        Require(hub.Requests.Any(url => url.Contains("sort=createdAt&direction=-1")), "The newest uploads were not asked for.");
        await ThrowsAsync(() => client.FilesAsync(ModelSite.HuggingFace, "../x", default));
    }

    private static async Task ModelScope()
    {
        byte[] runnable = Gguf("meanvc2", 500);
        string later = new('a', 40);
        string Model(string id, string extra) => $$$"""{"id":"{{{id}}}","downloads":7,"likes":1,"license":"Apache License 2.0","gated":false,"private":false,"tasks":["text-to-speech"],"tags":[{{{extra}}}]}""";
        using var hub = new Hub(request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            if (url.Contains("openapi/v1/models?")) return Json($$$"""{"success":true,"data":{"total_count":3,"models":[{{{Model("maker/voices", "\"library:gguf\"")}}},{{{Model("maker/weights", "\"library:pytorch\"")}}},{"bad":1}]}}""");
            if (url.Contains("openapi/v1/models/")) return Json("{\"data\":" + Model(url.EndsWith("maker/voices") ? "maker/voices" : AudioModelCatalog.Conversions, "") + "}");
            if (url.Contains("maker/weights/repo/files?")) return Json("{\"Code\":200,\"Data\":{\"Files\":[{\"Path\":\"model.pt\",\"Size\":5}]}}");
            if (url.Contains("/repo/files?")) return Json(JsonSerializer.Serialize(new { Code = 200, Data = new { Files = new object[] {
                new { Path = "sub", Size = 0, Sha256 = "", Revision = "", Type = "tree" },
                new { Path = "sub/meanvc2 a.gguf", Size = runnable.Length, Sha256 = Hash(runnable), Revision = url.Contains("&Root=sub") ? later : "", Type = "blob" },
                new { Path = "sub/meanvc2-bad.gguf", Size = 5, Sha256 = "", Revision = later, Type = "blob" } } } }));
            return url.StartsWith("https://cdn.modelscope.cn/") ? Bytes(request, runnable) : Redirect("https://cdn.modelscope.cn/x");
        });
        var client = new ModelHubClient(hub.Http);
        var found = await client.SearchAsync(ModelSite.ModelScope, "voice", "", 30, default);
        Require(found.Select(model => (model.Id, model.Support.State)).SequenceEqual([(AudioModelCatalog.Conversions, "yes"), ("maker/voices", "yes"), ("maker/weights", "no")]),
            "ModelScope search results were misread.");
        Require(found[2].Support.Reason.Contains("PyTorch"), "The ModelScope file format was not explained.");
        found = await client.SearchAsync(ModelSite.ModelScope, "voice", "my & voice", 30, default);
        Require(found.Length == 2 && hub.Requests.Any(url => url.EndsWith("&search=my%20%26%20voice") && !url.Contains("filter.")), "A typed ModelScope search was wrong.");
        var files = await client.FilesAsync(ModelSite.ModelScope, "maker/voices", default);
        var file = files.Files.Single().File;
        Require(files.Files[0].Family == "meanvc2" && file.Site == AudioModelFile.ModelScope && file.Revision == later && file.Bytes == runnable.Length, "ModelScope files were misread.");
        Require(ModelHubClient.FileUrl(file) == $"https://modelscope.cn/api/v1/models/maker/voices/repo?Revision={later}&FilePath=sub%2Fmeanvc2%20a.gguf", "The ModelScope file address is wrong.");
        // An address on the other site is refused.
        using var stray = new Hub(_ => Redirect("https://cdn.hf.co/x"));
        await ThrowsAsync(() => new ModelHubClient(stray.Http).FilesAsync(ModelSite.ModelScope, "maker/voices", default));
        Throws(() => ModelSite.Find("elsewhere"));
    }

    private static void Descriptions()
    {
        const string words = "This model changes one voice into another while you speak, using a short reference clip.";
        void Is(string? expected, string markdown) => Require(ModelCard.Describe(markdown) == expected, $"Described as {ModelCard.Describe(markdown)}");
        Is(words, "---\nlicense: mit\ndescription: not this one, which is only metadata for the website\n---\n# Title\n\n[![badge](https://a.b/c.svg)](https://a.b)\n\n<p align=\"center\"><img src=\"x\"></p>\n\n" + words + "\n\nMore text.");
        Is(words, "\uFEFF" + words.Replace("one voice", "**one** [voice](https://example.com/a)").Replace("while you", "while\r\nyou"));
        Is(words, "```\npip install something and then run this long command line\n```\n- a list item that is long enough to look like prose\n| a | table row that is long enough too |\n<!-- hidden words that are long enough to be shown -->\n" + words);
        Is("Tom & <b>Jerry</b> is shown exactly as written, because the page treats it as text.", "Tom &amp; &lt;b&gt;Jerry&lt;/b&gt; is shown exactly\u202E as written, because the page treats\u0007 it as text.");
        Is(null, "# Only a title\n\nShort.");
        Is(null, "---\nnever closed\n" + words);
        Is(null, "This model card has been automatically generated. More Information Needed, so there is nothing to show.");
        Require(ModelCard.Describe(string.Concat(Enumerable.Repeat("words that go on ", 60))) is { Length: <= 281 } cut && cut.EndsWith('…'), "A long description was not shortened.");
        Require(ModelCard.Describe(new string('声', 400)) is { Length: <= 281 }, "A Chinese description was refused.");
        Require(ModelCard.FromTags("text-to-speech", "maker/voice") == "Text to speech model, based on maker/voice." && ModelCard.FromTags("<b>", null) is null, "Tags were misread.");
        foreach (string hostile in new[] { new string('<', 60_000), new string('[', 60_000), string.Concat(Enumerable.Repeat("![a](", 12_000)), string.Concat(Enumerable.Repeat("<!--", 15_000)) })
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            _ = ModelCard.Describe(hostile);
            Require(clock.Elapsed < TimeSpan.FromSeconds(3), "A hostile description took too long.");
        }
    }

    private static void ClipLengths()
    {
        void Card(string text, double? min, double? max) => Require((ClipLength.FromCard(text) ?? ClipLength.Unknown) == new ClipLength(min, max), $"Read as {ClipLength.FromCard(text)}: {text}");
        Card("- **Zero-shot voice cloning** from 5-20 seconds of reference audio", 5, 20);
        Card("Use a 3–10 seconds reference audio clip.", 3, 10);
        Card("Without any training, it is able to clone a voice given a reference speech of 1~30 seconds.", null, null);
        Card("Clone a voice with a reference speech of 1~30 seconds.", 1, 30);
        Card("| Base | Base model capable of 3-second rapid voice clone from user audio input; can be used for fine-tuning (FT) other models. |", 3, null);
        Card("Voice cloning with just a 6-second audio clip.", 6, null);
        Card("Provide at least 5 seconds of reference audio. Keep the reference clip under 15 s.", 5, 15);
        Card("The reference audio should be up to 12.5 secs.", null, 12.5);
        // Other people's projects, training data, output and speed also mention seconds.
        Card("- [server](https://example.com/a) Clone any voice with just 20 seconds of audio.", null, null);
        Card("Voice clone training needs 10-20 seconds of reference audio for each speaker.", null, null);
        Card("With a reference clip it generates 10 to 15 seconds of audio.", null, null);
        Card("Sing for 3 to 10 seconds. A reference clip helps.", null, null);
        Card("Use a reference clip of 20 to 5 seconds, or 0-0 seconds.", null, null);
        Require(ClipLength.FromConfig("""{"model_args":{"gpt_max_prompt_tokens":70},"max_audio_len": Infinity,"low":-Infinity,"max_ref_len":30}""") == new ClipLength(Uses: 30), "XTTS settings were misread.");
        Require(ClipLength.FromConfig("""{"max_seconds":30.0,"min_seconds":0.4,"voice":{"ref_seconds":10.0,"min_ref_seconds":2}}""") == new ClipLength(Needs: 2, Uses: 10), "Nested settings were misread.");
        Require(ClipLength.FromConfig("""{"max_ref_len":4096,"ref_seconds":"10"}""") is null && ClipLength.FromConfig("[1]") is null && ClipLength.FromConfig("{") is null, "A count of frames was read as seconds.");
        Require(new ClipLength(5, 20, Uses: 10).Text == "5 to 20 seconds recommended. The model uses up to 10 seconds of it." && new ClipLength(6, 30, 0.33, 30).Text == "6 to 30 seconds recommended."
            && new ClipLength(3).Text == "3 seconds or longer recommended." && ClipLength.Unknown.Text == "The maker doesn’t recommend a length.", "A clip length reads wrong.");
        foreach (var family in AudioModelCatalog.Families)
            Require(family.Clip is null || family.CopiesVoices && family.Clip.Checked() == family.Clip && family.Clip.Source is not null, family.Id + " has a wrong clip length.");
        InstalledAudioModel Model(string family, ClipLength? clip) => new(1, "x", "X", family, "", new("a/b", Commit, "x.gguf", 1, new('0', 64)), Clip: clip);
        Require(AudioModelCatalog.ClipFor(Model("omnivoice", null)) is { Min: 3, Max: 10 } && AudioModelCatalog.ClipFor(Model("omnivoice", new(4))) is { Min: 4, Max: null }
            && AudioModelCatalog.ClipFor(Model("chatterbox", new(Uses: 25))) is { Min: 5, Uses: 10 } && AudioModelCatalog.ClipFor(Model("omnivoice", new(-1, 1e9))) is { Min: 3, Max: 10 }
            && AudioModelCatalog.ClipFor(Model("meanvc2", null)) == ClipLength.Unknown && AudioModelCatalog.ClipFor(Model("soprano_tts", new(4))) is null, "The wrong clip length was chosen.");
        foreach (string hostile in new[] { new string('9', 60_000), string.Concat(Enumerable.Repeat("reference audio 5-", 4_000)), string.Concat(Enumerable.Repeat("clone a voice ", 5_000)) })
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            _ = ClipLength.FromCard(hostile);
            Require(clock.Elapsed < TimeSpan.FromSeconds(3), "A hostile page took too long.");
        }
    }

    /// <summary>A conversion says nothing itself, so the answer comes from the model it was made from.</summary>
    private static async Task UploadClipLength()
    {
        string config = """{"ref_seconds":10}""";
        using var hub = new Hub(request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            if (url.EndsWith("maker/base/resolve/" + Commit + "/README.md")) return Bytes(request, "Clone a voice from 5-20 seconds of reference audio."u8.ToArray());
            if (url.EndsWith("/README.md")) return new(HttpStatusCode.NotFound);
            if (url.EndsWith("/config.json")) return Json(config);
            if (url.Contains("modelscope.cn")) return Json("""{"data":{"id":"maker/voices","readme":"Use a 3-10 second reference clip."}}""");
            bool parent = url.EndsWith("maker/base");
            return Json($$$"""{"id":"{{{(parent ? "maker/base" : "maker/voices")}}}","sha":"{{{Commit}}}","cardData":{"base_model":"maker/base"},"siblings":[{"rfilename":"README.md"}{{{(parent ? ",{\"rfilename\":\"config.json\"}" : "")}}}]}""");
        });
        var client = new ModelHubClient(hub.Http);
        Require(await client.ClipLengthAsync(ModelSite.HuggingFace, "maker/voices", default) == new ClipLength(5, 20, Uses: 10, Source: "https://huggingface.co/maker/base"), "The original model's clip length was missed.");
        config = "not json";
        Require(await client.ClipLengthAsync(ModelSite.HuggingFace, "maker/voices", default) is { Min: 5, Uses: null }, "A broken config.json hid the page.");
        config = "{}";
        Require(await client.ClipLengthAsync(ModelSite.ModelScope, "maker/voices", default) is { Min: 3, Max: 10 }, "A ModelScope page was misread.");
    }

    private static async Task Details()
    {
        string scan = "";
        using var hub = new Hub(request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            if (url.EndsWith("/README.md")) return new(HttpStatusCode.NotFound);
            if (url.Contains("modelscope.cn")) return Json("""{"data":{"id":"maker/voices","tasks":["text-to-speech"],"description":"","readme":"A voice model whose page has one plain sentence for people to read."}}""");
            return Json($$$"""{"id":"maker/voices","sha":"{{{Commit}}}","pipeline_tag":"text-to-speech","cardData":{"base_model":["maker/base"]},"siblings":[{"rfilename":"README.md"}]{{{scan}}}}""");
        });
        var client = new ModelHubClient(hub.Http);
        async Task<ModelDetails> Ask(string answer) { scan = answer; return await client.DetailsAsync(ModelSite.HuggingFace, "maker/voices", default); }
        var details = await Ask(",\"securityRepoStatus\":{\"scansDone\":true,\"filesWithIssues\":[{\"path\":\"b.py\",\"level\":\"caution\"},{\"path\":\"a.pkl\",\"level\":\"unsafe\"},{\"path\":\"c\",\"level\":\"brand-new\"}]}");
        Require(details.Scan is { State: "done", Issues: [{ Path: "a.pkl", Level: "unsafe" }, { Level: "caution" }, { Path: "c", Level: "caution" }] }, "Scan results were misread.");
        Require(details.Description == "Text to speech model, based on maker/base." && hub.Requests[0].EndsWith("?securityStatus=true"), "A missing page lost the scan or description.");
        Require((await Ask(",\"securityRepoStatus\":{\"scansDone\":true,\"filesWithIssues\":[]}")).Scan is { State: "done", Issues: [] }, "A clean scan was misread.");
        // Anything short of a finished answer must not read as a clean scan.
        foreach (string answer in new[] { ",\"securityRepoStatus\":{\"scansDone\":false,\"filesWithIssues\":[]}", ",\"securityRepoStatus\":{\"scansDone\":true}", ",\"securityRepoStatus\":{\"scansDone\":true,\"filesWithIssues\":[{\"path\":\"a\",\"level\":\"queued\"}]}", ",\"securityRepoStatus\":null", "" })
            Require((await Ask(answer)).Scan.State != "done", "Read as a clean scan: " + answer);
        details = await client.DetailsAsync(ModelSite.ModelScope, "maker/voices", default);
        Require(details is { Scan.State: "none", Description: "A voice model whose page has one plain sentence for people to read." }, "ModelScope details were misread.");
    }

    private static async Task Downloads(string root)
    {
        byte[] data = new byte[300_000];
        new Random(2).NextBytes(data);
        var file = new AudioModelFile("maker/voices", Commit, "m.gguf", data.Length, Hash(data));
        var store = new InstalledAudioModels(root);
        string partial = store.PartialPath(file.Sha256);

        // The connection drops once, and Studio asks only for the rest.
        int served = 0;
        using (var hub = new Hub(request => served++ == 0 ? new(HttpStatusCode.OK) { Content = new ByteArrayContent(data, 0, 100_000) } : Bytes(request, data)))
        {
            long last = 0;
            await new ModelHubClient(hub.Http).DownloadAsync(file, partial, bytes => last = bytes, default);
            Require(last == data.Length && File.ReadAllBytes(partial).AsSpan().SequenceEqual(data) && hub.Ranges[^1] == "bytes=100000-", "The download did not resume.");
        }
        // ModelScope sends the rest of some files with the status of a whole one.
        File.WriteAllBytes(partial, data[..50_000]);
        using (var hub = new Hub(request => { var rest = Bytes(request, data); rest.StatusCode = HttpStatusCode.OK; return rest; }))
        {
            await new ModelHubClient(hub.Http).DownloadAsync(file, partial, _ => { }, default);
            Require(hub.Requests.Count == 1 && File.ReadAllBytes(partial).AsSpan().SequenceEqual(data), "A range sent as a whole file did not resume.");
        }
        // A server that always restarts and stops early must not be asked forever.
        File.Delete(partial);
        using (var hub = new Hub(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(data, 0, 100_000) }))
        {
            try { await new ModelHubClient(hub.Http).DownloadAsync(file, partial, _ => { }, default); throw new Exception("A short download was accepted."); }
            catch (HttpRequestException) { }
            Require(hub.Requests.Count == 4, "Asked " + hub.Requests.Count + " times for a download that never finishes.");
        }
        // A server that ignores the range starts the file again.
        File.WriteAllBytes(partial, data[..50_000]);
        using (var hub = new Hub(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(data) }))
            await new ModelHubClient(hub.Http).DownloadAsync(file, partial, _ => { }, default);
        Require(File.ReadAllBytes(partial).AsSpan().SequenceEqual(data), "A full reply corrupted the download.");

        // Wrong content is discarded, so the next try starts clean.
        File.Delete(partial);
        using (var hub = new Hub(request => Bytes(request, new byte[data.Length])))
            await ThrowsAsync(() => new ModelHubClient(hub.Http).DownloadAsync(file, partial, _ => { }, default));
        Require(new FileInfo(partial).Length == 0, "A file with the wrong contents was kept.");
        using (var hub = new Hub(request => Bytes(request, new byte[data.Length + 1])))
            await ThrowsAsync(() => new ModelHubClient(hub.Http).DownloadAsync(file with { Bytes = 10 }, partial, _ => { }, default));

        foreach (string target in new[] { "http://cdn.hf.co/x", "https://example.com/x", "https://hf.co.example.com/x" })
        {
            File.Delete(partial);
            using var hub = new Hub(_ => Redirect(target));
            await ThrowsAsync(() => new ModelHubClient(hub.Http).DownloadAsync(file, partial, _ => { }, default));
            Require(hub.Requests.Count == 1, "Followed a redirect to " + target);
        }

        // Cancelling keeps what arrived.
        File.Delete(partial);
        using (var stop = new CancellationTokenSource())
        using (var hub = new Hub(request => Bytes(request, data)))
        {
            try { await new ModelHubClient(hub.Http).DownloadAsync(file, partial, bytes => { if (bytes > 0) stop.Cancel(); }, stop.Token); throw new Exception("Cancel was ignored."); }
            catch (OperationCanceledException) { }
        }
        Require(new FileInfo(partial).Length is > 0 and < 300_000, "Cancelling lost the partial download.");
        store.RemoveOldDownloads(DateTime.UtcNow);
        Require(File.Exists(partial), "A recent partial download was removed.");
        store.RemoveOldDownloads(DateTime.UtcNow.AddDays(8));
        Require(!File.Exists(partial), "An old partial download was kept.");
    }

    private static void Installs(string root)
    {
        var store = new InstalledAudioModels(root);
        byte[] data = Gguf("meanvc2", 1000);
        var file = new AudioModelFile("maker/voices", Commit, "Sub Folder/My Voice (v2).gguf", data.Length, Hash(data));
        var model = new InstalledAudioModel(1, InstalledAudioModels.IdFor(file), "My voice", "meanvc2", "mit", file);
        Require(model.Id == "my-voice-v2-" + file.Sha256[..12], "Unexpected folder name " + model.Id);
        void Put() { string partial = store.PartialPath(file.Sha256); File.WriteAllBytes(partial, data); store.Add(model, partial); }
        Put();
        Require(store.Read().Single() == model, "The installed model was not listed.");
        // Models installed before ModelScope was added have no site.
        string listing = Path.Combine(Path.GetDirectoryName(store.WeightsPath(model))!, "model.json");
        string text = File.ReadAllText(listing);
        File.WriteAllText(listing, System.Text.RegularExpressions.Regex.Replace(text, ",\\s*\"site\": \"huggingface\"", ""));
        Require(!File.ReadAllText(listing).Contains("site") && store.Read().Single() == model, "A model from an earlier version was not listed.");
        File.WriteAllBytes(store.WeightsPath(model), data[..100]);
        Require(store.Read().Length == 0, "An incomplete model was listed.");
        Put();
        store.Remove(model.Id);
        Require(store.Read().Length == 0 && !File.Exists(store.WeightsPath(model)), "The model was not removed.");
        Throws(() => store.Remove("../Engine"));
        // A model with a second file is listed only while both are there, and both go when it is removed.
        string Partial() { string path = store.PartialPath(Hash(data) + "x"); File.WriteAllBytes(path, data); return path; }
        void PutPair(InstalledAudioModel pair) { string main = store.PartialPath(file.Sha256); File.WriteAllBytes(main, data); store.Add(pair, main, Partial()); }
        var both = model with { Extras = [file with { Path = "Sub Folder/vocoder-f16.gguf" }] };
        PutPair(both);
        string beside = Path.Combine(Path.GetDirectoryName(store.WeightsPath(both))!, "vocoder-f16.gguf");
        Require(both.TotalBytes == data.Length * 2 && store.Read().Single().Extras!.Single() == both.Extras![0] && File.Exists(beside), "The extra file was not installed.");
        File.Delete(beside);
        Require(store.Read().Length == 0, "A model without its extra file was listed.");
        PutPair(both);
        store.Remove(both.Id);
        Require(!File.Exists(beside), "The extra file was not removed.");
        foreach (string name in new[] { "model.gguf", "model.json", "..", "a b.bin" })
            Throws(() => PutPair(model with { Extras = [file with { Path = name }] }));
        string source = store.PartialPath(new('1', 64));
        File.WriteAllBytes(source, data);
        Throws(() => store.Add(model with { Id = "../escape" }, source));

        string archive = store.PartialPath(new('2', 64));
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        using (var entry = zip.CreateEntry("libs/audiocpp.dll").Open()) entry.Write("not the engine"u8);
        Throws(() => store.AddEngine(archive));
        Require(!store.HasEngine, "An engine with the wrong contents was installed.");
    }

    private static string Hash(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));
    private static HttpResponseMessage Json(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
    private static HttpResponseMessage Redirect(string target) => new(HttpStatusCode.Found) { Headers = { Location = new Uri(target) } };
    private static HttpResponseMessage Bytes(HttpRequestMessage request, byte[] data)
    {
        if (request.Headers.Range?.Ranges.Single() is not { } range) return new(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
        int from = (int)range.From!, to = (int)Math.Min(range.To ?? long.MaxValue, data.Length - 1);
        var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(data, from, to - from + 1) };
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, data.Length);
        return response;
    }

    private static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static void Throws(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new Exception("An invalid model operation was accepted.");
    }
    private static async Task ThrowsAsync(Func<Task> action)
    {
        try { await action(); }
        catch (InvalidDataException) { return; }
        throw new Exception("An invalid model operation was accepted.");
    }

    private sealed class Hub : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _answer;
        internal readonly List<string> Requests = [], Ranges = [];
        internal HttpClient Http { get; }
        internal Hub(Func<HttpRequestMessage, HttpResponseMessage> answer) { _answer = answer; Http = new(this); }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            lock (Requests) { Requests.Add(request.RequestUri!.AbsoluteUri); Ranges.Add(request.Headers.Range?.ToString() ?? ""); }
            return Task.FromResult(_answer(request));
        }
    }
}
