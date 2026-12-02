using System.Text;

namespace DictationCore.Tests;

/// <summary>
/// Voice snippets, ported from upstream <c>VoiceSnippetsAndCommandsTests.swift</c> (its
/// Russian-correction and bullet cases live in <see cref="VoiceCommandsTests"/>).
/// </summary>
public sealed class VoiceSnippetsTests
{
    [Fact]
    public void TestStandaloneSnippetDropsTrailingSentencePeriod()
    {
        VoiceSnippet[] snippets =
        [
            new("my calendar", "https://cal.com/mik"),
            new("my email", "hi@example.com"),
        ];
        var pipeline = new TextPipeline(snippets: snippets, mode: PromptMode.Prose);
        Assert.Equal("https://cal.com/mik", pipeline.Process("Um, my calendar.").Text);
        Assert.Equal("hi@example.com", pipeline.Process("My email.").Text);
    }

    [Fact]
    public void TestLongestTriggerWinsAndMidSentencePreservesContext()
    {
        VoiceSnippet[] snippets =
        [
            new("my calendar", "https://cal.com/mik"),
            new("my calendar link", "https://cal.com/mik/30min"),
        ];
        var pipeline = new TextPipeline(snippets: snippets, mode: PromptMode.Prose);
        Assert.Equal(
            "Book time on https://cal.com/mik/30min tomorrow.",
            pipeline.Process("Book time on my calendar link tomorrow.").Text);
        Assert.Equal(
            "Book time on https://cal.com/mik",
            pipeline.Process("Book time on my calendar.").Text);
    }

    [Fact]
    public void TestSnippetDoesNotExpandInsideBackticks()
    {
        VoiceSnippet[] snippets = [new("my calendar", "https://cal.com/mik")];
        var pipeline = new TextPipeline(snippets: snippets, mode: PromptMode.Verbatim);
        Assert.Equal(
            "Rename `my calendar` to calendarURL.",
            pipeline.Process("Rename `my calendar` to calendarURL.").Text);
    }

    [Fact]
    public void TestSnippetExportAndImportRoundTripAndBackwardsCompat()
    {
        DictionaryReplacement[] replacements = [new("сенчури", "Sentry")];
        VoiceSnippet[] snippets = [new("zoom link", "https://zoom.us/j/12345")];
        byte[] data = DictionaryTransfer.Export(replacements, snippets);
        DictionaryTransfer.BundleContent bundle = DictionaryTransfer.ReadBundle(data);
        Assert.Equal(["Sentry"], bundle.Replacements.Select(replacement => replacement.Written));
        Assert.Equal(["zoom link"], bundle.Snippets.Select(snippet => snippet.Trigger));
        Assert.Equal(["https://zoom.us/j/12345"], bundle.Snippets.Select(snippet => snippet.Expansion));
        // Legacy Read still returns replacements seamlessly.
        Assert.Equal(["Sentry"], DictionaryTransfer.Read(data).Select(replacement => replacement.Written));
    }

    // MARK: - Beyond upstream's cases

    [Fact]
    public void MultiLineExpansionIsInsertedExactly()
    {
        VoiceSnippet[] snippets = [new("sign off", "Best,\nPavel")];
        var pipeline = new TextPipeline(snippets: snippets, mode: PromptMode.Prose);
        Assert.Equal("Best,\nPavel", pipeline.Process("Sign off.").Text);
        Assert.Equal("Thanks. Best,\nPavel.", pipeline.Process("Thanks. Sign off.").Text);
    }

    [Fact]
    public void TriggerMatchesWholeWordsOnly()
    {
        VoiceSnippet[] snippets = [new("zoom", "https://zoom.us/j/1")];
        Assert.Equal("zoomed in", VoiceSnippets.Apply(snippets, "zoomed in"));
        Assert.Equal("Open https://zoom.us/j/1 now", VoiceSnippets.Apply(snippets, "Open Zoom now"));
    }

    [Fact]
    public void ExportWithoutSnippetsOmitsTheKey()
    {
        string json = Encoding.UTF8.GetString(DictionaryTransfer.Export([new DictionaryReplacement("a", "A")]));
        Assert.DoesNotContain("snippets", json);
    }

    [Fact]
    public void DictionaryOnlyFileReadsWithNoSnippets()
    {
        byte[] legacy = Encoding.UTF8.GetBytes(
            """{"openRambleDictionary": 1, "replacements": [{"spoken": "центр", "written": "Sentry"}]}""");
        DictionaryTransfer.BundleContent bundle = DictionaryTransfer.ReadBundle(legacy);
        Assert.Equal(["Sentry"], bundle.Replacements.Select(replacement => replacement.Written));
        Assert.Empty(bundle.Snippets);
    }

    [Fact]
    public void EmptySnippetsInAFileAreDropped()
    {
        byte[] data = Encoding.UTF8.GetBytes(
            """{"openRambleDictionary": 1, "replacements": [], "snippets": [{"trigger": "  ", "expansion": "x"}, {"trigger": "a", "expansion": ""}, {"trigger": " sig ", "expansion": " exact\n"}]}""");
        VoiceSnippet only = Assert.Single(DictionaryTransfer.ReadBundle(data).Snippets);
        Assert.Equal("sig", only.Trigger);
        Assert.Equal(" exact\n", only.Expansion);
    }

    [Fact]
    public void MergeSnippetsUpdatesByTriggerAndAppendsTheRest()
    {
        var kept = new VoiceSnippet("my email", "old@example.com");
        DictionaryTransfer.SnippetsMergeResult merged = DictionaryTransfer.MergeSnippets(
            [kept],
            [new("My Email", "new@example.com"), new("zoom link", "https://zoom.us"), new("zoom link", "https://zoom.us")]);

        Assert.Equal(1, merged.Added);
        Assert.Equal(1, merged.Updated);
        Assert.Equal(kept.Id, merged.Snippets[0].Id);
        Assert.Equal(["new@example.com", "https://zoom.us"], merged.Snippets.Select(snippet => snippet.Expansion));
    }
}
