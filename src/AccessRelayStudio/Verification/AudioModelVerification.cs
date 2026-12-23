using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AccessRelayStudio.Core;

/// <summary>Checks model listings, hardware advice, downloads and installs against a scripted Hugging Face.</summary>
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
            await Downloads(root);
            Installs(root);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    /// <summary>Uses the real services: searches Hugging Face, checks a repository's files and installs one listed model.</summary>
    internal static async Task RunLiveAsync(string root, string listingId)
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
        var client = new HuggingFaceClient(http);
        foreach (var (id, _) in HuggingFaceClient.Categories)
        {
            var found = await client.SearchAsync(id, "", 30, default);
            Require(found.Length > 0, "Hugging Face returned no models for " + id);
            Console.WriteLine($"{id}: {found.Length} models, first {found[0].Id}, {found.Count(model => model.MayRun)} may run");
        }
        foreach (var group in AudioModelCatalog.Listings.Where(item => item.Family != AudioModelCatalog.MusicRemoval).GroupBy(item => item.File.Repository))
        {
            var files = await client.FilesAsync(group.Key, default);
            foreach (var listing in group)
            {
                var file = files.Files.FirstOrDefault(item => item.File.Path == listing.File.Path);
                Require(file is not null && file.File.Bytes == listing.File.Bytes && file.File.Sha256 == listing.File.Sha256 && file.Family == listing.Family,
                    $"{listing.Id} no longer matches Hugging Face: {file}");
                Console.WriteLine($"{listing.Id}: size, SHA-256 and family match");
            }
        }
        var chosen = AudioModelCatalog.Listings.Single(item => item.Id == listingId);
        var installed = new InstalledAudioModels(root);
        await installed.InstallAsync(client, new(1, chosen.Id, chosen.Name, chosen.Family, chosen.License, chosen.File), (_, _, _) => { }, default);
        Require(installed.HasEngine && installed.Read().Any(model => model.Id == chosen.Id), "The model did not install.");
        Console.WriteLine($"SUCCESS: installed {chosen.Name} and its engine in {root}");
    }

    private static void Listings()
    {
        Require(AudioModelCatalog.Listings.Select(item => item.Id).Distinct().Count() == AudioModelCatalog.Listings.Length, "Listing ids repeat.");
        foreach (var listing in AudioModelCatalog.Listings)
        {
            Require(AudioModelCatalog.Family(listing.Family) is not null, listing.Id + " has no family.");
            Require(listing.File.Sha256.Length == 64 && listing.File.Bytes > 0 && listing.License.Length > 0, listing.Id + " is incomplete.");
            Require(HuggingFaceClient.FileUrl(listing.File).StartsWith(HuggingFaceClient.Site + listing.File.Repository + "/resolve/" + listing.File.Revision + "/", StringComparison.Ordinal), listing.Id + " has a bad address.");
        }
        foreach (string repository in new[] { "../a", "a/..", "a", "a/b/c", "a/b?x", "" })
            Require(!HuggingFaceClient.ValidRepository(repository), "Accepted repository " + repository);
        Throws(() => HuggingFaceClient.FileUrl(new("a/b", Commit, "../x.gguf", 1, new('0', 64))));
        Throws(() => HuggingFaceClient.FileUrl(new("a/b", "main", "x.gguf", 1, new('0', 64))));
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
        Require(Level(AudioModelCatalog.Listings.Single(item => item.Id == "mrx"), none with { HasVulkan = false }) == "good", "MRX doesn't need a GPU.");
    }

    private static byte[] Gguf(string? family, int padding = 0)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        void Text(string value) { byte[] bytes = Encoding.UTF8.GetBytes(value); writer.Write((ulong)bytes.Length); writer.Write(bytes); }
        writer.Write("GGUF"u8); writer.Write(3u); writer.Write(0ul); writer.Write(family is null ? 3ul : 4ul);
        Text("general.architecture"); writer.Write(8u); Text("audio");
        Text("numbers"); writer.Write(9u); writer.Write(4u); writer.Write(3ul); writer.Write(new byte[12]);
        Text("names"); writer.Write(9u); writer.Write(8u); writer.Write(2ul); Text("a"); Text("b");
        if (family is not null) { Text("audiocpp.model_spec.family"); writer.Write(8u); Text(family); }
        writer.Write(new byte[padding]);
        return stream.ToArray();
    }

    private static void Headers()
    {
        byte[] file = Gguf("meanvc2");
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
        string Lfs(string path, byte[] data) => JsonSerializer.Serialize(new { type = "file", path, size = data.Length, lfs = new { oid = Hash(data), size = data.Length } });
        string info = $$$"""{"id":"maker/voices","sha":"{{{Commit}}}","downloads":12,"likes":3,"gated":false,"pipeline_tag":"voice-conversion","tags":["audio","license:mit"],"siblings":[{"rfilename":"sub/meanvc2-a.gguf"},{"rfilename":"sub/meanvc2-b.gguf"},{"rfilename":"readme.md"}]}""";
        using var hub = new Hub(request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            if (url.Contains("api/models?")) return Json("[" + info + ",{\"bad\":1}]");
            if (url.EndsWith("api/models/maker/voices")) return Json(info);
            if (url.EndsWith("/tree/" + Commit + "/sub")) return Json("[" + Lfs("sub/meanvc2-a.gguf", runnable) + "," + Lfs("sub/meanvc2-b.gguf", other) + "]");
            if (url.Contains("huggingface.co/maker/voices/resolve/")) return Redirect("https://cdn.hf.co/" + (url.EndsWith("a.gguf") ? "a" : "b"));
            return Bytes(request, url.EndsWith("/a") ? runnable : other);
        });
        var client = new HuggingFaceClient(hub.Http);
        var found = await client.SearchAsync("voice", "my & voice", 30, default);
        Require(found is [{ Id: "maker/voices", Downloads: 12, License: "mit", MayRun: true, Gated: false }], "Search results were misread.");
        Require(hub.Requests[0].Contains("search=my%20%26%20voice") && hub.Requests[0].Contains("filter=voice-conversion"), "The search was not escaped.");
        var files = await client.FilesAsync("maker/voices", default);
        Require(files.Files.Length == 2 && files.Files.Single(item => item.File.Path.EndsWith("a.gguf")).Family == "meanvc2"
            && files.Files.Single(item => item.File.Path.EndsWith("b.gguf")).Family == "something", "Model files were not checked.");
        await ThrowsAsync(() => client.SearchAsync("unknown", "", 30, default));
        await ThrowsAsync(() => client.FilesAsync("../x", default));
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
            await new HuggingFaceClient(hub.Http).DownloadAsync(file, partial, bytes => last = bytes, default);
            Require(last == data.Length && File.ReadAllBytes(partial).AsSpan().SequenceEqual(data) && hub.Ranges[^1] == "bytes=100000-", "The download did not resume.");
        }
        // A server that ignores the range starts the file again.
        File.WriteAllBytes(partial, data[..50_000]);
        using (var hub = new Hub(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(data) }))
            await new HuggingFaceClient(hub.Http).DownloadAsync(file, partial, _ => { }, default);
        Require(File.ReadAllBytes(partial).AsSpan().SequenceEqual(data), "A full reply corrupted the download.");

        // Wrong content is discarded, so the next try starts clean.
        File.Delete(partial);
        using (var hub = new Hub(request => Bytes(request, new byte[data.Length])))
            await ThrowsAsync(() => new HuggingFaceClient(hub.Http).DownloadAsync(file, partial, _ => { }, default));
        Require(new FileInfo(partial).Length == 0, "A file with the wrong contents was kept.");
        using (var hub = new Hub(request => Bytes(request, new byte[data.Length + 1])))
            await ThrowsAsync(() => new HuggingFaceClient(hub.Http).DownloadAsync(file with { Bytes = 10 }, partial, _ => { }, default));

        foreach (string target in new[] { "http://cdn.hf.co/x", "https://example.com/x", "https://hf.co.example.com/x" })
        {
            File.Delete(partial);
            using var hub = new Hub(_ => Redirect(target));
            await ThrowsAsync(() => new HuggingFaceClient(hub.Http).DownloadAsync(file, partial, _ => { }, default));
            Require(hub.Requests.Count == 1, "Followed a redirect to " + target);
        }

        // Cancelling keeps what arrived.
        File.Delete(partial);
        using (var stop = new CancellationTokenSource())
        using (var hub = new Hub(request => Bytes(request, data)))
        {
            try { await new HuggingFaceClient(hub.Http).DownloadAsync(file, partial, bytes => { if (bytes > 0) stop.Cancel(); }, stop.Token); throw new Exception("Cancel was ignored."); }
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
        File.WriteAllBytes(store.WeightsPath(model), data[..100]);
        Require(store.Read().Length == 0, "An incomplete model was listed.");
        Put();
        store.Remove(model.Id);
        Require(store.Read().Length == 0 && !File.Exists(store.WeightsPath(model)), "The model was not removed.");
        Throws(() => store.Remove("../Engine"));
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
