using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AccessRelayStudio.Core;

/// <summary>What a model website says about one upload. Everything here was written by other people, so show it as plain text.</summary>
/// <param name="Description">The first real paragraph of the publisher's own description, or a line made from its tags.</param>
internal sealed record ModelDetails(string Id, string? Description, ModelScan Scan, DateOnly? Created = null);

/// <param name="State">"done", "unfinished", "none" when the site gives no result, or "failed" when Studio couldn't ask. Only "done" without issues means that nothing was found.</param>
internal sealed record ModelScan(string State, ModelScanIssue[] Issues)
{
    internal static readonly ModelScan None = new("none", []);
}

/// <param name="Level">"unsafe", "suspicious" or "caution".</param>
internal sealed record ModelScanIssue(string Path, string Level);

internal sealed partial class ModelHubClient
{
    private const int CardBytes = 64 * 1024, MaxIssues = 500;

    internal async Task<ModelDetails> DetailsAsync(ModelSite site, string repository, CancellationToken cancellation)
    {
        if (!ValidRepository(repository)) throw new InvalidDataException("Choose a listed model.");
        if (site == ModelSite.ModelScope)
        {
            using var json = await ReadJsonAsync(site, $"{ModelScopeRoot}openapi/v1/models/{repository}", cancellation).ConfigureAwait(false);
            if (!json.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("ModelScope returned an unexpected answer.");
            string task = data.TryGetProperty("tasks", out var tasks) && tasks.ValueKind == JsonValueKind.Array && tasks.GetArrayLength() > 0
                && tasks[0].ValueKind == JsonValueKind.String ? tasks[0].GetString()! : "";
            string card = Text(data, "readme");
            return new(repository, ModelCard.Describe(Text(data, "description")) ?? ModelCard.Describe(card.Length > CardBytes ? card[..CardBytes] : card)
                ?? ModelCard.FromTags(task, null), ModelScan.None, Day(data, "created_at"));
        }

        using var info = await ReadJsonAsync(site, $"{site.Home}api/models/{repository}?securityStatus=true", cancellation).ConfigureAwait(false);
        string? description = null;
        if (Commit().IsMatch(Text(info.RootElement, "sha")) && FileNames(info.RootElement).Contains("README.md"))
        {
            // The scan result matters more than the text, so keep it when the text can't be read.
            try { description = ModelCard.Describe(await ReadCardAsync(site, $"{site.Home}{repository}/resolve/{Text(info.RootElement, "sha")}/README.md", cancellation).ConfigureAwait(false)); }
            catch (Exception error) when (!cancellation.IsCancellationRequested && (error is HttpRequestException or InvalidDataException or IOException or OperationCanceledException)) { }
        }
        return new(repository, description ?? ModelCard.FromTags(Text(info.RootElement, "pipeline_tag"), BaseModel(info.RootElement)), ReadScan(info.RootElement), Created(info.RootElement));
    }

    private async Task<string> ReadCardAsync(ModelSite site, string url, CancellationToken cancellation)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        using var response = await SendAsync(site, url, new RangeHeaderValue(0, CardBytes - 1), limit.Token).ConfigureAwait(false);
        await using var body = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
        var data = new byte[CardBytes];
        int count = await body.ReadAtLeastAsync(data, data.Length, throwOnEndOfStream: false, limit.Token).ConfigureAwait(false);
        return Encoding.UTF8.GetString(data, 0, count);
    }

    private static string? BaseModel(JsonElement item)
    {
        if (!item.TryGetProperty("cardData", out var card) || card.ValueKind != JsonValueKind.Object || !card.TryGetProperty("base_model", out var value)) return null;
        if (value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 1) value = value[0];
        return value.ValueKind == JsonValueKind.String && ValidRepository(value.GetString()!) ? value.GetString() : null;
    }

    internal static ModelScan ReadScan(JsonElement item)
    {
        if (!item.TryGetProperty("securityRepoStatus", out var status) || status.ValueKind != JsonValueKind.Object) return ModelScan.None;
        bool done = status.TryGetProperty("scansDone", out var flag) && flag.ValueKind == JsonValueKind.True;
        var issues = new List<ModelScanIssue>();
        if (!status.TryGetProperty("filesWithIssues", out var files) || files.ValueKind != JsonValueKind.Array) done = false;
        else foreach (var file in files.EnumerateArray().Where(file => file.ValueKind == JsonValueKind.Object))
        {
            string path = Text(file, "path"), level = Text(file, "level");
            if (level is "queued" or "error" or "unscanned") done = false;
            // A level that Studio doesn't know is still something the site chose to report.
            else if (path.Length > 0 && level != "safe") issues.Add(new(path, level is "unsafe" or "suspicious" ? level : "caution"));
        }
        return new(done ? "done" : "unfinished", [.. issues.OrderBy(issue => issue.Level switch { "unsafe" => 0, "suspicious" => 1, _ => 2 }).Take(MaxIssues)]);
    }
}

/// <summary>Finds a short plain-text description in a publisher's Markdown page.</summary>
internal static class ModelCard
{
    private const int MaxLength = 280;

    // These run on other people's text, so none of them can backtrack.
    private const RegexOptions Safe = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;
    private static readonly Regex Hidden = new(@"(?s)<!--.*?-->|```.*?(```|\z)|~~~.*?(~~~|\z)|(?i:<(script|style|table|details)\b.*?(</(script|style|table|details)>|\z))", Safe);
    private static readonly Regex Tag = new(@"</?[A-Za-z][^<>]*>", Safe);
    private static readonly Regex Image = new(@"!\[[^\]]*\](\([^)]*\)|\[[^\]]*\])", Safe);
    private static readonly Regex Link = new(@"\[([^\[\]]*)\](\([^)]*\)|\[[^\]]*\])", Safe);
    private static readonly Regex Address = new(@"https?://[^\s)>\]]+", Safe);
    private static readonly Regex NotProse = new(@"^\s*(#|>|\||[-*+]\s|\d+[.)]\s|[-=*_]{3,}\s*$|\[[^\]]+\]:)", Safe);
    private static readonly string[] Templates = ["more information needed", "this modelcard aims to be", "model card has been automatically generated", "provide a quick summary"];

    internal static string? Describe(string markdown)
    {
        string text = markdown.Replace("\r\n", "\n").TrimStart('\uFEFF', '\n', ' ');
        if (text.StartsWith("---\n", StringComparison.Ordinal))
        {
            int end = text.IndexOf("\n---", 3, StringComparison.Ordinal);
            if (end < 0) return null;
            text = text[(end + 4)..];
        }
        text = Tag.Replace(Hidden.Replace(text, "\n\n"), " ");
        var paragraph = new StringBuilder();
        foreach (string line in text.Split('\n').Append(""))
        {
            bool prose = !NotProse.IsMatch(line);
            if (prose && !string.IsNullOrWhiteSpace(line)) { paragraph.Append(line).Append(' '); continue; }
            if (Clean(paragraph.ToString()) is { } found) return found;
            paragraph.Clear();
        }
        return null;
    }

    /// <summary>A plain line for an upload without a description, such as "Text to speech model, based on maker/voice."</summary>
    internal static string? FromTags(string task, string? baseModel)
    {
        if (task.Length is 0 or > 60 || !task.All(letter => char.IsAsciiLetterOrDigit(letter) || letter == '-')) return null;
        string words = task.Replace('-', ' ');
        return char.ToUpperInvariant(words[0]) + words[1..] + " model" + (baseModel is null ? "." : $", based on {baseModel}.");
    }

    private static string? Clean(string paragraph)
    {
        string text = Address.Replace(Link.Replace(Image.Replace(paragraph, " "), "$1"), " ");
        text = WebUtility.HtmlDecode(text).Replace("**", "").Replace("__", "").Replace("`", "").Replace("~~", "");
        var plain = new StringBuilder(text.Length);
        foreach (char letter in text)
        {
            if (char.IsWhiteSpace(letter)) { if (plain.Length > 0 && plain[^1] != ' ') plain.Append(' '); }
            // Control and direction marks could make the text look like part of Studio.
            else if (CharUnicodeInfo.GetUnicodeCategory(letter) is not (UnicodeCategory.Control or UnicodeCategory.Format)) plain.Append(letter);
        }
        text = plain.ToString().Trim();
        int letters = text.Count(char.IsLetter), wide = text.Count(letter => letter >= '\u2E80');
        // Skips badges, link rows and single labels. Chinese and Japanese say more with fewer characters.
        if (letters + wide * 2 < 40 || letters * 2 < text.Length || Templates.Any(item => text.Contains(item, StringComparison.OrdinalIgnoreCase))) return null;
        if (text.Length <= MaxLength) return text;
        int cut = text.LastIndexOf(' ', MaxLength - 1);
        if (cut < MaxLength / 2) cut = char.IsHighSurrogate(text[MaxLength - 2]) ? MaxLength - 2 : MaxLength - 1;
        return text[..cut].TrimEnd(' ', ',', ';', ':', '.') + "…";
    }
}
