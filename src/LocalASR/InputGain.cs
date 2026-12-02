namespace LocalASR;

/// <summary>
/// Bring a quiet recording up to a level the recognizer works at.
/// </summary>
/// <remarks>
/// <para>
/// Measured, not assumed. Parakeet TDT v3 through sherpa-onnx recognizes a clean Russian
/// utterance perfectly at a −18 dBFS peak, starts to lose words around −50 dBFS and returns
/// nothing at −58 dBFS - and the same utterance attenuated to −68 dBFS (six LSB in a 16-bit
/// file) is recognized perfectly again once it is scaled back up. The features are normalized
/// per mel bin, but the log floor under them is not: a signal that sits at the floor has no
/// pattern left to normalize. Laptop microphone arrays deliver exactly such signals - the first
/// field machine peaked at −25 dBFS with an RMS of −48 dBFS on ordinary speech.
/// </para>
/// <para>
/// Parakeet Ultra through transcribe.cpp needs it as much. Upstream feeds its engine the
/// samples as recorded; on that same field take Ultra alone returned half the words ("Раз
/// аптека пять пришлось гулять."), and with this rule in front all of them - the text it gives
/// for the take raised by 20 dB by hand.
/// </para>
/// <para>
/// So: scale the speech up to a target, and never down. The level is taken from the voiced
/// 20 ms frames only, as upstream's <c>QuietSpeech</c> (<c>SpeechLevel.swift</c>) does: a frame
/// is voiced when it stands 6 dB above the take's floor, its 10th-percentile frame. Not RMS over
/// the whole take: a pause before the phrase is silence, and an RMS target would amplify it into
/// full-scale noise. Not the loudest sample either: one click - a key, a bumped laptop lid -
/// would set the gain and leave the speech as quiet as it came. The measure is the
/// 95th-percentile peak of the voiced frames, the loud end of the speech with the odd click left
/// out. Upstream raises only speech under −70 dBFS, to −50 dBFS; Ultra loses words well above
/// that (the field take above sits at −48 dBFS RMS), so the target here stays ours.
/// </para>
/// <para>
/// A take with under 0.1 s of voiced frames - silence, a steady hum, a lone click - holds no
/// speech and is never raised, as upstream: louder noise is only more for the model to mistake
/// for words. The gain is capped so that a muted device or a covered microphone is not turned
/// into a full-scale hiss.
/// </para>
/// <para>
/// What the percentile leaves out may still be loud: a click the gain lifts past full scale. It
/// is soft-limited rather than allowed to cap the gain: capping at full scale would hand the
/// click back the power to decide the gain the percentile just took from it. Above
/// <see cref="LimitKnee"/> samples bend smoothly towards full scale and never pass it; below
/// it - all of the speech up to its loudest syllables - nothing changes. A click distorted is
/// still a click to the model; speech left 20 dB down loses words.
/// </para>
/// </remarks>
public static class InputGain
{
    /// <summary>
    /// Where the speech's 95th-percentile frame peak ends up. Speech has a few dB of crest above
    /// it, so its loudest syllables land near <see cref="LimitKnee"/>, where the rule used to put
    /// the loudest sample.
    /// </summary>
    public const float TargetPeak = 0.5f;

    /// <summary>Samples louder than this after the gain are soft-limited towards full scale.</summary>
    public const float LimitKnee = 0.7f;

    /// <summary>+30 dB. Past this, what is being amplified is the microphone's own noise.</summary>
    public const float MaximumGain = 31.6f;

    /// <summary>0.1 s of voiced 20 ms frames: under this a take holds no speech.</summary>
    public const int LeastVoicedFrames = 5;

    /// <summary>
    /// The floor is never taken below −100 dBFS: a 16-bit file rounds its quietest passages to
    /// digital zero, and with no lowest floor every rounding speck would count as speech.
    /// </summary>
    private const float LowestFloor = 1e-5f;

    private const double SpeechPercentile = 0.95;

    /// <summary>The factor <see cref="Normalize"/> would apply; 1 when nothing is to be done.</summary>
    public static float GainFor(ReadOnlySpan<float> samples)
    {
        float speech = SpeechPeak(samples);
        if (speech <= 0f || speech >= TargetPeak) { return 1f; }

        return Math.Min(TargetPeak / speech, MaximumGain);
    }

    /// <summary>
    /// Scale <paramref name="samples"/> in place, soft-limiting what the gain lifts past
    /// <see cref="LimitKnee"/>; returns the gain applied.
    /// </summary>
    public static float Normalize(float[] samples)
    {
        float gain = GainFor(samples);
        if (gain == 1f) { return gain; }

        for (int index = 0; index < samples.Length; index++)
        {
            samples[index] = Limit(samples[index] * gain);
        }

        return gain;
    }

    /// <summary>
    /// The 95th-percentile sample peak of the voiced 20 ms frames; 0 when fewer than
    /// <see cref="LeastVoicedFrames"/> are voiced.
    /// </summary>
    public static float SpeechPeak(ReadOnlySpan<float> samples)
    {
        var meter = new LoudnessEnvelope();
        foreach (float sample in samples) { meter.Push(sample); }
        float[] envelope = meter.Finish();
        if (envelope.Length == 0) { return 0f; }

        float[] sorted = [.. envelope];
        Array.Sort(sorted);
        float threshold = 2 * Math.Max(sorted[sorted.Length / 10], LowestFloor);

        var peaks = new List<float>();
        for (int frame = 0; frame < envelope.Length; frame++)
        {
            if (envelope[frame] <= threshold) { continue; }

            int start = frame * PiecePlan.Frame;
            int length = Math.Min(PiecePlan.Frame, samples.Length - start);
            peaks.Add(Peak(samples.Slice(start, length)));
        }

        if (peaks.Count < LeastVoicedFrames) { return 0f; }

        peaks.Sort();
        return peaks[(int)(SpeechPercentile * (peaks.Count - 1))];
    }

    public static float Peak(ReadOnlySpan<float> samples)
    {
        float peak = 0f;
        foreach (float sample in samples)
        {
            float magnitude = Math.Abs(sample);
            if (magnitude > peak) { peak = magnitude; }
        }

        return peak;
    }

    /// <summary>
    /// Identity up to <see cref="LimitKnee"/>; above it a tanh curve that leaves the knee at slope
    /// 1 and approaches full scale without passing it.
    /// </summary>
    private static float Limit(float sample)
    {
        float magnitude = Math.Abs(sample);
        if (magnitude <= LimitKnee) { return sample; }

        const float room = 1f - LimitKnee;
        float limited = LimitKnee + room * MathF.Tanh((magnitude - LimitKnee) / room);
        return MathF.CopySign(limited, sample);
    }
}
