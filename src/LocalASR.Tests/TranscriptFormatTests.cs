using System.Text;
using System.Text.Json;
using DictationCore;

namespace LocalASR.Tests;

public sealed class TranscriptFormatTests : IDisposable
{
    private readonly string folder;

    private static readonly FileTranscript Transcript = new(
        "Привет, world!",
        [
            new ASRResult.Word("Привет,", TimeSpan.FromSeconds(59.9), TimeSpan.FromSeconds(60.1)),
            new ASRResult.Word("world!", TimeSpan.FromSeconds(60.2), TimeSpan.FromSeconds(60.5)),
        ],
        TimeSpan.FromSeconds(61),
        TimeSpan.FromSeconds(0.1));

    public TranscriptFormatTests()
    {
        folder = Path.Combine(Path.GetTempPath(), $"format-{Guid.NewGuid():D}");
        Directory.CreateDirectory(folder);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static string Text(TranscriptFormat format, FileTranscript transcript) =>
        Encoding.UTF8.GetString(format.Render(transcript));

    /// <summary>Upstream 0.47 <c>--diarize</c>: every format names who speaks, and a cue holds one speaker.</summary>
    [Fact]
    public void DiarizedTurnsLabelEveryFormat()
    {
        var transcript = new FileTranscript(
            "Hi there. Hello back.",
            [
                new ASRResult.Word("Hi", TimeSpan.FromSeconds(0), TimeSpan.FromSeconds(0.5)),
                new ASRResult.Word("there.", TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(1)),
                new ASRResult.Word("Hello", TimeSpan.FromSeconds(1.2), TimeSpan.FromSeconds(1.6)),
                new ASRResult.Word("back.", TimeSpan.FromSeconds(1.6), TimeSpan.FromSeconds(2)),
            ],
            TimeSpan.FromSeconds(3),
            TimeSpan.FromSeconds(0.1));
        SpeakerTurn[] turns = [new(0, 1.1, 0), new(1.1, 2, 1)];
        string Render(TranscriptFormat format) => Encoding.UTF8.GetString(format.Render(transcript, turns));

        Assert.Equal("Speaker 1: Hi there.\nSpeaker 2: Hello back.\n", Render(TranscriptFormat.Txt));
        Assert.Equal(
            "1\n00:00:00,000 --> 00:00:01,000\nSpeaker 1: Hi there.\n\n2\n00:00:01,200 --> 00:00:02,000\nSpeaker 2: Hello back.\n\n",
            Render(TranscriptFormat.Srt));

        using JsonDocument json = JsonDocument.Parse(Render(TranscriptFormat.Json));
        Assert.Equal(
            ["Speaker 1", "Speaker 1", "Speaker 2", "Speaker 2"],
            json.RootElement.GetProperty("words").EnumerateArray().Select(word => word.GetProperty("speaker").GetString()));
        JsonElement segment = json.RootElement.GetProperty("segments")[1];
        Assert.Equal("Speaker 2", segment.GetProperty("speaker").GetString());
        Assert.Equal(1.1, segment.GetProperty("start").GetDouble());

        // No turns: exactly the output before diarization existed.
        Assert.Equal("Hi there. Hello back.\n", Encoding.UTF8.GetString(TranscriptFormat.Txt.Render(transcript, [])));
        Assert.False(JsonDocument.Parse(TranscriptFormat.Json.Render(transcript)).RootElement.TryGetProperty("segments", out _));
    }

    /// <summary>Upstream 0.47: a speaker a saved voiceprint matched goes by its name, the others by their ID.</summary>
    [Fact]
    public void MatchedSpeakersGoByTheirNameInEveryFormat()
    {
        var transcript = new FileTranscript(
            "Hi there. Hello back.",
            [
                new ASRResult.Word("Hi", TimeSpan.FromSeconds(0), TimeSpan.FromSeconds(0.5)),
                new ASRResult.Word("there.", TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(1)),
                new ASRResult.Word("Hello", TimeSpan.FromSeconds(1.2), TimeSpan.FromSeconds(1.6)),
                new ASRResult.Word("back.", TimeSpan.FromSeconds(1.6), TimeSpan.FromSeconds(2)),
            ],
            TimeSpan.FromSeconds(3),
            TimeSpan.FromSeconds(0.1));
        SpeakerTurn[] turns = [new(0, 1.1, 0), new(1.1, 2, 1)];
        var names = new Dictionary<string, string> { ["Speaker 2"] = "Анна" };
        string Render(TranscriptFormat format) => Encoding.UTF8.GetString(format.Render(transcript, turns, names));

        Assert.Equal("Speaker 1: Hi there.\nАнна: Hello back.\n", Render(TranscriptFormat.Txt));
        Assert.Equal(
            "1\n00:00:00,000 --> 00:00:01,000\nSpeaker 1: Hi there.\n\n2\n00:00:01,200 --> 00:00:02,000\nАнна: Hello back.\n\n",
            Render(TranscriptFormat.Srt));
        Assert.Equal(
            "WEBVTT\n\n00:00:00.000 --> 00:00:01.000\nSpeaker 1: Hi there.\n\n00:00:01.200 --> 00:00:02.000\nАнна: Hello back.\n\n",
            Render(TranscriptFormat.Vtt));

        using JsonDocument json = JsonDocument.Parse(Render(TranscriptFormat.Json));
        Assert.Equal(
            ["Speaker 1", "Speaker 1", "Анна", "Анна"],
            json.RootElement.GetProperty("words").EnumerateArray().Select(word => word.GetProperty("speaker").GetString()));
        Assert.Equal(
            ["Speaker 1", "Анна"],
            json.RootElement.GetProperty("segments").EnumerateArray().Select(segment => segment.GetProperty("speaker").GetString()));
    }

    [Fact]
    public void SubtitleTimeCarriesAcrossMinutesAndPreservesUnicode()
    {
        Assert.Equal("1\n00:00:59,900 --> 00:01:00,500\nПривет, world!\n\n", Text(TranscriptFormat.Srt, Transcript));
        Assert.Equal("WEBVTT\n\n00:00:59.900 --> 00:01:00.500\nПривет, world!\n\n", Text(TranscriptFormat.Vtt, Transcript));
    }

    [Fact]
    public void JSONKeepsOriginalFileWordTimes()
    {
        using JsonDocument json = JsonDocument.Parse(TranscriptFormat.Json.Render(Transcript));
        Assert.Equal(Transcript.Text, json.RootElement.GetProperty("text").GetString());
        JsonElement words = json.RootElement.GetProperty("words");
        Assert.Equal(60.2, words[1].GetProperty("start").GetDouble());
        Assert.Equal("world!", words[1].GetProperty("text").GetString());
    }

    /// <summary>
    /// Port addition: the keys, their order and the values Foundation writes - schema version 1,
    /// whole seconds without a decimal point, text as is, a newline at the end.
    /// </summary>
    [Fact]
    public void JSONHasTheSortedKeysAndPlainTextOfTheOriginal()
    {
        string text = Text(TranscriptFormat.Json, Transcript);
        Assert.EndsWith("}\n", text);
        Assert.Contains("\"duration\": 61,", text);
        Assert.Contains("\"schemaVersion\": 1,", text);
        Assert.Contains("\"text\": \"Привет, world!\"", text);
        Assert.True(text.IndexOf("\"duration\"", StringComparison.Ordinal) < text.IndexOf("\"words\"", StringComparison.Ordinal));
        Assert.Contains("\"end\": 60.1,", text);
        Assert.DoesNotContain("confidence", text);
    }

    [Fact]
    public void TextIsTheTranscriptAndANewline()
    {
        Assert.Equal("Привет, world!\n", Text(TranscriptFormat.Txt, Transcript));
    }

    [Fact]
    public void ExistingOutputIsPreservedAndNoTemporaryFileRemains()
    {
        string output = Path.Combine(folder, "text.txt");
        File.WriteAllText(output, "original");
        Assert.ThrowsAny<IOException>(() => TranscriptFormat.Txt.Write(Transcript, output));
        Assert.Equal("original", File.ReadAllText(output));
        Assert.Equal(["text.txt"], Directory.GetFiles(folder).Select(Path.GetFileName));
        string fresh = Path.Combine(folder, "fresh.json");
        TranscriptFormat.Json.Write(Transcript, fresh);
        Assert.Equal(TranscriptFormat.Json.Render(Transcript), File.ReadAllBytes(fresh));
        if (!OperatingSystem.IsWindows())
        {
            // "Only you can read what it writes."
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(fresh));
        }
    }

    [Fact]
    public void SilenceHasNoInventedSubtitleCue()
    {
        var silence = new FileTranscript("", [], TimeSpan.FromSeconds(10), TimeSpan.Zero);
        Assert.Empty(TranscriptFormat.Srt.Render(silence));
        Assert.Equal("WEBVTT\n\n", Text(TranscriptFormat.Vtt, silence));
    }

    [Fact]
    public void MillisecondQuantizationNeverRunsPastTheSourceEnd()
    {
        var tail = new FileTranscript(
            "конец",
            [new ASRResult.Word("конец", TimeSpan.FromSeconds(0.9), TimeSpan.FromSeconds(1.0009))],
            TimeSpan.FromSeconds(1.0009),
            TimeSpan.Zero);
        Assert.Contains("--> 00:00:01,000", Text(TranscriptFormat.Srt, tail));
    }

    [Fact]
    public void FormatNamesAreTheCommandLineSpellings()
    {
        Assert.Equal(TranscriptFormat.Srt, TranscriptFormats.Parse("srt"));
        Assert.Null(TranscriptFormats.Parse("SRT"));
        Assert.Null(TranscriptFormats.Parse("text"));
        Assert.Equal(["txt", "json", "srt", "vtt"], Enum.GetValues<TranscriptFormat>().Select(format => format.Name));
    }
}
