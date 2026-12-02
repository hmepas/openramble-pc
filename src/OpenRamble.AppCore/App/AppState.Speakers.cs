using System.Diagnostics;
using DictationCore;
using DictationCore.Audio;
using LocalASR;

namespace OpenRamble.AppCore;

/// <summary>
/// Who said what: offline speaker identification over a finished recording (upstream 0.47
/// <c>diarizeRecording</c> and the speaker model's install state).
/// </summary>
/// <remarks>
/// <para>
/// Upstream runs it when the person presses "Identify Speakers" on a recording. Here it also
/// runs by itself once a transcript is done, while <see cref="IdentifiesSpeakers"/> is on - for
/// a meeting that heard the other side, and for an imported file. A voice note is left alone:
/// its one speaker is "You" by choice.
/// </para>
/// <para>
/// In a two-channel meeting only the other side is split; the microphone stays "You". Anything
/// else - an import, or a meeting whose WAV has already been compacted - is diarized as one
/// mixed stream over both channels, as upstream does. The labels go onto the utterances in
/// <c>transcript.json</c> (<see cref="MeetingUtterance.SpeakerId"/>); a failure or a cancel
/// leaves the transcript exactly as it was.
/// </para>
/// </remarks>
public sealed partial class AppState
{
    private ModelStore? speakerSegmentationStore;
    private ModelStore? speakerEmbeddingStore;
    private readonly ModelManifest speakerSegmentationManifest = ModelManifest.BundledDiarizationSegmentation();
    private readonly ModelManifest speakerEmbeddingManifest = ModelManifest.BundledSpeakerEmbedding();
    private string? speakerSegmentationDirectory;
    private string? speakerEmbeddingDirectory;
    private bool isInstallingSpeakerModel;
    private ModelState speakerModelState = new ModelState.NotInstalled();
    private bool identifiesSpeakers;
    private Guid? identifyingSpeakersRecordingId;
    private CancellationTokenSource? speakerCancellation;

    /// <summary>One diarization at a time: they share one native handle and the CPU.</summary>
    private readonly SemaphoreSlim speakerTurn = new(1, 1);

    /// <summary>The test seam; <c>null</c> - sherpa-onnx over the installed speaker models.</summary>
    private Func<float[], CancellationToken, Task<IReadOnlyList<SpeakerTurn>>>? diarizeSpeakers;
    private SpeakerDiarizer? speakerDiarizer;

    /// <summary>
    /// Identify speakers once a meeting's or an import's transcript is done. Turning it on
    /// downloads the speaker model if it is not there; turning it off stops a run in progress
    /// and a download.
    /// </summary>
    public bool IdentifiesSpeakers
    {
        get { lock (gate) { return identifiesSpeakers; } }
        set
        {
            if (!Set(ref identifiesSpeakers, value)) { return; }
            UpdateSettings(current => current with { IdentifiesSpeakers = value });
            if (value)
            {
                if (!SpeakerModelState.IsReady) { InstallSpeakerModel(); }
            }
            else
            {
                CancelSpeakerModelInstall();
                CancellationTokenSource? running;
                lock (gate) { running = speakerCancellation; }
                CancelQuietly(running);
            }
        }
    }

    /// <summary>
    /// Both speaker networks as one model: one download, one progress, ready only when both are.
    /// </summary>
    public ModelState SpeakerModelState
    {
        get { lock (gate) { return speakerModelState; } }
        private set => Set(ref speakerModelState, value);
    }

    /// <summary>What the speaker model's download weighs, rounded to whole megabytes.</summary>
    public int SpeakerModelMegabytes =>
        (int)((speakerSegmentationManifest.TotalByteCount + speakerEmbeddingManifest.TotalByteCount + 500_000) / 1_000_000);

    /// <summary>The recording being diarized right now, if any.</summary>
    public Guid? IdentifyingSpeakersRecordingId
    {
        get { lock (gate) { return identifyingSpeakersRecordingId; } }
        private set => Set(ref identifyingSpeakersRecordingId, value);
    }

    private void SetUpSpeakerModel(AppEnvironment environment)
    {
        var segmentation = new ModelInstallLayout(speakerSegmentationManifest, paths.Models());
        var embedding = new ModelInstallLayout(speakerEmbeddingManifest, paths.Models());
        speakerSegmentationStore = new ModelStore(speakerSegmentationManifest, segmentation, modelDownloader);
        speakerEmbeddingStore = new ModelStore(speakerEmbeddingManifest, embedding, modelDownloader);
        speakerSegmentationDirectory = segmentation.EngineDirectory;
        speakerEmbeddingDirectory = embedding.EngineDirectory;
        diarizeSpeakers = environment.DiarizeSpeakers;
        SetUpVoiceprints(environment);
    }

    /// <summary>Look at the disk again, unless a download owns the state right now.</summary>
    public async Task RefreshSpeakerModelState()
    {
        if (speakerSegmentationStore is not { } segmentation || speakerEmbeddingStore is not { } embedding) { return; }
        lock (gate)
        {
            if (isInstallingSpeakerModel) { return; }
        }

        await Task.Run(() =>
        {
            segmentation.RefreshState();
            embedding.RefreshState();
        }).ConfigureAwait(false);
        PublishSpeakerModelState();
    }

    /// <summary>Download (or repair) both speaker networks, one after the other.</summary>
    public void InstallSpeakerModel()
    {
        if (speakerSegmentationStore is not { } segmentation || speakerEmbeddingStore is not { } embedding) { return; }
        lock (gate)
        {
            if (isInstallingSpeakerModel) { return; }
            isInstallingSpeakerModel = true;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                foreach (ModelStore store in new[] { segmentation, embedding })
                {
                    ModelState latest = store.RefreshState();
                    if (latest.IsReady) { continue; }

                    using var monitor = new CancellationTokenSource();
                    Task watching = Task.Run(async () =>
                    {
                        try
                        {
                            await foreach (ModelState _ in store.States(monitor.Token).ConfigureAwait(false))
                            {
                                PublishSpeakerModelState();
                            }
                        }
                        catch (OperationCanceledException)
                        {
                        }
                    });

                    if (latest.RequiresRepair) { await store.Repair().ConfigureAwait(false); }
                    else { await store.Install().ConfigureAwait(false); }

                    await monitor.CancelAsync().ConfigureAwait(false);
                    await watching.ConfigureAwait(false);
                    // Failed or cancelled: the second download waits for another try.
                    if (!store.CurrentState().IsReady) { break; }
                }
            }
            finally
            {
                lock (gate) { isInstallingSpeakerModel = false; }
                PublishSpeakerModelState();
            }
        });
    }

    public void CancelSpeakerModelInstall()
    {
        lock (gate)
        {
            if (!isInstallingSpeakerModel) { return; }
        }

        speakerSegmentationStore?.CancelInstall();
        speakerEmbeddingStore?.CancelInstall();
    }

    private void PublishSpeakerModelState()
    {
        if (speakerSegmentationStore is not { } segmentation || speakerEmbeddingStore is not { } embedding) { return; }
        SpeakerModelState = CombineSpeakerStates(segmentation, embedding);
    }

    /// <summary>
    /// <see cref="ModelPairState"/>'s rules, with a repair named for what it is: its own wording
    /// says "recognition model" and "vocabulary helper".
    /// </summary>
    private ModelState CombineSpeakerStates(ModelStore segmentation, ModelStore embedding)
    {
        ModelState first = segmentation.CurrentState();
        ModelState second = embedding.CurrentState();
        if (first is not ModelState.Failed && second is not ModelState.Failed)
        {
            if (first is ModelState.RepairRequired firstRepair) { return new ModelState.RepairRequired($"speaker model: {firstRepair.Reason}"); }
            if (second is ModelState.RepairRequired secondRepair) { return new ModelState.RepairRequired($"speaker model: {secondRepair.Reason}"); }
        }

        return ModelPairState.Combine(
            first,
            second,
            speakerSegmentationManifest.TotalByteCount,
            speakerEmbeddingManifest.TotalByteCount,
            speakerSegmentationManifest.Files.Count,
            speakerEmbeddingManifest.Files.Count);
    }

    /// <summary>
    /// After a transcript is done: identify its speakers if the person wants that, the model is
    /// there, and the recording is one with other people in it. Never throws.
    /// </summary>
    private async Task IdentifySpeakersIfWanted(Guid id)
    {
        if (!IdentifiesSpeakers || !SpeakerModelState.IsReady) { return; }
        if (meetingStore?.Metadata(id) is not { TranscriptionState: MeetingTranscriptionState.Complete } recording) { return; }
        if (!(recording.IsImported || recording is { IsMeeting: true, SystemAudio.EverDeliveredAudio: true })) { return; }
        await IdentifySpeakers(id).ConfigureAwait(false);
    }

    /// <summary>
    /// Diarize one finished recording and label its utterances (upstream <c>diarizeRecording</c>).
    /// Off the caller's thread; it waits for another recording's run, and pauses while someone
    /// dictates. A recording already labelled is left alone, unless <paramref name="rerun"/>:
    /// then its labels are cleared first and it is diarized afresh (the person pressed
    /// "Identify Speakers" again). Names given to speakers are kept, as upstream does.
    /// </summary>
    /// <returns>Whether labels were written.</returns>
    public async Task<bool> IdentifySpeakers(Guid id, bool rerun = false)
    {
        if (meetingStore is not { } store || !SpeakerModelState.IsReady) { return false; }

        using var cancellation = new CancellationTokenSource();
        CancellationToken token = cancellation.Token;
        await speakerTurn.WaitAsync().ConfigureAwait(false);
        lock (gate) { speakerCancellation = cancellation; }
        IdentifyingSpeakersRecordingId = id;
        long began = Stopwatch.GetTimestamp();
        try
        {
            if (store.Metadata(id) is not { } recording
                || store.Transcript(id) is not { Utterances.Count: > 0 } transcript
                || (!rerun && transcript.Utterances.Any(utterance => utterance.SpeakerId is not null)))
            {
                return false;
            }

            (float[] samples, IReadOnlySet<MeetingChannel> channels) =
                await Task.Run(() => DiarizationAudio(store, recording), token).ConfigureAwait(false);
            DiagnosticLog.Emit("speakers.begin", ("audio_ms", samples.Length / 16), ("channels", channels.Count));
            IReadOnlyList<SpeakerTurn> turns = await Diarize(samples, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            Dictionary<string, float[]> embeddings = turns.Count == 0
                ? []
                : await EmbedSpeakers(samples, turns, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            // The transcript as it is now, in case anything was written meanwhile.
            MeetingTranscript latest = store.Transcript(id) ?? transcript;
            // A rerun starts from no labels: a paragraph the new turns do not cover is nobody's.
            IReadOnlyList<MeetingUtterance> unlabelled = rerun
                ? [.. latest.Utterances.Select(utterance => utterance with { SpeakerId = null })]
                : latest.Utterances;
            IReadOnlyList<MeetingUtterance> labelled = SpeakerAttribution.AssignSpeakers(unlabelled, turns, channels);
            // The store refuses a recording trashed meanwhile.
            store.Write(latest with { Utterances = [.. labelled] }, id);
            lock (gate) { loadedTranscripts[id] = labelled; }

            // Upstream: the voices are kept for a later "remember", and a remembered voice names
            // its speaker unless the person already did.
            IReadOnlyDictionary<string, string> matched = DictationCore.Voiceprints.Match(embeddings, SpeakerEmbedder.ModelId, Voiceprints);
            store.Update(id, metadata =>
            {
                metadata.SpeakerEmbeddings = embeddings;
                metadata.SpeakerEmbeddingModel = SpeakerEmbedder.ModelId;
                foreach ((string speakerId, string name) in matched) { metadata.SpeakerNames.TryAdd(speakerId, name); }
            });
            ReloadRecordings();
            DiagnosticLog.Emit("voiceprints.matched", ("speakers", embeddings.Count), ("matched", matched.Count));
            DiagnosticLog.Emit(
                "speakers.end",
                ("ms", Stopwatch.GetElapsedTime(began)),
                ("turns", turns.Count),
                ("speakers", turns.Select(turn => turn.Speaker).Distinct().Count()));
            TranscriptChanged?.Invoke(id);
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            DiagnosticLog.Emit("speakers.cancelled");
            return false;
        }
        catch (Exception error)
        {
            DiagnosticLog.EmitException("speakers.failed", error);
            Notify(DictationNotice.ForException(DictationNoticeKind.Warning, "Couldn't identify speakers", error));
            return false;
        }
        finally
        {
            lock (gate) { speakerCancellation = null; }
            IdentifyingSpeakersRecordingId = null;
            speakerTurn.Release();
        }
    }

    /// <summary>
    /// Give a diarized speaker a name in one recording (upstream <c>renameSpeaker</c>); a blank
    /// name gives the speaker back its number.
    /// </summary>
    /// <param name="saveAsVoiceprint">
    /// Also remember this speaker's voice under the name, so later recordings name them by
    /// themselves (upstream's "Remember this voice locally", on by default). Does nothing for a
    /// blank name or a speaker without a stored embedding.
    /// </param>
    public void RenameSpeaker(Guid recordingId, string speakerId, string? name, bool saveAsVoiceprint = true)
    {
        if (meetingStore is null) { return; }
        string trimmed = name?.Trim() ?? string.Empty;
        try
        {
            MeetingRecordingMetadata? renamed = meetingStore.Update(recordingId, metadata =>
            {
                if (trimmed.Length == 0) { metadata.SpeakerNames.Remove(speakerId); }
                else { metadata.SpeakerNames[speakerId] = trimmed; }
            });
            ReloadRecordings();
            if (saveAsVoiceprint && trimmed.Length > 0 && renamed is not null)
            {
                RememberVoice(renamed, speakerId, trimmed);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Notify(new DictationNotice(DictationNoticeKind.Failure, "Couldn't rename the speaker.", wordsDidNotLand: false));
        }
    }

    /// <summary>The recording's sound for diarizing, and the channels its turns apply to.</summary>
    private static (float[] Samples, IReadOnlySet<MeetingChannel> Channels) DiarizationAudio(
        MeetingStore store,
        MeetingRecordingMetadata recording)
    {
        HashSet<MeetingChannel> both = [MeetingChannel.Microphone, MeetingChannel.System];
        string? raw = store.RawAudioPath(recording.Id);
        long frames = raw is null ? 0 : MeetingWriter.FrameCountAt(raw);
        if (raw is not null && frames is > 0 and <= int.MaxValue)
        {
            // Upstream reads the other side alone from a two-channel meeting. Anything else has
            // its sound on the microphone's channel and silence on the other.
            bool meeting = recording is { IsMeeting: true, IsImported: false };
            MeetingChannel channel = meeting ? MeetingChannel.System : MeetingChannel.Microphone;
            float[] samples = new MeetingPcmWindowReader(raw, recording.ChannelLayout).Read(channel, 0, (int)frames);
            return (samples, meeting ? new HashSet<MeetingChannel> { MeetingChannel.System } : both);
        }

        string path = store.AudioPath(recording.Id) ?? throw new FileNotFoundException("the recording has no sound on disk");
        using AudioFileStream stream = AudioFileStream.Open(path);
        var mixed = new List<float>();
        for (float[] chunk = stream.Read(); chunk.Length > 0; chunk = stream.Read()) { mixed.AddRange(chunk); }
        return ([.. mixed], both);
    }

    private Task<IReadOnlyList<SpeakerTurn>> Diarize(float[] samples, CancellationToken token)
    {
        if (diarizeSpeakers is { } fake) { return fake(samples, token); }

        SpeakerDiarizer diarizer;
        lock (gate)
        {
            speakerDiarizer ??= new SpeakerDiarizer(
                speakerSegmentationDirectory!,
                speakerEmbeddingDirectory!,
                dictationPriority);
            diarizer = speakerDiarizer;
        }

        return diarizer.Diarize(samples, cancellationToken: token);
    }

    /// <summary>The recording went away: its run, if it is the one running, stops.</summary>
    private void CancelIdentifyingSpeakers(Guid id)
    {
        CancellationTokenSource? running;
        lock (gate) { running = identifyingSpeakersRecordingId == id ? speakerCancellation : null; }
        CancelQuietly(running);
    }

    /// <summary>The run may have just ended and disposed its source; then there is nothing to stop.</summary>
    private static void CancelQuietly(CancellationTokenSource? running)
    {
        try { running?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void StopIdentifyingSpeakers()
    {
        CancellationTokenSource? running;
        SpeakerDiarizer? diarizer;
        SpeakerEmbedder? embedder;
        lock (gate)
        {
            running = speakerCancellation;
            diarizer = speakerDiarizer;
            speakerDiarizer = null;
            embedder = speakerEmbedder;
            speakerEmbedder = null;
        }

        CancelQuietly(running);

        // A run inside the library cannot be stopped and the handle waits for it; quitting does not.
        if (diarizer is not null) { _ = Task.Run(diarizer.Dispose); }
        if (embedder is not null) { _ = Task.Run(embedder.Dispose); }
    }
}
