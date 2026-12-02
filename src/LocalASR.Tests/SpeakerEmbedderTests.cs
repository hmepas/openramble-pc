using DictationCore;

namespace LocalASR.Tests;

public class SpeakerEmbedderTests
{
    private const int Rate = SpeakerDiarizer.SampleRate;

    [Fact]
    public void MissingModelFileIsRefusedBeforeTheLibrarySeesIt()
    {
        string empty = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Assert.Throws<FileNotFoundException>(() => new SpeakerEmbedder(empty));
        }
        finally
        {
            Directory.Delete(empty);
        }
    }

    [Fact]
    public void ShortTurnsAreSkippedLongOnesCutAndEachSpeakerCapped()
    {
        IReadOnlyDictionary<int, IReadOnlyList<(int Start, int Length)>> pieces = SpeakerEmbedder.Pieces(
            [
                new(0, 1, 0),        // too short
                new(2, 25, 0),       // 23 s: 10 + 10 + 3
                new(30, 32, 0),      // 2 s
                new(40, 41.4, 1),    // too short: speaker 1 has nothing
                new(50, 130, 2),     // 80 s: capped at 60
                new(200, 210, 3),    // past the end of the audio: clipped to nothing
            ],
            sampleCount: 150 * Rate);

        Assert.Equal([0, 2], pieces.Keys.Order());
        Assert.Equal([(2 * Rate, 10 * Rate), (12 * Rate, 10 * Rate), (22 * Rate, 3 * Rate), (30 * Rate, 2 * Rate)], pieces[0]);
        Assert.Equal(60 * Rate, pieces[2].Sum(piece => piece.Length));
        Assert.Equal(6, pieces[2].Count);
    }

    [Fact]
    public void TheLongestTurnsGoFirstWhenTheBudgetRunsOut()
    {
        IReadOnlyDictionary<int, IReadOnlyList<(int Start, int Length)>> pieces = SpeakerEmbedder.Pieces(
            [new(0, 5, 0), new(10, 69, 0)],
            sampleCount: 100 * Rate);

        // 59 s from the long turn, then only 1 s of budget left: too little for another piece.
        Assert.Equal(59 * Rate, pieces[0].Sum(piece => piece.Length));
        Assert.All(pieces[0], piece => Assert.True(piece.Start >= 10 * Rate));
    }

    /// <summary>
    /// A voiceprint taken from one FLEURS clip names the same reader in another clip (a different
    /// sentence) and not a second reader heard in the same recording. FLEURS names no speakers:
    /// the pair is a woman's two sentences in en_us dev that both CAM++ (0.94) and 3D-Speaker's
    /// ERes2NetV2 (0.95) put closest, where no man and woman there score above 0.30 with CAM++;
    /// the stranger a man's clip.
    /// </summary>
    [FleursSpeakersFact]
    public async Task AVoiceprintRecognisesTheSameReaderInAnotherClipAndNotSomeoneElse()
    {
        var reader = new AudioFileReader();
        float[] enrolled = reader.Samples(FleursSpeakersFactAttribute.Clip(FleursSpeakersFactAttribute.SameReaderFirst));
        float[] again = reader.Samples(FleursSpeakersFactAttribute.Clip(FleursSpeakersFactAttribute.SameReaderSecond));
        float[] stranger = reader.Samples(FleursSpeakersFactAttribute.Clip(FleursSpeakersFactAttribute.Stranger));
        using var embedder = new SpeakerEmbedder(DiarizationModelFactAttribute.Embedding!);

        float[] voice = Assert.IsType<float[]>(await embedder.EmbedWhole(enrolled));
        IReadOnlyList<Voiceprint> saved = Voiceprints.Upsert([], "Reader", voice, SpeakerEmbedder.ModelId, DateTimeOffset.UtcNow);

        // One recording, two people: the reader again, then the stranger.
        double split = again.Length / (double)Rate;
        IReadOnlyDictionary<int, float[]> centroids = await embedder.Embed(
            [.. again, .. stranger],
            [new(0, split, 0), new(split, split + (stranger.Length / (double)Rate), 1)]);

        Assert.Equal([0, 1], centroids.Keys.Order());
        float same = Voiceprints.CosineSimilarity(voice, centroids[0]);
        float other = Voiceprints.CosineSimilarity(voice, centroids[1]);
        IReadOnlyDictionary<string, string> matched = Voiceprints.Match(
            centroids.ToDictionary(pair => SpeakerAttribution.SpeakerId(pair.Key), pair => pair.Value),
            SpeakerEmbedder.ModelId,
            saved);
        Assert.True(
            matched.Count == 1 && matched.GetValueOrDefault("Speaker 1") == "Reader",
            $"same reader {same:F3}, stranger {other:F3}, threshold {Voiceprints.DefaultThreshold}");
    }
}

/// <summary>
/// A fact that needs the speaker embedding model (as <see cref="DiarizationModelFactAttribute"/>
/// finds it) and three FLEURS en_us dev clips in <c>~/.cache/openramble-win/fleurs</c>, or
/// <c>OPENRAMBLE_FLEURS_DIR</c>; skipped without them.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class FleursSpeakersFactAttribute : FactAttribute
{
    public const string SameReaderFirst = "277646268559846549.wav";
    public const string SameReaderSecond = "89504047496701392.wav";
    public const string Stranger = "10511964668971448587.wav";

    private static readonly string Folder = Path.Combine(
        Environment.GetEnvironmentVariable("OPENRAMBLE_FLEURS_DIR") is { Length: > 0 } configured
            ? configured
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "openramble-win", "fleurs"),
        "en_us",
        "dev");

    public FleursSpeakersFactAttribute()
    {
        if (DiarizationModelFactAttribute.Embedding is null)
        {
            Skip = $"The speaker embedding model is not installed. Put {SpeakerDiarizer.EmbeddingFile} into ~/.cache/or-diar.";
        }
        else if (!new[] { SameReaderFirst, SameReaderSecond, Stranger }.All(name => File.Exists(Clip(name))))
        {
            Skip = "The FLEURS en_us dev clips are not there. Set OPENRAMBLE_FLEURS_DIR.";
        }
    }

    public static string Clip(string name) => Path.Combine(Folder, name);
}
