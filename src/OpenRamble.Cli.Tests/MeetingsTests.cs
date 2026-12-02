using System.Text.Json;
using DictationCore;
using OpenRamble.AppCore;

namespace OpenRamble.Cli.Tests;

/// <summary>
/// <c>openramble meetings</c> over a Library written into a temporary data folder, through
/// <c>OPENRAMBLE_SUPPORT_ROOT</c> - never the person's own recordings.
/// </summary>
[Collection(nameof(ConsoleCollection))]
public sealed class MeetingsTests : IDisposable
{
    private static readonly Guid Older = Guid.Parse("11111111-aaaa-4aaa-8aaa-000000000001");
    private static readonly Guid Newer = Guid.Parse("11111111-bbbb-4bbb-8bbb-000000000002");

    private readonly string root = Directory.CreateTempSubdirectory("openramble-meetings-").FullName;
    private readonly string? supportRoot = Environment.GetEnvironmentVariable(MeetingsCommand.SupportRootVariable);
    private readonly TextWriter output = Console.Out;
    private readonly TextWriter error = Console.Error;
    private readonly StringWriter stdout = new();
    private readonly StringWriter stderr = new();
    private readonly MeetingStore store;

    public MeetingsTests()
    {
        Environment.SetEnvironmentVariable(MeetingsCommand.SupportRootVariable, root);
        store = new MeetingStore(new AppPaths(root).Recordings());
        Console.SetOut(stdout);
        Console.SetError(stderr);
    }

    public void Dispose()
    {
        Console.SetOut(output);
        Console.SetError(error);
        Environment.SetEnvironmentVariable(MeetingsCommand.SupportRootVariable, supportRoot);
        Directory.Delete(root, recursive: true);
    }

    private void WriteLibrary()
    {
        store.Write(MeetingRecordingMetadata.Create(
            DateTimeOffset.FromUnixTimeSeconds(1_760_000_000),
            new SystemAudioSummary(wasRequested: true),
            id: Older,
            duration: 125,
            title: "Architecture Sync"));
        store.Write(
            new MeetingTranscript(
            [
                new MeetingUtterance(MeetingChannel.System, 5, 9, "Agreed."),
                new MeetingUtterance(MeetingChannel.Microphone, 1, 4, "Let's keep it offline."),
            ]),
            Older);
        store.Write(MeetingRecordingMetadata.Create(
            DateTimeOffset.FromUnixTimeSeconds(1_760_100_000),
            new SystemAudioSummary(),
            id: Newer,
            duration: 61));
    }

    [Fact]
    public void ListPrintsOneLinePerRecordingNewestFirst()
    {
        WriteLibrary();

        Assert.Equal(0, CommandLineTool.Run(["meetings", "list"]));
        Assert.Equal(
            $"{Newer}\t2025-10-10T12:40:00Z\t00:01:01\t(untitled)\n"
            + $"{Older}\t2025-10-09T08:53:20Z\t00:02:05\tArchitecture Sync\n",
            stdout.ToString());
        Assert.Empty(stderr.ToString());
    }

    [Fact]
    public void ListAsJsonHasUpstreamsRowShapeAndHonoursTheLimit()
    {
        WriteLibrary();

        Assert.Equal(0, CommandLineTool.Run(["meetings", "list", "--json", "--limit", "1"]));
        JsonElement row = Assert.Single(JsonDocument.Parse(stdout.ToString()).RootElement.EnumerateArray());
        Assert.Equal(Newer.ToString(), row.GetProperty("id").GetString());
        Assert.Equal("2025-10-10T12:40:00Z", row.GetProperty("startedAt").GetString());
        Assert.Equal(61, row.GetProperty("durationSeconds").GetDouble());
        Assert.False(row.GetProperty("isMeeting").GetBoolean());
        Assert.False(row.GetProperty("isImported").GetBoolean());
        Assert.Equal("audio", row.GetProperty("captureKind").GetString());
        Assert.False(row.GetProperty("hasSummary").GetBoolean());
        Assert.Empty(row.GetProperty("speakerNames").EnumerateObject());
    }

    [Fact]
    public void GetPrintsAgentMarkdownByDefaultForAPrefixInEitherCase()
    {
        WriteLibrary();

        Assert.Equal(0, CommandLineTool.Run(["meetings", "get", "11111111-AAAA"]));
        Assert.Equal(
            MeetingTranscriptFormatter.AgentMarkdown(store.Metadata(Older)!, store.Transcript(Older)!.Utterances),
            stdout.ToString());
        Assert.Contains("**You** · 00:00:01\nLet's keep it offline.", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void GetLatestAsTextAndAsJson()
    {
        WriteLibrary();

        Assert.Equal(0, CommandLineTool.Run(["meetings", "get", "latest", "--format", "txt"]));
        Assert.Equal("\n", stdout.ToString());

        stdout.GetStringBuilder().Clear();
        Assert.Equal(0, CommandLineTool.Run(["meetings", "get", Older.ToString(), "--format", "JSON"]));
        JsonElement export = JsonDocument.Parse(stdout.ToString()).RootElement;
        Assert.Equal(Older.ToString(), export.GetProperty("metadata").GetProperty("id").GetString());
        Assert.Equal(2, export.GetProperty("utterances").GetArrayLength());
    }

    [Theory]
    [InlineData(66, "No recording matches 'ffff'.", "get", "ffff")]
    [InlineData(64, "Prefix '11111111' matches 2 recordings; pass more characters.", "get", "11111111")]
    [InlineData(64, "--format must be markdown, json, or txt", "get", "latest", "--format", "srt")]
    [InlineData(64, "Unexpected extra argument: b", "get", "a", "b")]
    [InlineData(64, "Unknown option for meetings get: --json", "get", "a", "--json")]
    [InlineData(64, "--limit requires a positive integer", "list", "--limit", "0")]
    [InlineData(64, "Unknown option for meetings list: --format", "list", "--format")]
    public void ErrorsGoToStandardErrorWithUpstreamsCodes(int code, string message, params string[] arguments)
    {
        WriteLibrary();

        Assert.Equal(code, CommandLineTool.Run(["meetings", .. arguments]));
        Assert.Equal(message, stderr.ToString().Trim());
        Assert.Empty(stdout.ToString());
    }

    [Fact]
    public void LatestOfAnEmptyLibraryIs66()
    {
        Assert.Equal(66, CommandLineTool.Run(["meetings", "get", "latest"]));
        Assert.StartsWith("No recordings found in ", stderr.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData]
    [InlineData("help")]
    [InlineData("list", "--help")]
    public void HelpPrintsTheMeetingsUsage(params string[] arguments)
    {
        Assert.Equal(0, CommandLineTool.Run(["meetings", .. arguments]));
        Assert.Equal(MeetingsCommand.Usage + "\n", stdout.ToString().ReplaceLineEndings("\n"));
    }

    [Fact]
    public void AnUnknownSubcommandIs64WithTheUsage()
    {
        Assert.Equal(64, CommandLineTool.Run(["meetings", "delete"]));
        Assert.StartsWith("Unknown meetings subcommand: delete", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains(MeetingsCommand.Usage, stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void TheToolsHelpNamesTheMeetingsVerbs()
    {
        Assert.Contains("openramble meetings list [--json] [--limit N]", CommandLineTool.Usage, StringComparison.Ordinal);
        Assert.Contains("openramble meetings get <id|latest> [--format markdown|json|txt]", CommandLineTool.Usage, StringComparison.Ordinal);
    }
}
