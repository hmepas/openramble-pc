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

    private string VoiceprintsPath => Path.Combine(harness.Paths.Support(), "voiceprints.json");

    /// <summary>
    /// Each speaker's fake voice, by speaker number, as the embedder answers. The state takes the
    /// embedder once, so the answer changes underneath it.
    /// </summary>
    private void Voices(params float[][] bySpeaker)
    {
        voices = bySpeaker.Select((vector, speaker) => (vector, speaker)).ToDictionary(pair => pair.speaker, pair => pair.vector);
        harness.EmbedSpeakers = (_, _, _) => Task.FromResult<IReadOnlyDictionary<int, float[]>>(voices);
    }

    private Dictionary<int, float[]> voices = [];

    [Fact]
    public async Task ARememberedVoiceNamesItsSpeakerTheNextTimeItIsHeard()
    {
        float[] anna = [1, 0, 0, 0];
        float[] boris = [0, 2, 0, 0];
        DiarizeIntoTwo();
        Voices(anna, boris);
        harness.RecordingCompressor = new FakeCompressor(succeeds: false);
        AppState state = await ReadyState();
        Guid id = await RecordMeeting(state, compacts: false);

        // The voices are kept with the recording, by speaker ID, for a later "remember".
        MeetingRecordingMetadata stored = new MeetingStore(harness.Paths.Recordings()).Metadata(id)!;
        Assert.Equal(["Speaker 1", "Speaker 2"], stored.SpeakerEmbeddings.Keys.Order());
        Assert.Equal(boris, stored.SpeakerEmbeddings["Speaker 2"]);
        Assert.Equal(SpeakerEmbedder.ModelId, stored.SpeakerEmbeddingModel);
        Assert.Empty(state.Voiceprints);

        state.RenameSpeaker(id, "Speaker 2", " Boris ");

        Voiceprint saved = Assert.Single(state.Voiceprints);
        Assert.Equal("Boris", saved.Name);
        Assert.Equal(SpeakerEmbedder.ModelId, saved.Model);
        Assert.Equal([0f, 1f, 0f, 0f], saved.Embedding);
        Assert.Equal(1, saved.SampleCount);
        Assert.Equal(state.Voiceprints, new VoiceprintStore(VoiceprintsPath).Read().Voiceprints, new VoiceprintComparer());

        // The next run hears Boris first, slightly differently: he is named without being asked,
        // and the other speaker is left alone.
        state.RenameSpeaker(id, "Speaker 2", null);
        Voices([0.1f, 1, 0, 0], anna);
        Assert.True(await state.IdentifySpeakers(id, rerun: true), state.LastNotice?.Message);

        Assert.Equal(new Dictionary<string, string> { ["Speaker 1"] = "Boris" }, state.Recordings.Single().SpeakerNames);
        state.CopyTranscript(id);
        Assert.Contains("Boris · 00:00:01", Assert.Single(harness.Clipboard.Copied), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ANameThePersonGaveIsNotReplacedByARememberedVoice()
    {
        DiarizeIntoTwo();
        Voices([1, 0], [0, 1]);
        harness.RecordingCompressor = new FakeCompressor(succeeds: false);
        AppState state = await ReadyState();
        Guid id = await RecordMeeting(state, compacts: false);
        state.RenameSpeaker(id, "Speaker 1", "Anna");
        state.RenameSpeaker(id, "Speaker 2", "Grisha", saveAsVoiceprint: false);

        Assert.Equal(["Anna"], state.Voiceprints.Select(voiceprint => voiceprint.Name));

        Voices([0, 1], [1, 0]);
        Assert.True(await state.IdentifySpeakers(id, rerun: true));

        // Speaker 2 now sounds like Anna, but the person called them Grisha.
        Assert.Equal(
            new Dictionary<string, string> { ["Speaker 1"] = "Anna", ["Speaker 2"] = "Grisha" },
            state.Recordings.Single().SpeakerNames);
    }

    [Fact]
    public async Task VoiceprintsAreDeletedOneByOneOrAllAtOnce()
    {
        DiarizeIntoTwo();
        Voices([1, 0], [0, 1]);
        AppState state = await ReadyState();
        Guid id = await RecordMeeting(state);
        state.RenameSpeaker(id, "Speaker 1", "Anna");
        state.RenameSpeaker(id, "Speaker 2", "Boris");
        // A speaker without a voice of its own (none was embedded) is renamed and nothing more.
        state.RenameSpeaker(id, "Speaker 3", "Nobody");
        Assert.Equal(["Anna", "Boris"], state.Voiceprints.Select(voiceprint => voiceprint.Name));

        state.DeleteVoiceprint(state.Voiceprints[0].Id);
        Assert.Equal(["Boris"], state.Voiceprints.Select(voiceprint => voiceprint.Name));
        Assert.Equal(["Boris"], new VoiceprintStore(VoiceprintsPath).Read().Voiceprints.Select(voiceprint => voiceprint.Name));

        state.DeleteAllVoiceprints();
        Assert.Empty(state.Voiceprints);
        Assert.Empty(new VoiceprintStore(VoiceprintsPath).Read().Voiceprints);
    }

    [Fact]
    public async Task VoiceprintsOfAnotherModelAreDroppedOnceWithANotice()
    {
        DateTimeOffset then = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
        new VoiceprintStore(VoiceprintsPath).Save(
        [
            new Voiceprint(Guid.NewGuid(), "Anna", [1, 0], 3, then, null),
            new Voiceprint(Guid.NewGuid(), "Boris", [0, 1], 1, then, SpeakerEmbedder.ModelId),
        ]);

        AppState state = await ReadyState();

        Assert.Equal(["Boris"], state.Voiceprints.Select(voiceprint => voiceprint.Name));
        Assert.Contains("previous speaker model", state.VoiceprintsNotice, StringComparison.Ordinal);
        Assert.Null(state.VoiceprintsProblem);
        // Written back without them, so the notice comes once.
        Assert.Equal(["Boris"], new VoiceprintStore(VoiceprintsPath).Read().Voiceprints.Select(voiceprint => voiceprint.Name));
    }

    [Fact]
    public async Task VoicesKeptByAnotherModelAreNotRemembered()
    {
        DiarizeIntoTwo();
        Voices([1, 0], [0, 1]);
        harness.RecordingCompressor = new FakeCompressor(succeeds: false);
        AppState state = await ReadyState();
        Guid id = await RecordMeeting(state, compacts: false);
        // As a recording identified before the model changed has them: no model named.
        new MeetingStore(harness.Paths.Recordings()).Update(id, metadata => metadata.SpeakerEmbeddingModel = null);
        state.ReloadRecordings();

        state.RenameSpeaker(id, "Speaker 1", "Anna");

        Assert.Equal("Anna", state.Recordings.Single().SpeakerNames["Speaker 1"]);
        Assert.Empty(state.Voiceprints);
        Assert.False(File.Exists(VoiceprintsPath));
    }

    [Fact]
    public async Task AnUnreadableVoiceprintFileIsSetAsideAndNeverWrittenOver()
    {
        Directory.CreateDirectory(harness.Paths.Support());
        await File.WriteAllTextAsync(VoiceprintsPath, "{ not json");
        DiarizeIntoTwo();
        Voices([1, 0], [0, 1]);
        AppState state = await ReadyState();
        Assert.IsType<ReplacementsStore.Problem.Unreadable>(state.VoiceprintsProblem);
        Guid id = await RecordMeeting(state);

        state.RenameSpeaker(id, "Speaker 1", "Anna");

        Assert.Equal("Anna", state.Recordings.Single().SpeakerNames["Speaker 1"]);
        Assert.Empty(state.Voiceprints);
        Assert.Equal("{ not json", await File.ReadAllTextAsync(VoiceprintsPath));
        Assert.Equal(DictationNoticeKind.Warning, state.LastNotice?.Kind);
    }

    private sealed class VoiceprintComparer : IEqualityComparer<Voiceprint>
    {
        public bool Equals(Voiceprint? x, Voiceprint? y) =>
            x is not null && y is not null && x.Id == y.Id && x.Name == y.Name && x.Embedding.SequenceEqual(y.Embedding)
            && x.SampleCount == y.SampleCount && x.UpdatedAt == y.UpdatedAt;

        public int GetHashCode(Voiceprint obj) => obj.Id.GetHashCode();
    }
}
