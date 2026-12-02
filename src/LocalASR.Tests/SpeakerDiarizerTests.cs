using DictationCore;

namespace LocalASR.Tests;

public class SpeakerDiarizerTests
{
    [Fact]
    public void DiarizationManifestsAreValidAndListWhatTheDiarizerLoads()
    {
        // Parsing alone runs every decoder check: full revision, sizes, sums, safe paths.
        ModelManifest segmentation = ModelManifest.BundledDiarizationSegmentation();
        ModelManifest embedding = ModelManifest.BundledSpeakerEmbedding();

        Assert.Equal("csukuangfj/sherpa-onnx-pyannote-segmentation-3-0", segmentation.Repository);
        Assert.Equal([SpeakerDiarizer.SegmentationFile], segmentation.Files.Select(file => file.Path));
        Assert.Equal("csukuangfj/speaker-embedding-models", embedding.Repository);
        Assert.Equal([SpeakerDiarizer.EmbeddingFile], embedding.Files.Select(file => file.Path));

        // The model ID names the install folder: the WeSpeaker one's must not count as installed.
        Assert.NotEqual("wespeaker-en-voxceleb-resnet34-lm", embedding.ModelID);
    }

    [Fact]
    public void DiarizationModelsDownloadFromApprovedHosts()
    {
        var policy = new ModelDownloadPolicy();
        foreach (ModelManifest manifest in new[] { ModelManifest.BundledDiarizationSegmentation(), ModelManifest.BundledSpeakerEmbedding() })
        {
            Assert.All(manifest.Files.SelectMany(manifest.DownloadURLs), url => Assert.True(policy.Allows(url)));
        }
    }

    [Fact]
    public void MissingModelFilesAreRefusedBeforeTheLibrarySeesThem()
    {
        string empty = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Assert.Throws<FileNotFoundException>(() => new SpeakerDiarizer(empty, empty));
        }
        finally
        {
            Directory.Delete(empty);
        }
    }

    [Fact]
    public void SpeakersAreRenumberedByFirstAppearanceInTimeOrder()
    {
        IReadOnlyList<SpeakerTurn> turns = SpeakerDiarizer.Renumber(
        [
            new(5, 6, 0),
            new(0, 1, 3),
            new(2, 3, 0),
            new(4, 4, 7), // empty, dropped
        ]);

        Assert.Equal([new(0, 1, 0), new(2, 3, 1), new(5, 6, 1)], turns);
    }

    [Fact]
    public void ClustersWithLittleSpeechAreSmallByTimeOrByShare()
    {
        // 200 s, 100 s and 9 s of speech: 9 s is under 15 s.
        Assert.Equal([2], SpeakerDiarizer.SmallClusters([new(0, 200, 0), new(200, 300, 1), new(300, 309, 2)]));

        // 29 s in all: 5% is 1.45 s, so two 14 s voices both stand and a 1 s one does not.
        Assert.Equal([2], SpeakerDiarizer.SmallClusters([new(0, 14, 0), new(14, 28, 1), new(28, 29, 2)]));

        // Nothing big enough to merge into: left alone.
        Assert.Empty(SpeakerDiarizer.SmallClusters([new(0, 1, 0)]));
    }

    [Fact]
    public void ASmallClusterJoinsTheClusterWithTheClosestVoice()
    {
        IReadOnlyList<SpeakerTurn> turns =
        [
            new(0, 6, 7),     // the first sentence, split off: 6 s
            new(6, 140, 3),
            new(140, 270, 5),
            new(270, 400, 3),
        ];
        var centroids = new Dictionary<int, float[]>
        {
            [7] = Unit(0.9f, 0.1f, 0.42f),
            [3] = Unit(0.8f, 0.6f, 0),
            [5] = Unit(0.6f, 0, 0.8f),
        };

        IReadOnlyList<SpeakerTurn> merged = SpeakerDiarizer.MergeSmallClusters(turns, centroids);

        // Next to 3's turn in time, but its voice is closer to 5's (0.88 against 0.78).
        Assert.Equal([new(0, 6, 5), new(6, 140, 3), new(140, 270, 5), new(270, 400, 3)], merged);
    }

    [Fact]
    public void AClusterTooShortForACentroidJoinsWhoeverSpeaksNearestInTime()
    {
        IReadOnlyList<SpeakerTurn> turns =
        [
            new(0, 30, 0),
            new(30, 60, 1),
            new(61, 61.4, 2),   // just after 1: joins 1
            new(89.9, 90.3, 2), // overlapping 0's turn: joins 0
            new(90, 120, 0),
        ];
        var centroids = new Dictionary<int, float[]> { [0] = Unit(1, 0), [1] = Unit(0, 1) };

        IReadOnlyList<SpeakerTurn> merged = SpeakerDiarizer.MergeSmallClusters(turns, centroids);

        Assert.Equal([0, 1, 1, 0, 0], merged.Select(turn => turn.Speaker));
    }

    [Fact]
    public void WithNoSmallClusterTheTurnsStayAsTheyAre()
    {
        IReadOnlyList<SpeakerTurn> turns = [new(0, 30, 1), new(30, 60, 0)];

        Assert.Same(turns, SpeakerDiarizer.MergeSmallClusters(turns, new Dictionary<int, float[]>()));
    }

    private static float[] Unit(params float[] vector) => Voiceprints.L2Normalize(vector)!;

    /// <summary>
    /// Two voices, alternating: a local recording of one person and the model repository's
    /// English sample. Told there are two speakers, the diarizer must put each voice's stretches
    /// under one label and the two voices under different ones.
    /// </summary>
    [DiarizationModelFact]
    public Task TwoAlternatingVoicesBecomeTwoSpeakers() => TwoAlternatingVoices(speakerCount: 2);

    /// <summary>
    /// The same without being told how many: the default threshold alone must find two. sherpa-onnx's
    /// own default (0.5) found three here, which is what moved <see cref="SpeakerDiarizer.DefaultThreshold"/>.
    /// </summary>
    [DiarizationModelFact]
    public Task TwoAlternatingVoicesBecomeTwoSpeakersAtTheDefaultThreshold() => TwoAlternatingVoices(speakerCount: null);

    private static async Task TwoAlternatingVoices(int? speakerCount)
    {
        var reader = new AudioFileReader();
        float[] voice = reader.Samples(DiarizationModelFactAttribute.Voice!);
        float[] other = reader.Samples(Path.Combine(AppContext.BaseDirectory, "Fixtures", "en.wav"));
        var audio = new List<float>();
        var regions = new List<(double Start, double End, bool IsVoice)>();
        foreach ((float[] part, bool isVoice) in new[] { (voice, true), (other, false), (voice, true), (other, false) })
        {
            double start = audio.Count / (double)SpeakerDiarizer.SampleRate;
            audio.AddRange(part);
            regions.Add((start, audio.Count / (double)SpeakerDiarizer.SampleRate, isVoice));
        }

        using var diarizer = new SpeakerDiarizer(DiarizationModelFactAttribute.Segmentation!, DiarizationModelFactAttribute.Embedding!);
        IReadOnlyList<SpeakerTurn> turns = await diarizer.Diarize([.. audio], speakerCount);

        Assert.Equal(2, turns.Select(turn => turn.Speaker).Distinct().Count());
        int?[] labels = [.. regions.Select(region => SpeakerAttribution.SpeakerFor(region.Start, region.End, turns))];
        Assert.All(labels, label => Assert.NotNull(label));
        Assert.Equal(labels[0], labels[2]);
        Assert.Equal(labels[1], labels[3]);
        Assert.NotEqual(labels[0], labels[1]);
    }

    [DiarizationModelFact]
    public async Task ACancelledRunReturnsAtOnceAndTheNextOneStillWorks()
    {
        float[] audio = new AudioFileReader().Samples(DiarizationModelFactAttribute.Voice!);
        using var diarizer = new SpeakerDiarizer(DiarizationModelFactAttribute.Segmentation!, DiarizationModelFactAttribute.Embedding!);

        using var cancellation = new CancellationTokenSource();

        // Cancelled from inside the library's own progress callback, while the run is in flight.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => diarizer.Diarize(audio, progress: new CancelOnReport(cancellation), cancellationToken: cancellation.Token));
        Assert.True(cancellation.IsCancellationRequested);
        Assert.NotEmpty(await diarizer.Diarize(audio));
    }

    [DiarizationModelFact]
    public async Task ARunPausesWhileSomeoneDictates()
    {
        float[] audio = new AudioFileReader().Samples(DiarizationModelFactAttribute.Voice!);
        string folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            using var priority = new DictationPriority(Path.Combine(folder, DictationPriority.FileName));
            using var diarizer = new SpeakerDiarizer(
                DiarizationModelFactAttribute.Segmentation!, DiarizationModelFactAttribute.Embedding!, priority);
            using var started = new ManualResetEventSlim();

            // A take begins mid-run: the first progress report is where the library has handed
            // control back, and the callback must hold it there.
            Task<IReadOnlyList<SpeakerTurn>> run = diarizer.Diarize(audio, progress: new DictateOnReport(priority, started));
            Assert.True(started.Wait(TimeSpan.FromSeconds(30)));
            await Task.Delay(300);
            Assert.False(run.IsCompleted);

            priority.SetActive(false);
            Assert.NotEmpty(await run.WaitAsync(TimeSpan.FromSeconds(30)));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private sealed class DictateOnReport(DictationPriority priority, ManualResetEventSlim started) : IProgress<double>
    {
        public void Report(double value)
        {
            if (started.IsSet) { return; }
            priority.SetActive(true);
            started.Set();
        }
    }

    private sealed class CancelOnReport(CancellationTokenSource cancellation) : IProgress<double>
    {
        public void Report(double value) => cancellation.Cancel();
    }
}

/// <summary>
/// A fact that needs the two diarization models and a local recording of a voice that is not
/// the English fixture's, and is skipped without them. No such recording ships: a fixture in Git
/// may not be a person's voice.
/// </summary>
/// <remarks>
/// Models: <c>OPENRAMBLE_DIARIZATION_DIR</c>, else <c>~/.cache/or-diar</c>, holding both files
/// side by side; else the app's own model store. Voice: <c>OPENRAMBLE_DIARIZATION_VOICE</c>, else
/// <c>voice.wav</c> in that same cache folder.
/// </remarks>
[AttributeUsage(AttributeTargets.Method)]
public sealed class DiarizationModelFactAttribute : FactAttribute
{
    private static readonly string Cache = Environment.GetEnvironmentVariable("OPENRAMBLE_DIARIZATION_DIR") is { Length: > 0 } configured
        ? configured
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "or-diar");

    public DiarizationModelFactAttribute()
    {
        if (Segmentation is null || Embedding is null)
        {
            Skip = "The diarization models are not installed. Put model.onnx and "
                + $"{SpeakerDiarizer.EmbeddingFile} into ~/.cache/or-diar or set OPENRAMBLE_DIARIZATION_DIR.";
        }
        else if (Voice is null)
        {
            Skip = "No second voice. Set OPENRAMBLE_DIARIZATION_VOICE to a recording of someone "
                + "other than the en.wav fixture's speaker.";
        }
    }

    public static string? Segmentation => Find(SpeakerDiarizer.SegmentationFile, ModelManifest.BundledDiarizationSegmentation());

    public static string? Embedding => Find(SpeakerDiarizer.EmbeddingFile, ModelManifest.BundledSpeakerEmbedding());

    public static string? Voice
    {
        get
        {
            string? path = Environment.GetEnvironmentVariable("OPENRAMBLE_DIARIZATION_VOICE");
            path = string.IsNullOrEmpty(path) ? Path.Combine(Cache, "voice.wav") : path;
            return File.Exists(path) ? path : null;
        }
    }

    private static string? Find(string file, ModelManifest manifest)
    {
        if (File.Exists(Path.Combine(Cache, file))) { return Cache; }
        string installed = new ModelInstallLayout(manifest).EngineDirectory;
        return File.Exists(Path.Combine(installed, file)) ? installed : null;
    }
}
