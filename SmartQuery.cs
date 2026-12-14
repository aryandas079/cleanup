using System;
using System.Text.RegularExpressions;

namespace CrispHaze;

// Reads plain-language file queries such as "videos over 2GB older than 6 months" and
// turns them into search filters. Words it does not recognise stay as the name filter.
internal static class SmartQuery
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(100);

    private const string Number = @"(\d+(?:\.\d+)?|a|an|one|two|three|four|five|six|ten|twelve)";
    private const string Unit = @"(tb|t|gb|g|mb|m|kb|k|bytes?)\b";
    private const string Period = @"(days?|weeks?|months?|years?)\b";

    private static readonly Regex Larger = new(
        $@"\b(?:over|above|larger than|bigger than|more than|greater than|at least|>=?)\s*{Number}\s*{Unit}", Options, Limit);
    private static readonly Regex Smaller = new(
        $@"\b(?:under|below|smaller than|less than|at most|<=?)\s*{Number}\s*{Unit}", Options, Limit);
    private static readonly Regex Older = new(
        $@"\b(?:older than|not (?:modified|changed|touched|opened|used) (?:in|for)(?: the last| over)?|unused (?:for|in)(?: the last)?)\s*{Number}?\s*{Period}", Options, Limit);
    private static readonly Regex Newer = new(
        $@"\b(?:newer than|in the last|within(?: the last)?|from the last|modified in the last|changed in the last)\s*{Number}?\s*{Period}", Options, Limit);
    private static readonly Regex Today = new(@"\b(?:from |modified |changed )?today\b", Options, Limit);
    private static readonly Regex Named = new(@"\b(?:named|called|containing|with name)\s+(.+)$", Options, Limit);
    private static readonly Regex Everywhere = new(@"\b(?:everywhere|anywhere|on all drives|across all drives)\b", Options, Limit);
    private static readonly Regex Type = new(
        @"\b(videos?|movies?|clips?|photos?|pictures?|images?|screenshots?|music|songs?|audio|documents?|docs?|pdfs?|archives?|zips?|isos?|installers?|setups?|code|source files?)\b",
        Options, Limit);
    private static readonly Regex Filler = new(
        @"\b(?:find|show|list|search|search for|look for|me|my|all|the|any|files?|that are|which are|that|which|are|is|and|with|on|in|of)\b", Options, Limit);

    private static readonly Regex Lead = new(
        @"^(?:find |show |list )?(?:me )?(?:my |all |the )?(?:large |big |old )?(?:videos|movies|photos|pictures|images|screenshots|music|songs|documents|pdfs|archives|zips|isos|installers)\s",
        Options, Limit);

    // A size or age phrase, or a sentence that starts with a kind of file.
    internal static bool Looks(string text) =>
        !string.IsNullOrWhiteSpace(text) && (Larger.IsMatch(text) || Smaller.IsMatch(text) || Older.IsMatch(text) ||
            Newer.IsMatch(text) || Lead.IsMatch(text.Trim() + " "));

    private static double Amount(string value) => value.ToLowerInvariant() switch
    {
        "" or "a" or "an" or "one" => 1, "two" => 2, "three" => 3, "four" => 4, "five" => 5,
        "six" => 6, "ten" => 10, "twelve" => 12,
        _ => double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : 1
    };

    private static long Bytes(string amount, string unit) => (long)(Amount(amount) * char.ToLowerInvariant(unit[0]) switch
    {
        't' => 1024d * 1024 * 1024 * 1024,
        'g' => 1024d * 1024 * 1024,
        'm' => 1024d * 1024,
        'k' => 1024d,
        _ => 1d
    });

    private static DateTime Ago(string amount, string period, DateTime now)
    {
        double n = Amount(amount);
        return char.ToLowerInvariant(period[0]) switch
        {
            'd' => now.AddDays(-n),
            'w' => now.AddDays(-7 * n),
            'm' => now.AddMonths(-(int)Math.Round(n)),
            _ => now.AddYears(-(int)Math.Max(1, Math.Round(n)))
        };
    }

    // Applies what it understands to the query. Returns false and leaves the query
    // alone when the text has no size, age or type phrase.
    internal static bool Apply(ExplorerSearchQuery query)
    {
        var text = query.Text?.Trim() ?? "";
        if (!Looks(text)) return false;
        var now = DateTime.UtcNow;

        var named = Named.Match(text);
        string? name = null;
        if (named.Success)
        {
            name = named.Groups[1].Value.Trim().Trim('"', '\'');
            text = text[..named.Index];
        }

        text = Larger.Replace(text, m => { query.MinBytes = Bytes(m.Groups[1].Value, m.Groups[2].Value); return " "; });
        text = Smaller.Replace(text, m => { query.MaxBytes = Bytes(m.Groups[1].Value, m.Groups[2].Value); return " "; });
        text = Older.Replace(text, m => { query.ModifiedBeforeUtc = Ago(m.Groups[1].Value, m.Groups[2].Value, now); return " "; });
        text = Newer.Replace(text, m => { query.ModifiedAfterUtc = Ago(m.Groups[1].Value, m.Groups[2].Value, now); return " "; });
        text = Today.Replace(text, _ => { query.ModifiedAfterUtc = now.Date; return " "; });
        text = Everywhere.Replace(text, _ => { query.Scope = ExplorerSearchScope.AllDrives; return " "; });
        text = Type.Replace(text, m =>
        {
            var word = m.Groups[1].Value.ToLowerInvariant();
            if (word.StartsWith("pdf")) query.Extension = ".pdf";
            else if (word.StartsWith("iso")) query.Extension = ".iso";
            else if (word.StartsWith("zip")) query.Extension = ".zip;.7z;.rar";
            else query.Category = word switch
            {
                _ when word.StartsWith("video") || word.StartsWith("movie") || word.StartsWith("clip") => "Videos",
                _ when word.StartsWith("photo") || word.StartsWith("picture") || word.StartsWith("image") || word.StartsWith("screenshot") => "Images",
                _ when word is "music" or "audio" || word.StartsWith("song") => "Audio",
                _ when word.StartsWith("doc") => "Documents",
                _ when word.StartsWith("archive") => "Archives",
                _ when word.StartsWith("installer") || word.StartsWith("setup") => "Installers",
                _ => "Code"
            };
            return " ";
        });
        text = Filler.Replace(text, " ");
        var rest = Regex.Replace(text, @"\s+", " ", RegexOptions.None, Limit).Trim();
        query.Text = name ?? rest;
        return true;
    }

    internal static string Describe(ExplorerSearchQuery query)
    {
        var parts = new System.Collections.Generic.List<string>();
        if (query.MinBytes is { } min) parts.Add("over " + SystemData.Size(min));
        if (query.MaxBytes is { } max) parts.Add("under " + SystemData.Size(max));
        if (query.ModifiedBeforeUtc is { } before) parts.Add("not changed since " + before.ToLocalTime().ToString("d MMM yyyy"));
        if (query.ModifiedAfterUtc is { } after) parts.Add("changed since " + after.ToLocalTime().ToString("d MMM yyyy"));
        return string.Join("  ·  ", parts);
    }
}
