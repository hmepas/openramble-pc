using DictationCore;

namespace OpenRamble.Cli.Tests;

/// <summary><c>--diarize</c> names the speakers a saved voiceprint matches (upstream 0.47).</summary>
public sealed class SpeakerNamesTests
{
    private static readonly SpeakerTurn[] Turns = [new(0, 2, 0), new(2, 4, 1), new(4, 6, 2)];

    private static Voiceprint Print(string name, params float[] embedding) =>
        new(Guid.NewGuid(), name, embedding, 1, DateTimeOffset.UnixEpoch, LocalASR.SpeakerEmbedder.ModelId);

    [Fact]
    public async Task MatchedSpeakersAreNamedAndTheRestLeftOut()
    {
        IReadOnlyList<SpeakerTurn>? embedded = null;
        IReadOnlyDictionary<string, string> names = await CommandLineTool.SpeakerNames(
            new float[16],
            Turns,
            [Print("Anna", 1, 0, 0), Print("Boris", 0, 1, 0)],
            (_, turns, _) =>
            {
                embedded = turns;
                return Task.FromResult<IReadOnlyDictionary<int, float[]>>(new Dictionary<int, float[]>
                {
                    [0] = [0.1f, 0.99f, 0],
                    [1] = [0, 0, 1],
                    [2] = [0.98f, 0.2f, 0],
                });
            },
            CancellationToken.None);

        Assert.Same(Turns, embedded);
        Assert.Equal(
            new Dictionary<string, string> { ["Speaker 1"] = "Boris", ["Speaker 3"] = "Anna" },
            names);
    }

    [Fact]
    public async Task NoSavedVoiceprintsNeedNoEmbedding()
    {
        IReadOnlyDictionary<string, string> names = await CommandLineTool.SpeakerNames(
            new float[16],
            Turns,
            [],
            (_, _, _) => throw new InvalidOperationException("no voiceprint to match"),
            CancellationToken.None);

        Assert.Empty(names);
    }
}
