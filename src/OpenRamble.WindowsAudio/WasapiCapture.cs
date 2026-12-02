using System.Diagnostics;
using DictationCore;
using DictationCore.Audio;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using OpenRamble.AppCore;
using OpenRamble.AppCore.Audio;

namespace OpenRamble.WindowsAudio;

/// <summary>
/// Record from the default microphone to a 16 kHz mono file.
///
/// This is the driver half of <c>DictationAudio/MicrophoneCapture.swift</c> - the half that
/// needed AVFoundation there and needs WASAPI here. Everything the driver does not need a
/// microphone for was already ported into <c>DictationCore.Audio</c> and is reused rather than
/// rewritten: the frame queue that guarantees ordering, the in-memory recognition cap, and the
/// conversion policy that decides whether a resampler is needed at all.
///
/// <para>
/// The promises this type has to keep come from <see cref="IAudioCapturing"/>, and each one
/// exists because breaking it costs a word:
/// </para>
/// <list type="bullet">
/// <item><description><see cref="StartRecording"/> brings the engine up synchronously. Any delay
/// here cuts off the first word.</description></item>
/// <item><description><see cref="WaitForFirstFrame"/> waits for real audio, not for the engine.
/// Between the two lies about a tenth of a second, and a person who starts speaking at the signal
/// loses their first word in it.</description></item>
/// <item><description>The WAV on disk is the durable copy and is finished before
/// <see cref="StopRecording"/> returns. <see cref="TakeBufferedSamples"/> is an optimisation on
/// top of it, never a replacement: past the cap it returns <c>null</c> and recognition reads the
/// file.</description></item>
/// <item><description><b>The stop returns.</b> Whatever the audio stack does - a driver that
/// stops answering, a virtual device that never releases its thread - the take is closed and the
/// session goes on. See <see cref="StopRecording"/>.</description></item>
/// </list>
/// </summary>
/// <remarks>
/// <para>
/// <b>Resampling.</b> <c>WdlResamplingSampleProvider</c>, not <c>MediaFoundationResampler</c>.
/// Media Foundation is a COM subsystem that has to be started per process and per thread, is
/// absent on N/KN editions of Windows until the Media Feature Pack is installed, and answers a
/// missing codec with an <c>HRESULT</c> in the middle of a dictation. The WDL resampler is
/// managed, deterministic, has no install-time dependency, and its quality is far beyond what a
/// 16 kHz speech model can tell apart. A dictation product cannot afford an audio path that works
/// on most Windows installs.
/// </para>
/// <para>
/// <b>One session at a time, and each one on its own.</b> Everything a recording owns lives in a
/// <see cref="Session"/> that its own device's callbacks close over. A device whose thread will
/// not die is therefore harmless: it keeps handing frames to a session that is finished and
/// refuses them, instead of to whichever recording started next.
/// </para>
/// </remarks>
public sealed class WasapiCapture : IMicrophoneDevice
{
    /// <summary>What recognition waits for. Fixed by the model, not by the device.</summary>
    private static readonly AudioStreamFormat RecordingFormat = new(16_000, 1);

    /// <summary>
    /// The in-memory cap, in samples: ten minutes of 16 kHz mono float. Past it the WAV stays
    /// complete and recognition falls back to reading it.
    /// </summary>
    private const int MaximumBufferedSamples = 16_000 * 60 * 10;

    private readonly Lock gate = new();
    private readonly string takesDirectory;

    /// <summary>The recording that is accepting frames, if one is.</summary>
    private Session? current;

    /// <summary>Where finished pieces of a running take go, if anyone asked for them.</summary>
    private Action<float[]>? segmentSink;

    /// <summary>
    /// The take reached its in-memory cap with no disk copy to carry it on.
    /// </summary>
    /// <remarks>
    /// A healthy WAV lets a dictation outlive the cap: the in-memory copy is given up and
    /// recognition reads the file, so this is never raised for it. Only when the file could not
    /// be written is the take closed at the cap - the complete bounded prefix stays in memory -
    /// and the listener is expected to finish the dictation through the ordinary path, which is
    /// what <c>DictationController.StopAtCaptureMemoryLimit</c> does. Without a listener the
    /// take is reported as failed instead. Raised once per take, from the frame queue's own
    /// thread, with the take's session - and with the take's lock held, so a stop cannot begin
    /// under it: a listener may start the stop, but must not wait on another thread for it.
    /// </remarks>
    public Action<int>? OnMemoryLimitReached { get; set; }

    /// <summary>
    /// The most recent recording, live or just finished.
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="current"/> because the session reads two things <i>after</i> the
    /// stop: the buffered samples it will recognize, and the startup latency it will report. The
    /// stop has to clear <see cref="current"/> at once - so the next dictation can start while
    /// this one is still finishing - and those two reads must not come back empty because of it.
    /// </remarks>
    private Session? latest;

    /// <param name="takesDirectory">
    /// Where the take is written. The file lives exactly until the end of recognition - a
    /// person's voice has no business staying on disk.
    /// </param>
    /// <param name="preferredDeviceId">The microphone to open, see <see cref="PreferredDeviceId"/>.</param>
    public WasapiCapture(string takesDirectory, string? preferredDeviceId = null)
    {
        this.takesDirectory = takesDirectory;
        this.preferredDeviceId = preferredDeviceId;
    }

    private string? preferredDeviceId;

    /// <summary>
    /// The endpoint ID of the microphone to record through, or <c>null</c> for whatever the
    /// system calls default.
    /// </summary>
    /// <remarks>
    /// Read when a recording starts, not when the capture is built, so a microphone chosen in
    /// Settings is the one the very next dictation opens. A device that is not there any more -
    /// unplugged, disabled, or an ID from another machine's settings file - falls back to the
    /// default input rather than failing the dictation: the words matter more than the choice,
    /// and the notice that says which microphone is actually in use is the settings screen's
    /// (<see cref="AudioInputDevicePolicy.Notice"/>), computed from the same list this reads.
    /// </remarks>
    public string? PreferredDeviceId
    {
        get { lock (gate) { return preferredDeviceId; } }
        set { lock (gate) { preferredDeviceId = value; } }
    }

    /// <summary>
    /// Raised for every pull from the device with its peak level in 0…1, for the waveform.
    /// </summary>
    /// <remarks>
    /// A number, never samples. The overlay draws the shape of the signal and must not be handed
    /// anything from which speech could be reconstructed.
    /// </remarks>
    public Action<float>? OnInputLevel { get; set; }

    /// <summary>The stream died mid-dictation. Never silent: the session ends and says why.</summary>
    public Action<int, AudioCaptureError>? Failed { get; set; }

    /// <summary>
    /// What the latest session handed to the recorder: frames and samples, counts only.
    /// </summary>
    /// <remarks>
    /// The one number that tells "the microphone is delivering nothing" apart from "the microphone
    /// is delivering silence", and the bench tool's whole answer to "is the device alive". Never
    /// the samples themselves.
    /// </remarks>
    public (long Frames, long Samples) DeliveredCounts
    {
        get
        {
            Session? session;
            lock (gate) { session = latest; }
            return session is null ? (0, 0) : (session.Frames, session.Samples);
        }
    }

    public Task<string> StartRecording()
    {
        Action<float[]>? sink;
        lock (gate) { sink = segmentSink; }

        return Start(DiagnosticLog.Session, sink, supersedeOlder: false);
    }

    /// <summary>
    /// Start <paramref name="session"/>'s take. A recording still held by an older session is
    /// reclaimed rather than refused.
    /// </summary>
    /// <remarks>
    /// Sessions only ever begin after the previous one has ended, so an older session that still
    /// holds the microphone is a start nobody is waiting for any more - typically one whose
    /// watchdog gave up on it while the device was still coming up. Refusing the new take with
    /// "already recording" would make the person's immediate retry fail for a recording they had
    /// already been told was over.
    /// </remarks>
    public Task<string> StartRecording(int session, Action<float[]>? segmentSink) =>
        Start(session, segmentSink, supersedeOlder: true);

    private async Task<string> Start(int number, Action<float[]>? sink, bool supersedeOlder)
    {
        Session session;
        Session? superseded = null;
        bool supersededDeviceStarted = false;
        try
        {
            lock (gate)
            {
                if (current is { } active)
                {
                    if (!supersedeOlder || active.Number >= number)
                    {
                        throw new AudioCaptureError.EngineUnavailable("already recording");
                    }

                    superseded = active;
                    supersededDeviceStarted = active.DeviceStarted;
                    current = null;
                }

                try
                {
                    session = BuildSession(number, sink);
                }
                catch (Exception error)
                {
                    // Everything between "which microphone" and "start it" - the activation of
                    // the audio client, its mix format, the take file, the resampler. The
                    // activation is where Windows says no (E_ACCESSDENIED for a privacy switch, a
                    // device error for a driver), and without this line that answer never reached
                    // the log.
                    DiagnosticLog.EmitException(
                        "capture.start",
                        error,
                        ("session", number),
                        ("ok", false),
                        ("stage", "build"),
                        ("hresult", $"0x{error.HResult:X8}"));
                    if (error is AudioCaptureError) { throw; }
                    throw new AudioCaptureError.EngineUnavailable(error.Message);
                }

                current = session;
                latest = session;
            }
        }
        finally
        {
            // Whether or not this start gets as far as a take of its own: the older session is
            // no longer the current one from the line that detached it, so no stop and no abort
            // can reach it any more. A build that failed after that line - an endpoint Windows
            // refused, a WAV that cannot be opened - would otherwise leave its microphone open
            // and its file growing for the life of the process.
            if (superseded is not null)
            {
                DiagnosticLog.Emit("capture.superseded", ("session", superseded.Number), ("by", number));
                _ = Abort(superseded, supersededDeviceStarted);
            }
        }

        bool stillCurrent;
        try
        {
            session.Device.StartRecording();
            lock (gate)
            {
                session.DeviceStarted = true;
                stillCurrent = ReferenceEquals(current, session);
            }
        }
        catch (Exception error)
        {
            lock (gate)
            {
                if (ReferenceEquals(current, session)) { current = null; }
            }

            session.Close();
            session.Take.Abort();
            _ = ReleaseDevice(session);
            // The full exception, not just its type: a WASAPI refusal says everything useful in
            // its HRESULT message, and this line is the only place it survives.
            DiagnosticLog.EmitException(
                "capture.start",
                error,
                ("session", session.Number),
                ("ok", false),
                ("stage", "start"),
                ("hresult", $"0x{error.HResult:X8}"));
            throw new AudioCaptureError.EngineUnavailable(error.Message);
        }

        if (!stillCurrent)
        {
            // A newer take reclaimed the microphone, or an abort dropped this one, while this
            // device was starting. Nobody is waiting for it; it is stopped here, where its device
            // is known to be up.
            await Abort(session, deviceStarted: true).ConfigureAwait(false);
            throw new AudioCaptureError.NotRecording();
        }

        LookUpMicrophoneKind(session);
        DiagnosticLog.Emit(
            "capture.start",
            ("session", session.Number),
            ("ok", true),
            ("device_rate", session.DeviceFormat.SampleRate),
            ("device_channels", session.DeviceFormat.Channels),
            ("device_preferred", session.IsPreferredDevice),
            ("resampled", session.IsResampled));
        return session.Take.FilePath;
    }

    public Task<bool> WaitForFirstFrame()
    {
        lock (gate)
        {
            return current?.FirstFrame.Task ?? Task.FromResult(false);
        }
    }

    /// <summary>
    /// Close the take and give it to the session, within a bounded amount of time.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Nothing here waits on the audio stack to behave.</b> The order is deliberate and each
    /// step is the reason the next one cannot hang:
    /// </para>
    /// <list type="number">
    /// <item><description>The session stops being the current one, so the next dictation is free
    /// to start whatever this one turns out to be waiting for.</description></item>
    /// <item><description>The device is asked to stop. NAudio only flips a flag here; its
    /// blocking half is <c>Dispose</c>, which comes last and on another thread.</description></item>
    /// <item><description>One last pull, then the session is closed to frames - a capture thread
    /// that has not noticed the stop hands its bytes to a session that refuses them.</description></item>
    /// <item><description>The frame queue is completed immediately and waited on for
    /// <see cref="CaptureStopBudget.Drain"/> - long enough for the last word, not long enough to
    /// matter.</description></item>
    /// <item><description>The WAV is closed. From this line the dictation is safe on disk.</description></item>
    /// <item><description>The device is released on a worker with its own budget. NAudio's
    /// <c>Dispose</c> joins the capture thread with no timeout, and on a virtual audio path that
    /// thread may never return; the worker is abandoned to it and the process outlives it.</description></item>
    /// </list>
    /// </remarks>
    public Task<(string Url, TimeSpan Duration)> StopRecording()
    {
        Session session;
        lock (gate)
        {
            session = current ?? throw new AudioCaptureError.NotRecording();
            current = null;
        }

        return Stop(session);
    }

    public Task<(string Url, TimeSpan Duration)> StopRecording(int session)
    {
        Session stopping;
        lock (gate)
        {
            if (current is not { } active || active.Number != session)
            {
                throw new AudioCaptureError.NotRecording();
            }

            stopping = active;
            current = null;
        }

        return Stop(stopping);
    }

    private async Task<(string Url, TimeSpan Duration)> Stop(Session session)
    {
        long began = Stopwatch.GetTimestamp();
        DiagnosticLog.Emit("capture.stop.begin", ("session", session.Number));

        session.Take.BeginStopping();
        StopDevice(session);
        session.PullOnce(out _, out _);
        session.Close();

        // A drain that overruns its budget is abandoned by the take itself, which refuses
        // whatever it still delivers - see RecordingTake.Stop.
        RecordingTake.Stopped stopped;
        bool released;
        try
        {
            stopped = await session.Take.Stop(CaptureStopBudget.Drain).ConfigureAwait(false);
        }
        finally
        {
            // Whatever the take's close says - a broken queue, a file that has nothing behind it -
            // is the stop's to report, and the device is not its to keep: a stop that threw here
            // used to leave the microphone open, its callbacks attached, for nobody.
            released = await ReleaseDevice(session).ConfigureAwait(false);
        }

        bool drained = stopped.Drained;
        if (!drained)
        {
            DiagnosticLog.Emit(
                "capture.stop.drain-abandoned",
                ("session", session.Number),
                ("budget_ms", CaptureStopBudget.Drain));
        }

        TimeSpan duration = stopped.Duration;
        string path = stopped.Path;

        (string peakDbfs, string rmsDbfs) = session.LevelsDbfs;
        DiagnosticLog.Emit(
            "capture.stop.end",
            ("session", session.Number),
            ("frames", session.Frames),
            ("samples", session.Samples),
            ("peak_dbfs", peakDbfs),
            ("rms_dbfs", rmsDbfs),
            ("audio_ms", duration),
            ("ms", Stopwatch.GetElapsedTime(began)),
            ("drained", drained),
            ("storage", stopped.Storage),
            ("device_released", released));
        return (path, duration);
    }

    public Task<float[]?> TakeBufferedSamples()
    {
        Session? session;
        lock (gate) { session = latest; }

        return Task.FromResult(session?.Take.TakeSamples());
    }

    public Task<float[]?> TakeBufferedSamples(int session) =>
        Task.FromResult(Latest(session)?.Take.TakeSamples());

    public async Task AbortRecording()
    {
        Session? session;
        bool deviceStarted;
        lock (gate)
        {
            session = current;
            deviceStarted = session?.DeviceStarted ?? false;
            current = null;
        }

        if (session is null) { return; }

        await Abort(session, deviceStarted).ConfigureAwait(false);
    }

    public async Task AbortRecording(int session)
    {
        Session? aborted;
        bool deviceStarted;
        lock (gate)
        {
            aborted = current?.Number == session ? current : null;
            deviceStarted = aborted?.DeviceStarted ?? false;
            if (aborted is not null) { current = null; }
        }

        if (aborted is null) { return; }

        await Abort(aborted, deviceStarted).ConfigureAwait(false);
    }

    /// <summary>
    /// Drop the take, and let go of its device if the device is this call's to let go of.
    /// </summary>
    /// <param name="session">The session, already detached from <see cref="current"/>.</param>
    /// <param name="deviceStarted">
    /// <see cref="Session.DeviceStarted"/>, read under the gate in the same block that detached
    /// the session.
    /// </param>
    /// <remarks>
    /// A device still inside its own start must not be stopped or disposed under it: a dispose
    /// joins a capture thread the start may not have finished creating, and NAudio's start is not
    /// written to be raced by its own stop. That start finds itself no longer current when it
    /// returns and releases the device itself (see <see cref="Start"/>); only the take is dropped
    /// here. The flag and the detach are decided under the same gate as the start's own "started,
    /// and still current?", so exactly one of the two lets the device go - whichever came second
    /// leaves it to the other. The same rule covers an abort and a newer take reclaiming the
    /// microphone.
    /// </remarks>
    private async Task Abort(Session session, bool deviceStarted)
    {
        DiagnosticLog.Emit("capture.abort", ("session", session.Number), ("frames", session.Frames));
        session.Take.BeginStopping();
        if (deviceStarted) { StopDevice(session); }
        session.Close();
        session.Take.Abort();
        if (deviceStarted) { _ = await ReleaseDevice(session).ConfigureAwait(false); }
    }

    public Task<TimeSpan?> StartupLatency()
    {
        Session? session;
        lock (gate) { session = latest; }

        return Task.FromResult(session?.StartupLatency);
    }

    public Task<TimeSpan?> StartupLatency(int session) => Task.FromResult(Latest(session)?.StartupLatency);

    public Task<TakeMicrophone?> Microphone()
    {
        Session? session;
        lock (gate) { session = latest; }

        return Task.FromResult(session?.Microphone);
    }

    public Task<TakeMicrophone?> Microphone(int session) => Task.FromResult(Latest(session)?.Microphone);

    /// <summary>
    /// <c>DEVPKEY_Device_EnumeratorName</c>: <c>USB</c>, <c>BTHENUM</c>, <c>HDAUDIO</c>…
    /// </summary>
    private static readonly PropertyKey EnumeratorName = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 24);

    /// <summary>
    /// The endpoint's device instance ID, <c>{1}.USB\VID_…</c> - undocumented, read only when
    /// the enumerator name is not there.
    /// </summary>
    private static readonly PropertyKey InstanceId = new(new Guid("b3f8fa53-0004-438e-9003-51a46e139bfc"), 2);

    /// <summary>
    /// Ask the endpoint how its device is attached, off the start's path.
    /// </summary>
    /// <remarks>
    /// After the device is up, on a worker of its own, so a slow property store can never stand
    /// between the key press and the first word. A failure is <c>other</c>; a lookup still running
    /// at the stop leaves the take's microphone unknown, and nothing waits for it.
    /// </remarks>
    private static void LookUpMicrophoneKind(Session session)
    {
        string endpointId = session.EndpointId;
        session.KindLookup = Task.Run(() =>
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                using MMDevice endpoint = enumerator.GetDevice(endpointId);
                PropertyStore properties = endpoint.Properties;
                foreach (PropertyKey key in (PropertyKey[])[EnumeratorName, InstanceId])
                {
                    if (properties.Contains(key)
                        && properties[key].Value is string value
                        && MicrophoneKinds.FromWindowsDevice(value) is var kind and not MicrophoneKind.Other)
                    {
                        return kind;
                    }
                }
            }
            catch (Exception error)
            {
                DiagnosticLog.Emit("capture.microphone", ("session", session.Number), ("ok", false), ("error", error.GetType().Name));
            }

            return MicrophoneKind.Other;
        });
    }

    /// <summary>The latest recording, if it is <paramref name="session"/>'s.</summary>
    private Session? Latest(int session)
    {
        lock (gate) { return latest?.Number == session ? latest : null; }
    }

    public void Dispose() => AbortRecording().GetAwaiter().GetResult();

    /// <summary>
    /// Assemble one recording: device, take, queue and the provider chain between them.
    /// </summary>
    /// <remarks>
    /// The gate must be held: the session becomes the current one the moment this returns, and
    /// two of these built at once would be two microphones open.
    /// </remarks>
    private Session BuildSession(int number, Action<float[]>? sink)
    {
        MMDevice endpoint;
        bool preferred = false;
        bool fellBack = false;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            MMDevice? chosen = null;
            if (preferredDeviceId is { Length: > 0 } wanted)
            {
                // Asked for by ID and taken only if it can record right now. Anything else -
                // an ID Windows does not know, a device that is unplugged or disabled - is the
                // fallback below, never a failed dictation.
                try
                {
                    MMDevice candidate = enumerator.GetDevice(wanted);
                    if (candidate.State == DeviceState.Active && candidate.DataFlow == DataFlow.Capture)
                    {
                        chosen = candidate;
                    }
                    else
                    {
                        candidate.Dispose();
                    }
                }
                catch (Exception)
                {
                    chosen = null;
                }

                preferred = chosen is not null;
                fellBack = chosen is null;
            }

            endpoint = chosen ?? enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
        }
        catch (Exception error)
        {
            // No microphone, or the audio service is down. Both are "the engine is not
            // available", and neither may be reported as an empty recording.
            throw new AudioCaptureError.EngineUnavailable(error.Message);
        }

        if (fellBack)
        {
            // The one line that explains a transcript from the wrong microphone. The ID and
            // the name stay out of the log; the fact is what matters.
            DiagnosticLog.Emit("capture.device.fallback", ("session", number));
        }

        var device = new NAudio.CoreAudioApi.WasapiCapture(endpoint)
        {
            // Shared mode: exclusive mode would take the microphone away from every other
            // application, and a dictation tool is not entitled to that.
            ShareMode = AudioClientShareMode.Shared,
        };

        WaveFormat deviceFormat = device.WaveFormat;
        var source = new AudioStreamFormat(deviceFormat.SampleRate, deviceFormat.Channels);

        Directory.CreateDirectory(takesDirectory);
        string path = Path.Combine(takesDirectory, $"take-{Guid.NewGuid():N}.wav");
        var writer = new WAVWriter(path, (int)RecordingFormat.SampleRate, RecordingFormat.Channels);
        writer.Open();
        Session? owner = null;
        var take = new RecordingTake(
            writer,
            MaximumBufferedSamples,
            sink,
            happened => OnTakeEvent(owner!, happened),
            (int)RecordingFormat.SampleRate);

        // The audio thread hands bytes over and returns; one task in a row works the queue
        // through, and that is the ordering guarantee. Writing each frame from the callback
        // would mix the recording with itself, and closing the file without draining would
        // lose the last word - the one the person releases the key on.
        var buffer = new BufferedWaveProvider(deviceFormat)
        {
            DiscardOnBufferOverflow = false,
            BufferDuration = TimeSpan.FromSeconds(5),

            // The one line this whole file turns on. NAudio's default is `true`, which answers a
            // read of an empty buffer with the full count of zeroes - so a pull loop that stops
            // when it is given less than it asked for never stops. It manufactured silence at
            // processor speed, filled the frame queue with it, and the stop that had to drain
            // that queue outlived the session's deadline: "the microphone didn't stop when the
            // key was released". See CaptureDrainPolicy.
            ReadFully = false,
        };

        var session = new Session(
            // The dictation the take belongs to, not a counter of our own: every event of that
            // session - the recognition and the insertion included - is written against it. A
            // second counter here would agree with that one until the first session that ends
            // before it records, and disagree with it silently for the rest of the run.
            number,
            device,
            take,
            buffer,
            BuildPipeline(buffer, source),
            source,
            preferred,
            EndpointIdOf(endpoint));

        owner = session;
        session.OnData = (_, args) => OnDataAvailable(session, args);
        session.OnStopped = (_, args) => OnRecordingStopped(session, args);
        device.DataAvailable += session.OnData;
        device.RecordingStopped += session.OnStopped;
        return session;
    }


    /// <summary>The endpoint's ID for the background kind lookup; empty when it will not say.</summary>
    private static string EndpointIdOf(MMDevice endpoint)
    {
        try
        {
            return endpoint.ID;
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// What the take said about itself while it was recording. Never raised once a stop has
    /// taken it over, so nothing here can reach a take that started later.
    /// </summary>
    private void OnTakeEvent(Session session, RecordingTake.Event happened)
    {
        switch (happened)
        {
            case RecordingTake.Event.DiskFailed:
                DiagnosticLog.Emit("capture.disk-failed", ("session", session.Number));
                return;
            case RecordingTake.Event.MemoryLimitReached:
                session.Close();
                if (OnMemoryLimitReached is { } limitReached)
                {
                    DiagnosticLog.Emit("capture.memory-limit", ("session", session.Number), ("samples", session.Samples));
                    limitReached(session.Number);
                    return;
                }

                ReportFailure(session, new AudioCaptureError.DiskFull());
                return;
            case RecordingTake.Event.NothingKept:
                // The file failed after memory had already been given up: neither copy holds the
                // take any more, and the person has to hear it now rather than at the release.
                DiagnosticLog.Emit("capture.disk-failed", ("session", session.Number));
                session.Close();
                ReportFailure(session, new AudioCaptureError.DiskFull());
                return;
        }
    }

    public Task SetSegmentSink(Action<float[]>? sink)
    {
        lock (gate)
        {
            segmentSink = sink;
            current?.Take.SetSegmentSink(sink);
        }

        return Task.CompletedTask;
    }

    public Task<int> ConsumedSampleCount()
    {
        Session? session;
        lock (gate) { session = latest; }

        return Task.FromResult(session?.Take.ConsumedSampleCount() ?? 0);
    }

    /// <summary>
    /// Device format in, 16 kHz mono float out.
    /// </summary>
    /// <remarks>
    /// The fork is <see cref="MicrophoneCaptureFormat.Converter"/>'s: a resampler exists only when
    /// one is genuinely needed, and a conversion that cannot be performed throws rather than
    /// dropping frames. A frame quietly dropped here is a word missing from the recording with
    /// nothing to show for it.
    /// </remarks>
    private static ISampleProvider BuildPipeline(BufferedWaveProvider buffer, AudioStreamFormat source)
    {
        ISampleProvider samples = buffer.ToSampleProvider();
        if (source.Channels > 1)
        {
            // Averaged, not picked: taking one channel of a stereo microphone throws away half
            // the voice, and on some laptops that half is the one facing the person.
            samples = new AverageToMonoSampleProvider(samples);
        }

        IAudioSampleConverter? converter = MicrophoneCaptureFormat.Converter(
            source,
            RecordingFormat,
            (_, target) => new WdlConverter(samples, (int)target.SampleRate));

        return converter is WdlConverter wdl ? wdl.Provider : samples;
    }

    /// <summary>
    /// Any number of channels down to one, by averaging them.
    /// </summary>
    /// <remarks>
    /// Not NAudio's <c>StereoToMonoSampleProvider</c>: that one insists on exactly two channels,
    /// and a laptop's microphone array reports four in its shared-mode mix format. The first
    /// machine outside the VM answered every dictation with "Source must be stereo" - the whole
    /// product dead on a common laptop, for a check that only ever needed to be a division.
    /// </remarks>
    private sealed class AverageToMonoSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider source;
        private readonly int channels;
        private float[] interleaved = [];

        public AverageToMonoSampleProvider(ISampleProvider source)
        {
            this.source = source;
            channels = source.WaveFormat.Channels;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            int wanted = count * channels;
            if (interleaved.Length < wanted) { interleaved = new float[wanted]; }

            int read = source.Read(interleaved, 0, wanted);
            int frames = read / channels;
            for (int frame = 0; frame < frames; frame++)
            {
                float sum = 0;
                int first = frame * channels;
                for (int channel = 0; channel < channels; channel++)
                {
                    sum += interleaved[first + channel];
                }

                buffer[offset + frame] = sum / channels;
            }

            return frames;
        }
    }

    /// <summary>
    /// Adapts the port's conversion policy to NAudio's provider chain.
    /// </summary>
    /// <remarks>
    /// The port's <see cref="IAudioSampleConverter"/> is frame-in / frame-out because
    /// <c>AVAudioConverter</c> is; NAudio pulls instead of pushing. The policy that matters -
    /// "a conversion that cannot be performed must be visible" - is kept by constructing the
    /// resampler here and letting a failure throw out of the factory.
    /// </remarks>
    private sealed class WdlConverter : IAudioSampleConverter
    {
        public WdlConverter(ISampleProvider source, int targetSampleRate)
        {
            Provider = new WdlResamplingSampleProvider(source, targetSampleRate);
        }

        public ISampleProvider Provider { get; }

        public float[] Convert(float[] samples) => samples;
    }

    private void OnDataAvailable(Session session, WaveInEventArgs args)
    {
        if (args.BytesRecorded == 0) { return; }

        bool accepted = session.Accept(args.Buffer, args.BytesRecorded, out float peak, out bool first);
        if (!accepted)
        {
            // The queue backed up beyond five seconds, which means the drain has stopped. Losing
            // audio silently is not an option; report it once and end the session.
            ReportFailure(session, new AudioCaptureError.WriteFailed("the capture buffer overflowed"));
            return;
        }

        if (session.PullFailure is { } failure)
        {
            ReportFailure(session, failure);
            return;
        }

        if (first)
        {
            DiagnosticLog.Emit(
                "capture.first-frame",
                ("session", session.Number),
                ("ms", session.StartupLatency ?? TimeSpan.Zero));
        }

        // Outside the pull's own lock, always: this reaches the overlay, which is the interface,
        // and the audio thread must never be inside somebody else's lock while it is there.
        OnInputLevel?.Invoke(peak);
    }

    private void OnRecordingStopped(Session session, StoppedEventArgs args)
    {
        if (args.Exception is null || session.IsClosed) { return; }

        ReportFailure(session, new AudioCaptureError.EngineUnavailable(args.Exception.Message));
    }

    /// <summary>
    /// A stream can send several frames before it stops. One cause must not raise a dozen alarms,
    /// and it must not be swallowed either: whoever is waiting for the first frame is told that
    /// there will not be one.
    /// </summary>
    private void ReportFailure(Session session, AudioCaptureError error)
    {
        session.Failure.Run(() =>
        {
            DiagnosticLog.Emit(
                "capture.failed",
                ("session", session.Number),
                ("kind", error.GetType().Name),
                ("message", error.Message));
            // False, not an exception: "there is no recording any more" is what the port promises
            // here, and promising "speak" where nothing is being written is the one thing this
            // must never do.
            session.FirstFrame.TrySetResult(false);
            Failed?.Invoke(session.Number, error);
        });
    }

    /// <summary>Ask the device to stop. Non-blocking by NAudio's contract, guarded anyway.</summary>
    private static void StopDevice(Session session)
    {
        try
        {
            session.Device.StopRecording();
        }
        catch (Exception error)
        {
            DiagnosticLog.Emit(
                "capture.stop.request-failed",
                ("session", session.Number),
                ("kind", error.GetType().Name));
        }
    }

    /// <summary>
    /// Let go of the device, on a worker, within <see cref="CaptureStopBudget.DeviceRelease"/>.
    /// </summary>
    /// <remarks>
    /// The callbacks come off first, so a thread that outlives the budget can no longer reach
    /// anything of ours. Then the disposal - which is a thread join with no timeout - runs where
    /// nobody is waiting on it. Returning <c>false</c> means a background thread is still holding
    /// a microphone this process will not get back; it is the honest outcome, and it is bounded,
    /// which the alternative was not.
    /// </remarks>
    private static async Task<bool> ReleaseDevice(Session session)
    {
        if (session.OnData is { } data) { session.Device.DataAvailable -= data; }
        if (session.OnStopped is { } stopped) { session.Device.RecordingStopped -= stopped; }

        Task release = Task.Run(() =>
        {
            try
            {
                session.Device.Dispose();
            }
            catch (Exception error)
            {
                DiagnosticLog.Emit(
                    "capture.release-failed",
                    ("session", session.Number),
                    ("kind", error.GetType().Name));
            }
        });

        bool released = await Bounded(release, CaptureStopBudget.DeviceRelease).ConfigureAwait(false);
        if (!released)
        {
            Forget(release);
            DiagnosticLog.Emit(
                "capture.stop.device-abandoned",
                ("session", session.Number),
                ("budget_ms", CaptureStopBudget.DeviceRelease));
        }

        return released;
    }

    /// <summary>Wait for a task, but never past <paramref name="budget"/>.</summary>
    private static async Task<bool> Bounded(Task task, TimeSpan budget)
    {
        using var expiry = new CancellationTokenSource();
        Task finished = await Task.WhenAny(task, Task.Delay(budget, expiry.Token)).ConfigureAwait(false);
        if (ReferenceEquals(finished, task))
        {
            await expiry.CancelAsync().ConfigureAwait(false);
            return true;
        }

        return false;
    }

    /// <summary>Observe an abandoned task's failure so it does not surface as an unhandled one.</summary>
    private static void Forget(Task task) =>
        _ = task.ContinueWith(
            static finished => DiagnosticLog.Emit(
                "capture.abandoned-failed",
                ("kind", finished.Exception?.GetBaseException().GetType().Name ?? "none")),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);

    /// <summary>
    /// Everything one recording owns, and the only thing its device's callbacks can reach.
    /// </summary>
    /// <remarks>
    /// The previous shape was one set of fields on the capture, reused by every session. A device
    /// whose thread would not die then delivered its bytes into whichever recording happened to be
    /// running - one dictation's microphone writing into the next dictation's file. Here a zombie
    /// finds <see cref="IsClosed"/> and returns.
    /// </remarks>
    private sealed class Session
    {
        /// <summary>
        /// Serializes every pull.
        /// </summary>
        /// <remarks>
        /// The capture thread pulls on each callback and the stop pulls one last time; the
        /// resampler and the stereo fold behind them keep mutable buffers and are not
        /// thread-safe. Two pulls at once corrupt the conversion of the person's voice, which is
        /// the kind of defect that shows up as a bad transcript and is never traced back here.
        /// </remarks>
        private readonly Lock pullGate = new();

        private readonly float[] scratch = new float[CaptureDrainPolicy.ChunkSamples];
        private long frames;
        private long samples;
        private bool closed;
        private float peak;
        private double sumOfSquares;

        public Session(
            int number,
            NAudio.CoreAudioApi.WasapiCapture device,
            RecordingTake take,
            BufferedWaveProvider incoming,
            ISampleProvider pipeline,
            AudioStreamFormat deviceFormat,
            bool isPreferredDevice,
            string endpointId)
        {
            Number = number;
            IsPreferredDevice = isPreferredDevice;
            EndpointId = endpointId;
            Device = device;
            Take = take;
            Incoming = incoming;
            Pipeline = pipeline;
            DeviceFormat = deviceFormat;
            StartedAt = Stopwatch.GetTimestamp();
        }

        public int Number { get; }

        public NAudio.CoreAudioApi.WasapiCapture Device { get; }

        /// <summary>The file, the queue, the memory copy and the segmenter of this recording.</summary>
        public RecordingTake Take { get; }

        /// <summary>
        /// The device's own start has returned. Until then neither an abort nor a newer take may
        /// stop or dispose it; written and read under the capture's gate.
        /// </summary>
        public bool DeviceStarted { get; set; }

        public BufferedWaveProvider Incoming { get; }

        public ISampleProvider Pipeline { get; }

        public AudioStreamFormat DeviceFormat { get; }

        /// <summary>Whether the take records through the microphone the person chose, not the default.</summary>
        public bool IsPreferredDevice { get; }

        /// <summary>The endpoint this take opened, for the kind lookup. Never written to a log.</summary>
        public string EndpointId { get; }

        /// <summary>The background lookup of how the endpoint is attached, from the start on.</summary>
        public Task<MicrophoneKind>? KindLookup
        {
            get => Volatile.Read(ref kindLookup);
            set => Volatile.Write(ref kindLookup, value);
        }

        private Task<MicrophoneKind>? kindLookup;

        /// <summary>
        /// The take's microphone once the lookup has finished, at the rate the device delivered;
        /// never waited for.
        /// </summary>
        public TakeMicrophone? Microphone =>
            KindLookup is { IsCompletedSuccessfully: true } lookup
                ? new TakeMicrophone(lookup.Result, (int)Math.Round(DeviceFormat.SampleRate))
                : null;

        public bool IsResampled => DeviceFormat.SampleRate != RecordingFormat.SampleRate
            || DeviceFormat.Channels != RecordingFormat.Channels;

        public long StartedAt { get; }

        public TaskCompletionSource<bool> FirstFrame { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FailureOnce Failure { get; } = new();

        public Action<float[]> Deliver => Take.Deliver;

        public EventHandler<WaveInEventArgs>? OnData { get; set; }

        public EventHandler<StoppedEventArgs>? OnStopped { get; set; }

        /// <summary>Time from the start of the engine to the first sample that reached the file.</summary>
        public TimeSpan? StartupLatency { get; private set; }

        /// <summary>What the last pull could not convert, if anything.</summary>
        public AudioCaptureError? PullFailure { get; private set; }

        public long Frames => Interlocked.Read(ref frames);

        public long Samples => Interlocked.Read(ref samples);

        /// <summary>
        /// The take's level in dBFS - peak and RMS - as numbers for the log. Levels only: the
        /// one thing that tells "the microphone is quiet" from "the person was quiet" from "the
        /// device delivered zeros", and nothing from which a word could be rebuilt.
        /// </summary>
        public (string Peak, string Rms) LevelsDbfs
        {
            get
            {
                float p; double ss; long n;
                lock (pullGate) { p = peak; ss = sumOfSquares; n = samples; }
                return (Dbfs(p), n == 0 ? "-inf" : Dbfs(Math.Sqrt(ss / n)));
            }
        }

        private static string Dbfs(double linear) =>
            linear <= 0 ? "-inf" : Math.Round(20 * Math.Log10(linear)).ToString(System.Globalization.CultureInfo.InvariantCulture);

        public bool IsClosed { get { lock (pullGate) { return closed; } } }

        /// <summary>
        /// Take the device's bytes and pull whatever the conversion can produce from them.
        /// </summary>
        /// <returns><c>false</c> when the buffer overflowed - the drain has stopped.</returns>
        public bool Accept(byte[] buffer, int count, out float peak, out bool firstFrame)
        {
            peak = 0;
            firstFrame = false;
            lock (pullGate)
            {
                if (closed) { return true; }

                try
                {
                    Incoming.AddSamples(buffer, 0, count);
                }
                catch (InvalidOperationException)
                {
                    return false;
                }

                Pull(out peak, out firstFrame);
            }

            return true;
        }

        /// <summary>One last pull, from the stop.</summary>
        public void PullOnce(out float peak, out bool firstFrame)
        {
            lock (pullGate)
            {
                if (closed)
                {
                    peak = 0;
                    firstFrame = false;
                    return;
                }

                Pull(out peak, out firstFrame);
            }
        }

        /// <summary>
        /// Refuse every further frame. Irreversible, and the first thing a stop does.
        /// </summary>
        public void Close()
        {
            lock (pullGate) { closed = true; }
        }

        /// <summary>The gate must be held.</summary>
        private void Pull(out float peak, out bool firstFrame)
        {
            peak = 0;
            firstFrame = false;
            int chunks = 0;
            while (true)
            {
                int read;
                try
                {
                    read = Pipeline.Read(scratch, 0, CaptureDrainPolicy.ChunkSamples);
                }
                catch (Exception error)
                {
                    PullFailure = new AudioCaptureError.UnsupportedAudioFormat(error.Message);
                    return;
                }

                if (read > 0)
                {
                    if (StartupLatency is null)
                    {
                        StartupLatency = Stopwatch.GetElapsedTime(StartedAt);
                        firstFrame = true;
                        // Here rather than at the call site: the last pull of a stop can be the
                        // one that carries the first sample, and whoever is waiting to be told
                        // "speak" has to be released by that one too. Continuations are
                        // asynchronous by construction, so this is safe under the pull's lock.
                        FirstFrame.TrySetResult(true);
                    }

                    var frame = new float[read];
                    Array.Copy(scratch, frame, read);
                    float framePeak = Peak(frame);
                    peak = Math.Max(peak, framePeak);
                    this.peak = Math.Max(this.peak, framePeak);
                    foreach (float sample in frame) { sumOfSquares += (double)sample * sample; }
                    Deliver(frame);
                    Interlocked.Increment(ref frames);
                    Interlocked.Add(ref samples, read);
                }

                chunks += 1;
                if (CaptureDrainPolicy.Next(read, CaptureDrainPolicy.ChunkSamples, chunks)
                    is CaptureDrainStop stop and not CaptureDrainStop.Continue)
                {
                    if (stop == CaptureDrainStop.BudgetSpent)
                    {
                        // The provider answered every read in full past the point where the device
                        // could possibly have held that much. Not a wedge any more - just a pull
                        // that ends, and a line saying it did.
                        DiagnosticLog.Emit(
                            "capture.pull-budget-spent",
                            ("session", Number),
                            ("chunks", chunks));
                    }

                    return;
                }
            }
        }

        private static float Peak(float[] frame)
        {
            float peak = 0;
            foreach (float sample in frame)
            {
                float magnitude = Math.Abs(sample);
                if (magnitude > peak)
                {
                    peak = magnitude;
                }
            }

            return Math.Clamp(peak, 0f, 1f);
        }
    }
}
