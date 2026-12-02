namespace DictationCore.Tests;

/// <summary>
/// Voiceprint arithmetic, enrollment and matching - upstream's
/// <c>testVoiceprintMatchingIsOneToOneAndStorePersists</c> and the rules it rests on.
/// </summary>
public sealed class VoiceprintsTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);

    /// <summary>Upstream's test helper: a unit vector along one axis, optionally nudged off it.</summary>
    private static float[] Basis(int axis, float jitter = 0, int dimension = 8)
    {
        float[] vector = new float[dimension];
        vector[axis] = 1;
        if (jitter != 0) { vector[(axis + 1) % dimension] = jitter; }
        return vector;
    }

    private static Voiceprint Saved(string name, float[] embedding) => new(Guid.NewGuid(), name, embedding, 1, Now);

    [Fact]
    public void MatchingIsOneToOneAndLeavesStrangersUnnamed()
    {
        IReadOnlyList<Voiceprint> saved = Voiceprints.Upsert([], "Anna", Basis(0), Now);
        saved = Voiceprints.Upsert(saved, "Grisha", Basis(1), Now);
        Assert.Equal(["Anna", "Grisha"], saved.Select(voiceprint => voiceprint.Name));

        IReadOnlyDictionary<string, string> matched = Voiceprints.Match(
            new Dictionary<string, float[]>
            {
                ["Speaker 1"] = Basis(1, jitter: 0.05f),
                ["Speaker 2"] = Basis(0, jitter: 0.05f),
                ["Speaker 3"] = Basis(2),
            },
            saved);

        Assert.Equal(new Dictionary<string, string> { ["Speaker 1"] = "Grisha", ["Speaker 2"] = "Anna" }, matched);
    }

    [Fact]
    public void OneVoiceprintNamesOnlyTheClosestOfTwoSimilarSpeakers()
    {
        Voiceprint anna = Saved("Anna", Basis(0));

        IReadOnlyDictionary<string, string> matched = Voiceprints.Match(
            new Dictionary<string, float[]> { ["Speaker 1"] = Basis(0, jitter: 0.3f), ["Speaker 2"] = Basis(0, jitter: 0.1f) },
            [anna]);

        Assert.Equal(new Dictionary<string, string> { ["Speaker 2"] = "Anna" }, matched);
    }

    [Fact]
    public void TheThresholdIsInclusiveAndUpstreams()
    {
        Assert.Equal(0.62f, Voiceprints.DefaultThreshold);
        float[] at = [0.62f, MathF.Sqrt(1 - (0.62f * 0.62f))];
        float[] below = [0.61f, MathF.Sqrt(1 - (0.61f * 0.61f))];
        Voiceprint saved = Saved("Anna", [1, 0]);

        float similarity = Voiceprints.CosineSimilarity(at, saved.Embedding);
        Assert.Equal(0.62f, similarity, 5);
        Assert.Equal("Anna", Voiceprints.Match(new Dictionary<string, float[]> { ["Speaker 1"] = at }, [saved], similarity)["Speaker 1"]);
        Assert.Empty(Voiceprints.Match(new Dictionary<string, float[]> { ["Speaker 1"] = below }, [saved]));
    }

    [Fact]
    public void ADifferentLengthOrEmptyVectorNeverMatches()
    {
        Voiceprint saved = Saved("Anna", Basis(0));

        Assert.Empty(Voiceprints.Match(new Dictionary<string, float[]> { ["Speaker 1"] = Basis(0, dimension: 4) }, [saved]));
        Assert.Empty(Voiceprints.Match(new Dictionary<string, float[]> { ["Speaker 1"] = [] }, [saved]));
        Assert.Empty(Voiceprints.Match(new Dictionary<string, float[]>(), [saved]));
    }

    [Fact]
    public void UpdatingANameBlendsItsCentroidByHowManySamplesItHas()
    {
        IReadOnlyList<Voiceprint> saved = Voiceprints.Upsert([], "Anna", [2, 0], Now);
        Assert.Equal([1f, 0f], saved[0].Embedding);
        Guid id = saved[0].Id;

        saved = Voiceprints.Upsert(saved, "  anna ", [0, 1], Now.AddDays(1));
        Voiceprint once = Assert.Single(saved);
        Assert.Equal(id, once.Id);
        Assert.Equal("anna", once.Name);
        Assert.Equal(2, once.SampleCount);
        Assert.Equal(Now.AddDays(1), once.UpdatedAt);
        Assert.Equal(1 / MathF.Sqrt(2), once.Embedding[0], 5);
        Assert.Equal(1 / MathF.Sqrt(2), once.Embedding[1], 5);

        // Two samples behind it now: a third moves it a third of the way, not half.
        Voiceprint twice = Assert.Single(Voiceprints.Upsert(saved, "Anna", [0, 1], Now));
        Assert.Equal(3, twice.SampleCount);
        Assert.True(twice.Embedding[1] > twice.Embedding[0]);
        Assert.Equal(1, twice.Embedding[0] * twice.Embedding[0] + twice.Embedding[1] * twice.Embedding[1], 5);
    }

    [Fact]
    public void ABlankNameOrUnusableEmbeddingChangesNothing()
    {
        IReadOnlyList<Voiceprint> saved = [Saved("Anna", [1, 0])];

        Assert.Same(saved, Voiceprints.Upsert(saved, "   ", [0, 1], Now));
        Assert.Same(saved, Voiceprints.Upsert(saved, "Boris", [0, 0], Now));
        Assert.Same(saved, Voiceprints.Upsert(saved, "Boris", [float.NaN, 1], Now));
        Assert.Same(saved, Voiceprints.Upsert(saved, "Boris", [], Now));
    }

    [Fact]
    public void CosineSimilarityIsClampedAndScaleFree()
    {
        Assert.Equal(1, Voiceprints.CosineSimilarity([3, 4], [6, 8]), 5);
        Assert.Equal(-1, Voiceprints.CosineSimilarity([1, 0], [-2, 0]), 5);
        Assert.Equal(0, Voiceprints.CosineSimilarity([1, 0], [0, 0]));
        Assert.Equal(0, Voiceprints.CosineSimilarity([1, 0], [1, 0, 0]));
    }
}
