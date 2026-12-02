namespace DictationCore;

/// <summary>
/// One locally saved speaker voiceprint: an L2-normalised speaker embedding centroid and the name
/// the person chose for that speaker (upstream <c>Voiceprint</c>).
/// </summary>
/// <remarks>Kept strictly on this device and never logged, uploaded or shared.</remarks>
/// <param name="Model">
/// The ID of the embedding model that made <paramref name="Embedding"/>; <c>null</c> in files
/// written before it was recorded (the WeSpeaker model). Two models' embeddings live in
/// different spaces, so a voiceprint is only ever compared with or blended into embeddings of
/// its own model. Upstream has no such field: it never changed its model.
/// </param>
public sealed record Voiceprint(Guid Id, string Name, float[] Embedding, int SampleCount, DateTimeOffset UpdatedAt, string? Model);

/// <summary>
/// The pure half of upstream's Voiceprints: vector arithmetic, enrollment and matching. No model,
/// no disk.
/// </summary>
/// <remarks>
/// Port of the voiceprint parts of upstream's <c>SpeakerClustering</c> and of
/// <c>VoiceprintStore.upsert</c>. Upstream's own clustering is not ported (sherpa-onnx clusters
/// inside its diarization call), so a speaker's centroid comes from
/// <c>LocalASR.SpeakerEmbedder</c> instead.
/// </remarks>
public static class Voiceprints
{
    /// <summary>
    /// Cosine similarity a speaker's centroid needs to take a saved voiceprint's name
    /// (upstream <c>defaultVoiceprintThreshold</c>, 0.62, which was for WeSpeaker ResNet34-LM).
    /// </summary>
    /// <remarks>
    /// Measured for this port's 3D-Speaker CAM++ on <c>SpeakerEmbedder</c>'s centroids, each
    /// person's speech cut into disjoint parts of 7-120 s. A real 8-minute Russian call of three
    /// men, diarized by <c>SpeakerDiarizer</c>: one man's parts scored 0.81-0.98 (12 pairs),
    /// different men's 0.15-0.65 (39 pairs; the same line and room lift these). FLEURS dev
    /// readers (grouped by another network, as FLEURS names none), parts of up to six clips:
    /// one reader's scored 0.84-0.98 (167 pairs), clearly different readers at most 0.38 (672
    /// pairs). At 0.70 every same-person pair matched and no different-person pair did; 0.62
    /// would have named one of the call's men as another. Less speech matches less often: parts
    /// of one ~10 s clip matched 82% of the time, of two clips 98%.
    /// </remarks>
    public const float DefaultThreshold = 0.70f;

    /// <summary>The vector scaled to unit length; <c>null</c> for an empty, non-finite or zero one.</summary>
    public static float[]? L2Normalize(IReadOnlyList<float> vector)
    {
        if (vector.Count == 0) { return null; }
        double sumSquares = 0;
        foreach (float value in vector)
        {
            if (!float.IsFinite(value)) { return null; }
            sumSquares += (double)value * value;
        }

        double norm = Math.Sqrt(sumSquares);
        if (norm <= 1e-6) { return null; }
        return [.. vector.Select(value => (float)(value / norm))];
    }

    /// <summary>Cosine similarity clamped to [-1, 1]; 0 for vectors of different or no length.</summary>
    public static float CosineSimilarity(IReadOnlyList<float> a, IReadOnlyList<float> b)
    {
        if (a.Count != b.Count || a.Count == 0) { return 0; }
        double dot = 0, normA = 0, normB = 0;
        for (int index = 0; index < a.Count; index++)
        {
            dot += (double)a[index] * b[index];
            normA += (double)a[index] * a[index];
            normB += (double)b[index] * b[index];
        }

        double denominator = Math.Sqrt(normA) * Math.Sqrt(normB);
        if (denominator <= 1e-6) { return 0; }
        return (float)Math.Clamp(dot / denominator, -1, 1);
    }

    /// <summary>
    /// Upstream <c>matchVoiceprints</c>: greedy one-to-one matching of a recording's speaker
    /// centroids to saved voiceprints, best similarity first. Each voiceprint names at most one
    /// speaker per recording, so two people are never both given one name.
    /// </summary>
    /// <param name="model">The embedding model the centroids came from; voiceprints of any other are skipped.</param>
    /// <returns>Speaker ID to name, for the speakers that matched.</returns>
    public static IReadOnlyDictionary<string, string> Match(
        IReadOnlyDictionary<string, float[]> centroids,
        string model,
        IReadOnlyList<Voiceprint> voiceprints,
        float threshold = DefaultThreshold)
    {
        var assignments = new Dictionary<string, string>(StringComparer.Ordinal);
        if (centroids.Count == 0 || voiceprints.Count == 0) { return assignments; }

        var candidates =
            from centroid in centroids
            from voiceprint in voiceprints
            where voiceprint.Model == model
            let similarity = CosineSimilarity(centroid.Value, voiceprint.Embedding)
            where similarity >= threshold
            orderby similarity descending, centroid.Key, voiceprint.Name
            select (SpeakerId: centroid.Key, VoiceprintId: voiceprint.Id, voiceprint.Name);

        var matchedVoiceprints = new HashSet<Guid>();
        foreach ((string speakerId, Guid voiceprintId, string name) in candidates.ToList())
        {
            if (assignments.ContainsKey(speakerId) || !matchedVoiceprints.Add(voiceprintId)) { continue; }
            assignments[speakerId] = name;
        }

        return assignments;
    }

    /// <summary>
    /// Upstream <c>VoiceprintStore.upsert</c>: a new voiceprint for a new name, or, for a name
    /// already saved (case-insensitively), its weighted running centroid with one more sample.
    /// The list comes back sorted by name. A blank name or an unusable embedding changes nothing.
    /// </summary>
    /// <param name="model">The embedding model <paramref name="embedding"/> came from. A saved
    /// voiceprint of the name from another model is never blended with it but replaced, keeping its ID.</param>
    public static IReadOnlyList<Voiceprint> Upsert(
        IReadOnlyList<Voiceprint> existing,
        string name,
        IReadOnlyList<float> embedding,
        string model,
        DateTimeOffset now)
    {
        string cleanName = name.Trim();
        if (cleanName.Length == 0 || L2Normalize(embedding) is not { } normalized) { return existing; }

        var updated = existing.ToList();
        int index = updated.FindIndex(voiceprint =>
            string.Equals(voiceprint.Name, cleanName, StringComparison.CurrentCultureIgnoreCase));
        if (index >= 0 && (updated[index].Model != model || updated[index].Embedding.Length != normalized.Length))
        {
            updated[index] = updated[index] with
            {
                Name = cleanName,
                Embedding = normalized,
                SampleCount = 1,
                UpdatedAt = now,
                Model = model,
            };
        }
        else if (index >= 0)
        {
            Voiceprint previous = updated[index];
            float weight = Math.Max(1, previous.SampleCount);
            float[] blended = [.. previous.Embedding.Zip(normalized, (old, add) => ((old * weight) + add) / (weight + 1))];
            updated[index] = previous with
            {
                Name = cleanName,
                Embedding = L2Normalize(blended) ?? normalized,
                SampleCount = previous.SampleCount + 1,
                UpdatedAt = now,
            };
        }
        else
        {
            updated.Add(new Voiceprint(Guid.NewGuid(), cleanName, normalized, 1, now, model));
        }

        updated.Sort((left, right) => string.Compare(left.Name, right.Name, StringComparison.CurrentCultureIgnoreCase));
        return updated;
    }
}
