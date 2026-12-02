using DictationCore;

namespace LocalASR.Tests;

/// <summary>
/// The ore adapter, ported from upstream's <c>OreAdapterTests.swift</c>: its pure parts, its
/// error paths against <c>libore.so</c>, and - when Parakeet Ultra is on disk - the same words as
/// transcribe.cpp on the same clip.
/// </summary>
public sealed class OreAdapterTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"ore-{Guid.NewGuid()}");

    public OreAdapterTests() => Directory.CreateDirectory(root);

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Fact]
    public void LinuxShipsUltraOnOre()
    {
        Assert.IsType<OreAdapter>(EngineByModelFiles.Shipping().Gguf);
    }

    [Fact]
    public async Task RecognizingBeforeAModelIsLoadedSaysSo()
    {
        var adapter = new OreAdapter();

        await Assert.ThrowsAsync<ASREngineError.ModelsNotLoaded>(() => adapter.Transcribe(new float[16_000]));
        Assert.Null(adapter.Kernels);
    }

    [Fact]
    public async Task TaughtWordsAreTrimmedAndBlanksNeverReachTheEngine()
    {
        var adapter = new OreAdapter();

        await adapter.SetVocabulary([" Kubernetes ", "", "  ", "OpenRamble"]);

        Assert.Equal(["Kubernetes", "OpenRamble"], adapter.Vocabulary);
    }

    [Fact]
    public async Task UnloadWithoutLoadIsHarmless()
    {
        var adapter = new OreAdapter();

        await adapter.Unload();

        Assert.False(adapter.IsLoaded);
    }

    [OreRuntimeFact]
    public async Task AFileThatIsNotAModelFailsToLoadWithAReason()
    {
        File.WriteAllText(Path.Combine(root, "model.gguf"), "not a model");
        var adapter = new OreAdapter();

        ASREngineError.ModelsUnavailable error =
            await Assert.ThrowsAsync<ASREngineError.ModelsUnavailable>(() => adapter.LoadModels(root));

        Assert.False(string.IsNullOrEmpty(error.Reason));
        Assert.False(adapter.IsLoaded);
        Assert.NotEmpty(OreAdapter.RuntimeVersion);
        Assert.NotEmpty(OreAdapter.ProcessorKernels);
    }

    /// <summary>
    /// The same clip through both engines on the processor. The engine follows transcribe.cpp's
    /// arithmetic, so a clear take gives the same text.
    /// </summary>
    [InstalledUltraOnOreFact]
    public async Task ItGivesTheWordsTranscribeCppGivesOnTheProcessor()
    {
        float[] samples = Fixture();

        var reference = new TranscribeCppAdapter();
        await reference.LoadModels(InstalledUltraFactAttribute.Directory!);
        ASRResult expected = await reference.Transcribe(samples);
        await reference.Unload();

        var adapter = new OreAdapter();
        await adapter.LoadModels(InstalledUltraFactAttribute.Directory!);
        try
        {
            Assert.Equal(OreAdapter.ProcessorKernels, adapter.Kernels);
            ASRResult heard = await adapter.Transcribe(samples);

            Assert.NotEmpty(heard.Text);
            Assert.Equal(expected.Text, heard.Text);
            Assert.Equal(expected.AudioDuration, heard.AudioDuration);
            Assert.NotEmpty(heard.Words);
            Assert.Equal(heard.Text, string.Join(' ', heard.Words.Select(word => word.Text)));
            TimeSpan previous = TimeSpan.Zero;
            foreach (ASRResult.Word word in heard.Words)
            {
                Assert.True(word.Start >= previous);
                Assert.InRange(word.End, word.Start, heard.AudioDuration);
                previous = word.Start;
            }
        }
        finally
        {
            await adapter.Unload();
        }
    }

    /// <summary>
    /// A taught word that is not in the take changes nothing, and taking the words away again
    /// gives the first text back.
    /// </summary>
    [InstalledUltraOnOreFact]
    public async Task TaughtWordsAreSetAndCleared()
    {
        var adapter = new OreAdapter();
        await adapter.LoadModels(InstalledUltraFactAttribute.Directory!);
        try
        {
            float[] samples = Fixture();
            ASRResult plain = await adapter.Transcribe(samples);

            await adapter.SetVocabulary(["Zyxwvut Qponml", "  "]);
            ASRResult taught = await adapter.Transcribe(samples);
            Assert.Equal(plain.Text, taught.Text);

            await adapter.SetVocabulary([]);
            ASRResult cleared = await adapter.Transcribe(samples);
            Assert.Equal(plain.Text, cleared.Text);
        }
        finally
        {
            await adapter.Unload();
        }
    }

    [InstalledUltraOnOreFact]
    public async Task AVeryShortTakeIsAccepted()
    {
        var adapter = new OreAdapter();
        await adapter.LoadModels(InstalledUltraFactAttribute.Directory!);
        try
        {
            ASRResult result = await adapter.Transcribe(new float[200]);

            Assert.Equal(TimeSpan.FromSeconds(200.0 / 16_000), result.AudioDuration);
        }
        finally
        {
            await adapter.Unload();
        }
    }

    private static float[] Fixture() =>
        new AudioFileReader().Samples(Path.Combine(AppContext.BaseDirectory, "Fixtures", "en.wav"));
}

/// <summary>A fact that needs <c>libore.so</c> next to the test assembly.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class OreRuntimeFactAttribute : FactAttribute
{
    public OreRuntimeFactAttribute()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists(Path.Combine(AppContext.BaseDirectory, "libore.so")))
        {
            Skip = "The ore engine is not built. Run scripts/build-ore.sh.";
        }
    }
}

/// <summary>A fact that needs Parakeet Ultra on disk and both engines to compare on it.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class InstalledUltraOnOreFactAttribute : FactAttribute
{
    public InstalledUltraOnOreFactAttribute()
    {
        if (InstalledUltraFactAttribute.Directory is null
            || !File.Exists(Path.Combine(AppContext.BaseDirectory, "libore.so"))
            || !File.Exists(Path.Combine(AppContext.BaseDirectory, "libtranscribe.so")))
        {
            Skip = "Parakeet Ultra is not installed. Set OPENRAMBLE_ULTRA_MODEL_DIR to the folder holding "
                + "its GGUF and run scripts/build-ore.sh and scripts/build-transcribe.sh.";
        }
    }
}
