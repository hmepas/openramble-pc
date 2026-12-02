using DictationCore;
using OpenRamble.AppCore;

namespace OpenRamble.AppCore.Tests;

/// <summary>Storing voiceprints: round-trips exactly, and unreadable never becomes empty.</summary>
public sealed class VoiceprintStoreTests : IDisposable
{
    private readonly string directory;
    private readonly string path;
    private readonly VoiceprintStore store;

    public VoiceprintStoreTests()
    {
        directory = Path.Combine(Path.GetTempPath(), $"openramble-tests-{Guid.NewGuid()}");
        path = Path.Combine(directory, "Support", "voiceprints.json");
        store = new VoiceprintStore(path, () => DateTimeOffset.FromUnixTimeSeconds(1_700_000_000));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp directory is not worth failing a test run over.
        }
    }

    [Fact]
    public void NoFileIsAnEmptyListWithoutAProblem()
    {
        VoiceprintStore.Load loaded = store.Read();

        Assert.Empty(loaded.Voiceprints);
        Assert.Null(loaded.Problem);
    }

    [Fact]
    public void SavedVoiceprintsReadBackExactly()
    {
        var anna = new Voiceprint(Guid.NewGuid(), "Anna", [0.6f, -0.8f, 1e-7f], 3, DateTimeOffset.FromUnixTimeSeconds(1_700_000_123), "campplus");
        var grisha = new Voiceprint(Guid.NewGuid(), "Grisha", [0f, 1f, 0f], 1, DateTimeOffset.FromUnixTimeSeconds(1_700_000_456), "campplus");

        store.Save([anna, grisha]);
        VoiceprintStore.Load loaded = store.Read();

        Assert.Null(loaded.Problem);
        Assert.Equal(2, loaded.Voiceprints.Count);
        foreach ((Voiceprint expected, Voiceprint actual) in new[] { anna, grisha }.Zip(loaded.Voiceprints))
        {
            Assert.Equal(expected.Id, actual.Id);
            Assert.Equal(expected.Name, actual.Name);
            Assert.Equal(expected.Embedding, actual.Embedding);
            Assert.Equal(expected.SampleCount, actual.SampleCount);
            Assert.Equal(expected.UpdatedAt, actual.UpdatedAt);
            Assert.Equal("campplus", actual.Model);
        }

        Assert.Contains("\"version\":1", File.ReadAllText(path), StringComparison.Ordinal);
        Assert.Contains("\"model\":\"campplus\"", File.ReadAllText(path), StringComparison.Ordinal);
        Assert.False(File.Exists(path + ".new"));
    }

    /// <summary>A file from before the model was recorded (WeSpeaker's) reads, with no model.</summary>
    [Fact]
    public void AVoiceprintSavedWithoutAModelReadsAsNoModel()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(
            path,
            """{"version":1,"items":[{"id":"00000000-0000-0000-0000-000000000001","name":"Anna","embedding":[0.6,-0.8],"sampleCount":2,"updatedAt":"2023-11-14T22:13:20+00:00"}]}""");

        VoiceprintStore.Load loaded = store.Read();

        Assert.Null(loaded.Problem);
        Voiceprint anna = Assert.Single(loaded.Voiceprints);
        Assert.Equal("Anna", anna.Name);
        Assert.Null(anna.Model);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("[]")]
    [InlineData("{\"version\":1,\"items\":[{\"id\":\"00000000-0000-0000-0000-000000000001\"}]}")]
    public void AnUnreadableFileIsCopiedAsideAndReportedNotEmptied(string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, json);

        VoiceprintStore.Load loaded = store.Read();

        Assert.Empty(loaded.Voiceprints);
        var unreadable = Assert.IsType<ReplacementsStore.Problem.Unreadable>(loaded.Problem);
        Assert.Equal($"{path}.unreadable.20231114T221320Z", unreadable.QuarantinePath);
        Assert.Equal(json, File.ReadAllText(unreadable.QuarantinePath));
        Assert.Equal(json, File.ReadAllText(path));
    }

    [Fact]
    public void AFileFromANewerVersionIsLeftAlone()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{\"version\":2,\"items\":[]}");

        VoiceprintStore.Load loaded = store.Read();

        Assert.Equal(2, Assert.IsType<ReplacementsStore.Problem.WrittenByNewerVersion>(loaded.Problem).Version);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.unreadable.*"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{ not json")]
    [InlineData("{\"version\":2,\"items\":[]}")]
    public void ReadingOnlyGivesNoneForAMissingOrUnusableFileAndWritesNothing(string? json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (json is not null) { File.WriteAllText(path, json); }

        Assert.Empty(store.ReadOnly());
        Assert.Equal(json is null ? [] : [path], Directory.GetFiles(Path.GetDirectoryName(path)!));
    }

    [Fact]
    public void ReadingOnlyGivesTheSavedVoiceprints()
    {
        var anna = new Voiceprint(Guid.NewGuid(), "Anna", [0.6f, -0.8f], 2, DateTimeOffset.FromUnixTimeSeconds(1_700_000_123), "campplus");
        store.Save([anna]);

        Assert.Equal("Anna", Assert.Single(store.ReadOnly()).Name);
    }
}
