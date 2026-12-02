namespace DictationCore.Tests;

public sealed class DictionaryReplacementsTests
{
    [Fact]
    public void TestReplacesWholeWordsOnly()
    {
        DictionaryReplacement[] replacements = [new(spoken: "код", written: "code")];

        // "кодировка" must not become "codeировка".
        Assert.Equal(
            "code и кодировка",
            DictionaryReplacements.Apply(replacements, "код и кодировка"));
    }

    [Fact]
    public void TestIsCaseInsensitiveOnInput()
    {
        // Recognition does not guarantee the case, and the result must be stable.
        DictionaryReplacement[] replacements = [new(spoken: "сентри", written: "Sentry")];

        Assert.Equal(
            "Sentry упал",
            DictionaryReplacements.Apply(replacements, "Сентри упал"));
    }

    [Fact]
    public void TestLongerPhrasesWinOverShorterOnes()
    {
        DictionaryReplacement[] replacements =
        [
            new(spoken: "пул", written: "pull"),
            new(spoken: "пул реквест", written: "pull request"),
        ];

        Assert.Equal(
            "закинул pull request",
            DictionaryReplacements.Apply(replacements, "закинул пул реквест"));
    }

    [Fact]
    public void TestHandlesRussianEnglishMix()
    {
        // Main product scenario.
        DictionaryReplacement[] replacements =
        [
            new(spoken: "деплой", written: "deploy"),
            new(spoken: "ревью", written: "review"),
        ];

        Assert.Equal(
            "сделай review и deploy",
            DictionaryReplacements.Apply(replacements, "сделай ревью и деплой"));
    }

    [Fact]
    public void TestEmptyDictionaryLeavesTextIntact()
    {
        Assert.Equal("текст", DictionaryReplacements.Apply([], "текст"));
    }
}

public sealed class TrailingCommandParserTests
{
    [Fact]
    public void TestDetectsSendCommandAtTheEnd()
    {
        TrailingCommandParser.Result result =
            TrailingCommandParser.Parse("привет как дела отправь");

        Assert.Equal(TrailingCommand.PressReturn, result.Command);
        Assert.Equal("привет как дела", result.Text);
    }

    [Fact]
    public void TestIgnoresCommandWordInTheMiddle()
    {
        // "отправь" in the middle is an ordinary word, not a command.
        TrailingCommandParser.Result result =
            TrailingCommandParser.Parse("отправь ему письмо завтра");

        Assert.Null(result.Command);
        Assert.Equal("отправь ему письмо завтра", result.Text);
    }

    [Fact]
    public void TestToleratesTrailingPunctuation()
    {
        TrailingCommandParser.Result result = TrailingCommandParser.Parse("готово, отправь.");

        Assert.Equal(TrailingCommand.PressReturn, result.Command);
        Assert.Equal("готово", result.Text);
    }

    [Fact]
    public void TestTextWithoutCommandStaysWhole()
    {
        TrailingCommandParser.Result result = TrailingCommandParser.Parse("просто текст");

        Assert.Null(result.Command);
        Assert.Equal("просто текст", result.Text);
    }
}

public sealed class TextPipelineTests
{
    [Fact]
    public void TestFullPathFromRecognizedToInsertable()
    {
        var pipeline = new TextPipeline(
            replacements: [new DictionaryReplacement(spoken: "сентри", written: "Sentry")],
            allowPressReturnCommand: true);

        TextPipeline.Output output = pipeline.Process("сентри снова упал , посмотри. отправь");

        Assert.Equal("Sentry снова упал, посмотри.", output.Text);
        Assert.Equal(TrailingCommand.PressReturn, output.Command);
    }

    [Fact]
    public void TestCommandIsStrippedBeforeDictionaryRuns()
    {
        // The order matters: if you apply the dictionary first, it may affect
        // the command word and the command will no longer be recognized.
        var pipeline = new TextPipeline(
            replacements: [new DictionaryReplacement(spoken: "отправь", written: "ОТПРАВЬ")],
            allowPressReturnCommand: true);

        TextPipeline.Output output = pipeline.Process("готово. отправь");

        Assert.Equal(TrailingCommand.PressReturn, output.Command);
        Assert.Equal("Готово.", output.Text);
    }

    /// <summary>
    /// Return submits irreversibly, so the command counts only as its own
    /// final sentence.
    /// </summary>
    [Fact]
    public void TestSendItMidThoughtStaysWords()
    {
        var pipeline = new TextPipeline(allowPressReturnCommand: true);
        Assert.Null(pipeline.Process("and then we send it").Command);
        Assert.Null(pipeline.Process("Review the doc, send it.").Command);
        Assert.Equal("And then we send it", pipeline.Process("and then we send it").Text);

        TextPipeline.Output standalone = pipeline.Process("Ship it. Send it.");
        Assert.Equal(TrailingCommand.PressReturn, standalone.Command);
        Assert.Equal("Ship it.", standalone.Text);
    }

    [Fact]
    public void TestEmptyRecognitionProducesEmptyOutput()
    {
        TextPipeline.Output output = new TextPipeline().Process("   ");

        Assert.Equal("", output.Text);
        Assert.Null(output.Command);
    }

    [Fact]
    public void TestSafeBetaDoesNotExecuteSpokenSendCommand()
    {
        TextPipeline.Output output = new TextPipeline().Process("важное сообщение отправь");

        Assert.Equal("Важное сообщение отправь", output.Text);
        Assert.Null(output.Command);
    }

    [Fact]
    public void TestNewLineCommandActuallyBreaksTheLine()
    {
        // "New line" at the end of a phrase is the only command that cannot be executed
        // by pressing: Return in someone else's window will send a message, not break the
        // line. Therefore the line break goes directly into the text. Previously, the words
        // were cut out of the text and nothing happened in return.
        TextPipeline.Output output = new TextPipeline().Process("запушил в гитхаб новая строка");

        Assert.Equal("Запушил в гитхаб\n", output.Text);
        Assert.True(output.Command is null, "Нажимать тут нечего — перенос уже в тексте");
    }

    [Fact]
    public void TestNewLineWithoutTextInsertsNothing()
    {
        // One command without text is just a word, and there is nothing to break.
        TextPipeline.Output output = new TextPipeline().Process("новая строка");

        Assert.Equal("Новая строка", output.Text);
        Assert.Null(output.Command);
    }

    /// <summary>
    /// The "hedge:" cases of upstream's conformance fixture
    /// core/conformance/fixtures/text/pipeline.json: hedges and repeated
    /// starts go through the whole pipeline, words that might be meant stay.
    /// </summary>
    [Theory]
    [InlineData("It was, like, really slow when I opened the dashboard.", "It was really slow when I opened the dashboard.")]
    [InlineData("It was like really slow when I opened the dashboard.", "It was really slow when I opened the dashboard.")]
    [InlineData("Like, I don't even know where to start with this bug.", "I don't even know where to start with this bug.")]
    [InlineData("The build takes like 10 minutes and it took, like, 10 minutes today.", "The build takes like 10 minutes and it took, like, 10 minutes today.")]
    [InlineData("I like the new design. It looks like rain. He was like, no way.", "I like the new design. It looks like rain. He was like, no way.")]
    [InlineData("You know, we should ship this on Friday.", "We should ship this on Friday.")]
    [InlineData("We should, you know, ship this on Friday.", "We should ship this on Friday.")]
    [InlineData("If you know the answer, send it to me.", "If you know the answer, send it to me.")]
    [InlineData("I mean, the API works, but the docs are wrong.", "The API works, but the docs are wrong.")]
    [InlineData("Let's meet on Tuesday, I mean Wednesday, at three.", "Let's meet on Tuesday, I mean Wednesday, at three.")]
    [InlineData("I like the idea, I mean, we'd just need to check it with legal first.", "I like the idea, we'd just need to check it with legal first.")]
    [InlineData("The migration is kind of broken and I sort of fixed it.", "The migration is kind of broken and I sort of fixed it.")]
    [InlineData("It's a kind of bird. That kind of thing. It's kind of you to help.", "It's a kind of bird. That kind of thing. It's kind of you to help.")]
    [InlineData("So, I need you to rename the billing module.", "I need you to rename the billing module.")]
    [InlineData("So I need you to rename the billing module.", "I need you to rename the billing module.")]
    [InlineData("So it is likely that the notation was added as a label.", "So it is likely that the notation was added as a label.")]
    [InlineData("So far the results look good. Well done on the launch.", "So far the results look good. Well done on the launch.")]
    [InlineData("Okay, so the problem is in the auth middleware.", "The problem is in the auth middleware.")]
    [InlineData("Okay, thanks, I'll merge it once the checks go green.", "Okay, thanks, I'll merge it once the checks go green.")]
    [InlineData("Okay, the migration ran but the old column is still there.", "The migration ran but the old column is still there.")]
    [InlineData("Oh, and also update the changelog. Oh, no, the build broke.", "And also update the changelog. Oh, no, the build broke.")]
    [InlineData("Well, I think we should wait for the review.", "I think we should wait for the review.")]
    [InlineData("I think we, we should roll back the release.", "I think we should roll back the release.")]
    [InlineData("We need to, we need to finish the report today.", "We need to finish the report today.")]
    [InlineData("We need to we need to finish the report today.", "We need to finish the report today.")]
    [InlineData("I think the cache key is, the cache key is missing the locale.", "I think the cache key is missing the locale.")]
    [InlineData("We tried it again and again and it still crashes. Back to back to back meetings.", "We tried it again and again and it still crashes. Back to back to back meetings.")]
    [InlineData("Between you and I, and I mean this, it's fine.", "Between you and I, and I mean this, it's fine.")]
    [InlineData("Ну, я думаю, что надо подождать до пятницы.", "Я думаю, что надо подождать до пятницы.")]
    [InlineData("Ну, конечно, сервер упал именно в пятницу.", "Ну, конечно, сервер упал именно в пятницу.")]
    [InlineData("Это, типа, очень медленно работает. Есть два типа ошибок.", "Это очень медленно работает. Есть два типа ошибок.")]
    [InlineData("Короче, сервер упал ночью. Сделай текст короче, пожалуйста.", "Сервер упал ночью. Сделай текст короче, пожалуйста.")]
    [InlineData("Я, как бы, не против. Как бы нам не опоздать на встречу.", "Я не против. Как бы нам не опоздать на встречу.")]
    [InlineData("В общем, давайте перенесём релиз. Это в общем и целом готово.", "Давайте перенесём релиз. Это в общем и целом готово.")]
    [InlineData("Мы решили мы решили переехать на Postgres.", "Мы решили переехать на Postgres.")]
    public void TestHedgeConformanceFixtures(string input, string expected)
    {
        Assert.Equal(expected, new TextPipeline().Process(input).Text);
    }
}
