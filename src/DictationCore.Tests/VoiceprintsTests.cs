namespace DictationCore.Tests;

/// <summary>
/// Voiceprint arithmetic, enrollment and matching - upstream's
/// <c>testVoiceprintMatchingIsOneToOneAndStorePersists</c> and the rules it rests on.
/// </summary>
public sealed class VoiceprintsTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
    private const string Model = "campplus";

    /// <summary>Upstream's test helper: a unit vector along one axis, optionally nudged off it.</summary>
    private static float[] Basis(int axis, float jitter = 0, int dimension = 8)
    {
        float[] vector = new float[dimension];
        vector[axis] = 1;
        if (jitter != 0) { vector[(axis + 1) % dimension] = jitter; }
        return vector;
    }

    private static Voiceprint Saved(string name, float[] embedding) => new(Guid.NewGuid(), name, embedding, 1, Now, Model);

    [Fact]
    public void MatchingIsOneToOneAndLeavesStrangersUnnamed()
    {
        IReadOnlyList<Voiceprint> saved = Voiceprints.Upsert([], "Anna", Basis(0), Model, Now);
        saved = Voiceprints.Upsert(saved, "Grisha", Basis(1), Model, Now);
        Assert.Equal(["Anna", "Grisha"], saved.Select(voiceprint => voiceprint.Name));

        IReadOnlyDictionary<string, string> matched = Voiceprints.Match(
            new Dictionary<string, float[]>
            {
                ["Speaker 1"] = Basis(1, jitter: 0.05f),
                ["Speaker 2"] = Basis(0, jitter: 0.05f),
                ["Speaker 3"] = Basis(2),
            },
            Model,
            saved);

        Assert.Equal(new Dictionary<string, string> { ["Speaker 1"] = "Grisha", ["Speaker 2"] = "Anna" }, matched);
    }

    [Fact]
    public void OneVoiceprintNamesOnlyTheClosestOfTwoSimilarSpeakers()
    {
        Voiceprint anna = Saved("Anna", Basis(0));

        IReadOnlyDictionary<string, string> matched = Voiceprints.Match(
            new Dictionary<string, float[]> { ["Speaker 1"] = Basis(0, jitter: 0.3f), ["Speaker 2"] = Basis(0, jitter: 0.1f) },
            Model,
            [anna]);

        Assert.Equal(new Dictionary<string, string> { ["Speaker 2"] = "Anna" }, matched);
    }

    [Fact]
    public void TheThresholdIsInclusiveAndCalibratedForCamPlusPlus()
    {
        Assert.Equal(0.70f, Voiceprints.DefaultThreshold);
        float[] at = [0.70f, MathF.Sqrt(1 - (0.70f * 0.70f))];
        float[] below = [0.69f, MathF.Sqrt(1 - (0.69f * 0.69f))];
        Voiceprint saved = Saved("Anna", [1, 0]);

        float similarity = Voiceprints.CosineSimilarity(at, saved.Embedding);
        Assert.Equal(0.70f, similarity, 5);
        Assert.Equal("Anna", Voiceprints.Match(new Dictionary<string, float[]> { ["Speaker 1"] = at }, Model, [saved], similarity)["Speaker 1"]);
        Assert.Empty(Voiceprints.Match(new Dictionary<string, float[]> { ["Speaker 1"] = below }, Model, [saved]));
    }

    [Fact]
    public void ADifferentLengthOrEmptyVectorNeverMatches()
    {
        Voiceprint saved = Saved("Anna", Basis(0));

        Assert.Empty(Voiceprints.Match(new Dictionary<string, float[]> { ["Speaker 1"] = Basis(0, dimension: 4) }, Model, [saved]));
        Assert.Empty(Voiceprints.Match(new Dictionary<string, float[]> { ["Speaker 1"] = [] }, Model, [saved]));
        Assert.Empty(Voiceprints.Match(new Dictionary<string, float[]>(), Model, [saved]));
    }

    [Fact]
    public void AnotherModelsVoiceprintNeverMatches()
    {
        Voiceprint wespeaker = Saved("Anna", Basis(0)) with { Model = null };
        Voiceprint other = Saved("Boris", Basis(1)) with { Model = "another" };

        Assert.Empty(Voiceprints.Match(
            new Dictionary<string, float[]> { ["Speaker 1"] = Basis(0), ["Speaker 2"] = Basis(1) },
            Model,
            [wespeaker, other]));
    }

    [Fact]
    public void AnotherModelsVoiceprintIsReplacedNotBlended()
    {
        Voiceprint old = Saved("Anna", Basis(0)) with { Model = null, SampleCount = 5 };

        Voiceprint renewed = Assert.Single(Voiceprints.Upsert([old], "anna", Basis(1), Model, Now.AddDays(1)));

        Assert.Equal(old.Id, renewed.Id);
        Assert.Equal(Model, renewed.Model);
        Assert.Equal(Basis(1), renewed.Embedding);
        Assert.Equal(1, renewed.SampleCount);
        Assert.Equal(Now.AddDays(1), renewed.UpdatedAt);
        Assert.Equal(Model, Assert.Single(Voiceprints.Upsert([], "Boris", Basis(2), Model, Now)).Model);
    }

    [Fact]
    public void UpdatingANameBlendsItsCentroidByHowManySamplesItHas()
    {
        IReadOnlyList<Voiceprint> saved = Voiceprints.Upsert([], "Anna", [2, 0], Model, Now);
        Assert.Equal([1f, 0f], saved[0].Embedding);
        Guid id = saved[0].Id;

        saved = Voiceprints.Upsert(saved, "  anna ", [0, 1], Model, Now.AddDays(1));
        Voiceprint once = Assert.Single(saved);
        Assert.Equal(id, once.Id);
        Assert.Equal("anna", once.Name);
        Assert.Equal(2, once.SampleCount);
        Assert.Equal(Now.AddDays(1), once.UpdatedAt);
        Assert.Equal(1 / MathF.Sqrt(2), once.Embedding[0], 5);
        Assert.Equal(1 / MathF.Sqrt(2), once.Embedding[1], 5);

        // Two samples behind it now: a third moves it a third of the way, not half.
        Voiceprint twice = Assert.Single(Voiceprints.Upsert(saved, "Anna", [0, 1], Model, Now));
        Assert.Equal(3, twice.SampleCount);
        Assert.True(twice.Embedding[1] > twice.Embedding[0]);
        Assert.Equal(1, twice.Embedding[0] * twice.Embedding[0] + twice.Embedding[1] * twice.Embedding[1], 5);
    }

    [Fact]
    public void ABlankNameOrUnusableEmbeddingChangesNothing()
    {
        IReadOnlyList<Voiceprint> saved = [Saved("Anna", [1, 0])];

        Assert.Same(saved, Voiceprints.Upsert(saved, "   ", [0, 1], Model, Now));
        Assert.Same(saved, Voiceprints.Upsert(saved, "Boris", [0, 0], Model, Now));
        Assert.Same(saved, Voiceprints.Upsert(saved, "Boris", [float.NaN, 1], Model, Now));
        Assert.Same(saved, Voiceprints.Upsert(saved, "Boris", [], Model, Now));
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
