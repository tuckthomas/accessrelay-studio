using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AccessRelayStudio.Core;

/// <summary>How many seconds of a voice a model wants to copy it. A missing number means that its maker doesn't say.</summary>
/// <param name="Min">The shortest clip the maker recommends.</param>
/// <param name="Max">The longest clip the maker recommends.</param>
/// <param name="Needs">The shortest clip the model accepts.</param>
/// <param name="Uses">The most speech the model takes from a clip. It ignores the rest.</param>
/// <param name="Source">The page or file that says so.</param>
internal sealed record ClipLength(double? Min = null, double? Max = null, double? Needs = null, double? Uses = null, string? Source = null)
{
    internal static readonly ClipLength Unknown = new();

    /// <summary>What to tell people, for a model that can copy a saved voice.</summary>
    internal string Text
    {
        get
        {
            static string Seconds(double value) => value.ToString("0.##", CultureInfo.InvariantCulture) + (value == 1 ? " second" : " seconds");
            var parts = new List<string>();
            if (Min is { } low && Max is { } high) parts.Add($"{low.ToString("0.##", CultureInfo.InvariantCulture)} to {Seconds(high)} recommended.");
            else if (Min is { } least) parts.Add($"{Seconds(least)} or longer recommended.");
            else if (Max is { } most) parts.Add($"Up to {Seconds(most)} recommended.");
            // Studio never saves less than a second, so a smaller need can't come up.
            if (Needs is >= 1 and { } needs) parts.Add($"At least {Seconds(needs)} needed.");
            if (Uses is { } uses && uses != Max) parts.Add($"The model uses up to {Seconds(uses)} of it.");
            return parts.Count == 0 ? "The maker doesn’t recommend a length." : string.Join(" ", parts);
        }
    }

    /// <summary>For the interface, which compares saved voices with it.</summary>
    internal object View => new { Min, Max, Uses, Text };

    /// <summary>These numbers, with any that are missing taken from another answer.</summary>
    internal ClipLength Or(ClipLength? other)
    {
        if (other is null || other == Unknown) return this;
        // A range is one statement, so its two ends stay together.
        bool own = Min is not null || Max is not null;
        return new(own ? Min : other.Min, own ? Max : other.Max, Needs ?? other.Needs, Uses ?? other.Uses, Source ?? other.Source);
    }

    /// <summary>Drops numbers that can't be right. They may come from a file that somebody else wrote.</summary>
    internal ClipLength? Checked()
    {
        static double? Sane(double? value) => value is > 0 and <= 600 ? value : null;
        var (min, max) = (Sane(Min), Sane(Max));
        if (min > max) (min, max) = (null, null);
        var clean = new ClipLength(min, max, Sane(Needs), Sane(Uses));
        return clean == Unknown ? null : clean with { Source = Source is { Length: <= 300 } ? Source : null };
    }

    // Settings that hold a voice clip's length in seconds. Similar names that count frames or limit the output are left out on purpose.
    private static readonly string[] UsesKeys = ["max_ref_len", "max_ref_length", "max_ref_seconds", "ref_seconds", "max_reference_seconds", "max_reference_duration", "reference_duration_sec", "max_prompt_seconds", "max_prompt_duration"];
    private static readonly string[] NeedsKeys = ["min_ref_len", "min_ref_length", "min_ref_seconds", "min_reference_seconds", "min_reference_duration", "min_prompt_seconds", "min_prompt_duration"];

    // Python writes these, and they aren't valid JSON.
    private static readonly Regex NotANumber = new(@":\s*(?:-?Infinity|NaN)\b", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    /// <summary>Reads the limits in a model's config.json. Few makers put them there.</summary>
    internal static ClipLength? FromConfig(string json)
    {
        try
        {
            using var config = JsonDocument.Parse(NotANumber.Replace(json, ":null"));
            return FromConfig(config.RootElement);
        }
        catch (JsonException) { return null; }
    }

    private static ClipLength? FromConfig(JsonElement config)
    {
        double? uses = null, needs = null;
        void Look(JsonElement item, int depth)
        {
            if (item.ValueKind != JsonValueKind.Object || depth > 4) return;
            foreach (var property in item.EnumerateObject())
            {
                // A value over a minute is more likely to count frames or samples.
                if (property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetDouble(out double value) && value is > 0 and <= 60)
                {
                    if (UsesKeys.Contains(property.Name)) uses ??= value;
                    else if (NeedsKeys.Contains(property.Name)) needs ??= value;
                }
                else Look(property.Value, depth + 1);
            }
        }
        Look(config, 0);
        return new ClipLength(Needs: needs, Uses: uses).Checked();
    }

    // These run on other people's text, so none of them can backtrack.
    private const RegexOptions Safe = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;
    private const string Unit = @"\s*-?\s*(?:s|secs?|seconds?)\b";
    private static readonly Regex VoiceClip = new(@"\b(?:reference|ref|prompt|speaker|voice)[ _-](?:audio|speech|voice|clip|sample|recording|wav)s?\b|\baudio (?:clip|sample|prompt)s?\b|\b(?:voice|speaker)[ -]clon(?:e|es|ing)\b|\bclones?\b.{0,40}\bvoices?\b", Safe);
    private static readonly Regex OtherTopic = new(@"\btrain(?:ed|ing)?\b|\bfine-?tun|\bdatasets?\b|\blatency\b|\breal[- ]time factor\b|\brtf\b|\bgenerat(?:es|ed|ing)\b|\boutputs?\b|\bper second\b|\bevaluat", Safe);
    private static readonly Regex LinkItem = new(@"^\s*(?:[-*+]|\d+[.)])\s*\[", Safe);
    private static readonly Regex Range = new(@"\b(\d{1,3}(?:\.\d+)?)" + @"(?:\s*-?s(?:ec|econds)?)?\s*(?:-|–|—|~|～|to)\s*(\d{1,3}(?:\.\d+)?)" + Unit, Safe);
    private static readonly Regex AtLeast = new(@"(?:\b(?:at least|minimum(?: of)?|min\.?|longer than|more than|just|only)\s+(?:an?\s+)?|≥\s*|>=?\s*)(\d{1,3}(?:\.\d+)?)" + Unit, Safe);
    private static readonly Regex AndUp = new(@"\b(\d{1,3}(?:\.\d+)?)\s*(?:\+" + Unit + @"|-(?:s|sec|second)\b)", Safe);
    private static readonly Regex AtMost = new(@"(?:\b(?:up to|at most|maximum(?: of)?|max\.?|shorter than|less than|under|within|first)\s+|≤\s*|<=?\s*)(\d{1,3}(?:\.\d+)?)" + Unit, Safe);
    private static readonly Regex Sentence = new(@"[.!?。！？](?:\s|$)|[|;\r\n]+", Safe);

    /// <summary>Reads the length that a model's own page recommends, from the first sentence that gives one for a voice clip.</summary>
    internal static ClipLength? FromCard(string markdown)
    {
        double? min = null, max = null;
        foreach (string line in markdown.Split('\n'))
        {
            // Lists of links describe other people's projects.
            if (LinkItem.IsMatch(line)) continue;
            foreach (string sentence in Sentence.Split(line.Replace("**", "").Replace("`", "")))
            {
                if (!VoiceClip.IsMatch(sentence) || OtherTopic.IsMatch(sentence)) continue;
                static double Number(Match match, int group) => double.Parse(match.Groups[group].ValueSpan, CultureInfo.InvariantCulture);
                if (Range.Match(sentence) is { Success: true } range && new ClipLength(Number(range, 1), Number(range, 2)).Checked() is { Min: not null } found) return found;
                if (AtMost.Match(sentence) is { Success: true } most) max ??= Number(most, 1);
                else if (AtLeast.Match(sentence) is { Success: true } least) min ??= Number(least, 1);
                else if (AndUp.Match(sentence) is { Success: true } up) min ??= Number(up, 1);
            }
        }
        return new ClipLength(min, max).Checked();
    }
}

internal sealed partial class ModelHubClient
{
    /// <summary>What an upload says about the voice clip it wants, from its config.json and page, then from those of the model it was made from. Null when none of them say.</summary>
    internal async Task<ClipLength?> ClipLengthAsync(ModelSite site, string repository, CancellationToken cancellation)
    {
        if (!ValidRepository(repository)) throw new InvalidDataException("Choose a listed model.");
        ClipLength? answer = null;
        for (int step = 0; step < 2; step++)
        {
            string? parent = null;
            string page = site.Home + repository;
            if (site == ModelSite.ModelScope)
            {
                using var json = await ReadJsonAsync(site, $"{ModelScopeRoot}openapi/v1/models/{repository}", cancellation).ConfigureAwait(false);
                if (!json.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) return answer;
                string card = Text(data, "readme");
                Add(ClipLength.FromCard(card.Length > CardBytes ? card[..CardBytes] : card), page);
                await AddConfigAsync($"{ModelScopeRoot}api/v1/models/{repository}/repo?Revision=master&FilePath=config.json").ConfigureAwait(false);
            }
            else
            {
                using var info = await ReadJsonAsync(site, $"{site.Home}api/models/{repository}", cancellation).ConfigureAwait(false);
                string revision = Text(info.RootElement, "sha");
                if (!Commit().IsMatch(revision)) return answer;
                var names = FileNames(info.RootElement).ToHashSet();
                string files = $"{site.Home}{repository}/resolve/{revision}/";
                if (names.Contains("README.md"))
                    try { Add(ClipLength.FromCard(await ReadCardAsync(site, files + "README.md", cancellation).ConfigureAwait(false)), page); }
                    catch (Exception error) when (Skippable(error)) { }
                if (names.Contains("config.json")) await AddConfigAsync(files + "config.json").ConfigureAwait(false);
                parent = BaseModel(info.RootElement);
            }
            if (answer is { Min: not null, Uses: not null } || parent is null || parent == repository) break;
            repository = parent;

            void Add(ClipLength? found, string source)
            {
                if (found is not null) answer = (answer ?? ClipLength.Unknown).Or(found with { Source = source });
            }
            async Task AddConfigAsync(string url)
            {
                try { Add(ClipLength.FromConfig(await ReadCardAsync(site, url, cancellation).ConfigureAwait(false)), page); }
                catch (Exception error) when (Skippable(error)) { }
            }
            // One missing file shouldn't hide what the others say.
            bool Skippable(Exception error) => !cancellation.IsCancellationRequested && error is (HttpRequestException or InvalidDataException or IOException or OperationCanceledException);
        }
        return answer;
    }
}
