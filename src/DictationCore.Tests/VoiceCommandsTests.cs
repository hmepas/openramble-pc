namespace DictationCore.Tests;

/// <summary>
/// Russian spoken corrections and spoken bullet lists, ported from upstream
/// <c>VoiceSnippetsAndCommandsTests.swift</c> (its snippet cases are not ported here).
/// </summary>
public sealed class VoiceCommandsTests
{
    // MARK: - Russian self-corrections

    [Fact]
    public void TestRussianSelfCorrectionParityWithScratchThat()
    {
        var pipeline = new TextPipeline(mode: PromptMode.Prose);
        Assert.Equal(
            "Релиз завтра.",
            pipeline.Process("Релиз сегодня. Ой, отмени последнее. Релиз завтра.").Text);
        Assert.Equal(
            "Напиши в чат.",
            pipeline.Process("Отправь письмо, удали последнее, напиши в чат.").Text);
        Assert.Equal(
            "Встреча в пять.",
            pipeline.Process("Встреча в три. Забудь это. Встреча в пять.").Text);
        // Quoted after a speech verb stays intact.
        Assert.Equal(
            "Если я скажу, отмени последнее, система удалит фразу.",
            pipeline.Process("Если я скажу, отмени последнее, система удалит фразу.").Text);
    }

    [Fact]
    public void TestRussianCorrectionLeadInsAndQuestions()
    {
        Assert.Equal(
            "Встреча в пять.",
            CleanVerbatim.Clean("Встреча в три. Извини, сотри последнее, встреча в пять."));
        // "Нет" right after a question is the answer being corrected, not a lead-in.
        Assert.Equal(
            "Готово? Да.",
            CleanVerbatim.Clean("Готово? Нет, отмени последнее, да."));
        // A question is not a command.
        Assert.Equal(
            "Отмени последнее? Или оставить?",
            CleanVerbatim.Clean("Отмени последнее? Или оставить?"));
        Assert.Equal(
            "Релиз сегодня. Отмени последнее. Релиз завтра.",
            CleanVerbatim.Clean("Релиз сегодня. Отмени последнее. Релиз завтра.", spokenCorrections: false));
    }

    // MARK: - Spoken bullet lists

    [Fact]
    public void TestSpokenBulletsFormatInProseOnly()
    {
        var prose = new TextPipeline(mode: PromptMode.Prose);
        Assert.Equal(
            "Agenda:\n- Ship mac app.\n- Test iOS keyboard.",
            prose.Process("Agenda: bullet point ship mac app. Bullet point test iOS keyboard.").Text);
        Assert.Equal(
            "План:\n- Проверить диктовку.\n- Собрать релиз.",
            prose.Process("План: новый пункт проверить диктовку. Новый пункт собрать релиз.").Text);
        // Never adds newlines in terminal/code verbatim mode.
        var verbatim = new TextPipeline(mode: PromptMode.Verbatim);
        Assert.Equal(
            "Bullet point ship mac app.",
            verbatim.Process("Bullet point ship mac app.").Text);
        // Normal prose with "point" or "пункт" is untouched.
        Assert.Equal(
            "That is a good point. Это важный пункт плана.",
            prose.Process("That is a good point. Это важный пункт плана.").Text);
    }

    /// <summary>Parakeet often closes the sentence before the cue, or puts a comma after it.</summary>
    [Fact]
    public void TestRussianCueAfterParakeetPunctuation()
    {
        var prose = new TextPipeline(mode: PromptMode.Prose);
        Assert.Equal("Купить молоко.\n- Хлеб.", prose.Process("Купить молоко. Новый пункт хлеб.").Text);
        Assert.Equal(
            "Список покупок:\n- Молоко.\n- Хлеб.",
            prose.Process("Список покупок: новый пункт молоко. Новый пункт, хлеб.").Text);
        Assert.Equal("- Молоко.\n- Хлеб.", prose.Process("Новый пункт молоко. Новый пункт хлеб.").Text);
        Assert.Equal("Задачи!\n- Проверить логи.", prose.Process("Задачи! Буллет: проверить логи.").Text);
        // Mid-sentence the cue is a plain phrase.
        Assert.Equal("Добавь новый пункт в меню.", prose.Process("Добавь новый пункт в меню.").Text);
    }

    [Fact]
    public void TestSpokenListsLeaveProtectedSpansAlone()
    {
        const string text = "Run `ls`. New bullet keep going.";
        Assert.Equal(
            "Run `ls`.\n- Keep going.",
            SpokenLists.Format(text, PromptMode.Prose, ProtectedSpanDetector.Detect(text)));

        // A cue inside a protected span is never formatted.
        const string inside = "Note: bullet point x";
        var span = new ProtectedSpan(ProtectedSpanKind.Backticks, 5..20, inside[5..]);
        Assert.Equal(inside, SpokenLists.Format(inside, PromptMode.Prose, [span]));
        Assert.Equal("Note:\n- X", SpokenLists.Format(inside, PromptMode.Prose));
    }

    [Fact]
    public void TestSpokenListsOnlyInProse()
    {
        Assert.Equal("New bullet milk.", SpokenLists.Format("New bullet milk.", PromptMode.Verbatim));
        Assert.Equal("- Milk.", SpokenLists.Format("New bullet milk.", PromptMode.Prose));
        Assert.Equal("", SpokenLists.Format("", PromptMode.Prose));
    }
}
