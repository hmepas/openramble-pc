using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using DictationCore;

namespace OpenRamble.App.Linux.UiTests;

/// <summary>The live words under the take line: shown while speaking, two lines, newest kept.</summary>
public sealed class OverlayWindowTests
{
    [AvaloniaFact]
    public void LivePreviewShowsUnderTheTakeAndClearsWithIt()
    {
        var window = new OverlayWindow();
        TextBlock preview = window.FindControl<TextBlock>("PreviewText")!;
        Border panel = window.FindControl<Border>("Panel")!;

        window.Present(DictationState.Listening, TimeSpan.Zero);
        window.SetLivePreview("hello there");
        Ui.Settle();

        Assert.True(preview.IsVisible);
        Assert.Equal("hello there", preview.Text);
        Assert.Equal(360, panel.Width);

        // A long take keeps its newest words and loses its oldest, never the other way round.
        string longText = string.Join(' ', Enumerable.Range(1, 200).Select(index => $"word{index}"));
        window.SetLivePreview(longText);
        Ui.Settle();

        Assert.StartsWith("…", preview.Text);
        Assert.EndsWith("word200", preview.Text);
        Assert.True(preview.Text!.Length < longText.Length);

        window.SetLivePreview(null);
        Ui.Settle();

        Assert.False(preview.IsVisible);
        Assert.Equal(244, panel.Width);

        window.Close();
        Ui.Settle();
    }
}
