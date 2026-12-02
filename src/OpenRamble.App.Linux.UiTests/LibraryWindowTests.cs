using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using DictationCore;
using DictationCore.Audio;
using LocalASR;
using OpenRamble.AppCore;
using OpenRamble.AppCore.Tests;

namespace OpenRamble.App.Linux.UiTests;

/// <summary>
/// The Library's list over a real <see cref="AppState"/>: what changes beside it (the history's
/// limit, a new take, a renamed recording) must not move what the person is looking at, and a
/// search starts from the top.
/// </summary>
public sealed class LibraryWindowTests : IDisposable
{
    private readonly AppHarness harness = new();
    private LibraryWindow? window;

    public void Dispose()
    {
        window?.Close();
        harness.Dispose();
    }

    /// <summary>Dictations of today and yesterday, and two recordings, on disk before the state reads them.</summary>
    private void Seed(int dictations = 8)
    {
        var history = new DictationHistoryStore(Path.Combine(harness.Paths.Support(), "History"));
        DateTimeOffset now = DateTimeOffset.Now;
        for (int index = 0; index < dictations; index++)
        {
            _ = history.Record($"take number {index} with a few words in it", null, 50, now.AddMinutes(-index - (index >= dictations / 2 ? 24 * 60 : 0)));
        }

        var recordings = new MeetingStore(harness.Paths.Recordings(), harness.RecordingTrasher);
        for (int index = 0; index < 2; index++)
        {
            recordings.Write(MeetingRecordingMetadata.Create(
                startedAt: now.AddMinutes(-30 - index),
                duration: 12,
                title: $"Call {index}",
                systemAudio: new SystemAudioSummary(wasRequested: false),
                endReason: MeetingEndReason.StoppedByUser));
        }
    }

    private LibraryWindow Open(AppState state)
    {
        state.HistoryLimit = 50;
        window = new LibraryWindow(state);
        window.Show();
        Ui.Settle();
        return window;
    }

    private ListBox List => window!.FindControl<ListBox>("ItemList")!;

    /// <summary>Where the list's first row - a day header - sits, in the window.</summary>
    private double FirstHeaderY()
    {
        Ui.Settle();
        Control first = List.ContainerFromIndex(0) ?? throw new InvalidOperationException("no first row");
        Assert.Contains("dayHeader", first.Classes);
        return first.TranslatePoint(default, window!)!.Value.Y;
    }

    private Vector Offset => List.Scroll?.Offset ?? default;

    [AvaloniaFact]
    public void OpeningWithItemsDoesNotThrow()
    {
        Seed();
        AppState state = harness.MakeState();

        Open(state);

        Assert.True(List.ItemCount > 0);
        Assert.Single(List.SelectedItems!.Cast<object>());
    }

    [AvaloniaFact]
    public void ChangingTheHistoryLimitLeavesTheListWhereItWas()
    {
        Seed();
        AppState state = harness.MakeState();
        Open(state);
        double header = FirstHeaderY();
        Vector offset = Offset;

        foreach (int limit in new[] { 20, 10, 20, 30, 40 })
        {
            state.HistoryLimit = limit;
            Assert.Equal(header, FirstHeaderY(), 0.5);
            Assert.Equal(offset, Offset);
        }
    }

    [AvaloniaFact]
    public void ARenamedRecordingLeavesTheListWhereItWas()
    {
        Seed();
        AppState state = harness.MakeState();
        Open(state);
        double header = FirstHeaderY();
        Vector offset = Offset;
        Guid id = state.Recordings[0].Id;

        foreach (string title in new[] { "One", "Two", "Three" })
        {
            state.RenameRecording(id, title);
            Assert.Equal(header, FirstHeaderY(), 0.5);
            Assert.Equal(offset, Offset);
        }
    }

    [AvaloniaFact]
    public async Task ANewTakeLeavesTheListWhereItWas()
    {
        Seed();
        harness.InstallModelMarker();
        AppState state = harness.MakeState();
        await state.RefreshModelState();
        Open(state);
        double header = FirstHeaderY();
        Vector offset = Offset;

        for (int take = 0; take < 3; take++)
        {
            int before = state.History.Count;
            harness.Monitor.OnPress!();
            await Ui.WaitFor("recording has started", () => state.DictationStateValue == DictationState.Listening);
            harness.Monitor.OnRelease!();
            await Ui.WaitFor("the take was archived", () => state.History.Count > before);
            await Ui.WaitFor("dictation ended", () => state.DictationStateValue == DictationState.Idle);

            Assert.Equal(header, FirstHeaderY(), 0.5);
            Assert.Equal(offset, Offset);
        }
    }

    [AvaloniaFact]
    public void TypingASearchStartsTheListFromItsTop()
    {
        Seed(dictations: 30);
        AppState state = harness.MakeState();
        Open(state);
        double header = FirstHeaderY();
        TextBox search = window!.FindControl<TextBox>("SearchBox")!;

        foreach (string query in new[] { "t", "ta", "tak", "take", "take n" })
        {
            search.Text = query;
            Assert.Equal(header, FirstHeaderY(), 0.5);
            Assert.Equal(default, Offset);
        }

        search.Text = string.Empty;
        Assert.Equal(header, FirstHeaderY(), 0.5);
        Assert.Equal(default, Offset);
    }

    // MARK: - Recording, renaming, deleting

    /// <summary>The list's row containers from the top, realized ones only.</summary>
    private List<ListBoxItem> Rows()
    {
        Ui.Settle();
        return [.. Enumerable.Range(0, List.ItemCount).Select(index => List.ContainerFromIndex(index)).OfType<ListBoxItem>()];
    }

    private static string? Name(Control container) => AutomationProperties.GetName(container);

    private double Y(Control control) => control.TranslatePoint(default, window!)!.Value.Y;

    private ListBoxItem Row(string name) => Rows().First(row => Name(row) == name);

    private Point Centre(Control control) =>
        control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window!)!.Value;

    private void Click(Control control, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        Point at = Centre(control);
        window!.MouseDown(at, MouseButton.Left, modifiers);
        window!.MouseUp(at, MouseButton.Left, modifiers);
        Ui.Settle();
    }

    private void Press(Key key, PhysicalKey physical)
    {
        window!.KeyPress(key, RawInputModifiers.None, physical, null);
        window!.KeyRelease(key, RawInputModifiers.None, physical, null);
        Ui.Settle();
    }

    private void Type(string text)
    {
        window!.KeyTextInput(text);
        Ui.Settle();
    }

    private List<string?> SelectedNames() => [.. Rows().Where(row => row.IsSelected).Select(Name)];

    /// <summary>Each realized row below the live one, by name, where it sits in the window.</summary>
    private List<(string? Name, double Y)> Layout() =>
        [.. Rows().Where(row => Name(row) is not ("Recording" or "Recording, paused")).Select(row => (Name(row), Y(row)))];

    [AvaloniaFact]
    public async Task StartingAndStoppingARecordingMovesTheListOnlyByTheLiveRow()
    {
        Seed();
        AppState state = harness.MakeState();
        Open(state);
        double header = FirstHeaderY();
        List<(string? Name, double Y)> before = Layout();
        List<(string? Name, double Y)>? recordingLayout = null, stoppedLayout = null;

        for (int cycle = 0; cycle < 3; cycle++)
        {
            await state.StartRecording(includeSystemAudio: false);
            await Ui.WaitFor("the live row", () => Rows().FirstOrDefault() is { } first && Name(first) == "Recording");

            ListBoxItem live = Rows()[0];
            Assert.Equal(header, Y(live), 0.5);
            Assert.Equal(["Recording"], SelectedNames());
            Assert.Equal(default, Offset);
            double pushed = live.Bounds.Height;
            List<(string? Name, double Y)> during = Layout();
            // The rows still realized - the last ones may have left the viewport - each pushed down by the live row alone.
            foreach (((string? name, double was), (string? nowName, double now)) in before.Zip(during))
            {
                Assert.Equal(name, nowName);
                Assert.Equal(was + pushed, now, 0.5);
            }

            // Each cycle the same: the live row and the first header below it where they were the first time.
            // Only where the first row under the header sits, not which it is: a filed recording keeps its
            // start to the second, so it sorts above or below the newest seeded take (stamped to the tick)
            // depending on whether a second turned between seeding and recording.
            if (recordingLayout is null) { recordingLayout = during; }
            else
            {
                Assert.Equal(recordingLayout[0], during[0]);
                Assert.Equal(recordingLayout[1].Y, during[1].Y, 0.5);
            }

            Guid id = state.LiveRecordingId!.Value;
            await state.StopRecording();
            await Ui.WaitFor("the recording was filed", () => state.RecordingState == MeetingRecordingState.Idle && state.Recordings.Any(stored => stored.Id == id));
            Ui.Settle();

            Assert.DoesNotContain(Rows(), row => Name(row) == "Recording");
            Assert.Equal(header, FirstHeaderY(), 0.5);
            Assert.Equal(default, Offset);
            string finished = state.Recordings.First(stored => stored.Id == id).Title ?? RecordingsPlaceholder.DefaultTitle(state.Recordings.First(stored => stored.Id == id).StartedAt);
            Assert.Equal([finished], SelectedNames());

            // Every cycle files one more recording under today's header: the rows above it hold still.
            List<(string? Name, double Y)> after = Layout();
            if (stoppedLayout is not null)
            {
                Assert.Equal(stoppedLayout[0].Y, after[0].Y, 0.5);
                Assert.Equal(stoppedLayout[1].Y, after[1].Y, 0.5);
            }

            stoppedLayout = after;
            before = after;
        }
    }

    // MARK: - The Record control

    private SplitButton RecordSplit => window!.FindControl<SplitButton>("RecordSplit")!;

    private Button Half(string part) =>
        RecordSplit.GetVisualDescendants().OfType<Button>().Single(button => button.Name == part);

    private double ListY() => Y(List);

    private static async Task StopAndWait(AppState state)
    {
        await state.StopRecording();
        await Ui.WaitFor("the recording was filed", () => state.RecordingState == MeetingRecordingState.Idle);
        Ui.Settle();
    }

    private AppState OpenWithRecordings()
    {
        Seed();
        AppState state = harness.MakeState();
        Open(state);
        return state;
    }

    [AvaloniaFact]
    public async Task RecordRecordsAMeetingAndTheListHoldsStill()
    {
        AppState state = OpenWithRecordings();
        Button primary = Half("PART_PrimaryButton");
        Assert.True(RecordSplit.IsEffectivelyVisible);
        Assert.True(primary.Bounds.Width > 0 && primary.Bounds.Height > 0);
        // The ink split theme, not Fluent's: its chevron is a Lucide icon.
        Assert.Contains(Half("PART_SecondaryButton").GetVisualDescendants(), visual => visual is OpenRamble.App.Linux.Controls.LucideIcon);
        Assert.Null(window!.FindControl<CheckBox>("MicOnlyToggle"));
        double listY = ListY();

        for (int cycle = 0; cycle < 2; cycle++)
        {
            Click(Half("PART_PrimaryButton"));
            await Ui.WaitFor("recording", () => state.RecordingState == MeetingRecordingState.Recording);
            Ui.Settle();

            Assert.True(state.LiveRecording!.IsMeeting);
            Assert.False(RecordSplit.IsVisible);
            Assert.True(window!.FindControl<Button>("RecordButton")!.IsEffectivelyVisible);
            Assert.True(window!.FindControl<Control>("OthersMeterPanel")!.IsVisible);
            Assert.Equal(listY, ListY(), 0.5);

            await StopAndWait(state);
            Assert.True(RecordSplit.IsVisible);
            Assert.Equal(listY, ListY(), 0.5);
        }
    }

    [AvaloniaFact]
    public async Task RecordVoiceNoteFromTheMenuRecordsOnlyTheMicrophone()
    {
        AppState state = OpenWithRecordings();
        double listY = ListY();
        var menu = Assert.IsType<MenuFlyout>(RecordSplit.Flyout);
        List<string?> headers = [.. menu.Items.OfType<MenuItem>().Select(item => item.Header as string)];
        Assert.Equal(["Record meeting", "Record voice note"], headers);
        MenuItem voiceNote = menu.Items.OfType<MenuItem>().Single(item => (string?)item.Header == "Record voice note");

        voiceNote.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await Ui.WaitFor("recording", () => state.RecordingState == MeetingRecordingState.Recording);
        Ui.Settle();

        Assert.False(state.LiveRecording!.IsMeeting);
        Assert.False(window!.FindControl<Control>("OthersMeterPanel")!.IsVisible);
        Assert.Equal(listY, ListY(), 0.5);

        await StopAndWait(state);
        Assert.Equal(listY, ListY(), 0.5);
    }

    [AvaloniaFact]
    public async Task RecordMeetingFromTheMenuRecordsBothSides()
    {
        AppState state = OpenWithRecordings();
        MenuItem meeting = Assert.IsType<MenuFlyout>(RecordSplit.Flyout).Items.OfType<MenuItem>()
            .Single(item => (string?)item.Header == "Record meeting");

        meeting.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await Ui.WaitFor("recording", () => state.RecordingState == MeetingRecordingState.Recording);

        Assert.True(state.LiveRecording!.IsMeeting);
        await StopAndWait(state);
    }

    private RecordingDetailView OpenRecording(string title)
    {
        Click(Row(title));
        return Assert.IsType<RecordingDetailView>(window!.FindControl<ContentControl>("Detail")!.Content);
    }

    private static TextBlock TitleOf(RecordingDetailView detail) =>
        detail.GetVisualDescendants().OfType<TextBlock>().First(text => text.Classes.Contains("display24") && text.IsVisible);

    private static TextBox EditorOf(RecordingDetailView detail) =>
        detail.GetVisualDescendants().OfType<TextBox>().First(box => AutomationProperties.GetName(box) == "Recording name");

    private void DoubleClick(Control control)
    {
        Point at = Centre(control);
        window!.MouseDown(at, MouseButton.Left);
        window!.MouseUp(at, MouseButton.Left);
        window!.MouseDown(at, MouseButton.Left);
        window!.MouseUp(at, MouseButton.Left);
        Ui.Settle();
    }

    [AvaloniaFact]
    public void DoubleClickingTheTitleRenamesWithReturnAndEscapeCancels()
    {
        Seed();
        AppState state = harness.MakeState();
        Open(state);
        double header = FirstHeaderY();
        RecordingDetailView detail = OpenRecording("Call 0");
        Guid id = state.Recordings.First(stored => stored.Title == "Call 0").Id;

        DoubleClick(TitleOf(detail));
        TextBox editor = EditorOf(detail);
        Assert.True(editor.IsVisible);
        Assert.True(editor.IsFocused);
        Type("Planning");
        Press(Key.Enter, PhysicalKey.Enter);

        Assert.False(editor.IsVisible);
        Assert.Equal("Planning", state.Recordings.First(stored => stored.Id == id).Title);
        Assert.Equal("Planning", TitleOf(detail).Text);
        Assert.Equal(["Planning"], SelectedNames());
        Assert.Contains(Rows(), row => Name(row) == "Planning");
        Assert.Equal(header, FirstHeaderY(), 0.5);

        DoubleClick(TitleOf(detail));
        Assert.True(editor.IsVisible);
        Type("Never saved");
        Press(Key.Escape, PhysicalKey.Escape);

        Assert.False(editor.IsVisible);
        Assert.Equal("Planning", state.Recordings.First(stored => stored.Id == id).Title);
        Assert.Equal("Planning", TitleOf(detail).Text);
        Assert.Equal(header, FirstHeaderY(), 0.5);
    }

    [AvaloniaFact]
    public void RenameFromTheRowsMenuOpensTheTitle()
    {
        Seed();
        AppState state = harness.MakeState();
        Open(state);
        Guid id = state.Recordings.First(stored => stored.Title == "Call 1").Id;
        MenuItem rename = Row("Call 1").ContextMenu!.ItemsSource!.OfType<MenuItem>().First(item => (string?)item.Header == "Rename…");

        rename.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Ui.Settle();

        var detail = Assert.IsType<RecordingDetailView>(window!.FindControl<ContentControl>("Detail")!.Content);
        TextBox editor = EditorOf(detail);
        Assert.True(editor.IsVisible);
        Assert.True(editor.IsFocused);
        Type("Standup");
        Press(Key.Enter, PhysicalKey.Enter);

        Assert.Equal("Standup", state.Recordings.First(stored => stored.Id == id).Title);
        Assert.Equal(["Standup"], SelectedNames());
    }

    [AvaloniaFact]
    public void DeletingTwoDictationsChosenWithCtrlClickSelectsTheirNeighbour()
    {
        Seed();
        AppState state = harness.MakeState();
        Open(state);
        double header = FirstHeaderY();
        const string second = "take number 1 with a few words in it", third = "take number 2 with a few words in it";
        int count = state.History.Count;
        // The row after the deleted block in the list as it was, not the first row of the list.
        List<string?> names = [.. Rows().Where(row => !row.Classes.Contains("dayHeader")).Select(Name)];
        int last = Math.Max(names.IndexOf(second), names.IndexOf(third));
        string? neighbour = names[last + 1];

        Click(Row(second));
        Click(Row(third), RawInputModifiers.Control);
        Assert.Equal([second, third], SelectedNames());

        Press(Key.Delete, PhysicalKey.Delete);

        Assert.Equal(count - 2, state.History.Count);
        Assert.DoesNotContain(state.History, entry => entry.Text is second or third);
        Assert.DoesNotContain(Rows(), row => Name(row) is second or third);
        Assert.Equal([neighbour], SelectedNames());
        Assert.Equal(header, FirstHeaderY(), 0.5);
        Assert.Equal(default, Offset);
    }

    [AvaloniaFact]
    public void DeleteAgainDeletesTheRowSelectedInItsPlace()
    {
        Seed();
        AppState state = harness.MakeState();
        Open(state);
        const string second = "take number 1 with a few words in it";
        int count = state.History.Count;

        Click(Row(second));
        Press(Key.Delete, PhysicalKey.Delete);
        Assert.Equal(count - 1, state.History.Count);
        List<string?> next = SelectedNames();
        Assert.Single(next);
        Assert.True(List.IsKeyboardFocusWithin);

        Press(Key.Delete, PhysicalKey.Delete);

        Assert.Equal(count - 2, state.History.Count);
        Assert.DoesNotContain(Rows(), row => Name(row) == next[0]);
        Assert.Single(SelectedNames());
    }

    [AvaloniaFact]
    public async Task BackspaceDeletesEverySelectedRowAndAgainTheNext()
    {
        Seed();
        AppState state = harness.MakeState();
        Open(state);
        const string second = "take number 1 with a few words in it", fourth = "take number 3 with a few words in it";
        int count = state.Recordings.Count + state.History.Count;

        Click(Row(second));
        Click(Row(fourth), RawInputModifiers.Shift);
        Assert.Equal(3, SelectedNames().Count);

        Press(Key.Back, PhysicalKey.Backspace);
        Assert.Equal(count - 3, state.Recordings.Count + state.History.Count);
        // The row after the block takes over - here a recording, whose trash is asynchronous.
        string? next = Assert.Single(SelectedNames());

        Press(Key.Back, PhysicalKey.Backspace);
        await Ui.WaitFor("the next row is gone too", () => state.Recordings.Count + state.History.Count == count - 4);
        Assert.DoesNotContain(Rows(), row => Name(row) == next);
    }

    [AvaloniaFact]
    public async Task DeleteAgainAfterARecordingWentToTheTrashDeletesTheNext()
    {
        Seed();
        AppState state = harness.MakeState();
        Open(state);
        int count = state.Recordings.Count + state.History.Count;

        Click(Row("Call 0"));
        Press(Key.Delete, PhysicalKey.Delete);
        await Ui.WaitFor("the recording is in the Trash", () => state.Recordings.Count + state.History.Count == count - 1);
        Ui.Settle();
        Assert.Single(SelectedNames());
        Assert.True(List.IsKeyboardFocusWithin);

        Press(Key.Delete, PhysicalKey.Delete);
        await Ui.WaitFor("the next is gone too", () => state.Recordings.Count + state.History.Count == count - 2);
    }

    [AvaloniaFact]
    public void BackspaceInTheSearchBoxOrTheTitleEditsTextAndDeletesNothing()
    {
        Seed();
        AppState state = harness.MakeState();
        Open(state);
        int count = state.Recordings.Count + state.History.Count;
        TextBox search = window!.FindControl<TextBox>("SearchBox")!;

        search.Focus();
        Type("takes");
        Press(Key.Back, PhysicalKey.Backspace);
        Assert.Equal("take", search.Text);
        Assert.Equal(count, state.Recordings.Count + state.History.Count);
        search.Text = string.Empty;

        RecordingDetailView detail = OpenRecording("Call 0");
        DoubleClick(TitleOf(detail));
        TextBox editor = EditorOf(detail);
        Assert.True(editor.IsFocused);
        Type("Plans");
        Press(Key.Back, PhysicalKey.Backspace);
        Assert.Equal("Plan", editor.Text);
        Assert.Equal(count, state.Recordings.Count + state.History.Count);
    }

    // MARK: - Speakers

    /// <summary>
    /// An imported interview with its words, a real two-channel WAV (the microphone's channel
    /// carries the file) and, when asked, diarized labels and names.
    /// </summary>
    /// <param name="voiceModel">The model the voices are from; <c>null</c> - an old file's, which names none.</param>
    private Guid SeedInterview(
        bool labelled,
        Dictionary<string, string>? names = null,
        Dictionary<string, float[]>? voices = null,
        string? voiceModel = null)
    {
        var store = new MeetingStore(harness.Paths.Recordings(), harness.RecordingTrasher);
        MeetingRecordingMetadata recording = MeetingRecordingMetadata.Create(
            startedAt: DateTimeOffset.Now.AddMinutes(-5),
            duration: 4,
            title: "Interview",
            systemAudio: new SystemAudioSummary(wasRequested: false),
            endReason: MeetingEndReason.StoppedByUser,
            transcriptionState: MeetingTranscriptionState.Complete,
            importLanguage: RecordingImportLanguage.Automatic);
        foreach ((string speaker, string name) in names ?? []) { recording.SpeakerNames[speaker] = name; }
        foreach ((string speaker, float[] voice) in voices ?? []) { recording.SpeakerEmbeddings[speaker] = voice; }
        recording.SpeakerEmbeddingModel = voiceModel;
        store.Write(recording);
        var writer = new MeetingWriter(store.Directory(recording.Id));
        writer.Open();
        writer.Append(new float[64_000], new float[64_000]);
        writer.Finish();
        store.Write(
            new MeetingTranscript(
            [
                new MeetingUtterance(MeetingChannel.Microphone, 0, 2, "How did it start?") { SpeakerId = labelled ? "Speaker 1" : null },
                new MeetingUtterance(MeetingChannel.Microphone, 2, 4, "With a garage.") { SpeakerId = labelled ? "Speaker 2" : null },
            ]),
            recording.Id);
        return recording.Id;
    }

    /// <summary>The section headings' names, in order.</summary>
    private static List<string?> Headings(RecordingDetailView detail) =>
        [.. detail.GetVisualDescendants().OfType<TextBlock>()
            .Where(text => text.Classes.Contains("small") && !text.Classes.Contains("tnum") && text.IsEffectivelyVisible)
            .Select(text => text.Text)];

    private static Button ButtonNamed(RecordingDetailView detail, string name) =>
        detail.GetVisualDescendants().OfType<Button>().First(button => AutomationProperties.GetName(button) == name && button.IsEffectivelyVisible);

    private static Button IdentifyButton(RecordingDetailView detail) =>
        detail.GetVisualDescendants().OfType<Button>()
            .First(button => AutomationProperties.GetName(button) is "Identify Speakers" or "Identifying speakers…");

    private static TextBox SpeakerEditorOf(RecordingDetailView detail) =>
        detail.GetVisualDescendants().OfType<TextBox>().First(box => AutomationProperties.GetName(box) == "Speaker name");

    [AvaloniaFact]
    public void AnIdentifiedImportShowsItsSpeakersByName()
    {
        SeedInterview(labelled: true, names: new Dictionary<string, string> { ["Speaker 1"] = "Anna" });
        AppState state = harness.MakeState();
        Open(state);

        RecordingDetailView detail = OpenRecording("Interview");

        Assert.Equal(["Anna", "Speaker 2"], Headings(detail));
        Assert.Contains(
            detail.GetVisualDescendants().OfType<SelectableTextBlock>(),
            text => AutomationProperties.GetName(text) == "Anna: How did it start?");
        Assert.DoesNotContain("You", Headings(detail));
    }

    [AvaloniaFact]
    public void AnUnidentifiedImportHasNoSpeakerHeadings()
    {
        SeedInterview(labelled: false);
        AppState state = harness.MakeState();
        Open(state);

        RecordingDetailView detail = OpenRecording("Interview");

        Assert.Empty(Headings(detail));
    }

    [AvaloniaFact]
    public void ClickingASpeakerRenamesItWithReturnAndEscapeCancels()
    {
        Guid id = SeedInterview(labelled: true);
        AppState state = harness.MakeState();
        Open(state);
        RecordingDetailView detail = OpenRecording("Interview");

        Click(ButtonNamed(detail, "Rename Speaker 2"));
        TextBox editor = SpeakerEditorOf(detail);
        Assert.True(editor.IsFocused);
        Assert.Equal("Speaker 2", editor.Watermark);
        Type("Boris");
        Press(Key.Enter, PhysicalKey.Enter);

        Assert.Equal("Boris", state.Recordings.First(stored => stored.Id == id).SpeakerNames["Speaker 2"]);
        Assert.Equal(["Speaker 1", "Boris"], Headings(detail));
        Assert.Null(editor.GetVisualRoot());

        // The context menu opens the same editor, with the name given so far.
        MenuItem rename = ButtonNamed(detail, "Rename Boris").ContextMenu!.ItemsSource!.OfType<MenuItem>().Single();
        rename.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Ui.Settle();
        Assert.True(editor.IsFocused);
        Assert.Equal("Boris", editor.Text);
        Type("Never saved");
        Press(Key.Escape, PhysicalKey.Escape);

        Assert.Equal("Boris", state.Recordings.First(stored => stored.Id == id).SpeakerNames["Speaker 2"]);
        Assert.Equal(["Speaker 1", "Boris"], Headings(detail));

        // A blank name gives the speaker its number back.
        Click(ButtonNamed(detail, "Rename Boris"));
        editor.SelectAll();
        Press(Key.Back, PhysicalKey.Backspace);
        Press(Key.Enter, PhysicalKey.Enter);
        Assert.Empty(state.Recordings.First(stored => stored.Id == id).SpeakerNames);
        Assert.Equal(["Speaker 1", "Speaker 2"], Headings(detail));
    }

    private static CheckBox? RememberVoiceOf(RecordingDetailView detail) =>
        detail.GetVisualDescendants().OfType<CheckBox>()
            .SingleOrDefault(box => Equals(box.Content, "Remember this voice on this PC") && box.IsEffectivelyVisible);

    /// <summary>
    /// "Remember this voice" sits beside the editor only for a speaker whose voice the recording
    /// kept; on by default it saves a voiceprint with the name, unticked it only renames. The
    /// caret on the check box keeps the rename open, and Return there commits as in the box.
    /// </summary>
    [AvaloniaFact]
    public void RenamingASpeakerWithAVoiceOffersToRememberIt()
    {
        Guid id = SeedInterview(
            labelled: true,
            voices: new Dictionary<string, float[]> { ["Speaker 2"] = [0, 1, 0] },
            voiceModel: SpeakerEmbedder.ModelId);
        AppState state = harness.MakeState();
        Open(state);
        RecordingDetailView detail = OpenRecording("Interview");

        // Speaker 1 has no voice to remember: no check box, and nothing is saved.
        Click(ButtonNamed(detail, "Rename Speaker 1"));
        Assert.Null(RememberVoiceOf(detail));
        Type("Anna");
        Press(Key.Enter, PhysicalKey.Enter);
        Assert.Equal("Anna", state.Recordings.First(stored => stored.Id == id).SpeakerNames["Speaker 1"]);
        Assert.Empty(state.Voiceprints);

        // Speaker 2 has: on by default; unticked, the name is given but no voiceprint saved.
        Click(ButtonNamed(detail, "Rename Speaker 2"));
        CheckBox remember = Assert.IsType<CheckBox>(RememberVoiceOf(detail));
        Assert.True(remember.IsChecked);
        Type("Grisha");
        remember.Focus();
        remember.IsChecked = false;
        Ui.Settle();
        Assert.NotNull(RememberVoiceOf(detail));
        Press(Key.Enter, PhysicalKey.Enter);
        Assert.Equal("Grisha", state.Recordings.First(stored => stored.Id == id).SpeakerNames["Speaker 2"]);
        Assert.Empty(state.Voiceprints);
        Assert.Null(RememberVoiceOf(detail));

        // Opened again it is ticked again, and Return saves the voice under the name.
        Click(ButtonNamed(detail, "Rename Grisha"));
        remember = Assert.IsType<CheckBox>(RememberVoiceOf(detail));
        Assert.True(remember.IsChecked);
        Type("Boris");
        Press(Key.Enter, PhysicalKey.Enter);
        Assert.Equal("Boris", state.Recordings.First(stored => stored.Id == id).SpeakerNames["Speaker 2"]);
        Assert.Equal(["Boris"], state.Voiceprints.Select(voiceprint => voiceprint.Name));
    }

    /// <summary>
    /// A voice kept by the previous speaker model (a file that names no model) cannot become a
    /// voiceprint: no check box, until Identify Speakers runs again.
    /// </summary>
    [AvaloniaFact]
    public void AVoiceFromTheOldModelIsNotOfferedToRemember()
    {
        Guid id = SeedInterview(labelled: true, voices: new Dictionary<string, float[]> { ["Speaker 2"] = [0, 1, 0] });
        AppState state = harness.MakeState();
        Open(state);
        RecordingDetailView detail = OpenRecording("Interview");

        Click(ButtonNamed(detail, "Rename Speaker 2"));
        Assert.Null(RememberVoiceOf(detail));
        Type("Grisha");
        Press(Key.Enter, PhysicalKey.Enter);
        Assert.Equal("Grisha", state.Recordings.First(stored => stored.Id == id).SpeakerNames["Speaker 2"]);
        Assert.Empty(state.Voiceprints);
    }

    [AvaloniaFact]
    public async Task IdentifySpeakersWaitsWhileItRunsAndLabelsTheTranscript()
    {
        Guid id = SeedInterview(labelled: false);
        var release = new TaskCompletionSource<IReadOnlyList<SpeakerTurn>>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.DiarizeSpeakers = (_, _) => release.Task;
        // The WAV stays: a finished import's would otherwise be swapped for the (fake) archive.
        harness.RecordingCompressor = new FakeCompressor(succeeds: false);
        harness.InstallModelMarker();
        harness.InstallSpeakerModelMarker();
        AppState state = harness.MakeState();
        await state.RefreshModelState();
        Open(state);
        RecordingDetailView detail = OpenRecording("Interview");
        Button identify = IdentifyButton(detail);
        Assert.True(identify.IsEffectivelyVisible);
        Assert.True(identify.IsEnabled);

        identify.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Ui.WaitFor("the run", () => state.IdentifyingSpeakersRecordingId == id && Equals(identify.Content, "Identifying speakers…"));
        Assert.False(identify.IsEnabled);

        release.SetResult([new SpeakerTurn(0, 2, 0), new SpeakerTurn(2, 4, 1)]);
        await Ui.WaitFor("the labels", () => Headings(detail).Count == 2 && identify.IsEnabled);
        Assert.Equal(["Speaker 1", "Speaker 2"], Headings(detail));
        Assert.Equal("Identify Speakers", identify.Content);
    }

    [AvaloniaFact]
    public async Task IdentifySpeakersWithoutTheModelOffersItsDownload()
    {
        SeedInterview(labelled: false);
        harness.InstallModelMarker();
        AppState state = harness.MakeState();
        await state.RefreshModelState();
        Open(state);
        RecordingDetailView detail = OpenRecording("Interview");
        Assert.DoesNotContain(
            detail.GetVisualDescendants().OfType<Border>(),
            border => AutomationProperties.GetName(border) == "Speaker model" && border.IsEffectivelyVisible);

        IdentifyButton(detail).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Ui.Settle();

        Border shown = detail.GetVisualDescendants().OfType<Border>().Single(border => AutomationProperties.GetName(border) == "Speaker model");
        Assert.True(shown.IsEffectivelyVisible);
        Assert.Contains(
            shown.GetVisualDescendants().OfType<Button>(),
            button => (button.Content as string)?.StartsWith("Download Model — ", StringComparison.Ordinal) == true);
        Assert.Null(state.IdentifyingSpeakersRecordingId);
    }
}
