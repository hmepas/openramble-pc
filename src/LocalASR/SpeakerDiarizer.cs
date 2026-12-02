using DictationCore;
using SherpaOnnx;

namespace LocalASR;

/// <summary>
/// Who spoke when, offline: sherpa-onnx's speaker diarization over a whole recording.
/// </summary>
/// <remarks>
/// <para>
/// The local substitute for upstream's <c>CoreMLSpeakerDiarizer</c>. The networks are the same
/// segmentation network - pyannote segmentation 3.0 over sliding windows - but the embeddings are
/// 3D-Speaker's CAM++ rather than WeSpeaker's (see <see cref="ModelManifest.BundledSpeakerEmbedding"/>),
/// and the windowing, embedding and clustering all run inside one sherpa-onnx call, so upstream's
/// own average-linkage clustering is not ported; sherpa-onnx's fast clustering takes its place,
/// with either a known speaker count or a distance threshold.
/// </para>
/// <para>
/// When the count is not known, the clusters are cleaned up afterwards: blips shorter than
/// <see cref="MinimumTurnSeconds"/> go, and a cluster with too little speech to be a participant
/// (<see cref="SmallClusterSeconds"/>) joins the cluster whose voice it is closest to.
/// </para>
/// <para>
/// Background work by nature, so it yields to dictation: the library calls back after every
/// embedding (the bulk of the cost), and while <see cref="DictationPriority"/> says someone is
/// dictating, that callback simply waits. The library ignores the callback's return value, so a
/// run cannot be stopped from the inside: cancelling completes the returned task at once, and
/// the run already in the library finishes on its own thread and is thrown away. The next run
/// and <see cref="Dispose"/> wait for it, because they share its native handle.
/// </para>
/// </remarks>
public sealed class SpeakerDiarizer : IDisposable
{
    /// <summary>The only rate the models accept: 16 kHz mono.</summary>
    public const int SampleRate = 16_000;

    /// <summary>The segmentation model's file, as <see cref="ModelManifest.BundledDiarizationSegmentation"/> installs it.</summary>
    public const string SegmentationFile = "model.onnx";

    /// <summary>The embedding model's file, as <see cref="ModelManifest.BundledSpeakerEmbedding"/> installs it.</summary>
    public const string EmbeddingFile = "3dspeaker_speech_campplus_sv_zh_en_16k-common_advanced.onnx";

    /// <summary>
    /// Clustering distance threshold when the speaker count is unknown; smaller splits into more
    /// speakers.
    /// </summary>
    /// <remarks>
    /// Measured with CAM++ and the small-cluster merge (<see cref="SmallClusterSeconds"/>). On an
    /// 8-minute call of three men, every value from 0.6 to 1.0 found the three of them; 1.1
    /// merged two into one. On interleaved 7 s turns of FLEURS readers (2 and 3 people, 96-143 s,
    /// English and Russian) the count was right for 1 set in 10 at 0.6, 5 at 0.75, 8 at 0.9, 9
    /// at 0.95-1.0 and 6 at 1.1, where it started merging people. 0.9 keeps a margin from that
    /// edge: over-splitting is the safer error, since two labels for one person read as such
    /// and one label for two people hides someone. sherpa-onnx's own default of 0.5 over-splits
    /// even more, and upstream's 0.42 is an average-linkage distance over its own windows, a
    /// different clustering.
    /// </remarks>
    public const float DefaultThreshold = 0.9f;

    /// <summary>Shorter turns are dropped: a frame or two of the segmentation network, not speech.</summary>
    public const double MinimumTurnSeconds = 0.1;

    /// <summary>
    /// A cluster with less speech than this, or than <see cref="SmallClusterShare"/> of all the
    /// speech when that is less, is merged into another when the speaker count is not known.
    /// </summary>
    /// <remarks>
    /// The clustering splits a voice off for a sentence or two - a person's first words before
    /// the room settles, a laugh, a fragment under someone else - and leaves sub-second clusters
    /// of nobody. On an 8-minute three-person call they came to 9 s and 0.4 s, against 64 s for
    /// the quietest real participant. 15 s is past both and still a fraction of what anyone who
    /// takes part in a meeting says; the share keeps it from swallowing a real speaker in a
    /// recording of a minute or less.
    /// </remarks>
    public const double SmallClusterSeconds = 15;

    /// <summary>See <see cref="SmallClusterSeconds"/>.</summary>
    public const double SmallClusterShare = 0.05;

    private readonly string segmentationModel;
    private readonly string embeddingDirectory;
    private readonly string embeddingModel;
    private readonly DictationPriority? priority;
    private readonly int numThreads;

    /// <summary>One run at a time on the one native handle, including a cancelled run still finishing.</summary>
    private readonly SemaphoreSlim gate = new(1, 1);
    private OfflineSpeakerDiarization? engine;
    private SpeakerEmbedder? embedder;
    private bool disposed;

    /// <param name="segmentationDirectory">The installed segmentation model folder.</param>
    /// <param name="embeddingDirectory">The installed embedding model folder.</param>
    /// <param name="priority">When given, the run pauses while anyone dictates.</param>
    /// <param name="numThreads">ONNX Runtime threads for each of the two networks.</param>
    /// <exception cref="FileNotFoundException">A model file is missing. Checked here because the
    /// library does not report a failed load: it hands back a null handle the next call crashes on.</exception>
    public SpeakerDiarizer(
        string segmentationDirectory,
        string embeddingDirectory,
        DictationPriority? priority = null,
        int numThreads = 2)
    {
        segmentationModel = Path.Combine(segmentationDirectory, SegmentationFile);
        this.embeddingDirectory = embeddingDirectory;
        embeddingModel = Path.Combine(embeddingDirectory, EmbeddingFile);
        foreach (string model in new[] { segmentationModel, embeddingModel })
        {
            if (!File.Exists(model))
            {
                throw new FileNotFoundException("a speaker diarization model file is missing", model);
            }
        }

        this.priority = priority;
        this.numThreads = numThreads;
    }

    /// <summary>
    /// Find the speakers in 16 kHz mono samples.
    /// </summary>
    /// <param name="speakerCount">How many people spoke, when known; otherwise <paramref name="threshold"/> decides.</param>
    /// <param name="threshold">Clustering distance threshold, used when the count is not known.</param>
    /// <param name="progress">Fraction of the embedding work done, from the run's own thread.</param>
    /// <returns>Turns in time order; speakers numbered from zero in order of first appearance.</returns>
    public async Task<IReadOnlyList<SpeakerTurn>> Diarize(
        float[] samples,
        int? speakerCount = null,
        float threshold = DefaultThreshold,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (speakerCount is <= 0) { throw new ArgumentOutOfRangeException(nameof(speakerCount)); }

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        Task<IReadOnlyList<SpeakerTurn>> run;
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (priority is not null) { await priority.WaitForTurn(cancellationToken).ConfigureAwait(false); }
            cancellationToken.ThrowIfCancellationRequested();
            run = DedicatedThread.Run(
                () => Run(samples, speakerCount, threshold, progress, cancellationToken),
                "Speaker diarization");
        }
        catch
        {
            gate.Release();
            throw;
        }

        // The gate opens when the native run ends, not when the caller stops waiting for it.
        // Reading the exception marks a cancelled run's late failure as observed.
        _ = run.ContinueWith(
            finished =>
            {
                _ = finished.Exception;
                gate.Release();
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return await run.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private IReadOnlyList<SpeakerTurn> Run(
        float[] samples,
        int? speakerCount,
        float threshold,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        if (samples.Length == 0) { return []; }

        var config = new OfflineSpeakerDiarizationConfig();
        config.Segmentation.Pyannote.Model = segmentationModel;
        config.Segmentation.NumThreads = numThreads;
        config.Embedding.Model = embeddingModel;
        config.Embedding.NumThreads = numThreads;
        config.Clustering.NumClusters = speakerCount ?? -1;
        config.Clustering.Threshold = threshold;

        // Loading reads both models once; later runs only change the clustering.
        if (engine is null) { engine = new OfflineSpeakerDiarization(config); }
        else { engine.SetConfig(config); }

        OfflineSpeakerDiarizationProgressCallback callback = (done, total, _) =>
        {
            if (total > 0) { progress?.Report((double)done / total); }
            while (priority is not null && !cancellationToken.IsCancellationRequested && priority.IsActive())
            {
                Thread.Sleep(50);
            }

            return 0;
        };
        OfflineSpeakerDiarizationSegment[] segments = engine.ProcessWithCallback(samples, callback, IntPtr.Zero);
        GC.KeepAlive(callback);
        IReadOnlyList<SpeakerTurn> turns = [.. segments
            .Select(segment => new SpeakerTurn(segment.Start, segment.End, segment.Speaker))
            .Where(turn => turn.End - turn.Start >= MinimumTurnSeconds)];

        // A count the caller gave is the count; merging would undercut it.
        if (speakerCount is null && SmallClusters(turns).Count > 0)
        {
            embedder ??= new SpeakerEmbedder(embeddingDirectory, priority, numThreads);
            turns = MergeSmallClusters(turns, embedder.EmbedOnThisThread(samples, turns, cancellationToken));
        }

        return Renumber(turns);
    }

    /// <summary>The clusters with too little speech to stand alone (<see cref="SmallClusterSeconds"/>).</summary>
    internal static IReadOnlySet<int> SmallClusters(IReadOnlyList<SpeakerTurn> turns)
    {
        Dictionary<int, double> speech = turns
            .GroupBy(turn => turn.Speaker)
            .ToDictionary(group => group.Key, group => group.Sum(turn => turn.End - turn.Start));
        double minimum = Math.Min(SmallClusterSeconds, SmallClusterShare * speech.Values.Sum());
        var small = speech.Where(pair => pair.Value < minimum).Select(pair => pair.Key).ToHashSet();

        // Nothing to merge into: leave them be.
        return small.Count < speech.Count ? small : new HashSet<int>();
    }

    /// <summary>
    /// Each small cluster (<see cref="SmallClusters"/>) joins the remaining cluster whose centroid
    /// is the most similar to its own. A cluster too short to have a centroid is not a voice to
    /// compare, so each of its turns joins whoever speaks nearest to it in time instead.
    /// </summary>
    /// <param name="centroids">L2-normalised centroids by cluster, as <see cref="SpeakerEmbedder"/> makes them.</param>
    internal static IReadOnlyList<SpeakerTurn> MergeSmallClusters(
        IReadOnlyList<SpeakerTurn> turns,
        IReadOnlyDictionary<int, float[]> centroids)
    {
        IReadOnlySet<int> small = SmallClusters(turns);
        if (small.Count == 0) { return turns; }

        var kept = turns.Where(turn => !small.Contains(turn.Speaker)).ToList();
        var targets = kept.Select(turn => turn.Speaker).Distinct().Where(centroids.ContainsKey).ToList();
        var into = new Dictionary<int, int>();
        foreach (int cluster in small)
        {
            if (targets.Count > 0 && centroids.TryGetValue(cluster, out float[]? centroid))
            {
                into[cluster] = targets.MaxBy(target => Voiceprints.CosineSimilarity(centroid, centroids[target]));
            }
        }

        return [.. turns.Select(turn =>
            !small.Contains(turn.Speaker) ? turn
            : into.TryGetValue(turn.Speaker, out int target) ? turn with { Speaker = target }
            : turn with { Speaker = kept.MinBy(other => Gap(turn, other))!.Speaker })];
    }

    /// <summary>Seconds between two turns; zero when they overlap.</summary>
    private static double Gap(SpeakerTurn first, SpeakerTurn second) =>
        Math.Max(0, Math.Max(first.Start, second.Start) - Math.Min(first.End, second.End));

    /// <summary>
    /// Time order, and speakers renumbered by first appearance - what upstream's clustering
    /// promises (<c>Speaker 1</c> speaks first) and the library's cluster ids do not.
    /// </summary>
    internal static IReadOnlyList<SpeakerTurn> Renumber(IEnumerable<SpeakerTurn> turns)
    {
        var ordered = turns.Where(turn => turn.End > turn.Start).OrderBy(turn => turn.Start).ToList();
        var numbers = new Dictionary<int, int>();
        for (int index = 0; index < ordered.Count; index++)
        {
            SpeakerTurn turn = ordered[index];
            if (!numbers.TryGetValue(turn.Speaker, out int number))
            {
                number = numbers.Count;
                numbers[turn.Speaker] = number;
            }

            ordered[index] = turn with { Speaker = number };
        }

        return ordered;
    }

    /// <summary>Waits for a run still inside the library, then frees the models.</summary>
    public void Dispose()
    {
        gate.Wait();
        try
        {
            if (disposed) { return; }
            disposed = true;
            engine?.Dispose();
            engine = null;
            embedder?.Dispose();
            embedder = null;
        }
        finally
        {
            gate.Release();
        }
    }
}
