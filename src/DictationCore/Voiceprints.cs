namespace DictationCore;

/// <summary>
/// One locally saved speaker voiceprint: an L2-normalised speaker embedding centroid and the name
/// the person chose for that speaker (upstream <c>Voiceprint</c>).
/// </summary>
/// <remarks>Kept strictly on this device and never logged, uploaded or shared.</remarks>
public sealed record Voiceprint(Guid Id, string Name, float[] Embedding, int SampleCount, DateTimeOffset UpdatedAt);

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
    /// (upstream <c>defaultVoiceprintThreshold</c>).
    /// </summary>
    /// <remarks>
    /// Upstream's value is for the same network (WeSpeaker ResNet34-LM) over 10 s windows, and it
    /// holds for <c>SpeakerEmbedder</c>'s centroids too. On FLEURS dev, one embedding per clip
    /// (FLEURS names no speakers, so a man and a woman stand in for "certainly two people", and
    /// the two halves of one clip for "certainly one"): different people scored 0.12 on average
    /// and at most 0.60 in en_us (36,505 pairs), 0.30 on average with 99% under 0.51 in ru_ru
    /// (31,059 pairs, 0.08% at or above 0.62); halves of 3-5 s scored 0.74 / 0.78 on average,
    /// 90% / 94% of them at or above 0.62. All clip pairs together fall into two humps with the
    /// valley at 0.35-0.5, the upper hump (one reader's many clips) centred near 0.75. A
    /// centroid over a whole meeting's turns is steadier than a 3 s half, so misses are rarer
    /// in use than here.
    /// </remarks>
    public const float DefaultThreshold = 0.62f;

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
    /// <returns>Speaker ID to name, for the speakers that matched.</returns>
    public static IReadOnlyDictionary<string, string> Match(
        IReadOnlyDictionary<string, float[]> centroids,
        IReadOnlyList<Voiceprint> voiceprints,
        float threshold = DefaultThreshold)
    {
        var assignments = new Dictionary<string, string>(StringComparer.Ordinal);
        if (centroids.Count == 0 || voiceprints.Count == 0) { return assignments; }

        var candidates =
            from centroid in centroids
            from voiceprint in voiceprints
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
    public static IReadOnlyList<Voiceprint> Upsert(
        IReadOnlyList<Voiceprint> existing,
        string name,
        IReadOnlyList<float> embedding,
        DateTimeOffset now)
    {
        string cleanName = name.Trim();
        if (cleanName.Length == 0 || L2Normalize(embedding) is not { } normalized) { return existing; }

        var updated = existing.ToList();
        int index = updated.FindIndex(voiceprint =>
            string.Equals(voiceprint.Name, cleanName, StringComparison.CurrentCultureIgnoreCase)
            && voiceprint.Embedding.Length == normalized.Length);
        if (index >= 0)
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
            updated.Add(new Voiceprint(Guid.NewGuid(), cleanName, normalized, 1, now));
        }

        updated.Sort((left, right) => string.Compare(left.Name, right.Name, StringComparison.CurrentCultureIgnoreCase));
        return updated;
    }
}
