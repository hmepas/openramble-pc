using DictationCore;

namespace LocalASR.Tests;

/// <summary>
/// The level rule in front of the recognizer. Numbers, not a screen: a quiet laptop take
/// must come up whether or not a click rides on it, a hot take must not be touched, and silence
/// must stay silence.
/// </summary>
public sealed class InputGainTests
{
    private const int Rate = 16_000;

    private static float Amplitude(float dbfs) => MathF.Pow(10, dbfs / 20);

    private static float Decibels(float amplitude) => 20 * MathF.Log10(amplitude);

    /// <summary>
    /// Speech-like noise at <paramref name="dbfs"/> RMS whose 20 ms frames swing by up to
    /// ±<paramref name="swing"/> around the level, as syllables do. A constant signal is no
    /// speech to the voicing gate.
    /// </summary>
    private static float[] Speech(double seconds, float dbfs, int seed = 1, float swing = 0.4f)
    {
        var random = new Random(seed);
        float level = Amplitude(dbfs) * MathF.Sqrt(3);
        var buffer = new float[(int)(seconds * Rate)];
        float loudness = 1;
        for (int index = 0; index < buffer.Length; index++)
        {
            if (index % PiecePlan.Frame == 0) { loudness = 1 - swing + 2 * swing * random.NextSingle(); }
            buffer[index] = level * loudness * (2 * random.NextSingle() - 1);
        }

        return buffer;
    }

    private static float[] Silence(double seconds) => new float[(int)(seconds * Rate)];

    /// <summary>A second of silence, the phrase, a second of silence: how a dictation looks.</summary>
    private static float[] Take(float[] speech) => [.. Silence(1), .. speech, .. Silence(1)];

    /// <summary>Quiet speech, its loud end 30 dB under the target, has to reach it.</summary>
    [Fact]
    public void QuietSpeechIsBroughtUpToTheTarget()
    {
        float[] samples = Take(Speech(4, -40));
        float before = InputGain.SpeechPeak(samples);

        float gain = InputGain.Normalize(samples);

        Assert.InRange(Decibels(gain), 20, 29);
        Assert.InRange(before * gain, InputGain.TargetPeak - 0.001f, InputGain.TargetPeak + 0.001f);
        Assert.InRange(InputGain.SpeechPeak(samples), InputGain.TargetPeak - 0.01f, InputGain.TargetPeak + 0.01f);
    }

    /// <summary>
    /// The reason the rule measures voiced frames: a click 40 dB above the speech used to set the
    /// gain on its own and leave the words where they were.
    /// </summary>
    [Fact]
    public void AClickDoesNotStealTheGainFromQuietSpeech()
    {
        float[] clean = Take(Speech(4, -40));
        float[] clicked = [.. clean];
        int click = 2 * Rate + 37;
        clicked[click] = 0.5f;
        clicked[click + 1] = -0.4f;

        float cleanGain = InputGain.GainFor(clean);
        float clickedGain = InputGain.Normalize(clicked);

        Assert.InRange(Decibels(clickedGain) - Decibels(cleanGain), -0.5f, 0.5f);
        // The click is soft-limited below full scale; the speech next to it is scaled, not bent.
        Assert.InRange(Math.Abs(clicked[click]), InputGain.LimitKnee, 1f);
        Assert.InRange(Math.Abs(clicked[click + 1]), InputGain.LimitKnee, 1f);
        Assert.Equal(clean[click + 100] * clickedGain, clicked[click + 100]);
    }

    [Fact]
    public void TheLimiterNeverPassesFullScaleAndLeavesTheSpeechBelowTheKneeAlone()
    {
        float[] samples = Take(Speech(4, -40));
        float[] before = [.. samples];
        samples[Rate + 5] = 0.9f;

        float gain = InputGain.Normalize(samples);

        Assert.All(samples, sample => Assert.InRange(sample, -1f, 1f));
        for (int index = 0; index < samples.Length; index++)
        {
            if (index == Rate + 5 || Math.Abs(before[index] * gain) > InputGain.LimitKnee) { continue; }

            Assert.Equal(before[index] * gain, samples[index]);
        }
    }

    /// <summary>Speech that already reaches the target - an ordinary microphone - is left alone.</summary>
    [Fact]
    public void ANormalTakeIsLeftAlone()
    {
        float[] samples = Take(Speech(4, -12));
        float[] before = [.. samples];

        Assert.Equal(1f, InputGain.Normalize(samples));
        Assert.Equal(before, samples);
    }

    /// <summary>Speech at −90 dBFS: the cap is what stops it at +30 dB.</summary>
    [Fact]
    public void TheGainIsCappedSoNoiseIsNotPromotedToSpeech()
    {
        float[] samples = Take(Speech(4, -90));

        Assert.Equal(InputGain.MaximumGain, InputGain.Normalize(samples));
    }

    public static TheoryData<string> NoSpeech => ["digital silence", "steady noise", "a click in silence", "a lone sample", "nothing at all"];

    /// <summary>Under 0.1 s of voiced frames there is no speech, and nothing is raised.</summary>
    [Theory]
    [MemberData(nameof(NoSpeech))]
    public void ATakeWithoutSpeechIsNeverRaised(string name)
    {
        float[] samples = name switch
        {
            "digital silence" => Silence(5),
            "steady noise" => Speech(5, -70, swing: 0.05f),
            "a click in silence" => [.. Silence(2), .. Speech(0.06, -40), .. Silence(2)],
            "a lone sample" => [.. Silence(0.5), 0.3f, .. Silence(0.5)],
            _ => [],
        };
        float[] before = [.. samples];

        Assert.Equal(1f, InputGain.Normalize(samples));
        Assert.Equal(before, samples);
    }

    /// <summary>The rule is applied on the way into the engine, not somewhere a caller can skip.</summary>
    [Fact]
    public async Task TheTranscriberNormalizesBeforeTheEngineSeesTheSamples()
    {
        var engine = new StubEngine();
        var transcriber = new LocalTranscriber(engine);
        string directory = Path.Combine(Path.GetTempPath(), $"gain-{Guid.NewGuid():D}");
        Directory.CreateDirectory(directory);
        try
        {
            await transcriber.Prepare(directory);
            _ = await transcriber.Transcribe(Take(Speech(2, -40)));

            float[] received = engine.ReceivedBatches[^1];
            Assert.InRange(InputGain.SpeechPeak(received), InputGain.TargetPeak - 0.01f, InputGain.TargetPeak + 0.01f);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
