using System.Text;
using System.Text.Json;
using DictationCore;

namespace DictationCore.Tests;

/// <summary>
/// <c>meta.json</c> and <c>transcript.json</c> have to read back what was written, and - the part
/// that has bitten this project before - read back older files after fields are added.
/// </summary>
public sealed class MeetingRecordingCodableTests
{
    private static MeetingRecordingMetadata Sample() => MeetingRecordingMetadata.Create(
        id: Guid.Parse("6F9619FF-8B86-D011-B42D-00C04FC964FF"),
        startedAt: DateTimeOffset.FromUnixTimeSeconds(1_756_900_000),
        duration: 1234.5,
        title: "Weekly sync",
        microphoneDeviceName: "MacBook Pro Microphone",
        systemAudio: new SystemAudioSummary(
            wasRequested: true,
            everDeliveredBuffers: true,
            everDeliveredAudio: true,
            outputTransport: "built-in"),
        pauses: [new MeetingInterval(10, 20)],
        gaps: [new MeetingGap(MeetingChannel.System, 30, 31, MeetingGap.GapReason.SystemAudioRouteChange)],
        endReason: MeetingEndReason.StoppedByUser,
        transcriptionState: MeetingTranscriptionState.Complete,
        captureKind: RecordingCaptureKind.Screen,
        videoFileName: "video.mp4",
        screenOptions: new ScreenRecordingOptions
        {
            DisplayId = 42,
            CameraEnabled = true,
            MicrophoneEnabled = true,
            SystemAudioEnabled = true,
            BubbleScale = 0.24,
            BubblePosition = new NormalizedPoint(0.8, 0.1),
        },
        displayName: "Built-in Retina Display");

    private static T Decode<T>(string json) => MeetingRecordingCoding.Decode<T>(Encoding.UTF8.GetBytes(json));

    [Fact]
    public void MetadataRoundTrips()
    {
        MeetingRecordingMetadata original = Sample();
        byte[] data = MeetingRecordingCoding.Encode(original);
        MeetingRecordingMetadata decoded = MeetingRecordingCoding.Decode<MeetingRecordingMetadata>(data);
        Assert.Equal(original, decoded);
    }

    [Fact]
    public void DatesAreWrittenAsIso8601ForAPersonToRead()
    {
        string text = Encoding.UTF8.GetString(MeetingRecordingCoding.Encode(Sample()));
        Assert.Contains("\"startedAt\": \"2025-09-03T11:46:40Z\"", text, StringComparison.Ordinal);
    }

    [Fact]
    public void AMinimalFileFromAnEarlierVersionStillLoads()
    {
        MeetingRecordingMetadata decoded = Decode<MeetingRecordingMetadata>(
            """{"id":"6F9619FF-8B86-D011-B42D-00C04FC964FF","startedAt":"2025-09-03T11:46:40Z"}""");
        Assert.Equal(0, decoded.Duration);
        Assert.Null(decoded.Title);
        Assert.Equal(16_000, decoded.SampleRate);
        Assert.Equal([MeetingChannel.Microphone, MeetingChannel.System], decoded.ChannelLayout);
        Assert.False(decoded.SystemAudio.WasRequested);
        Assert.Null(decoded.MicrophoneEverDeliveredAudio);
        Assert.Equal(RecordingCaptureKind.Audio, decoded.CaptureKind);
        Assert.Null(decoded.VideoFileName);
        Assert.Null(decoded.ScreenOptions);
        Assert.Null(decoded.DisplayName);
        Assert.Empty(decoded.Pauses);
        Assert.Empty(decoded.Gaps);
        Assert.Null(decoded.EndReason);
        Assert.Equal(MeetingTranscriptionState.None, decoded.TranscriptionState);
        Assert.False(decoded.IsMeeting);
        Assert.Null(decoded.ImportLanguage);
        // Every recording made before files could be imported was recorded here.
        Assert.False(decoded.IsImported);
    }

    /// <summary>
    /// An imported file says so on disk, and says which model reads it, so an import a quit
    /// interrupted is taken up again the same way.
    /// </summary>
    [Fact]
    public void AnImportedRecordingRemembersItsLanguage()
    {
        MeetingRecordingMetadata imported = Sample();
        imported.ImportLanguage = RecordingImportLanguage.Hebrew;
        MeetingRecordingMetadata decoded =
            MeetingRecordingCoding.Decode<MeetingRecordingMetadata>(MeetingRecordingCoding.Encode(imported));
        Assert.Equal(RecordingImportLanguage.Hebrew, decoded.ImportLanguage);
        Assert.True(decoded.IsImported);

        // A language a later version adds must not cost the recording.
        MeetingRecordingMetadata fromLater = Decode<MeetingRecordingMetadata>(
            """{"id":"6F9619FF-8B86-D011-B42D-00C04FC964FF","startedAt":"2025-09-03T11:46:40Z","importLanguage":"yiddish"}""");
        Assert.Equal(RecordingImportLanguage.Automatic, fromLater.ImportLanguage);
        Assert.True(fromLater.IsImported);
    }

    /// <summary>Swift's <c>decodeIfPresent</c> reads an explicit <c>null</c> as absent: the default.</summary>
    [Fact]
    public void AnExplicitNullReadsAsTheDefault()
    {
        MeetingRecordingMetadata decoded = Decode<MeetingRecordingMetadata>(
            """{"id":"6F9619FF-8B86-D011-B42D-00C04FC964FF","startedAt":"2025-09-03T11:46:40Z","channelLayout":null,"systemAudio":null,"pauses":null,"gaps":null}""");
        Assert.Equal([MeetingChannel.Microphone, MeetingChannel.System], decoded.ChannelLayout);
        Assert.NotNull(decoded.SystemAudio);
        Assert.False(decoded.IsMeeting);
        Assert.Empty(decoded.Pauses);
        Assert.Empty(decoded.Gaps);

        MeetingTranscript transcript = Decode<MeetingTranscript>("""{"utterances":null,"decodedFrames":null}""");
        Assert.Empty(transcript.Utterances);
        Assert.Empty(transcript.DecodedFrames);

        MeetingTranscript withNullText = Decode<MeetingTranscript>(
            """{"utterances":[{"id":"6F9619FF-8B86-D011-B42D-00C04FC964FF","channel":"microphone","start":0,"end":1,"text":null}]}""");
        Assert.Equal(string.Empty, withNullText.Utterances[0].Text);
    }

    [Fact]
    public void AnUnknownFieldFromALaterVersionIsIgnored()
    {
        MeetingRecordingMetadata decoded = Decode<MeetingRecordingMetadata>(
            """{"id":"6F9619FF-8B86-D011-B42D-00C04FC964FF","startedAt":"2025-09-03T11:46:40Z","futureField":42}""");
        Assert.Equal(Guid.Parse("6F9619FF-8B86-D011-B42D-00C04FC964FF"), decoded.Id);
    }

    [Fact]
    public void TranscriptRoundTripsIncludingThePerChannelResumptionPoint()
    {
        var original = new MeetingTranscript(
            utterances:
            [
                new MeetingUtterance(MeetingChannel.Microphone, 0.5, 4.2, "Right, can everyone hear me?"),
                new MeetingUtterance(MeetingChannel.System, 4.9, 6.0, string.Empty, isFailed: true),
            ],
            decodedFrames: new Dictionary<MeetingChannel, int>
            {
                [MeetingChannel.Microphone] = 67_200,
                [MeetingChannel.System] = 96_000,
            });
        byte[] data = MeetingRecordingCoding.Encode(original);
        Assert.Equal(original, MeetingRecordingCoding.Decode<MeetingTranscript>(data));
    }

    [Fact]
    public void AnEmptyTranscriptFileLoadsAsEmpty()
    {
        MeetingTranscript decoded = Decode<MeetingTranscript>("{}");
        Assert.Empty(decoded.Utterances);
        Assert.Empty(decoded.DecodedFrames);
    }

    /// <summary>Not upstream: a transcript.json as the macOS app writes it reads back here.</summary>
    [Fact]
    public void AnUpstreamTranscriptFileReadsItsResumptionPoint()
    {
        MeetingTranscript decoded = Decode<MeetingTranscript>(
            """{"schemaVersion":1,"utterances":[],"decodedFrames":["microphone",67200,"system",96000]}""");
        Assert.Equal(67_200, decoded.DecodedFrames[MeetingChannel.Microphone]);
        Assert.Equal(96_000, decoded.DecodedFrames[MeetingChannel.System]);
    }

    /// <summary>Not upstream: pins the on-disk spelling the spec names (channel keys, enum values).</summary>
    [Fact]
    public void ChannelsAndStatesAreSpelledAsUpstreamWritesThem()
    {
        var transcript = new MeetingTranscript(decodedFrames: new Dictionary<MeetingChannel, int> { [MeetingChannel.System] = 1 });
        string text = Encoding.UTF8.GetString(MeetingRecordingCoding.Encode(transcript));
        using (JsonDocument document = JsonDocument.Parse(text))
        {
            // Swift encodes [MeetingChannel: Int] as a flat key/value array.
            Assert.Equal("[\"system\",1]", document.RootElement.GetProperty("decodedFrames").GetRawText().Replace(" ", "").Replace("\n", ""));
        }

        MeetingRecordingMetadata waiting = Sample();
        waiting.TranscriptionState = MeetingTranscriptionState.WaitingForModel;
        string meta = Encoding.UTF8.GetString(MeetingRecordingCoding.Encode(waiting));
        Assert.Contains("\"transcriptionState\": \"waitingForModel\"", meta, StringComparison.Ordinal);
        Assert.Contains("\"displayID\": 42", meta, StringComparison.Ordinal);
        Assert.DoesNotContain("isImported", meta, StringComparison.Ordinal);
    }

    /// <summary>
    /// Speaker labels as upstream 0.47 writes them: <c>speakerID</c> on an utterance, the names
    /// in <c>speakerNames</c> with their keys as they are. Older files have neither, and an
    /// utterance nobody diarized writes no <c>speakerID</c> at all.
    /// </summary>
    [Fact]
    public void SpeakerLabelsAndNamesRoundTripAndOlderFilesHaveNone()
    {
        MeetingRecordingMetadata named = Sample();
        named.SpeakerNames = new Dictionary<string, string> { ["Speaker 1"] = "Anna" };
        string meta = Encoding.UTF8.GetString(MeetingRecordingCoding.Encode(named));
        Assert.Contains("\"Speaker 1\": \"Anna\"", meta, StringComparison.Ordinal);
        Assert.Equal(named, MeetingRecordingCoding.Decode<MeetingRecordingMetadata>(Encoding.UTF8.GetBytes(meta)));
        Assert.NotEqual(Sample(), named);

        var transcript = new MeetingTranscript(
        [
            new MeetingUtterance(MeetingChannel.Microphone, 0, 1, "Hi."),
            new MeetingUtterance(MeetingChannel.System, 1, 2, "Hello.", speakerId: "Speaker 2"),
        ]);
        string text = Encoding.UTF8.GetString(MeetingRecordingCoding.Encode(transcript));
        Assert.Equal(1, text.Split("\"speakerID\"").Length - 1);
        Assert.Contains("\"speakerID\": \"Speaker 2\"", text, StringComparison.Ordinal);
        Assert.Equal(transcript, MeetingRecordingCoding.Decode<MeetingTranscript>(Encoding.UTF8.GetBytes(text)));

        MeetingRecordingMetadata old = Decode<MeetingRecordingMetadata>(
            """{"id":"6F9619FF-8B86-D011-B42D-00C04FC964FF","startedAt":"2025-09-03T11:46:40Z","speakerNames":null}""");
        Assert.Empty(old.SpeakerNames);
        Assert.Empty(Decode<MeetingRecordingMetadata>(
            """{"id":"6F9619FF-8B86-D011-B42D-00C04FC964FF","startedAt":"2025-09-03T11:46:40Z"}""").SpeakerNames);
        MeetingTranscript oldTranscript = Decode<MeetingTranscript>(
            """{"utterances":[{"id":"6F9619FF-8B86-D011-B42D-00C04FC964FF","channel":"system","start":0,"end":1,"text":"Hi."}]}""");
        Assert.Null(oldTranscript.Utterances[0].SpeakerId);
    }

    /// <summary>
    /// Speaker voices as upstream 0.47 writes them: <c>speakerEmbeddings</c>, keyed by speaker ID
    /// as it is. Older files have none.
    /// </summary>
    [Fact]
    public void SpeakerEmbeddingsRoundTripWithTheirKeysAsTheyAre()
    {
        MeetingRecordingMetadata heard = Sample();
        heard.SpeakerEmbeddings = new Dictionary<string, float[]> { ["Speaker 1"] = [0.6f, -0.8f] };
        string meta = Encoding.UTF8.GetString(MeetingRecordingCoding.Encode(heard));
        Assert.Contains("\"speakerEmbeddings\"", meta, StringComparison.Ordinal);
        Assert.Contains("\"Speaker 1\"", meta, StringComparison.Ordinal);
        MeetingRecordingMetadata decoded = MeetingRecordingCoding.Decode<MeetingRecordingMetadata>(Encoding.UTF8.GetBytes(meta));
        Assert.Equal(heard, decoded);
        Assert.Equal([0.6f, -0.8f], decoded.SpeakerEmbeddings["Speaker 1"]);
        Assert.NotEqual(Sample(), heard);

        Assert.Empty(Decode<MeetingRecordingMetadata>(
            """{"id":"6F9619FF-8B86-D011-B42D-00C04FC964FF","startedAt":"2025-09-03T11:46:40Z","speakerEmbeddings":null}""").SpeakerEmbeddings);
        Assert.Empty(Decode<MeetingRecordingMetadata>(
            """{"id":"6F9619FF-8B86-D011-B42D-00C04FC964FF","startedAt":"2025-09-03T11:46:40Z"}""").SpeakerEmbeddings);
    }

    /// <summary>
    /// The model that made the voices round-trips; voices from another model, or from a file
    /// that names none (the old WeSpeaker ones), are as good as none.
    /// </summary>
    [Fact]
    public void SpeakerEmbeddingsCountOnlyForTheModelThatMadeThem()
    {
        MeetingRecordingMetadata heard = Sample();
        heard.SpeakerEmbeddings = new Dictionary<string, float[]> { ["Speaker 1"] = [0.6f, -0.8f] };
        heard.SpeakerEmbeddingModel = "campplus";
        MeetingRecordingMetadata decoded = MeetingRecordingCoding.Decode<MeetingRecordingMetadata>(MeetingRecordingCoding.Encode(heard));
        Assert.Equal(heard, decoded);
        Assert.Equal("campplus", decoded.SpeakerEmbeddingModel);
        Assert.Equal([0.6f, -0.8f], decoded.SpeakerEmbedding("Speaker 1", "campplus")!);
        Assert.Null(decoded.SpeakerEmbedding("Speaker 2", "campplus"));
        Assert.Null(decoded.SpeakerEmbedding("Speaker 1", "another"));

        MeetingRecordingMetadata old = Decode<MeetingRecordingMetadata>(
            """{"id":"6F9619FF-8B86-D011-B42D-00C04FC964FF","startedAt":"2025-09-03T11:46:40Z","speakerEmbeddings":{"Speaker 1":[0.6,-0.8]}}""");
        Assert.Null(old.SpeakerEmbeddingModel);
        Assert.Null(old.SpeakerEmbedding("Speaker 1", "campplus"));
    }

    /// <summary>Upstream throws on a missing id; so does this, and the store skips the file.</summary>
    [Fact]
    public void AFileWithoutAnIdIsRejected()
    {
        Assert.ThrowsAny<JsonException>(() => Decode<MeetingRecordingMetadata>("""{"startedAt":"2025-09-03T11:46:40Z"}"""));
    }
}
