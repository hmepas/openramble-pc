using System.Diagnostics;
using System.Runtime.InteropServices;
using DictationCore;

namespace LocalASR;

/// <summary>
/// Parakeet Ultra on upstream's own engine, <c>ore</c>: the one place in the project that talks
/// to <c>libore.so</c>.
/// </summary>
/// <remarks>
/// <para>
/// Ported from upstream's <c>OreAdapter.swift</c> and the desktop core's <c>ramble-engine</c>
/// (<c>ore.rs</c>), against the engine vendored in <c>third_party/ore</c> and built by
/// <c>scripts/build-ore.sh</c>. It reads the same GGUF as <see cref="TranscribeCppAdapter"/> and
/// follows transcribe.cpp's arithmetic, its long-audio cutting and its treatment of taught
/// words, so it gives the same words; on the processor it is about twice as fast.
/// </para>
/// <para>
/// The contract is <see cref="TranscribeCppAdapter"/>'s, on purpose, so either can sit behind
/// <see cref="EngineByModelFiles"/>: word times always asked for, the same padding of a short
/// clip, the same lease that keeps an unload from freeing the session under a running decode.
/// The engine's abort callback is not wired: <see cref="IASREngineAdapting"/> takes no token, and
/// <see cref="LocalTranscriber"/> already discards the answer of a call it gave up on.
/// </para>
/// <para>
/// A model and its session are plain C with no global state, so there is no once-per-process
/// start and nothing to silence: the engine writes no log.
/// </para>
/// </remarks>
public sealed partial class OreAdapter : IASREngineAdapting
{
    private readonly Lock gate = new();
    private RuntimeLease<Runtime>? runtime;
    private string? loadedDirectory;
    private string[] vocabulary = [];
    private readonly int threadCount;

    /// <summary>
    /// <paramref name="threadCount"/> defaults to the same count transcribe.cpp runs with - half
    /// the processors, at most eight. Upstream lets the engine pick (at most four); on a 16-core
    /// desktop eight threads recognized a take about 1.6x faster than four. Zero still hands the
    /// choice to the engine. The engine's threads never wait for one another, so a busy machine
    /// slows a recognition down without stalling it.
    /// </summary>
    public OreAdapter(int? threadCount = null)
    {
        this.threadCount = Math.Max(0, threadCount ?? TranscribeCppAdapter.DefaultThreadCount);
    }

    /// <summary>Is the model loaded right now? Test seam for the load/unload cycle.</summary>
    internal bool IsLoaded
    {
        get { lock (gate) { return runtime is not null; } }
    }

    /// <summary>The engine's own version string, for the bench and the diagnostics.</summary>
    public static string RuntimeVersion => Marshal.PtrToStringUTF8(Native.ore_version()) ?? string.Empty;

    /// <summary>
    /// The kernel set a session on this processor uses, known without a model: "avx512",
    /// "avx512+avx2", "avx2" or "neon" for the fast ones, "sse" or "generic" otherwise.
    /// </summary>
    public static string ProcessorKernels => Marshal.PtrToStringUTF8(Native.ore_processor_kernels()) ?? string.Empty;

    /// <summary>
    /// The kernel set the loaded session computes with, e.g. <c>avx2</c>, for the diagnostics
    /// log. Null with no model loaded.
    /// </summary>
    public string? Kernels
    {
        get
        {
            RuntimeLease<Runtime>? current;
            lock (gate) { current = runtime; }
            return current?.Value.Kernels;
        }
    }

    /// <summary>
    /// Words the person taught, which the decoder leans toward: given to the session, in priority
    /// order, whenever they changed since its last run.
    /// </summary>
    /// <remarks>
    /// Terms only: the engine takes no weight and applies transcribe.cpp's default, the same one
    /// <see cref="TranscribeCppAdapter"/> passes. The decoder completes one of these spellings
    /// once the model has begun it on its own; it never starts one. With no terms a run is what
    /// it was.
    /// </remarks>
    public Task SetVocabulary(IReadOnlyList<string> terms)
    {
        string[] cleaned = [.. terms.Select(term => term.Trim()).Where(term => term.Length > 0)];
        lock (gate) { vocabulary = cleaned; }
        return Task.CompletedTask;
    }

    /// <summary>For the test that guards what reaches the engine.</summary>
    internal IReadOnlyList<string> Vocabulary
    {
        get { lock (gate) { return vocabulary; } }
    }

    /// <summary>
    /// Load the model from a prepared directory, which holds exactly one GGUF file. Idempotent for
    /// the same directory; a different directory replaces the loaded model.
    /// </summary>
    /// <remarks>
    /// The file is memory-mapped and must stay in place until the model is closed; installs
    /// replace a revision by renaming a new directory into place, never by rewriting the file.
    /// </remarks>
    public async Task LoadModels(string directory)
    {
        lock (gate)
        {
            if (runtime is not null && loadedDirectory == directory) { return; }
        }

        string weights = TranscribeCppAdapter.ModelFile(directory);
        if (runtime is not null) { await Unload().ConfigureAwait(false); }

        Runtime built;
        try
        {
            built = await Task.Run(() => Runtime.Load(weights, threadCount)).ConfigureAwait(false);
        }
        catch (Exception error) when (TranscribeCppAdapter.IsRuntimeMissing(error))
        {
            throw new ASREngineError.RuntimeUnavailable(error.Message);
        }
        catch (Exception error) when (error is not ASREngineError)
        {
            throw new ASREngineError.ModelsUnavailable(error.Message);
        }

        bool superseded;
        lock (gate)
        {
            superseded = runtime is not null;
            if (!superseded)
            {
                runtime = new RuntimeLease<Runtime>(built);
                loadedDirectory = directory;
            }
        }

        // Two loads raced and the other one won.
        if (superseded) { built.Dispose(); }
    }

    /// <summary>Recognize one fragment.</summary>
    /// <remarks>
    /// A fragment longer than thirty seconds would be cut at pauses by the engine's own speech
    /// detector; none arrives here, because <see cref="LocalTranscriber"/> cuts every longer
    /// buffer into pieces of at most twenty seconds first.
    /// </remarks>
    public async Task<ASRResult> Transcribe(float[] samples)
    {
        RuntimeLease<Runtime> lease;
        string[] terms;
        lock (gate)
        {
            if (runtime is null) { throw new ASREngineError.ModelsNotLoaded(); }
            if (samples.Length == 0) { throw new ASREngineError.UnsupportedAudioFormat("empty buffer"); }

            lease = runtime;
            lease.Acquire();
            terms = vocabulary;
        }

        Runtime engine = lease.Value;

        try
        {
            long started = Stopwatch.GetTimestamp();
            double audioSeconds = samples.Length / AudioFileReader.TargetSampleRate;
            // The front-end needs more than a few frames: a short clip is padded with silence at
            // its end, so no time moves, and the reported duration stays the real one.
            int minimum = TranscribeCppAdapter.MinimumEngineSamples;
            float[] input = samples.Length >= minimum
                ? samples
                : [.. samples, .. new float[minimum - samples.Length]];

            Outcome outcome;
            try
            {
                // On a thread of its own, never the pool: the run is a synchronous native call
                // that occupies its thread for the whole inference.
                outcome = await DedicatedThread.Run(
                    () => engine.Run(input, terms, audioSeconds),
                    "OpenRamble recognition").ConfigureAwait(false);
            }
            catch (Exception error) when (error is not ASREngineError)
            {
                throw new ASREngineError.InferenceFailed(error.Message);
            }

            if (outcome.Status != Native.Ok)
            {
                throw new ASREngineError.InferenceFailed(Describe(outcome.Status), outcome.Status);
            }

            TimeSpan whole = Stopwatch.GetElapsedTime(started);
            return new ASRResult(
                outcome.Text.Trim(),
                outcome.Words,
                TimeSpan.FromSeconds(audioSeconds),
                outcome.Processing,
                engineDispatchDuration: whole > outcome.Processing ? whole - outcome.Processing : TimeSpan.Zero);
        }
        finally
        {
            lease.Release();
        }
    }

    /// <summary>
    /// Free the memory under the model. A recognition still running frees it on its way out.
    /// </summary>
    public Task Unload()
    {
        RuntimeLease<Runtime>? taken;
        lock (gate)
        {
            taken = runtime;
            runtime = null;
            loadedDirectory = null;
        }

        taken?.Retire();
        return Task.CompletedTask;
    }

    internal static string Describe(int status) => status switch
    {
        Native.ErrorMemory => "not enough memory",
        Native.ErrorAborted => "the recognition was stopped",
        _ => "the model cannot take this clip",
    };

    // MARK: - The engine

    private sealed record Outcome(int Status, string Text, IReadOnlyList<ASRResult.Word> Words, TimeSpan Processing);

    /// <summary>
    /// One opened model and its session, freed in the one correct order: session, then model.
    /// </summary>
    private sealed class Runtime : IDisposable
    {
        private readonly IntPtr model;
        private readonly IntPtr session;

        /// <summary>A session is used by one thread at a time: runs on it take turns.</summary>
        private readonly Lock turn = new();

        /// <summary>The terms the session was last given. Read and written only under the turn.</summary>
        private string[] appliedVocabulary = [];

        private Runtime(IntPtr model, IntPtr session)
        {
            this.model = model;
            this.session = session;
            Kernels = Marshal.PtrToStringUTF8(Native.ore_session_kernels(session)) ?? string.Empty;
        }

        public string Kernels { get; }

        public static Runtime Load(string path, int threads)
        {
            IntPtr model = Native.ore_model_open(path, out IntPtr reason);
            if (model == IntPtr.Zero)
            {
                string? detail = reason == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(reason);
                throw new ASREngineError.ModelsUnavailable(
                    string.IsNullOrEmpty(detail) ? "the model file could not be opened" : detail);
            }

            IntPtr session = Native.ore_session_open(model, threads);
            if (session == IntPtr.Zero)
            {
                Native.ore_model_close(model);
                throw new ASREngineError.ModelsUnavailable("not enough memory to start the recognizer");
            }

            return new Runtime(model, session);
        }

        public Outcome Run(float[] samples, string[] terms, double clipSeconds)
        {
            lock (turn)
            {
                if (!terms.AsSpan().SequenceEqual(appliedVocabulary))
                {
                    int status = SetVocabulary(terms);
                    if (status != Native.Ok) { return new Outcome(status, string.Empty, [], TimeSpan.Zero); }
                    appliedVocabulary = terms;
                }

                long started = Stopwatch.GetTimestamp();
                int result = Native.ore_run(session, samples, samples.Length);
                TimeSpan processing = Stopwatch.GetElapsedTime(started);
                if (result != Native.Ok) { return new Outcome(result, string.Empty, [], processing); }

                // Copied before the turn ends: the next run on this session replaces it.
                string text = Marshal.PtrToStringUTF8(Native.ore_text(session)) ?? string.Empty;
                return new Outcome(Native.Ok, text, TranscribeCppAdapter.Words(ReadWords(), clipSeconds), processing);
            }
        }

        /// <summary>The engine copies the strings before the call returns.</summary>
        private int SetVocabulary(string[] terms)
        {
            if (terms.Length == 0) { return Native.ore_session_set_vocabulary(session, null, 0); }

            IntPtr[] strings = [.. terms.Select(Marshal.StringToCoTaskMemUTF8)];
            try
            {
                return Native.ore_session_set_vocabulary(session, strings, strings.Length);
            }
            finally
            {
                foreach (IntPtr text in strings) { Marshal.ZeroFreeCoTaskMemUTF8(text); }
            }
        }

        private List<(string?, long, long)> ReadWords()
        {
            int count = Native.ore_word_count(session);
            var rows = new List<(string?, long, long)>(Math.Max(0, count));
            for (int index = 0; index < count; index++)
            {
                if (Native.ore_word_at(session, index, out Native.Word word) == 0 || word.Text == IntPtr.Zero) { continue; }

                rows.Add((Marshal.PtrToStringUTF8(word.Text), word.StartMs, word.EndMs));
            }

            return rows;
        }

        public void Dispose()
        {
            Native.ore_session_close(session);
            Native.ore_model_close(model);
        }
    }

    /// <summary><c>third_party/ore/include/ore.h</c>, as much of it as this adapter calls.</summary>
    internal static partial class Native
    {
        private const string Library = "ore";

        public const int Ok = 0;
        public const int ErrorInvalid = 1;
        public const int ErrorMemory = 2;
        public const int ErrorAborted = 3;

        [StructLayout(LayoutKind.Sequential)]
        public struct Word
        {
            public IntPtr Text;
            public long StartMs;
            public long EndMs;
        }

        [LibraryImport(Library)]
        public static partial IntPtr ore_version();

        [LibraryImport(Library)]
        public static partial IntPtr ore_processor_kernels();

        [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
        public static partial IntPtr ore_model_open(string path, out IntPtr error);

        [LibraryImport(Library)]
        public static partial void ore_model_close(IntPtr model);

        [LibraryImport(Library)]
        public static partial IntPtr ore_session_open(IntPtr model, int threads);

        [LibraryImport(Library)]
        public static partial void ore_session_close(IntPtr session);

        [LibraryImport(Library)]
        public static partial int ore_session_set_vocabulary(IntPtr session, IntPtr[]? terms, int count);

        [LibraryImport(Library)]
        public static partial int ore_run(IntPtr session, float[] samples, int count);

        [LibraryImport(Library)]
        public static partial IntPtr ore_text(IntPtr session);

        [LibraryImport(Library)]
        public static partial int ore_word_count(IntPtr session);

        [LibraryImport(Library)]
        public static partial int ore_word_at(IntPtr session, int index, out Word word);

        [LibraryImport(Library)]
        public static partial IntPtr ore_session_kernels(IntPtr session);
    }
}
