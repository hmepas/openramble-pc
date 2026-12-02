using System.Globalization;

namespace DictationCore;

/// <summary>
/// A transcript as text - for the clipboard, a file, or another app (upstream
/// <c>MeetingTranscriptFormatter.swift</c>).
/// </summary>
/// <remarks>
/// Speaker names come from the channel at render time, so relabelling is a metadata edit rather
/// than a rewrite. Timestamps are always included: a checkbox for them is exactly the kind of
/// option this app refuses, and removing them is a find-and-replace in any editor. Pure.
/// </remarks>
public static class MeetingTranscriptFormatter
{
    public const string FailedLine = "[couldn't transcribe this part]";

    /// <summary>Upstream says "produced on this Mac"; the port says PC, as elsewhere.</summary>
    public const string ProvenanceLine = "> Recorded with OpenRamble. This transcript was produced on this PC.";

    public static IReadOnlyDictionary<MeetingChannel, string> DefaultNames { get; } =
        new Dictionary<MeetingChannel, string> { [MeetingChannel.Microphone] = "You", [MeetingChannel.System] = "Others" };

    /// <param name="speakers">
    /// <c>false</c> for an imported file: its one stream of sound is on the microphone's channel,
    /// and it is not "You" - who speaks in a file is not something the app knows. A diarized
    /// utterance is labelled with its speaker either way.
    /// </param>
    /// <param name="speakerNames">Names given to diarized speakers, by speaker ID.</param>
    public static string PlainText(
        IEnumerable<MeetingUtterance> utterances,
        IReadOnlyDictionary<MeetingChannel, string>? names = null,
        bool speakers = true,
        IReadOnlyDictionary<string, string>? speakerNames = null) =>
        string.Join(
            "\n\n",
            Ordered(utterances).Select(utterance =>
            {
                string heading = speakers || utterance.SpeakerId is not null
                    ? $"{SpeakerDisplayName(utterance, names, speakerNames)} · {Timestamp(utterance.Start)}"
                    : Timestamp(utterance.Start);
                return $"{heading}\n{Body(utterance)}";
            }));

    /// <param name="note">
    /// A line that survives in the artefact - "only the microphone was recorded" - when the
    /// recording was one-sided.
    /// </param>
    /// <param name="speakers">As for <see cref="PlainText"/>.</param>
    public static string Markdown(
        IEnumerable<MeetingUtterance> utterances,
        string title,
        string subtitle,
        string? note = null,
        IReadOnlyDictionary<MeetingChannel, string>? names = null,
        bool speakers = true,
        IReadOnlyDictionary<string, string>? speakerNames = null)
    {
        List<string> lines = [$"# {title}", string.Empty, subtitle, string.Empty, ProvenanceLine];
        if (note is not null) { lines.AddRange([string.Empty, $"> {note}"]); }
        foreach (MeetingUtterance utterance in Ordered(utterances))
        {
            string heading = speakers || utterance.SpeakerId is not null
                ? $"**{SpeakerDisplayName(utterance, names, speakerNames)}** · {Timestamp(utterance.Start)}"
                : $"**{Timestamp(utterance.Start)}**";
            lines.AddRange([string.Empty, heading, Body(utterance)]);
        }

        return string.Join("\n", lines) + "\n";
    }

    /// <summary>
    /// Structured Markdown for AI coding and writing agents: the recording's metadata, then the
    /// speaker-labelled transcript (upstream <c>agentMarkdown</c>).
    /// </summary>
    /// <remarks>
    /// Upstream also inserts the on-device summary; this port has none, so there is no summary
    /// section.
    /// </remarks>
    public static string AgentMarkdown(
        MeetingRecordingMetadata metadata,
        IEnumerable<MeetingUtterance> utterances,
        IReadOnlyDictionary<MeetingChannel, string>? names = null)
    {
        string date = metadata.StartedAt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        string heading = metadata.Title?.Trim() is { Length: > 0 } title ? title : $"Recording {date}";
        string kind = metadata.CaptureKind == RecordingCaptureKind.Screen ? "Screen recording"
            : metadata.IsImported ? "Imported audio"
            : metadata.IsMeeting ? "Meeting"
            : "Voice note";

        List<MeetingUtterance> ordered = [.. Ordered(utterances)];
        bool speakers = !metadata.IsImported;
        List<string> lines =
        [
            $"# {heading}",
            string.Empty,
            $"- **ID:** `{metadata.Id}`",
            $"- **Date:** {date}",
            $"- **Duration:** {Timestamp(metadata.Duration)}",
            $"- **Type:** {kind}",
        ];
        List<string> labels =
        [
            .. ordered
                .Where(utterance => speakers || utterance.SpeakerId is not null)
                .Select(utterance => SpeakerDisplayName(utterance, names, metadata.SpeakerNames))
                .Distinct(),
        ];
        if (labels.Count > 0)
        {
            lines.Add($"- **Speakers:** {string.Join(", ", labels)}");
        }

        lines.AddRange([string.Empty, "## Transcript"]);
        if (ordered.Count == 0)
        {
            lines.AddRange([string.Empty, "_No transcript available._"]);
        }

        foreach (MeetingUtterance utterance in ordered)
        {
            string line = speakers || utterance.SpeakerId is not null
                ? $"**{SpeakerDisplayName(utterance, names, metadata.SpeakerNames)}** · {Timestamp(utterance.Start)}"
                : $"**{Timestamp(utterance.Start)}**";
            lines.AddRange([string.Empty, line, Body(utterance)]);
        }

        return string.Join("\n", lines) + "\n";
    }

    /// <summary>
    /// Who said this: the diarized speaker's given name, else its ID (<c>"Speaker 2"</c>), else
    /// the channel's name (upstream <c>speakerDisplayName</c>).
    /// </summary>
    public static string SpeakerDisplayName(
        MeetingUtterance utterance,
        IReadOnlyDictionary<MeetingChannel, string>? names = null,
        IReadOnlyDictionary<string, string>? speakerNames = null) =>
        utterance.SpeakerId is { } speakerId
            ? speakerNames is not null && speakerNames.TryGetValue(speakerId, out string? given) ? given : speakerId
            : Name(utterance.Channel, names);

    /// <summary><c>hh:mm:ss</c>, always three fields, so a column of them lines up.</summary>
    public static string Timestamp(double seconds)
    {
        int total = Math.Max(0, (int)Math.Floor(seconds));
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{total / 3_600:00}:{total % 3_600 / 60:00}:{total % 60:00}");
    }

    public static string Name(MeetingChannel channel, IReadOnlyDictionary<MeetingChannel, string>? names = null) =>
        names is not null && names.TryGetValue(channel, out string? name) ? name : DefaultNames[channel];

    private static IOrderedEnumerable<MeetingUtterance> Ordered(IEnumerable<MeetingUtterance> utterances) =>
        utterances.OrderBy(utterance => utterance.Start);

    private static string Body(MeetingUtterance utterance) => utterance.IsFailed ? FailedLine : utterance.Text;
}
