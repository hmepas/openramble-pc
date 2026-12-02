using System.Text;
using DictationCore;
using OpenRamble.AppCore;

namespace OpenRamble.AppCore.Tests;

/// <summary>Storing voice snippets: round-trips exactly, and unreadable never becomes empty.</summary>
public sealed class SnippetsStoreTests : IDisposable
{
    private readonly string directory;
    private readonly string path;
    private readonly SnippetsStore store;

    public SnippetsStoreTests()
    {
        directory = Path.Combine(Path.GetTempPath(), $"openramble-tests-{Guid.NewGuid()}");
        Directory.CreateDirectory(directory);
        path = Path.Combine(directory, "snippets.json");
        store = new SnippetsStore(path, () => DateTimeOffset.FromUnixTimeSeconds(1_700_000_000));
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

    private void Write(string json) => File.WriteAllBytes(path, Encoding.UTF8.GetBytes(json));

    [Fact]
    public void NoFileIsAnEmptyListWithoutAProblem()
    {
        SnippetsStore.Load loaded = store.Read();

        Assert.Empty(loaded.Snippets);
        Assert.Null(loaded.Problem);
    }

    [Fact]
    public void SavedSnippetsReadBackExactly()
    {
        VoiceSnippet[] items =
        [
            new("my calendar", "https://cal.com/mik"),
            new("sign off", "Best,\n  Pavel\n"),
        ];

        store.Save(items);
        SnippetsStore.Load loaded = store.Read();

        Assert.Null(loaded.Problem);
        Assert.Equal(items, loaded.Snippets);
        Assert.Contains("\"version\":1", File.ReadAllText(path, Encoding.UTF8));
    }

    [Fact]
    public void UnreadableFileIsQuarantinedAndLeftInPlace()
    {
        Write("{this is not json");

        SnippetsStore.Load loaded = store.Read();

        ReplacementsStore.Problem.Unreadable problem = Assert.IsType<ReplacementsStore.Problem.Unreadable>(loaded.Problem);
        Assert.Empty(loaded.Snippets);
        Assert.Equal("{this is not json", File.ReadAllText(problem.QuarantinePath, Encoding.UTF8));
        Assert.Equal("{this is not json", File.ReadAllText(path, Encoding.UTF8));
    }

    [Fact]
    public void NewerVersionIsHandsOff()
    {
        Write("""{"version": 99, "items": [{"shape": "unknown"}]}""");

        SnippetsStore.Load loaded = store.Read();

        Assert.Equal(new ReplacementsStore.Problem.WrittenByNewerVersion(99), loaded.Problem);
        Assert.Single(Directory.GetFiles(directory));
    }
}
