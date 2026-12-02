using DictationCore;
using LocalASR;

namespace OpenRamble.AppCore;

/// <summary>
/// Local Voiceprints (upstream 0.47): a named speaker's voice, remembered on this machine, names
/// that speaker by itself in the next recording.
/// </summary>
/// <remarks>
/// <para>
/// As upstream: identifying speakers also stores each speaker's voice embedding in the
/// recording's <c>meta.json</c> (<see cref="MeetingRecordingMetadata.SpeakerEmbeddings"/>) and
/// gives the speakers that match a saved voiceprint its name, unless they already have one.
/// Renaming a speaker with "remember this voice" saves or updates that name's voiceprint from
/// the stored embedding - stored rather than recomputed, so a rename is instant and works
/// after the WAV has been compacted. The microphone's "You" is never diarized, so it has no
/// embedding and never becomes a voiceprint.
/// </para>
/// <para>
/// Upstream has no setting for it: matching runs with every identification, and saving is the
/// rename's own choice. Embeddings never leave the machine and are never logged - only counts.
/// </para>
/// </remarks>
public sealed partial class AppState
{
    private VoiceprintStore? voiceprintStore;
    private IReadOnlyList<Voiceprint> voiceprints = [];
    private ReplacementsStore.Problem? voiceprintsProblem;

    /// <summary>The test seam; <c>null</c> - <see cref="SpeakerEmbedder"/> over the installed embedding model.</summary>
    private Func<float[], IReadOnlyList<SpeakerTurn>, CancellationToken, Task<IReadOnlyDictionary<int, float[]>>>? embedSpeakers;
    private SpeakerEmbedder? speakerEmbedder;

    /// <summary>The saved voiceprints, sorted by name.</summary>
    public IReadOnlyList<Voiceprint> Voiceprints
    {
        get { lock (gate) { return voiceprints; } }
        private set => Set(ref voiceprints, value);
    }

    /// <summary>Not <c>null</c> - <c>voiceprints.json</c> could not be read and will not be written over.</summary>
    public ReplacementsStore.Problem? VoiceprintsProblem
    {
        get { lock (gate) { return voiceprintsProblem; } }
        private set => Set(ref voiceprintsProblem, value);
    }

    private void SetUpVoiceprints(AppEnvironment environment)
    {
        voiceprintStore = new VoiceprintStore(Path.Combine(paths.Support(), "voiceprints.json"));
        VoiceprintStore.Load loaded = voiceprintStore.Read();
        voiceprints = loaded.Voiceprints;
        voiceprintsProblem = loaded.Problem;
        embedSpeakers = environment.EmbedSpeakers;
        DropOtherModelsVoiceprints();
    }

    /// <summary>
    /// Not <c>null</c> - voiceprints saved by an older speaker model were removed at start, and
    /// this says so. Once: the file is rewritten without them.
    /// </summary>
    public string? VoiceprintsNotice { get; private set; }

    /// <summary>
    /// Voiceprints another embedding model made (the WeSpeaker ones, with no model ID) can never
    /// match again, and no audio is kept to remake them, so they are removed rather than listed
    /// as names that would silently never be recognised.
    /// </summary>
    private void DropOtherModelsVoiceprints()
    {
        if (voiceprintsProblem is not null || voiceprintStore is null) { return; }
        Voiceprint[] kept = [.. voiceprints.Where(voiceprint => voiceprint.Model == SpeakerEmbedder.ModelId)];
        int dropped = voiceprints.Count - kept.Length;
        if (dropped == 0) { return; }
        try
        {
            voiceprintStore.Save(kept);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            DiagnosticLog.EmitException("voiceprints.drop_failed", error);
        }

        voiceprints = kept;
        VoiceprintsNotice = dropped == 1
            ? "1 saved voiceprint was made by the previous speaker model and was removed. Identify speakers again and rename them to save it anew."
            : $"{dropped} saved voiceprints were made by the previous speaker model and were removed. Identify speakers again and rename them to save them anew.";
        DiagnosticLog.Emit("voiceprints.dropped", ("count", dropped));
    }

    /// <summary>Forget one saved voiceprint (upstream <c>deleteVoiceprint</c>).</summary>
    public void DeleteVoiceprint(Guid id) =>
        UpdateVoiceprints([.. Voiceprints.Where(voiceprint => voiceprint.Id != id)]);

    /// <summary>Forget every saved voiceprint.</summary>
    public void DeleteAllVoiceprints() => UpdateVoiceprints([]);

    /// <summary>Save or update <paramref name="name"/>'s voiceprint from one recording's speaker.</summary>
    private void RememberVoice(MeetingRecordingMetadata recording, string speakerId, string name)
    {
        if (recording.SpeakerEmbedding(speakerId, SpeakerEmbedder.ModelId) is not { } embedding) { return; }
        UpdateVoiceprints(DictationCore.Voiceprints.Upsert(Voiceprints, name, embedding, SpeakerEmbedder.ModelId, DateTimeOffset.UtcNow));
    }

    /// <summary>The snippets' rule: a store that cannot be written is not written, and unsaved means unchanged.</summary>
    private void UpdateVoiceprints(IReadOnlyList<Voiceprint> updated)
    {
        if (voiceprintStore is null) { return; }
        if (VoiceprintsProblem is ReplacementsStore.Problem problem)
        {
            Notify(new DictationNotice(DictationNoticeKind.Warning, problem.Message));
            return;
        }

        try
        {
            voiceprintStore.Save(updated);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Notify(DictationNotice.ForException(DictationNoticeKind.Failure, "Voiceprints weren't saved", error));
            return;
        }

        Voiceprints = updated;
        DiagnosticLog.Emit("voiceprints.saved", ("count", updated.Count));
    }

    /// <summary>Each speaker's centroid, by speaker ID; speakers without one are left out.</summary>
    private async Task<Dictionary<string, float[]>> EmbedSpeakers(
        float[] samples,
        IReadOnlyList<SpeakerTurn> turns,
        CancellationToken token)
    {
        IReadOnlyDictionary<int, float[]> embeddings;
        if (embedSpeakers is { } fake)
        {
            embeddings = await fake(samples, turns, token).ConfigureAwait(false);
        }
        else
        {
            SpeakerEmbedder embedder;
            lock (gate)
            {
                speakerEmbedder ??= new SpeakerEmbedder(speakerEmbeddingDirectory!, dictationPriority);
                embedder = speakerEmbedder;
            }

            embeddings = await embedder.Embed(samples, turns, token).ConfigureAwait(false);
        }

        return embeddings.ToDictionary(pair => SpeakerAttribution.SpeakerId(pair.Key), pair => pair.Value, StringComparer.Ordinal);
    }
}
