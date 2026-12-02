namespace DictationCore.Tests;

/// <summary>
/// The same cases as upstream <c>WrittenFormsTests.swift</c> and <c>written.rs</c>,
/// plus the pipeline cases of the conformance fixtures.
/// </summary>
public sealed class WrittenFormsTests
{
    /// <summary>
    /// What the recognizer writes for a spoken address or link, as a Mac voice
    /// read it, and the written form.
    /// </summary>
    [Theory]
    [InlineData("Send the contract to john.smith at example.com by Friday.", "Send the contract to john.smith@example.com by Friday.")]
    [InlineData("My email is anna at gmail.com", "My email is anna@gmail.com")]
    [InlineData("My email is anna underscore lee at gmail dot com.", "My email is anna_lee@gmail.com.")]
    [InlineData("Email maria at outlook.com and ask about the venue.", "Email maria@outlook.com and ask about the venue.")]
    [InlineData("Go to github.com slash openramble slash releases.", "Go to github.com/openramble/releases.")]
    [InlineData("Open localhost colon 8080 slash admin.", "Open localhost:8080/admin.")]
    [InlineData("The link is https colon slash slash openramble.app slash download.", "The link is https://openramble.app/download.")]
    [InlineData("Our blog moved to medium.com slash at waiwai.", "Our blog moved to medium.com/@waiwai.")]
    public void TestWritesASpokenAddressAndLink(string input, string expected)
    {
        Assert.Equal(expected, WrittenForms.Write(input));
        Assert.Equal(expected, WrittenForms.Write(expected));
    }

    /// <summary>
    /// "at" that means where, a dot that is a dot, a file name the recognizer
    /// already wrote, and text in backticks stay as they are.
    /// </summary>
    [Theory]
    [InlineData("I bought it at amazon.com last week.")]
    [InlineData("Sign up at example.com and send me the link.")]
    [InlineData("Send it to me at example.com.")]
    [InlineData("Meet me at the station at five.")]
    [InlineData("There is a red dot on the map.")]
    [InlineData("Open billing.ts and fix the rounding bug.")]
    [InlineData("We slashed the budget by half.")]
    [InlineData("Look at `user at example.com` and src/app at github.com.")]
    [InlineData("Email the team at noon.")]
    [InlineData("The docs are at docs.python.org.")]
    public void TestKeepsWhatIsNotAnAddressOrLink(string text)
    {
        Assert.Equal(text, WrittenForms.Write(text));
    }

    /// <summary>
    /// Every rule is English and ASCII-only: Russian speech, and a Russian name
    /// beside an English "at", stay as they are.
    /// </summary>
    [Theory]
    [InlineData("Напиши на иван точка петров собака яндекс точка ру.")]
    [InlineData("Отправь письмо Анне на почту, адрес в чате.")]
    [InlineData("Анна, at gmail.com напиши мне.")]
    [InlineData("Напиши Анна at gmail.com, она ответит.")]
    [InlineData("Зайди на сайт example.com и посмотри.")]
    [InlineData("Слэш, двоеточие и точка - это знаки препинания.")]
    [InlineData("Пиши на почту ivan точка petrov собака yandex точка ru.")]
    public void TestKeepsRussianSpeech(string text)
    {
        Assert.Equal(text, WrittenForms.Write(text));
    }

    /// <summary>The whole pipeline: the address survives the polisher as written.</summary>
    [Fact]
    public void TestThePipelineWritesTheAddress()
    {
        Assert.Equal("Send it to anna@gmail.com, please.", new TextPipeline().Process("Um, send it to anna at gmail.com, please.").Text);
    }

    /// <summary>The conformance fixtures of the upstream commit, through the whole pipeline.</summary>
    [Theory]
    [InlineData("Send the contract to john.smith at example.com by Friday.", "Send the contract to john.smith@example.com by Friday.")]
    [InlineData("My email is anna at gmail.com", "My email is anna@gmail.com")]
    [InlineData("My email is anna underscore lee at gmail dot com.", "My email is anna_lee@gmail.com.")]
    [InlineData("Email maria at outlook.com and ask about the venue.", "Email maria@outlook.com and ask about the venue.")]
    [InlineData("Um, cc tom123 at hotmail.com and maria at outlook.com, please.", "Cc tom123@hotmail.com and maria@outlook.com, please.")]
    [InlineData("Go to github.com slash openramble slash releases.", "Go to github.com/openramble/releases.")]
    [InlineData("Open localhost colon 8080 slash admin.", "Open localhost:8080/admin.")]
    [InlineData("The link is https colon slash slash openramble.app slash download.", "The link is https://openramble.app/download.")]
    [InlineData("Our blog moved to medium.com slash at waiwai.", "Our blog moved to medium.com/@waiwai.")]
    [InlineData("I bought it at amazon.com and the docs are at docs.python.org.", "I bought it at amazon.com and the docs are at docs.python.org.")]
    [InlineData("Sign up at example.com, then send it to me at example.com.", "Sign up at example.com, then send it to me at example.com.")]
    [InlineData("There is a red dot on the map and we slashed the budget.", "There is a red dot on the map and we slashed the budget.")]
    [InlineData("Look at `user at example.com` and open billing.ts.", "Look at `user at example.com` and open billing.ts.")]
    [InlineData("Напиши на иван точка петров собака яндекс точка ру.", "Напиши на иван точка петров собака яндекс точка ру.")]
    public void TestThePipelineMatchesTheFixtures(string input, string expected)
    {
        Assert.Equal(expected, new TextPipeline().Process(input).Text);
    }
}
