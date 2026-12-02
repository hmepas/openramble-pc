using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using DictationCore;
using LocalASR;
using OpenRamble.AppCore;
using OpenRamble.AppCore.Tests;

namespace OpenRamble.App.Linux.UiTests;

/// <summary>Settings comes up on each of its pages without throwing.</summary>
public sealed class SettingsWindowTests : IDisposable
{
    private readonly AppHarness harness = new();

    public void Dispose() => harness.Dispose();

    [AvaloniaTheory]
    [InlineData("general")]
    [InlineData("setup")]
    [InlineData("dictionary")]
    [InlineData("about")]
    public void EachPageOpens(string page)
    {
        AppState state = harness.MakeState();
        var window = new SettingsWindow(state);
        window.Show();
        window.SelectPage(page);
        Ui.Settle();

        Assert.True(window.IsVisible);
        window.Close();
        Ui.Settle();
    }

    /// <summary>The Voice snippets section adds, edits (same trigger) and removes a snippet.</summary>
    [AvaloniaFact]
    public void SnippetsSectionAddsEditsAndRemoves()
    {
        AppState state = harness.MakeState();
        var window = new SettingsWindow(state);
        window.Show();
        window.SelectPage("dictionary");
        Ui.Settle();

        TextBox trigger = window.FindControl<TextBox>("TriggerBox")!;
        TextBox expansion = window.FindControl<TextBox>("ExpansionBox")!;
        Button add = window.FindControl<Button>("AddSnippetButton")!;
        ListBox list = window.FindControl<ListBox>("SnippetList")!;
        Assert.True(expansion.AcceptsReturn);
        Assert.True(window.FindControl<TextBlock>("SnippetsEmpty")!.IsVisible);
        Assert.False(add.IsEnabled);

        trigger.Text = "sign off";
        expansion.Text = "Best,\nPavel";
        Ui.Settle();
        Assert.True(add.IsEnabled);
        add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Ui.Settle();

        VoiceSnippet added = Assert.Single(state.Snippets);
        Assert.Equal("Best,\nPavel", added.Expansion);
        Assert.True(list.IsVisible);
        Assert.Equal(string.Empty, trigger.Text);

        // Selecting the row loads it for editing; the same trigger updates in place.
        list.SelectedIndex = 0;
        Ui.Settle();
        Assert.Equal("sign off", trigger.Text);
        Assert.Equal("Update", add.Content);
        expansion.Text = "Cheers";
        add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Ui.Settle();
        Assert.Equal(added.Id, Assert.Single(state.Snippets).Id);
        Assert.Equal("Cheers", state.Snippets[0].Expansion);

        list.SelectedIndex = 0;
        Ui.Settle();
        window.FindControl<Button>("RemoveSnippetButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Ui.Settle();
        Assert.Empty(state.Snippets);
        Assert.False(window.FindControl<Button>("ExportButton")!.IsEnabled);

        window.Close();
        Ui.Settle();
    }

    /// <summary>
    /// "Identify speakers in meetings" on the Setup page: on, it downloads the speaker model and
    /// the row under it follows the download; Cancel stops it; the arrow puts the setting back.
    /// </summary>
    [AvaloniaFact]
    public async Task TheSpeakersToggleDownloadsTheModelAndItsRowFollows()
    {
        AppState state = harness.MakeState();
        await state.RefreshModelState();
        var window = new SettingsWindow(state);
        window.Show();
        window.SelectPage("setup");
        Ui.Settle();
        ToggleSwitch toggle = window.FindControl<ToggleSwitch>("SpeakersToggle")!;
        Button revert = window.FindControl<Button>("RevertSpeakers")!;
        SetupRow row = window.FindControl<SetupRow>("SpeakerModelRow")!;
        Assert.False(toggle.IsChecked);
        Assert.False(revert.IsEnabled);
        Assert.Equal("Speaker model", row.Title);
        Assert.StartsWith("Download Model — ", row.ActionText, StringComparison.Ordinal);

        toggle.IsChecked = true;
        await Ui.WaitFor("the download", () => row.Title == "Downloading speaker model…");

        Assert.True(state.IdentifiesSpeakers);
        Assert.True(revert.IsEnabled);
        Assert.Equal("Cancel Download", row.ActionText);
        row.ActionButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Ui.WaitFor("the cancelled download", () => state.SpeakerModelState is not ModelState.Downloading);
        Assert.True(state.IdentifiesSpeakers);

        revert.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Ui.Settle();
        Assert.False(state.IdentifiesSpeakers);
        Assert.False(toggle.IsChecked);
        Assert.False(harness.Settings.Read().IdentifiesSpeakers);
        window.Close();
        Ui.Settle();
    }
}
