using DictationCore;
using SherpaOnnx;

namespace LocalASR;

/// <summary>
/// One voice embedding per diarized speaker: what a voiceprint is made of and matched against.
/// </summary>
/// <remarks>
/// <para>
/// sherpa-onnx's diarization keeps its embeddings to itself, so this runs the same CAM++
/// network once more, through <see cref="SpeakerEmbeddingExtractor"/>, over each speaker's own
/// turns. Upstream's centroid is the normalised sum of its 10 s window embeddings; here it is the
/// same over pieces of at most <see cref="MaximumPieceSeconds"/> cut from the speaker's turns.
/// Turns shorter than <see cref="MinimumTurnSeconds"/> say too little about a voice and are
/// skipped; the longest turns go first, up to <see cref="MaximumSecondsPerSpeaker"/> a speaker,
/// so a long meeting costs no more than a few dozen network runs.
/// </para>
/// <para>
/// Background work like <see cref="SpeakerDiarizer"/>: between pieces it waits while someone
/// dictates and stops when cancelled.
/// </para>
/// </remarks>
public sealed class SpeakerEmbedder : IDisposable
{
    /// <summary>Shorter turns are left out of a speaker's centroid.</summary>
    public const double MinimumTurnSeconds = 1.5;

    /// <summary>A longer turn is cut into pieces of this length, as upstream's windows are.</summary>
    public const double MaximumPieceSeconds = 10;

    /// <summary>At most this much of one speaker's audio is embedded.</summary>
    public const double MaximumSecondsPerSpeaker = 60;

    /// <summary>
    /// The model every embedding here comes from, by its manifest ID: stored with each voiceprint
    /// and each recording's voices, so that one model's are never compared with another's.
    /// </summary>
    public static string ModelId { get; } = ModelManifest.BundledSpeakerEmbedding().ModelID;

    private readonly string embeddingModel;
    private readonly DictationPriority? priority;
    private readonly int numThreads;
    private readonly SemaphoreSlim gate = new(1, 1);
    private SpeakerEmbeddingExtractor? extractor;
    private bool disposed;

    /// <param name="embeddingDirectory">The installed embedding model folder.</param>
    /// <param name="priority">When given, the run pauses while anyone dictates.</param>
    /// <exception cref="FileNotFoundException">The model file is missing.</exception>
    public SpeakerEmbedder(string embeddingDirectory, DictationPriority? priority = null, int numThreads = 2)
    {
        embeddingModel = Path.Combine(embeddingDirectory, SpeakerDiarizer.EmbeddingFile);
        if (!File.Exists(embeddingModel))
        {
            throw new FileNotFoundException("the speaker embedding model file is missing", embeddingModel);
        }

        this.priority = priority;
        this.numThreads = numThreads;
    }

    /// <summary>
    /// Each speaker's L2-normalised centroid over 16 kHz mono <paramref name="samples"/>, by the
    /// zero-based speaker number of <paramref name="turns"/>. A speaker with no turn long enough
    /// has none.
    /// </summary>
    public async Task<IReadOnlyDictionary<int, float[]>> Embed(
        float[] samples,
        IReadOnlyList<SpeakerTurn> turns,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(samples);
        ArgumentNullException.ThrowIfNull(turns);
        IReadOnlyDictionary<int, IReadOnlyList<(int Start, int Length)>> pieces = Pieces(turns, samples.Length);
        if (pieces.Count == 0) { return new Dictionary<int, float[]>(); }

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return await DedicatedThread.Run(() => Run(samples, pieces, cancellationToken), "Speaker embedding")
                .ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// <see cref="Embed"/> on the caller's own thread, for a caller that already runs on a
    /// background one (<see cref="SpeakerDiarizer"/>'s run).
    /// </summary>
    internal IReadOnlyDictionary<int, float[]> EmbedOnThisThread(
        float[] samples,
        IReadOnlyList<SpeakerTurn> turns,
        CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<int, IReadOnlyList<(int Start, int Length)>> pieces = Pieces(turns, samples.Length);
        if (pieces.Count == 0) { return new Dictionary<int, float[]>(); }

        gate.Wait(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return Run(samples, pieces, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>One L2-normalised embedding of the whole of 16 kHz mono <paramref name="samples"/>.</summary>
    public async Task<float[]?> EmbedWhole(float[] samples, CancellationToken cancellationToken = default)
    {
        IReadOnlyDictionary<int, float[]> result = await Embed(
            samples,
            [new SpeakerTurn(0, samples.Length / (double)SpeakerDiarizer.SampleRate, 0)],
            cancellationToken).ConfigureAwait(false);
        return result.GetValueOrDefault(0);
    }

    /// <summary>
    /// Which stretches of audio each speaker's centroid is made of, as sample offsets: turns of
    /// at least <see cref="MinimumTurnSeconds"/>, longest first, cut into pieces of at most
    /// <see cref="MaximumPieceSeconds"/>, until <see cref="MaximumSecondsPerSpeaker"/>.
    /// </summary>
    internal static IReadOnlyDictionary<int, IReadOnlyList<(int Start, int Length)>> Pieces(
        IReadOnlyList<SpeakerTurn> turns,
        int sampleCount)
    {
        const int rate = SpeakerDiarizer.SampleRate;
        int minimum = (int)(MinimumTurnSeconds * rate);
        int pieceLength = (int)(MaximumPieceSeconds * rate);
        int budget = (int)(MaximumSecondsPerSpeaker * rate);

        var result = new Dictionary<int, IReadOnlyList<(int Start, int Length)>>();
        foreach (IGrouping<int, SpeakerTurn> speaker in turns.GroupBy(turn => turn.Speaker).OrderBy(group => group.Key))
        {
            var pieces = new List<(int Start, int Length)>();
            int left = budget;
            var spans = speaker
                .Select(turn => (Start: Math.Clamp((int)(turn.Start * rate), 0, sampleCount), End: Math.Clamp((int)(turn.End * rate), 0, sampleCount)))
                .Where(span => span.End - span.Start >= minimum)
                .OrderByDescending(span => span.End - span.Start)
                .ThenBy(span => span.Start);
            foreach ((int start, int end) in spans)
            {
                for (int at = start; at < end && left >= minimum; at += pieceLength)
                {
                    int length = Math.Min(Math.Min(pieceLength, end - at), left);
                    if (length < minimum) { break; }
                    pieces.Add((at, length));
                    left -= length;
                }
            }

            if (pieces.Count > 0) { result[speaker.Key] = pieces; }
        }

        return result;
    }

    private Dictionary<int, float[]> Run(
        float[] samples,
        IReadOnlyDictionary<int, IReadOnlyList<(int Start, int Length)>> pieces,
        CancellationToken cancellationToken)
    {
        if (extractor is null)
        {
            var config = new SpeakerEmbeddingExtractorConfig
            {
                Model = embeddingModel,
                NumThreads = numThreads,
            };
            extractor = new SpeakerEmbeddingExtractor(config);
        }

        var centroids = new Dictionary<int, float[]>();
        foreach ((int speaker, IReadOnlyList<(int Start, int Length)> spans) in pieces)
        {
            float[]? sum = null;
            foreach ((int start, int length) in spans)
            {
                while (priority is not null && !cancellationToken.IsCancellationRequested && priority.IsActive())
                {
                    Thread.Sleep(50);
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (Voiceprints.L2Normalize(Compute(samples, start, length)) is not { } embedding) { continue; }
                sum ??= new float[embedding.Length];
                for (int index = 0; index < sum.Length; index++) { sum[index] += embedding[index]; }
            }

            if (sum is not null && Voiceprints.L2Normalize(sum) is { } centroid) { centroids[speaker] = centroid; }
        }

        return centroids;
    }

    private float[] Compute(float[] samples, int start, int length)
    {
        using OnlineStream stream = extractor!.CreateStream();
        stream.AcceptWaveform(SpeakerDiarizer.SampleRate, samples.AsSpan(start, length).ToArray());
        stream.InputFinished();
        return extractor.IsReady(stream) ? extractor.Compute(stream) : [];
    }

    /// <summary>Waits for a run in progress, then frees the model.</summary>
    public void Dispose()
    {
        gate.Wait();
        try
        {
            if (disposed) { return; }
            disposed = true;
            extractor?.Dispose();
            extractor = null;
        }
        finally
        {
            gate.Release();
        }
    }
}
