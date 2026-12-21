#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using static AccessRelayStudio.Updates.DevelopmentChannel;

namespace AccessRelayStudio.Updates;

internal sealed class MainBuild
{
    internal readonly long RunId, Number;
    internal readonly string Commit;
    private MainBuild(long id, long number, string commit) { RunId = id; Number = number; Commit = commit; }

    internal static async Task<string> QueryAsync(IGitHubClient client, string directory, string path, string selector,
        CancellationToken token)
    {
        using var data = new MemoryStream();
        await client.RunAsync(directory, data, 128 * 1024, token, "api", "--hostname", "github.com",
            "repos/" + Project + "/" + path, "--jq", selector).ConfigureAwait(false);
        return Encoding.UTF8.GetString(data.ToArray()).TrimEnd('\n', '\r');
    }

    internal static bool TryId(string value, out long id) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0;

    internal static MainBuild? Latest(string rows)
    {
        MainBuild? top = null;
        foreach (string line in rows.Split('\n'))
        {
            var item = line.TrimEnd('\r').Split('\t');
            if (item.Length != 9 || !TryId(item[0], out long number) || !TryId(item[1], out long id) ||
                !ValidCommit(item[2]) || item[3] != "main" || item[4] != "push" || item[5] != "completed" ||
                item[6] != "success" || item[7] != Project || item[8] != Workflow) continue;
            // A rerun of an older commit must never outrank a newer successful push.
            if (top == null || number > top.Number) top = new MainBuild(id, number, item[2]);
        }
        return top;
    }

    internal static async Task<MainBuild?> FindAsync(IGitHubClient client, string directory, string current, CancellationToken token)
    {
        if (!ValidCommit(current)) throw new InvalidDataException("No installed Studio revision.");
        string rows = await QueryAsync(client, directory,
            "actions/workflows/build.yml/runs?branch=main&event=push&status=success&per_page=30",
            ".workflow_runs[]|[.run_number,.id,.head_sha,.head_branch,.event,.status,.conclusion,.head_repository.full_name,.path]|@tsv",
            token).ConfigureAwait(false);
        var build = Latest(rows) ?? throw new InvalidDataException("No successful Studio build was found.");
        if (build.Commit == current) return null;
        // Only advance along main. Suppress downgrades, disconnected histories and superseded force-pushes.
        var advance = await QueryAsync(client, directory, "compare/" + current + "..." + build.Commit + "?per_page=1",
            ".status", token).ConfigureAwait(false);
        if (advance is "behind" or "identical") return null;
        if (advance != "ahead") throw new InvalidDataException("The current build and main have diverged.");
        var branch = await QueryAsync(client, directory, "compare/" + build.Commit + "...main?per_page=1",
            ".status", token).ConfigureAwait(false);
        if (branch != "identical" && branch != "ahead") throw new InvalidDataException("Build is no longer on main.");
        return build;
    }

    internal async Task VerifyAsync(IGitHubClient client, string directory, CancellationToken token)
    {
        // The caller keeps the file locked for reading through verification and use.
        // A matching GitHub artifact digest alone does not authenticate a build.
        await client.RunAsync(directory, Stream.Null, 1024 * 1024, token,
            "attestation", "verify", StudioRelease.Archive, "--hostname", "github.com",
            "--repo", Project, "--signer-workflow", Project + "/" + Workflow,
            "--source-ref", "refs/heads/main", "--source-digest", Commit, "--deny-self-hosted-runners",
            "--predicate-type", "https://slsa.dev/provenance/v1").ConfigureAwait(false);
    }
}
