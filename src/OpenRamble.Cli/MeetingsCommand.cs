using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using DictationCore;
using OpenRamble.AppCore;

namespace OpenRamble.Cli;

/// <summary>
/// <c>openramble meetings list|get</c>: the Library's recordings read straight from disk, offline,
/// the app open or closed (upstream <c>apps/macos/OpenRambleCLI/main.swift</c>).
/// </summary>
/// <remarks>
/// Upstream's rows also carry a summary flag and diarized speaker names; this port has neither,
/// so <c>hasSummary</c> is always false and <c>speakerNames</c> always empty, and the text list
/// never shows <c>[summary]</c>. Ids are printed as the folders are named, in lower case; a
/// prefix matches either case.
/// </remarks>
internal static class MeetingsCommand
{
    internal const string Usage = """
        Usage: openramble meetings list [--json] [--limit N]
               openramble meetings get <id|latest> [--format markdown|json|txt]

        Reads local OpenRamble recordings directly from the app's data folder, completely offline.
        """;

    internal const string SupportRootVariable = "OPENRAMBLE_SUPPORT_ROOT";

    internal abstract record Command
    {
        internal sealed record Help : Command;

        internal sealed record List(bool Json, int? Limit) : Command;

        internal sealed record Get(string Query, string Format) : Command;
    }

    /// <summary>The upstream <c>CLIMeetingSummaryRow</c>.</summary>
    private sealed record SummaryRow(
        string Id,
        string? Title,
        DateTimeOffset StartedAt,
        double DurationSeconds,
        bool IsMeeting,
        bool IsImported,
        RecordingCaptureKind CaptureKind,
        bool HasSummary,
        [property: JsonConverter(typeof(VerbatimKeysConverter))] Dictionary<string, string> SpeakerNames);

    /// <summary>The upstream <c>CLIMeetingExport</c>.</summary>
    private sealed record Export(MeetingRecordingMetadata Metadata, List<MeetingUtterance> Utterances);

    /// <param name="arguments">Everything after <c>meetings</c>.</param>
    public static int Run(IReadOnlyList<string> arguments)
    {
        try
        {
            return Run(Parse(arguments));
        }
        catch (CliError error)
        {
            Console.Error.WriteLine(error.Message);
            return error.Code;
        }
    }

    internal static Command Parse(IReadOnlyList<string> arguments)
    {
        if (arguments.Count == 0) { return new Command.Help(); }
        switch (arguments[0])
        {
            case "-h" or "--help" or "help":
                return new Command.Help();
            case "list":
            {
                bool json = false;
                int? limit = null;
                for (int index = 1; index < arguments.Count; index++)
                {
                    switch (arguments[index])
                    {
                        case "--json":
                            json = true;
                            break;
                        case "--limit":
                            index++;
                            limit = index < arguments.Count
                                && int.TryParse(arguments[index], NumberStyles.None, CultureInfo.InvariantCulture, out int parsed)
                                && parsed > 0
                                    ? parsed
                                    : throw new CliError(64, "--limit requires a positive integer");
                            break;
                        case "-h" or "--help":
                            return new Command.Help();
                        default:
                            throw new CliError(64, $"Unknown option for meetings list: {arguments[index]}");
                    }
                }

                return new Command.List(json, limit);
            }

            case "get":
            {
                string? query = null;
                string format = "markdown";
                for (int index = 1; index < arguments.Count; index++)
                {
                    string argument = arguments[index];
                    switch (argument)
                    {
                        case "--format":
                            index++;
                            format = index < arguments.Count && arguments[index].ToLowerInvariant() is "markdown" or "json" or "txt"
                                ? arguments[index].ToLowerInvariant()
                                : throw new CliError(64, "--format must be markdown, json, or txt");
                            break;
                        case "-h" or "--help":
                            return new Command.Help();
                        default:
                            if (argument.StartsWith('-')) { throw new CliError(64, $"Unknown option for meetings get: {argument}"); }
                            if (query is not null) { throw new CliError(64, $"Unexpected extra argument: {argument}"); }
                            query = argument;
                            break;
                    }
                }

                return query is null
                    ? throw new CliError(64, $"Specify a recording ID (or 'latest').\n\n{Usage}")
                    : new Command.Get(query, format);
            }

            default:
                throw new CliError(64, $"Unknown meetings subcommand: {arguments[0]}\n\n{Usage}");
        }
    }

    private static int Run(Command command)
    {
        if (command is Command.Help)
        {
            Console.Out.WriteLine(Usage);
            return 0;
        }

        string root = RecordingsRoot();
        var store = new MeetingStore(root);
        IReadOnlyList<MeetingRecordingMetadata> recordings = store.List();
        switch (command)
        {
            case Command.List(bool json, var limit):
            {
                IEnumerable<MeetingRecordingMetadata> slice = limit is { } count ? recordings.Take(count) : recordings;
                if (json)
                {
                    SummaryRow[] rows =
                    [
                        .. slice.Select(meta => new SummaryRow(
                            meta.Id.ToString(),
                            meta.Title,
                            meta.StartedAt,
                            meta.Duration,
                            meta.IsMeeting,
                            meta.IsImported,
                            meta.CaptureKind,
                            HasSummary: false,
                            meta.SpeakerNames)),
                    ];
                    Console.Out.Write(Encoding.UTF8.GetString(MeetingRecordingCoding.Encode(rows)) + "\n");
                }
                else
                {
                    foreach (MeetingRecordingMetadata meta in slice)
                    {
                        string started = meta.StartedAt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
                        Console.Out.Write($"{meta.Id}\t{started}\t{MeetingTranscriptFormatter.Timestamp(meta.Duration)}\t{meta.Title ?? "(untitled)"}\n");
                    }
                }

                return 0;
            }

            case Command.Get(string query, string format):
            {
                MeetingRecordingMetadata target;
                if (query.Equals("latest", StringComparison.OrdinalIgnoreCase))
                {
                    target = recordings.Count > 0 ? recordings[0] : throw new CliError(66, $"No recordings found in {root}.");
                }
                else
                {
                    MeetingRecordingMetadata[] matches =
                    [
                        .. recordings.Where(meta => meta.Id.ToString().StartsWith(query, StringComparison.OrdinalIgnoreCase)),
                    ];
                    if (matches.Length == 0) { throw new CliError(66, $"No recording matches '{query}'."); }
                    if (matches.Length > 1)
                    {
                        throw new CliError(64, $"Prefix '{query}' matches {matches.Length} recordings; pass more characters.");
                    }

                    target = matches[0];
                }

                List<MeetingUtterance> utterances = store.Transcript(target.Id)?.Utterances ?? [];
                Console.Out.Write(format switch
                {
                    "markdown" => MeetingTranscriptFormatter.AgentMarkdown(target, utterances),
                    "txt" => MeetingTranscriptFormatter.PlainText(
                        utterances,
                        speakers: !target.IsImported,
                        speakerNames: target.SpeakerNames) + "\n",
                    _ => Encoding.UTF8.GetString(MeetingRecordingCoding.Encode(new Export(target, utterances))) + "\n",
                });
                return 0;
            }

            default:
                throw new InvalidOperationException();
        }
    }

    /// <summary>
    /// The app's Recordings folder; <c>OPENRAMBLE_SUPPORT_ROOT</c> stands in for the data root the
    /// app's own folder sits in, as upstream's stands in for Application Support.
    /// </summary>
    private static string RecordingsRoot() =>
        (Environment.GetEnvironmentVariable(SupportRootVariable) is { Length: > 0 } root ? new AppPaths(root) : AppPaths.Standard())
            .Recordings();
}
