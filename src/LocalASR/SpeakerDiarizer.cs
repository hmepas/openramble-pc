using DictationCore;
using SherpaOnnx;

namespace LocalASR;

/// <summary>
/// Who spoke when, offline: sherpa-onnx's speaker diarization over a whole recording.
/// </summary>
/// <remarks>
/// <para>
/// The local substitute for upstream's <c>CoreMLSpeakerDiarizer</c>. The networks are the same
/// families - pyannote segmentation 3.0 over sliding windows, then WeSpeaker ResNet34 embeddings
/// per local speaker - but the windowing, embedding and clustering all run inside one sherpa-onnx
/// call, so upstream's own average-linkage clustering is not ported; sherpa-onnx's fast
/// clustering takes its place, with either a known speaker count or a distance threshold.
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
    public const string EmbeddingFile = "wespeaker_en_voxceleb_resnet34_LM.onnx";

    /// <summary>
    /// Clustering distance threshold when the speaker count is unknown; smaller splits into more
    /// speakers.
    /// </summary>
    /// <remarks>
    /// Not sherpa-onnx's own default of 0.5, which over-split everything tried: a 20 s two-voice
    /// clip came out as three speakers. Upstream's 0.42 does not carry over either - it is an
    /// average-linkage distance over its own windows, a different clustering. 0.75 was the best
    /// value on interleaved 7 s turns of FLEURS speakers (2, 3, 3 and 4 people, 43-91 s each):
    /// every set got its true count, where 0.7 split one three-person set into five and 0.8
    /// merged two sets down by a speaker. Over-splitting is the safer error: two labels for one
    /// person read as such, one label for two people hides someone.
    /// </remarks>
    public const float DefaultThreshold = 0.75f;

    private readonly string segmentationModel;
    private readonly string embeddingModel;
    private readonly DictationPriority? priority;
    private readonly int numThreads;

    /// <summary>One run at a time on the one native handle, including a cancelled run still finishing.</summary>
    private readonly SemaphoreSlim gate = new(1, 1);
    private OfflineSpeakerDiarization? engine;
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
        return Renumber(segments.Select(segment => new SpeakerTurn(segment.Start, segment.End, segment.Speaker)));
    }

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
        }
        finally
        {
            gate.Release();
        }
    }
}
