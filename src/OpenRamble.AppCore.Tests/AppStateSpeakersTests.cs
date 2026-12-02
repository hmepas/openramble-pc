using DictationCore;
using DictationCore.Audio;
using LocalASR;

namespace OpenRamble.AppCore.Tests;

/// <summary>
/// Speaker identification wired into the Library: after a meeting's transcript is done, the other
/// side is diarized and labelled while the microphone stays "You"; a failure changes nothing.
/// The diarizer is a fake that answers with fixed turns.
/// </summary>
[Collection(DiagnosticLogCollection.Name)]
public sealed class AppStateSpeakersTests : IDisposable
{
    private readonly AppHarness harness = new();
    private readonly List<float[]> diarized = [];

    public AppStateSpeakersTests()
    {
        harness.MeetingCapture.Frames = 96_000;
        harness.MeetingCapture.SystemHealth = new MeetingCapture.ChannelHealth(true, true);
        harness.MeetingCapture.MicrophoneHealth = new MeetingCapture.ChannelHealth(true, true);
    }

    public void Dispose() => harness.Dispose();

    private static Task WaitFor(string what, Func<bool> condition, int timeoutMilliseconds = 10_000) =>
        TestWait.For(what, condition, timeoutMilliseconds);

    /// <summary>Two speakers on the other side: 1-3.5 s and 3.5-6 s.</summary>
    private void DiarizeIntoTwo() =>
        harness.DiarizeSpeakers = (samples, _) =>
        {
            lock (diarized) { diarized.Add(samples); }
            return Task.FromResult<IReadOnlyList<SpeakerTurn>>([new(1, 3.5, 0), new(3.5, 6, 1)]);
        };

    private async Task<AppState> ReadyState(bool identifiesSpeakers = true)
    {
        harness.InstallModelMarker();
        harness.InstallSpeakerModelMarker();
        AppState state = harness.MakeState();
        await state.RefreshModelState();
        Assert.True(state.SpeakerModelState.IsReady);
        state.IdentifiesSpeakers = identifiesSpeakers;
        return state;
    }

    /// <summary>A meeting: the microphone at 0-1 s, the other side at 1-3 s and 4.5-6 s.</summary>
    /// <param name="compacts">
    /// <c>false</c>: the compression fails and the two-channel WAV stays, readable by a later run.
    /// </param>
    private async Task<Guid> RecordMeeting(AppState state, bool compacts = true)
    {
        await state.StartRecording(includeSystemAudio: true);
        Guid id = state.LiveRecordingId!.Value;
        harness.MeetingCapture.OnSegment!(new MeetingSegmentRef(MeetingChannel.Microphone, 0, 16_000));
        harness.MeetingCapture.OnSegment!(new MeetingSegmentRef(MeetingChannel.System, 16_000, 32_000));
        // Past the assembler's 1.2 s gap: a paragraph of its own.
        harness.MeetingCapture.OnSegment!(new MeetingSegmentRef(MeetingChannel.System, 72_000, 24_000));
        await WaitFor("three pieces", () => harness.ImportEngine.DecodedSamples.Count == 3);
        await state.StopRecording();
        if (!compacts)
        {
            await WaitFor(
                "the labels",
                () => state.Transcript(id).Any(utterance => utterance.SpeakerId is not null) && state.IdentifyingSpeakersRecordingId is null);
            return id;
        }

        await WaitFor(
            "the compact archive",
            () => Path.GetFileName(state.RecordingAudioPath(id)) == MeetingStore.CompressedAudioFileName);
        return id;
    }

    [Fact]
    public async Task AMeetingsOtherSideIsSplitIntoSpeakersAndTheMicrophoneStaysYou()
    {
        DiarizeIntoTwo();
        AppState state = await ReadyState();

        Guid id = await RecordMeeting(state);

        // Diarized from the two-channel WAV before compaction: the other side alone, which the
        // fake capture leaves silent while the microphone carries 0.2.
        float[] samples = Assert.Single(diarized);
        Assert.Equal(96_000, samples.Length);
        Assert.All(samples, sample => Assert.Equal(0f, sample));

        MeetingTranscript onDisk = new MeetingStore(harness.Paths.Recordings()).Transcript(id)!;
        Assert.All(
            onDisk.Utterances.Where(utterance => utterance.Channel == MeetingChannel.Microphone),
            utterance => Assert.Null(utterance.SpeakerId));
        Assert.Equal(
            ["Speaker 1", "Speaker 2"],
            onDisk.Utterances.Where(utterance => utterance.Channel == MeetingChannel.System).Select(utterance => utterance.SpeakerId));
        Assert.Equal(onDisk.Utterances, state.Transcript(id));
        Assert.Empty(state.Recordings.Single().SpeakerNames);
        Assert.Null(state.IdentifyingSpeakersRecordingId);

        state.CopyTranscript(id);
        string copied = Assert.Single(harness.Clipboard.Copied);
        Assert.Contains("You · 00:00:00", copied, StringComparison.Ordinal);
        Assert.Contains("Speaker 1 · 00:00:01", copied, StringComparison.Ordinal);
        Assert.Contains("Speaker 2 · 00:00:04", copied, StringComparison.Ordinal);
        Assert.DoesNotContain("Others", copied, StringComparison.Ordinal);

        state.CopyForAgent(id);
        Assert.Contains("- **Speakers:** You, Speaker 1, Speaker 2", harness.Clipboard.Copied[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithTheSettingOffNothingIsDiarized()
    {
        DiarizeIntoTwo();
        AppState state = await ReadyState(identifiesSpeakers: false);

        Guid id = await RecordMeeting(state);

        Assert.Empty(diarized);
        Assert.All(state.Transcript(id), utterance => Assert.Null(utterance.SpeakerId));
    }

    [Fact]
    public async Task AFailedRunLeavesTheTranscriptAsItWasAndSaysSo()
    {
        harness.DiarizeSpeakers = (_, _) => throw new InvalidOperationException("no luck");
        AppState state = await ReadyState();

        Guid id = await RecordMeeting(state);

        Assert.All(new MeetingStore(harness.Paths.Recordings()).Transcript(id)!.Utterances, utterance => Assert.Null(utterance.SpeakerId));
        Assert.Equal(3, state.Transcript(id).Count);
        Assert.Equal(DictationNoticeKind.Warning, state.LastNotice?.Kind);
        Assert.StartsWith("Couldn't identify speakers", state.LastNotice?.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TurningTheSettingOnDownloadsTheSpeakerModelAndItIsKept()
    {
        AppState state = harness.MakeState();
        await state.RefreshModelState();
        Assert.IsType<ModelState.NotInstalled>(state.SpeakerModelState);

        state.IdentifiesSpeakers = true;

        await WaitFor(
            "the download and its progress",
            () => harness.Downloader.HasStarted && state.SpeakerModelState is ModelState.Downloading);
        Assert.True(harness.Settings.Read().IdentifiesSpeakers);
        state.IdentifiesSpeakers = false;
        await WaitFor("the cancelled download", () => state.SpeakerModelState is not ModelState.Downloading);
        Assert.False(harness.Settings.Read().IdentifiesSpeakers);
    }

    [Fact]
    public async Task IdentifyingAgainClearsTheOldLabelsFirstOnlyWhenAskedTo()
    {
        // The state takes the diarizer once: the turns it answers with change underneath it.
        IReadOnlyList<SpeakerTurn> turns = [new(1, 3.5, 0), new(3.5, 6, 1)];
        harness.DiarizeSpeakers = (_, _) => Task.FromResult(turns);
        harness.RecordingCompressor = new FakeCompressor(succeeds: false);
        AppState state = await ReadyState();
        Guid id = await RecordMeeting(state, compacts: false);
        state.RenameSpeaker(id, "Speaker 1", "Anna");

        // One speaker now, and only over the first paragraph of the other side.
        turns = [new(1, 3, 0)];
        Assert.False(await state.IdentifySpeakers(id));
        Assert.Equal(
            ["Speaker 1", "Speaker 2"],
            state.Transcript(id).Where(utterance => utterance.Channel == MeetingChannel.System).Select(utterance => utterance.SpeakerId));

        Assert.True(await state.IdentifySpeakers(id, rerun: true), state.LastNotice?.Message);

        MeetingTranscript onDisk = new MeetingStore(harness.Paths.Recordings()).Transcript(id)!;
        Assert.Equal(
            ["Speaker 1", null],
            onDisk.Utterances.Where(utterance => utterance.Channel == MeetingChannel.System).Select(utterance => utterance.SpeakerId));
        Assert.All(
            onDisk.Utterances.Where(utterance => utterance.Channel == MeetingChannel.Microphone),
            utterance => Assert.Null(utterance.SpeakerId));
        Assert.Equal(onDisk.Utterances, state.Transcript(id));
        Assert.Equal("Anna", state.Recordings.Single().SpeakerNames["Speaker 1"]);
        Assert.Null(state.IdentifyingSpeakersRecordingId);
    }

    [Fact]
    public async Task RenamingASpeakerNamesItInTheRecordingAndABlankNameUndoesIt()
    {
        DiarizeIntoTwo();
        AppState state = await ReadyState();
        Guid id = await RecordMeeting(state);

        state.RenameSpeaker(id, "Speaker 2", "  Boris  ");

        Assert.Equal(new Dictionary<string, string> { ["Speaker 2"] = "Boris" }, state.Recordings.Single().SpeakerNames);
        Assert.Equal("Boris", new MeetingStore(harness.Paths.Recordings()).Metadata(id)!.SpeakerNames["Speaker 2"]);
        state.CopyTranscript(id);
        Assert.Contains("Boris · 00:00:04", Assert.Single(harness.Clipboard.Copied), StringComparison.Ordinal);

        state.RenameSpeaker(id, "Speaker 2", "   ");

        Assert.Empty(state.Recordings.Single().SpeakerNames);
        Assert.Empty(new MeetingStore(harness.Paths.Recordings()).Metadata(id)!.SpeakerNames);
    }
}
