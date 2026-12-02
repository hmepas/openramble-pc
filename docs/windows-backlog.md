# Windows backlog: what the Linux build has and the WPF build lacks

State as of 2026-12-02, branch `port/upstream-0.47` (upstream 0.47.0, `9d0b786`). Since the
Windows port (Aug–Sep 2026) two upstream syncs went Linux-first: 0.27→0.42 (`port/upstream-0.42`)
and 0.42→0.47 (`port/upstream-0.47`). The shared core moved with them; the WPF shell did not.
This file lists what to port, where the Linux code lives and how to check it. Read
`PORTING.md` (conventions, privacy rules) and `docs/differences-from-macos.md` first.

## Layout in one paragraph

Shared, platform-neutral: `src/DictationCore` (dictation kernel, text pipeline, meeting capture
core), `src/LocalASR` (engines, models, file transcription, diarization), `src/OpenRamble.AppCore`
(`AppState`, settings, stores, presentation models, port interfaces in `App/AppPorts.cs`, the
host's wiring contract in `App/AppEnvironment.cs`), `src/OpenRamble.Cli`. Linux host:
`src/OpenRamble.App.Linux` (Avalonia) + `OpenRamble.LinuxAudio` + `OpenRamble.LinuxInput`.
Windows host: `src/OpenRamble.App` (WPF; only Onboarding/Overlay/Settings windows) +
`OpenRamble.WindowsAudio`. Each host's composition root is one method: Linux
`App.axaml.cs` `Compose()`, Windows `App.xaml.cs` `OnStartup()`. Diffing the two
`new AppEnvironment { ... }` blocks is the fastest way to see what Windows does not wire.

## Building and testing on Windows

- Everything builds on the Linux host. `export DOTNET_ROOT=$HOME/.dotnet PATH=$HOME/.dotnet:$PATH`;
  `dotnet build openramble.sln` compiles the WPF app too (`EnableWindowsTargeting`). Unit tests run
  on Linux; there are no WPF UI tests (Linux has Avalonia.Headless ones in `OpenRamble.App.Linux.UiTests`).
- `scripts/build-win.sh` runs all tests, then publishes `dist/win-x64` (self-contained, no model)
  plus `tools/asr-bench.exe`. `scripts/package.sh` makes the zip + Velopack `Setup.exe`.
- VM: `/home/hmepas/project/openrable-win/vm` — Quickemu Windows 11. `./start.sh` boots it (spice;
  `./start.sh viewer` reattaches), `./serve.sh` serves the build and model to the guest at
  `http://10.0.2.2:8765/`. **`serve.sh` is stale**: it tars `../openramble-windows/dist` (that repo
  no longer exists; now `../openramble-pc/dist`) and the old int8 sherpa model folder. Fix it first.
- `docs/manual-run.md`: model import without download (`tools\asr-bench.exe import`, or a `model\`
  folder next to the exe), the opt-in diagnostic log, the hand-test checklist, the VM Right-Ctrl
  quirk. Windows verification is manual in the VM: never launch the GUI on the Linux desktop.

## Already on Windows for free (do not redo)

Shared code that Windows gets without work: spoken lists, Russian self-corrections, hedges /
Clean Verbatim, written forms, voice snippet *expansion* (`DictationCore`); voiced-frame input
gain (`LocalASR/InputGain.cs`); last-take paste shortcut and session takes in the tray (wired in
`App.xaml.cs`); microphone kind in the journal (`WasapiCapture.LookUpMicrophoneKind`, not checked on
hardware); speaker diarization itself (`AppState.Speakers.cs` builds `SpeakerDiarizer` on sherpa-onnx,
which already ships win-x64 natives); file import and meeting transcription logic
(`AppCore/App/RecordingImporter.cs`, `DictationCore/MeetingTranscriptionQueue.cs`); the
CLI's dictation-yield lock (`LocalASR/DictationPriority.cs` has a Windows branch).

## Decision before the UI work: WPF or Avalonia on Windows

The big missing pieces (Library ~2.5k lines, redesigned Settings, recording pill) exist only as
Avalonia code in `src/OpenRamble.App.Linux/Windows`, `Controls`, `Theme`. Two ways:
1. **Rewrite in WPF** (current direction). Keeps the working Win32 overlay (no-activate,
   click-through extended styles, UIA `Announce` for Narrator). Every window is written twice.
2. **Move the Avalonia UI into a shared project and host it on Windows**, reusing the Win32
   adapters from `src/OpenRamble.App/System` (hook, inserter, tray, events). Library/Settings come
   almost for free; the overlay would need Win32 styles through Avalonia's platform handle, and
   Avalonia has no UIA announce (same gap Linux has). Linux-only bits inside those windows must be
   cut out first: `RecordingPlayer` (pw-cat), `OwnWindowTextInserter` (XWayland workaround),
   `CommandLineToolInstaller`, `CursorEnvironment`.
Not decided here; ask the user. A middle way: keep the WPF overlay/tray, host only Library (and
maybe Settings) in Avalonia. Sizes below assume option 1.

## Backlog

### A. Engine

**A1. Build `ore.dll` for win-x64 — M.** Linux: `scripts/build-ore.sh` → `artifacts/native/linux-x64/libore.so`;
binding `src/LocalASR/OreAdapter.cs` (`LibraryImport("ore")`, so `ore.dll` on Windows); sources
`third_party/ore` (plain C11, has `_WIN32` paths for threads, mmap, CPU detection). Windows-specific:
`ore.h` has no export macros, so a DLL needs a `.def` file listing the `ore_*` functions in
`third_party/ore/include/ore.h` (or a wrapper with `__declspec(dllexport)`; do not edit the
vendored sources). Under MSVC the AVX2/AVX-512 function attributes are empty, so
`ore_kernels_avx2.c` alone gets `/arch:AVX2`, plus `/O2 /fp:precise` for all — exactly upstream's
`engine/CMakeLists.txt` and `core/ramble-engine/build.rs` (read-only checkout
`/home/hmepas/project/openrable-win/openramble`). MSVC needs a Windows box (the VM, Developer
PowerShell); an untested alternative is cross-compiling on the Linux host with mingw-w64 gcc
(non-MSVC attribute path, exports everything by default), not installed on the host today.
Output to `artifacts/native/win-x64/ore.dll` + licence notice. Verify: in the VM,
`tools\asr-bench.exe` (or a small test) loads the model, `ore_session_kernels` reports `avx2`/`avx512`,
and the FLEURS WER matches Linux on the same GGUF.

**A2. Compose Ultra on Windows — S/M (after A1).** Linux composition: `new LocalTranscriber(EngineByModelFiles.Shipping())`,
`ModelManifest = ModelManifest.BundledUltra()`, `PreviousModelManifest = ModelManifest.Bundled()`.
Windows today: `new LocalTranscriber(new SherpaOnnxAdapter())`, no manifests (v3 int4 ONNX).
Change both in `src/OpenRamble.App/App.xaml.cs`, and the `OperatingSystem.IsWindows()` branches in
`src/OpenRamble.Cli/CommandLineTool.cs` (`Manifests()`, `MakeEngine()`). Add a win-x64 counterpart
of `src/LocalASR/TranscribeCppNative.props` (it copies only `linux-x64/*.so*`) so `ore.dll` lands in
the publish, and import it from the WPF and AsrBench projects. Existing installs move v3→Ultra via
`ModelLineup` (needs the Settings upgrade row, D1). `EngineByModelFiles.Shipping()` only touches
transcribe.cpp under `OPENRAMBLE_ENGINE=tcpp`, so it needs no `transcribe.dll`.
Verify: fresh install downloads Ultra; a VM with v3 keeps dictating, offers Ultra, deletes v3 after
Ultra loads; `openramble --check-model` agrees.

**A3. transcribe.cpp on Windows — skip unless asked.** Only a comparison fallback on Linux.
`scripts/build-transcribe.sh` header documents the MSVC CMake invocation if it is ever wanted.

### B. Dictation UX (overlay and capture)

**B1. Live preview in the WPF panel — S.** Implement `ILivePreviewPresenting.SetLivePreview` on
`src/OpenRamble.App/Windows/OverlayWindow.xaml.cs`. Linux: `OverlayWindow.axaml.cs` (`SetLivePreview`,
`RenderPreview`, `TailThatFits` — two lines max, oldest words cut first). The text comes from
`OverlayModel.SetLivePreview` / `OverlayContent.LivePreview` (shared); preview is engine-agnostic
(pause-cut pieces, `StreamedSegmentRecognizer`), so it works on sherpa-onnx too. Never log it.
Verify: a >15 s take with pauses grows text in the panel; Settings toggle (D1) hides it.

**B2. Waiting words — M.** Implement `IWaitingWordsPresenting` (`AppPorts.cs`: `SetWaiting`,
`ShowOutcome`, `SetKeyDown`, `OnWaitingAction`, `OnWaitingLater`) on the WPF overlay; wire
`OnWaitingCopy = state.CopyWaitingWords` as Linux does. Linux: `OverlayWindow.axaml(.cs)` (Copy /
Later buttons, Escape = Later), core `AppState.Waiting.cs`, `Presentation/WaitingWords.cs`. Today a
failed paste on Windows is only a notice. The panel must become clickable while words wait but stay
non-activating otherwise — the Win32 part. Verify: dictate into a target that changes/closes
mid-recognition → words wait; key tap pastes, Later moves them to History.

**B3. Hands-free indicator — S.** Linux `App.axaml.cs` forwards `AppState.IsHandsFreeActive` to
`panel.SetHandsFree`; WPF has no counterpart. Verify: double-tap → panel shows hands-free state.

**B4. Microphone change without relaunch — S (bug).** `AppState.InputDeviceUid` setter calls
`(capture as IPreferredInputDevice)?.PreferredDeviceId = ...`; `WasapiCapture` has a
`PreferredDeviceId` property but does not declare `IPreferredInputDevice`, so the change is ignored
until restart. Add the interface (WindowsAudio already references AppCore). Verify: switch mic in
Settings, next take records from it (diagnostic log `device_preferred`).

**B5. Glass panel restyle — S/M, optional.** Linux commit `31d910e` ("Restyle the dictation panel
and recording pill as glass"); tokens in `App.Linux/Theme/Tokens.axaml`, `Controls/ThemeTokens.cs`.

### C. Library and meetings

**C1. Meeting audio sources: microphone + WASAPI loopback — L.** `src/OpenRamble.WindowsAudio/WindowsMeetingSources.cs`
returns `null` for system audio, and there is no microphone `IMeetingAudioSource` either, so Windows
cannot record at all (`AppState.CanRecord` is false without `MakeMeetingCapture`). Contract:
`DictationCore/Audio/MeetingAudioSource.cs` (`Start(onBlock, onFailure)`, `Stop`, `DeviceName`,
failures `Unavailable/StartFailed/ConfigurationChanged/ConversionFailed`). Linux:
`OpenRamble.LinuxAudio/PipeWireMeetingSource.cs` (mic + default sink monitor). Windows: NAudio
`WasapiCapture` for the chosen mic, `WasapiLoopbackCapture` on the default render endpoint
(loopback delivers nothing during silence — feed silence/keep the clock moving; handle default
device change as `ConfigurationChanged`), convert to 16 kHz mono float. Then wire
`MakeMeetingCapture = MeetingCaptures.FromSources(...)`, `SupportsSystemAudio = true`.
Verify: a meeting with a YouTube video + speaking gives two channels in the Library transcript.

**C2. Platform services for the Library — M.** Linux-side implementations and the Windows choice:
- `IRecordingTrasher`: Linux `GioTrasher` (`AppCore/Storage/MeetingStore.cs`) → Recycle Bin via
  `SHFileOperation`/`IFileOperation` (or `Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory`
  with `SendToRecycleBin`).
- `IRecordingAudioCompressor` and `MeetingAudioExporter` use `ffmpeg`; non-WAV import/CLI decoding
  (`LocalASR/AudioFileStream.cs`) too. **Bug on Windows:** `DictationCore/ExecutablePath.Find("ffmpeg")`
  only tries the bare name, never `ffmpeg.exe`/`PATHEXT`, so these are always unavailable there. Fix
  that first; Media Foundation (NAudio `MediaFoundationReader`/`MediaFoundationEncoder`, AAC) is
  the no-dependency alternative — decide with the user.
- Playback: Linux `App.Linux/System/RecordingPlayer.cs` (pw-cat, seek, mixes stereo meeting files
  to mono, position by clock) → NAudio `WaveOutEvent` + a seekable reader; WPF already has
  `System/WavPlayback.cs` for History.
Verify: delete → Recycle Bin; finished recording compacts to `audio.m4a`; export audio; play/seek.

**C3. Library window — L.** Linux: `App.Linux/Windows/LibraryWindow.axaml(.cs)` and `Windows/Library/*`
(`RecordingDetailView` with transcript, speakers, rename, export, Copy for Agent; `DictationDetailView`;
`LibraryRows`; `PeakWaveform`; `RecordingExport`). Shared models: `Presentation/LibraryIndex.cs`,
`LibraryRecording.cs`, `RecordingsPresentation.cs`, `RecordingsPlaceholder.cs`, `RecordingTime.cs`,
`RecordingWaveformLayout.cs`, `TitleRenameSession.cs`, `TranscriptFollowState.cs`; AppState APIs in
`AppState.Library.cs`, `AppState.Export.cs`, `AppState.Speakers.cs`, `AppState.History.cs`. On Linux the
Library replaced Settings' history pane (commit `05fb35a`); do the same in WPF (Settings ▸ Dictation
History list moves to the Library). File import = `state.ImportFiles` + drag-and-drop. Add a
"Library…" tray row (`MenuRow.Library`, pass `hasLibrary: true` to `MenuSections.Sections`).
Verify: list, open, play, rename, import a WAV, Copy for Agent copies Markdown, trash.

**C4. Recording controls — M (after C1).** Tray rows: pass `RecordingState`, `CanRecord`,
`SupportsSystemAudio` to `MenuSections.Sections` and map `RecordingLine/StartRecording/StartVoiceNote/
Pause/Resume/StopRecording` (Linux `App.axaml.cs` `Row`, `RecordingTitle`); tray badge for recording
and degraded capture (`TrayStatus.Activity/Badge` with recording args). Recording shortcut: a second
`WindowsShortcutMonitor(hotkeys.Hook)` as `RecordingShortcutMonitor`, default Ctrl+Win+R (`0x52`,
upstream's Control-Command-R). Recording pill: Linux `Windows/RecordingHudWindow.axaml(.cs)` +
`Presentation/RecordingHud.cs`; the dictation panel steps past it (`panel.EdgeReserve`,
`hud.EdgeChanged`). Quit while recording: `StopRecordingBeforeQuit()` in `OnExit` as Linux `ShutDown`.
Verify: start/pause/stop from tray and shortcut; quit mid-recording keeps the recording.

**C5. Speaker identification UI — S (after C3).** Settings toggle `state.IdentifiesSpeakers` + model
row (`ModelStatus.Speakers`, `InstallSpeakerModel`/`CancelSpeakerModelInstall`) — Linux
`SettingsWindow.axaml.cs` `RenderSpeakers`; Library "Identify Speakers" + rename speaker
(`IdentifySpeakers`, `RenameSpeaker`). Voiceprints are in progress on Linux; mirror when they land.
Verify: two-voice recording → speakers labelled, renamed names persist.

### D. Settings

**D1. Missing rows — S each.** Compare `App.Linux/Windows/SettingsWindow.axaml` with
`App/Windows/SettingsWindow.xaml`. Missing on Windows: "Show live preview while dictating"
(`ShowsLivePreview`); "Start or stop recording" shortcut (C4); speaker identification (C5);
command-line tool install/remove (E1); Speech model **upgrade row** (`ModelStatus.Upgrade`,
`UpgradeRow` in Linux `RenderModel`, needed by A2). Linux tests: `OpenRamble.App.Linux.UiTests/SettingsWindowTests.cs`.

**D2. Voice snippets editor — S/M.** Linux Dictionary page: snippets grid + Add/Remove
(`AddSnippet`, `RemoveSnippets`, `Snippets`, `AreSnippetsEditable`, `SnippetsProblem` in AppState).
Import/export already carries snippets (`ExportedDictionary` → `DictionaryTransfer.Export(Replacements, Snippets)`);
update the WPF button captions ("phrases and snippets"). Verify: add trigger, dictate it, expansion lands.

**D3. Redesign parity — M, optional.** Linux pages General/Setup/Dictionary/About built from
`Controls/BlockSection.cs`, `SetupRow.cs`, `KeyCap.cs`, `LucideIcon.cs`, `StateGlyph.cs`; the Linux onboarding
uses them too. Cosmetic; do it with or after the WPF/Avalonia decision.

### E. CLI

**E1. `openramble.exe` on Windows — M.** Linux: the app executable is the tool
(`App.Linux/Program.cs` hands non-app arguments to `OpenRamble.Cli.CommandLineTool.Run`), and
`System/CommandLineToolInstaller.cs` links it into `~/.local/bin`. On Windows the app is a `WinExe`
(no console), so add a small console project (`openramble.exe`, references `OpenRamble.Cli`) and
publish it beside the app; Settings installs it by adding the app folder to the user PATH
(`HKCU\Environment`, broadcast `WM_SETTINGCHANGE`) and removes only its own entry. Check Ctrl-C
(`CommandLineTool` uses `PosixSignalRegistration`), `meetings list|get` against
`%LOCALAPPDATA%\OpenRambleData`, `--diarize`, and non-WAV input (needs the C2 ffmpeg fix).
Verify: `openramble clip.wav`, `--format srt`, `openramble meetings get latest`, while app dictates.

### F. Packaging and docs

**F1. Natives in the Windows build — S.** `scripts/build-win.sh` must stage `ore.dll` (A1) and fail
if the publish lacks it, as `scripts/build-linux.sh` does for `libore.so`; add the ore licence
notice. sherpa-onnx stays for the v3 transition and diarization.

**F2. Bundled model — S/M.** The installer ships the v3 int4 ONNX in `model\` (`de37ef9`,
`BundledModelDirectory` in `App.xaml.cs`). Switch to the Ultra GGUF, and check that the bundled-folder
install path (`LocalASR/ModelInstallLayout.cs`, `ModelStore`) accepts a GGUF — Linux sets no
`BundledModelDirectory`, so this path is untested for Ultra. Update `serve.sh`'s model tarball.

**F3. Docs — S.** When items land, update `README.md` (engine sentence), `docs/differences-from-macos.md`
("ore on Linux, sherpa-onnx on Windows", live preview "Linux only"), `docs/manual-run.md` (model,
checklist, "Known gaps"), and trim this file.

## Not gaps (Linux-only by nature)

Control socket and `ctl` verb (`LinuxInput/ControlSocket*` — compositor keybinds; the Windows hook
needs none), evdev/keyd/`input` group, `wtype`/`wl-copy` insertion and paste read receipts,
`OwnWindowTextInserter` (XWayland), `CursorEnvironment`, `GioTrasher` itself, XDG autostart.
`IFocusedFieldReading` is `null` on both hosts (edit learning is inert everywhere).

## Suggested order

1. Fix `vm/serve.sh`; B4 and the `ExecutablePath` `.exe` bug (tiny, unblock testing).
2. B1 live preview + D1 live-preview toggle + B3 hands-free (quick visible wins, no new natives).
3. D2 snippets editor.
4. A1 `ore.dll` → A2 Ultra composition + D1 upgrade row → F1 → F2 (engine parity with Linux).
5. Decide WPF vs Avalonia for the remaining UI.
6. C2 platform services → C3 Library (replaces Settings history) → C5 speakers UI.
7. C1 mic + WASAPI loopback sources → C4 recording controls, pill, shortcut.
8. B2 waiting words.
9. E1 CLI console host + PATH install.
10. B5/D3 visual parity, F3 docs.
