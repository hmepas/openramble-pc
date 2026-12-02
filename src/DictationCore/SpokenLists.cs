using System.Globalization;
using System.Text.RegularExpressions;

namespace DictationCore;

/// <summary>
/// Turns explicit spoken bullet cues in prose mode into clean Markdown bullets.
///
/// Only runs when <c>mode == Prose</c> (Mail, Notes, Slack, browsers, docs) and never
/// in terminals or code editors where an unexpected newline can run a command.
/// Conservative by design: only unambiguous bullet cues ("new bullet", "bullet point",
/// "новый пункт", "буллет") trigger formatting, and text inside protected spans
/// (backticks, paths, flags) is never modified.
/// </summary>
public static class SpokenLists
{
    private static readonly string[] BulletCues =
    [
        "bullet point",
        "new bullet",
        "новый пункт",
        "буллет",
    ];

    // Match a cue at the start of the text, after sentence punctuation, or after a
    // newline/colon, optionally followed by a comma/colon/period and whitespace
    // before the item text.
    private static readonly Regex CueRegex = new(
        @"(?:^|(?<=[.!?:\n]))\s*(?:"
            + string.Join("|", BulletCues.Select(cue =>
                string.Join(@"\s+", cue.Split(' ').Select(Regex.Escape))))
            + @")[,:;.]?\s+(?=\S)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string Format(string text, PromptMode mode, IReadOnlyList<ProtectedSpan>? spans = null)
    {
        if (mode != PromptMode.Prose || text.Length == 0) { return text; }

        MatchCollection rawMatches = CueRegex.Matches(text);
        if (rawMatches.Count == 0) { return text; }

        List<(int Start, int End)> protectedRanges = CharRanges(spans ?? [], text);
        List<Match> matches = rawMatches
            .Where(match => !protectedRanges.Any(range =>
                range.Start < match.Index + match.Length && match.Index < range.End))
            .ToList();
        if (matches.Count == 0) { return text; }

        string result = text;
        for (int index = matches.Count - 1; index >= 0; index -= 1)
        {
            Match match = matches[index];
            int afterCue = match.Index + match.Length;
            string replacement = match.Index == 0 ? "- " : "\n- ";
            int replacedEnd = afterCue;
            // Capitalize the first character of the bullet item if it is lowercase.
            if (afterCue < result.Length)
            {
                string first = StringInfo.GetNextTextElement(result, afterCue);
                string upper = first.ToUpperInvariant();
                if (upper != first)
                {
                    replacement += upper;
                    replacedEnd += first.Length;
                }
            }

            result = string.Concat(result.AsSpan(0, match.Index), replacement, result.AsSpan(replacedEnd));
        }

        return result;
    }

    /// <summary>Span ranges are grapheme offsets; the regex works in UTF-16 units.</summary>
    private static List<(int Start, int End)> CharRanges(IReadOnlyList<ProtectedSpan> spans, string text)
    {
        var ranges = new List<(int Start, int End)>();
        if (spans.Count == 0) { return ranges; }

        int[] starts = StringInfo.ParseCombiningCharacters(text);
        int count = starts.Length;
        int Offset(int grapheme) => grapheme >= count ? text.Length : starts[grapheme];

        foreach (ProtectedSpan span in spans)
        {
            int lower = Math.Max(0, Math.Min(span.Range.Start.Value, count));
            int upper = Math.Max(lower, Math.Min(span.Range.End.Value, count));
            if (lower < upper) { ranges.Add((Offset(lower), Offset(upper))); }
        }

        return ranges;
    }
}
