using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using AccessRelayStudio.Updates;
using static Program;

internal static class DevelopmentChecks
{
    private static readonly string Current = new('a', 40);
    private static readonly string Next = new('b', 40);

    private static string Row(int number, string commit, string branch = "main", string result = "success",
        string repository = DevelopmentChannel.Project, string trigger = "push", string workflow = DevelopmentChannel.Workflow)
        => $"{number}\t{1000 + number}\t{commit}\t{branch}\t{trigger}\tcompleted\t{result}\t{repository}\t{workflow}";

    internal static async Task RunAsync(string root)
    {
        string cache = StudioRelease.DirectoryUnder(root, "development-test");
        Require(DevelopmentChannel.Read(cache) == DevelopmentMode.Off, "A fresh folder was enrolled.");
        await Throws<InvalidOperationException>(() => Task.Run(() => DevelopmentChannel.SetPaused(cache, true)));
        Require(!DevelopmentChannel.ValidCommit("../build") && !DevelopmentChannel.ValidCommit(Next + "\n"),
            "Unexpected commit syntax accepted.");
        string list = string.Join("\n", Row(15, Next), Row(3, Current), Row(8, Current), Row(7, Current),
            Row(16, Current, result: "failure"), Row(17, Current, "test"), Row(18, Current, trigger: "pull_request"),
            Row(19, Current, repository: "other/project"), Row(20, Current, workflow: "other.yml"), Row(22, "../fake"));
        var fake = new Workflow(list);
        var feed = new DevelopmentFeed(fake);
        var build = await feed.FindAsync(cache, Current, default);
        Require(build is { Number: 15, RunId: 1015 } && build.Commit == Next, "Did not select the newest successful main push.");
        Require(await feed.FindAsync(cache, Next, default) is null, "The installed commit was offered again.");
        fake.Advance = "behind";
        Require(await feed.FindAsync(cache, Current, default) is null, "A rollback was offered.");
        fake.Advance = "diverged";
        await Throws<InvalidDataException>(() => feed.FindAsync(cache, Current, default));
        fake.Advance = "ahead";
        fake.Branch = "diverged";
        await Throws<InvalidDataException>(() => feed.FindAsync(cache, Current, default));
        fake.Branch = "identical";

        string target = Path.Combine(DevelopmentChannel.PackageDirectory(cache, Next), StudioRelease.Archive);
        fake.Artifact = Wrapper("../payload.zip");
        await Throws<InvalidDataException>(() => feed.StageAsync(build!, cache, default));
        fake.Artifact = Wrapper(StudioRelease.Archive);
        fake.DigestMismatch = true;
        await Throws<InvalidDataException>(() => feed.StageAsync(build!, cache, default));
        fake.DigestMismatch = false;
        fake.Expired = true;
        await Throws<InvalidDataException>(() => feed.StageAsync(build!, cache, default));
        fake.Expired = false;
        Require(!File.Exists(target) && fake.Verifications == 0, "Invalid workflow archive reached attestation.");
        fake.Verified = false;
        await Throws<IOException>(() => feed.StageAsync(build!, cache, default));
        Require(!File.Exists(target), "Unverified update persisted.");
        fake.Verified = true;
        await feed.StageAsync(build!, cache, default);
        Require(File.ReadAllText(target) == "payload", "Selected artifact was not staged.");
        int before = fake.Downloads;
        await feed.StageAsync(build!, cache, default);
        Require(fake.Downloads == before && fake.Verifications == 3, "Staged build was re-downloaded or trusted without verification.");
        string old = DevelopmentChannel.PackageDirectory(cache, Current);
        File.WriteAllText(Path.Combine(old, StudioRelease.Archive), "stale");
        string unknown = Path.Combine(old, "unrelated");
        File.WriteAllText(unknown, "keep");
        DevelopmentChannel.DiscardSuperseded(cache, Next);
        Require(File.Exists(target) && !File.Exists(Path.Combine(old, StudioRelease.Archive)) &&
            File.ReadAllText(unknown) == "keep", "Stale download handling changed unrelated files.");
        Console.WriteLine("PASS development opt-in, newest green push, ancestry, artifact bounds, attestation and verified reuse.");
    }

    private static byte[] Wrapper(string name)
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, true))
        {
            using var stream = archive.CreateEntry(name).Open();
            stream.Write("payload"u8);
        }
        return memory.ToArray();
    }

    private sealed class Workflow(string rows) : IGitHubClient
    {
        internal string Advance = "ahead", Branch = "identical";
        internal bool Expired, DigestMismatch, Verified;
        internal int Verifications, Downloads;
        internal byte[] Artifact = [];

        public async Task RunAsync(string directory, Stream output, long limit, CancellationToken token, params string[] args)
        {
            token.ThrowIfCancellationRequested();
            string value;
            if (args[0] == "attestation")
            {
                Verifications++;
                Require(args.SequenceEqual(new[] {
                    "attestation", "verify", StudioRelease.Archive, "--hostname", "github.com",
                    "--repo", "tuckthomas/accessrelay-studio", "--signer-workflow",
                    "tuckthomas/accessrelay-studio/.github/workflows/build.yml", "--source-ref", "refs/heads/main",
                    "--source-digest", Next, "--deny-self-hosted-runners", "--predicate-type", "https://slsa.dev/provenance/v1"
                }), "Attestation verification did not bind the artifact to the expected workflow, branch and commit.");
                if (!Verified) throw new IOException("Unverified artifact.");
                return;
            }
            Require(args[0] == "api" && args[2] == "github.com" &&
                args[3].StartsWith("repos/tuckthomas/accessrelay-studio/", StringComparison.Ordinal), "Unexpected API route.");
            string path = args[3];
            if (path.Contains("actions/workflows/build.yml/runs?")) value = rows;
            else if (path.Contains($"compare/{Current}...{Next}")) value = Advance;
            else if (path.Contains($"compare/{Next}...main")) value = Branch;
            else if (path.Contains("/actions/runs/1015/artifacts?"))
            {
                string digest = DigestMismatch ? new string('0', 64) : Convert.ToHexStringLower(SHA256.HashData(Artifact));
                value = $"142857\tstudio-main-{Next}\t{(Expired ? "true" : "false")}\t{Artifact.Length}\tsha256:{digest}";
            }
            else if (path.EndsWith("/actions/artifacts/142857/zip", StringComparison.Ordinal))
            {
                Downloads++;
                Require(limit == Artifact.Length, "Missing artifact size bound.");
                await output.WriteAsync(Artifact, token);
                return;
            }
            else throw new Exception("Unexpected development request.");
            await output.WriteAsync(Encoding.UTF8.GetBytes(value), token);
        }
    }
}
