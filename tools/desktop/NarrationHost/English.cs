using System.Text;
using System.Text.RegularExpressions;

// English neural voices only. Windows handles its own language and numbers.
internal static partial class English
{
    private static readonly string[] Small = ["zero", "one", "two", "three", "four", "five", "six", "seven",
        "eight", "nine", "ten", "eleven", "twelve", "thirteen", "fourteen", "fifteen", "sixteen", "seventeen",
        "eighteen", "nineteen"];
    private static readonly string[] Tens = ["", "", "twenty", "thirty", "forty", "fifty", "sixty",
        "seventy", "eighty", "ninety"];

    private static string Number(int n)
    {
        if (n < 20) return Small[n];
        var (prefix, rest) = n < 100 ? (Tens[n / 10], n % 10)
            : n < 1000 ? (Small[n / 100] + " hundred", n % 100)
            : (Number(n / 1000) + " thousand", n % 1000);
        return rest == 0 ? prefix : prefix + " " + Number(rest);
    }

    [GeneratedRegex(@"[0-9]+|[A-Za-z]+(?:'[A-Za-z]+)?|[.,!?%&+]|(?<![A-Za-z0-9])-(?=[0-9])")]
    private static partial Regex Pieces();

    internal static string Normalize(string input)
    {
        var result = new StringBuilder();
        foreach (Match match in Pieces().Matches(input.Replace('’', '\'')))
        {
            string word = match.Value;
            if (word == "." && match.Index > 0 && match.Index + 1 < input.Length &&
                char.IsAsciiDigit(input[match.Index - 1]) && char.IsAsciiDigit(input[match.Index + 1]))
                word = "point";
            if (word is "." or "!" or "?" or ",")
            {
                if (result.Length > 0 && char.IsLetter(result[^1])) result.Append(word);
                continue;
            }
            if (char.IsAsciiDigit(word[0]))
            {
                bool digits = word.Length > 6 || (word.Length > 1 && word[0] == '0') ||
                    (match.Index > 1 && input[match.Index - 1] == '.' && char.IsAsciiDigit(input[match.Index - 2]));
                word = digits ? string.Join(' ', word.Select(c => Small[c - '0'])) : Number(int.Parse(word));
            }
            else word = word.ToLowerInvariant() switch
            {
                "%" => "percent", "&" => "and", "+" => "plus", "-" => "minus",
                "accessrelay" => "Access Relay", "xbox" => "X Box", "gamepad" => "game pad",
                "webview" => "web view", "f" => "F", "ms" => "milliseconds",
                "fps" => "frames per second", "gpu" => "G P U", "cpu" => "C P U", "usb" => "U S B",
                _ => word
            };
            if (result.Length + word.Length > 260) break;
            if (result.Length > 0) result.Append(' ');
            result.Append(word);
        }
        if (result.Length == 0) return "";
        if (char.IsLetter(result[^1])) result.Append('.');
        return result.ToString();
    }
}

// Use Unicode code points directly. Unknown abbreviations are spelled out
// instead of silently skipping part of a control's name.
internal sealed class EnglishPronunciation
{
    private readonly Dictionary<string, string> _phones = new(170000, StringComparer.OrdinalIgnoreCase);

    internal EnglishPronunciation(string path)
    {
        foreach (var line in File.ReadLines(path))
        {
            int separator = line.IndexOf(" || ", StringComparison.Ordinal);
            if (separator > 0 && separator == line.IndexOf(' '))
                _phones[line[..separator]] = line[(separator + 4)..].Replace(" ", "");
        }
        if (!_phones.ContainsKey("settings")) throw new InvalidDataException();
    }

    internal int[][] Encode(string text)
    {
        var phones = new StringBuilder();
        foreach (var part in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var word = part.TrimEnd('.', '!', '?', ',');
            if (!_phones.TryGetValue(word, out string? sound))
                sound = string.Join(" ", word.Where(char.IsAsciiLetter).Select(c => _phones[c.ToString()]));
            // Leave space for Kitten's start, end and padding tokens.
            if (phones.Length + sound.Length > 390) break;
            if (phones.Length != 0) phones.Append(' ');
            phones.Append(sound);
            if (word.Length < part.Length) phones.Append(part[^1]);
        }
        if (phones.Length == 0) throw new InvalidDataException();
        return [phones.ToString().Select(c => (int)c).ToArray()];
    }
}
