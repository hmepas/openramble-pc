using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace DictationCore;

/// <summary>A spoken phrase that expands into exact text, such as a link, address, or template.</summary>
public sealed record VoiceSnippet
{
    public VoiceSnippet(string trigger, string expansion)
        : this(Guid.NewGuid(), trigger, expansion)
    {
    }

    [JsonConstructor]
    public VoiceSnippet(Guid id, string trigger, string expansion)
    {
        Id = id;
        Trigger = trigger;
        Expansion = expansion;
    }

    public Guid Id { get; init; }

    /// <summary>Short spoken trigger phrase (matched case-insensitively on word boundaries).</summary>
    public string Trigger { get; init; }

    /// <summary>Exact text inserted in place of the trigger.</summary>
    public string Expansion { get; init; }
}

/// <summary>
/// Deterministic, zero-latency snippet expansion. Runs at stage 8.5 of
/// <see cref="TextPipeline"/>, after the polisher, so the expansion reaches the
/// output verbatim: nothing after it recases, re-spaces or folds its typography.
/// </summary>
public static class VoiceSnippets
{
    /// <summary>
    /// Expands matching snippet triggers outside protected spans.
    ///
    /// Rules:
    /// - Longest triggers run first so "my calendar link" wins over "my calendar".
    /// - Triggers match whole words case-insensitively and skip backticks, paths,
    ///   flags, and identifiers already protected by <paramref name="spans"/>.
    /// - When the entire utterance (aside from an ASR-added sentence period) is a
    ///   single trigger, drop the trailing period so expanding "My calendar." yields
    ///   "https://cal.com/mik" instead of breaking the URL with a trailing dot.
    /// - When a trigger is expanded inside a sentence and its expansion already ends
    ///   with terminal punctuation or a newline, avoid doubling a trailing period.
    /// </summary>
    public static string Apply(
        IReadOnlyList<VoiceSnippet> snippets,
        string text,
        IReadOnlyList<ProtectedSpan>? spans = null)
    {
        spans ??= [];
        List<VoiceSnippet> active = snippets
            .Select(snippet => snippet with { Trigger = snippet.Trigger.Trim() })
            .Where(snippet => snippet.Trigger.Length != 0 && snippet.Expansion.Length != 0)
            .ToList();
        if (active.Count == 0 || text.Length == 0) { return text; }

        List<VoiceSnippet> ordered = active
            .OrderByDescending(snippet => new StringInfo(snippet.Trigger).LengthInTextElements)
            .ThenBy(snippet => snippet.Trigger.ToLowerInvariant(), StringComparer.Ordinal)
            .ToList();

        // Fast path for a standalone trigger utterance such as "My calendar."
        string strippedStandalone = StripTrailingSentenceDot(text.Trim());
        if (spans.Count == 0)
        {
            foreach (VoiceSnippet snippet in ordered)
            {
                if (NormalizedWords(strippedStandalone) == NormalizedWords(snippet.Trigger))
                {
                    return snippet.Expansion;
                }
            }
        }

        string result = text;
        IReadOnlyList<ProtectedSpan> currentSpans = spans;
        foreach (VoiceSnippet snippet in ordered)
        {
            string replaced = ReplaceOutsideSpans(snippet.Trigger, snippet.Expansion, result, currentSpans);
            if (replaced != result)
            {
                result = replaced;
                currentSpans = ProtectedSpanDetector.Detect(result);
            }
        }

        return result;
    }

    private static string ReplaceOutsideSpans(
        string trigger,
        string expansion,
        string text,
        IReadOnlyList<ProtectedSpan> spans)
    {
        string[] words = SplitWords(trigger);
        if (words.Length == 0) { return text; }
        string body = string.Join(@"\s+", words.Select(Regex.Escape));
        var regex = new Regex(
            @"(?<![\p{L}\p{N}])" + body + @"(?![\p{L}\p{N}])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        MatchCollection matches = regex.Matches(text);
        if (matches.Count == 0) { return text; }

        List<(int Start, int End)> protectedRanges = CharRanges(spans, text);

        string output = text;
        for (int index = matches.Count - 1; index >= 0; index -= 1)
        {
            Match match = matches[index];
            int start = match.Index;
            int end = match.Index + match.Length;
            if (protectedRanges.Any(range => range.Start < end && start < range.End)) { continue; }

            // If the expansion ends cleanly and the next char is a bare period, swallow it.
            if (ExpansionEndsCleanly(expansion)
                && end < output.Length
                && output[end] == '.'
                && (end + 1 == output.Length || char.IsWhiteSpace(output[end + 1])))
            {
                end += 1;
            }

            output = string.Concat(output.AsSpan(0, start), expansion, output.AsSpan(end));
        }

        return output;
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

    private static string StripTrailingSentenceDot(string text) =>
        text.EndsWith('.') || text.EndsWith('!') || text.EndsWith('?')
            ? text[..^1].Trim()
            : text;

    private static string NormalizedWords(string text) =>
        string.Join(' ', SplitWords(text.ToLowerInvariant()));

    private static string[] SplitWords(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private static bool ExpansionEndsCleanly(string expansion)
    {
        if (expansion.Length == 0) { return false; }
        char last = expansion[^1];
        return last is '.' or '!' or '?' or '\n'
            || expansion.Contains("://", StringComparison.Ordinal)
            || expansion.Contains('@');
    }
}
