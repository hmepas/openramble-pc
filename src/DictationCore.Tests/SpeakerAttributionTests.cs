namespace DictationCore.Tests;

/// <summary>
/// Speakers onto words by time - the alignment half of upstream's <c>SpeakerClustering</c>,
/// whose <c>assignSpeakers</c> tests these mirror.
/// </summary>
public sealed class SpeakerAttributionTests
{
    private static readonly SpeakerTurn[] TwoPeople =
    [
        new(0.0, 4.0, 0),
        new(4.2, 8.0, 1),
        new(8.5, 10.0, 0),
    ];

    [Fact]
    public void NoTurnsMeansNoSpeaker()
    {
        Assert.Null(SpeakerAttribution.SpeakerFor(1, 2, []));
    }

    [Fact]
    public void LargestTotalOverlapWins()
    {
        // 3.5-4.0 is speaker 0 (0.5 s), 4.2-5.0 is speaker 1 (0.8 s).
        Assert.Equal(1, SpeakerAttribution.SpeakerFor(3.5, 5.0, TwoPeople));
    }

    [Fact]
    public void OverlapIsSummedAcrossTurnsOfOneSpeaker()
    {
        SpeakerTurn[] turns = [new(0, 1, 0), new(1, 2.2, 1), new(2.2, 3, 0)];
        // Speaker 0: 1.0 + 0.8 = 1.8 s against speaker 1's 1.2 s.
        Assert.Equal(0, SpeakerAttribution.SpeakerFor(0, 3, turns));
    }

    [Fact]
    public void ATieGoesToTheLowerSpeaker()
    {
        SpeakerTurn[] turns = [new(0, 1, 1), new(1, 2, 0)];
        Assert.Equal(0, SpeakerAttribution.SpeakerFor(0.5, 1.5, turns));
    }

    [Fact]
    public void ASpanInAGapTakesTheNearestTurnWithinTolerance()
    {
        // Midpoint 8.3: 0.3 s after speaker 1, 0.2 s before speaker 0.
        Assert.Equal(0, SpeakerAttribution.SpeakerFor(8.2, 8.4, TwoPeople));
    }

    [Fact]
    public void ASpanFarFromEveryTurnHasNoSpeaker()
    {
        Assert.Null(SpeakerAttribution.SpeakerFor(12.0, 12.5, TwoPeople));
    }

    [Fact]
    public void AReversedSpanIsTreatedAsAnInstant()
    {
        Assert.Equal(1, SpeakerAttribution.SpeakerFor(5.0, 4.0, TwoPeople));
    }

    [Fact]
    public void WordsGroupIntoSegmentsWhereTheSpeakerChanges()
    {
        IReadOnlyList<ASRResult.Word> words = ParagraphBreaksTests.Words(
            ("Hello", 0.5, 0.9),
            ("there.", 1.0, 1.4),
            ("Hi,", 4.5, 4.8),
            ("how", 5.0, 5.2),
            ("are", 5.3, 5.5),
            ("you?", 5.6, 6.0),
            ("Fine.", 8.6, 9.0));

        IReadOnlyList<SpeakerLabelledSegment> segments = SpeakerAttribution.LabelWords(words, TwoPeople);

        Assert.Equal(
            [
                new SpeakerLabelledSegment(0.5, 1.4, 0, "Hello there."),
                new SpeakerLabelledSegment(4.5, 6.0, 1, "Hi, how are you?"),
                new SpeakerLabelledSegment(8.6, 9.0, 0, "Fine."),
            ],
            segments);
    }

    [Fact]
    public void AnUnreachedWordStaysWithTheSpeakerBeforeIt()
    {
        SpeakerTurn[] turns = [new(0, 2, 0), new(10, 12, 1)];
        IReadOnlyList<ASRResult.Word> words = ParagraphBreaksTests.Words(
            ("one", 0.5, 1.0),
            ("two", 5.0, 5.5),
            ("three", 10.5, 11.0));

        IReadOnlyList<SpeakerLabelledSegment> segments = SpeakerAttribution.LabelWords(words, turns);

        Assert.Equal(
            [
                new SpeakerLabelledSegment(0.5, 5.5, 0, "one two"),
                new SpeakerLabelledSegment(10.5, 11.0, 1, "three"),
            ],
            segments);
    }

    [Fact]
    public void LeadingUnreachedWordsTakeTheFirstSpeakerAfterThem()
    {
        SpeakerTurn[] turns = [new(10, 12, 1)];
        IReadOnlyList<ASRResult.Word> words = ParagraphBreaksTests.Words(("um", 0.0, 0.2), ("yes", 10.5, 11.0));

        Assert.Equal(
            [new SpeakerLabelledSegment(0.0, 11.0, 1, "um yes")],
            SpeakerAttribution.LabelWords(words, turns));
    }

    [Fact]
    public void WithoutTurnsEverythingIsOneUnlabelledSegment()
    {
        IReadOnlyList<ASRResult.Word> words = ParagraphBreaksTests.Words(("a", 0, 1), ("b", 1, 2));

        Assert.Equal(
            [new SpeakerLabelledSegment(0, 2, null, "a b")],
            SpeakerAttribution.LabelWords(words, []));
    }

    [Fact]
    public void NoWordsNoSegments()
    {
        Assert.Empty(SpeakerAttribution.LabelWords([], TwoPeople));
    }

    /// <summary>Upstream <c>assignSpeakers</c>: only the diarized channels are labelled.</summary>
    [Fact]
    public void UtterancesOnDiarizedChannelsTakeTheirSpeakerAndTheOthersStayAsTheyWere()
    {
        SpeakerTurn[] turns = [new(0, 5, 0), new(5, 10, 1)];
        MeetingUtterance mine = new(MeetingChannel.Microphone, 0, 4, "Mine.");
        MeetingUtterance theirs = new(MeetingChannel.System, 6, 9, "Theirs.");
        MeetingUtterance far = new(MeetingChannel.System, 20, 21, "Nobody near.");

        IReadOnlyList<MeetingUtterance> labelled = SpeakerAttribution.AssignSpeakers(
            [mine, theirs, far],
            turns,
            new HashSet<MeetingChannel> { MeetingChannel.System });

        Assert.Same(mine, labelled[0]);
        Assert.Equal(theirs with { SpeakerId = "Speaker 2" }, labelled[1]);
        Assert.Null(labelled[2].SpeakerId);

        MeetingUtterance[] both = [.. SpeakerAttribution.AssignSpeakers([mine], turns, new HashSet<MeetingChannel> { MeetingChannel.Microphone, MeetingChannel.System })];
        Assert.Equal("Speaker 1", both[0].SpeakerId);

        MeetingUtterance[] untouched = [mine, theirs];
        Assert.Same(untouched, SpeakerAttribution.AssignSpeakers(untouched, [], new HashSet<MeetingChannel> { MeetingChannel.System }));
    }
}
