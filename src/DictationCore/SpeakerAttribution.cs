namespace DictationCore;

/// <summary>One stretch of audio attributed to one speaker, in seconds on the recording's timeline.</summary>
/// <param name="Speaker">Zero-based, numbered in order of first appearance.</param>
public readonly record struct SpeakerTurn(double Start, double End, int Speaker);

/// <summary>Consecutive words that the same speaker said.</summary>
/// <param name="Speaker"><c>null</c> when no turn lies near the words at all.</param>
public sealed record SpeakerLabelledSegment(double Start, double End, int? Speaker, string Text);

/// <summary>
/// Puts diarized speakers onto recognized text by time. Pure: no model, no audio.
/// </summary>
/// <remarks>
/// Port of the alignment half of upstream's <c>SpeakerClustering</c> (<c>speaker(for:in:)</c>):
/// the speaker with the most total overlap wins, ties go to the lower speaker number, and a span
/// that overlaps nothing takes the nearest turn within 1.5 seconds of its midpoint. Clustering
/// itself is not ported: sherpa-onnx clusters inside its own diarization call.
/// </remarks>
public static class SpeakerAttribution
{
    /// <summary>How far from a turn a span that overlaps none may be and still belong to it.</summary>
    public const double NearestTurnTolerance = 1.5;

    /// <summary>
    /// The stored and shown ID of a zero-based speaker number: <c>"Speaker 1"</c> for 0, as
    /// upstream's clustering names its clusters.
    /// </summary>
    public static string SpeakerId(int speaker) => $"Speaker {speaker + 1}";

    /// <summary>
    /// Upstream <c>assignSpeakers(to:segments:channelsToDiarize:)</c>: each utterance on a
    /// diarized channel takes its speaker by <see cref="SpeakerFor"/>; utterances on other
    /// channels are left as they are (in a two-channel meeting the microphone stays "You" while
    /// the other side splits into people). No turns at all leave everything untouched.
    /// </summary>
    public static IReadOnlyList<MeetingUtterance> AssignSpeakers(
        IReadOnlyList<MeetingUtterance> utterances,
        IReadOnlyList<SpeakerTurn> turns,
        IReadOnlySet<MeetingChannel> channelsToDiarize)
    {
        if (turns.Count == 0) { return utterances; }
        return
        [
            .. utterances.Select(utterance => channelsToDiarize.Contains(utterance.Channel)
                ? utterance with
                {
                    SpeakerId = SpeakerFor(utterance.Start, utterance.End, turns) is { } speaker ? SpeakerId(speaker) : null,
                }
                : utterance),
        ];
    }

    /// <summary>The speaker of one span - an utterance, a segment, a word.</summary>
    public static int? SpeakerFor(double start, double end, IReadOnlyList<SpeakerTurn> turns)
    {
        if (turns.Count == 0) { return null; }
        end = Math.Max(start, end);

        var overlapBySpeaker = new Dictionary<int, double>();
        foreach (SpeakerTurn turn in turns)
        {
            double overlap = Math.Min(end, turn.End) - Math.Max(start, turn.Start);
            if (overlap > 0)
            {
                overlapBySpeaker[turn.Speaker] = overlapBySpeaker.GetValueOrDefault(turn.Speaker) + overlap;
            }
        }

        if (overlapBySpeaker.Count > 0)
        {
            return overlapBySpeaker
                .OrderByDescending(pair => pair.Value)
                .ThenBy(pair => pair.Key)
                .First().Key;
        }

        double midpoint = (start + end) / 2;
        int? nearest = null;
        double nearestGap = double.MaxValue;
        foreach (SpeakerTurn turn in turns)
        {
            double gap = midpoint < turn.Start ? turn.Start - midpoint
                : midpoint > turn.End ? midpoint - turn.End
                : 0;
            if (gap <= NearestTurnTolerance && gap < nearestGap)
            {
                nearest = turn.Speaker;
                nearestGap = gap;
            }
        }

        return nearest;
    }

    /// <summary>
    /// Group timed words into speaker-labelled segments: a new segment starts wherever the
    /// speaker changes. A word no turn reaches stays with the speaker before it (or, at the very
    /// start, the first speaker after it), so a short unattributed word does not split a sentence.
    /// </summary>
    public static IReadOnlyList<SpeakerLabelledSegment> LabelWords(
        IReadOnlyList<ASRResult.Word> words,
        IReadOnlyList<SpeakerTurn> turns)
    {
        var speakers = new int?[words.Count];
        for (int index = 0; index < words.Count; index++)
        {
            speakers[index] = SpeakerFor(words[index].Start.TotalSeconds, words[index].End.TotalSeconds, turns);
        }

        int? carried = speakers.FirstOrDefault(speaker => speaker is not null);
        for (int index = 0; index < speakers.Length; index++)
        {
            if (speakers[index] is null) { speakers[index] = carried; }
            else { carried = speakers[index]; }
        }

        var segments = new List<SpeakerLabelledSegment>();
        int first = 0;
        for (int index = 1; index <= words.Count; index++)
        {
            if (index < words.Count && speakers[index] == speakers[first]) { continue; }
            segments.Add(new SpeakerLabelledSegment(
                words[first].Start.TotalSeconds,
                words[index - 1].End.TotalSeconds,
                speakers[first],
                string.Join(' ', words.Skip(first).Take(index - first).Select(word => word.Text))));
            first = index;
        }

        return segments;
    }
}
