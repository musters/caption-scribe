using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CaptionScribe.Models;
using CaptionScribe.Core.Logging;

namespace CaptionScribe.Services
{
    public sealed class CaptureController : ICaptureController, IDisposable
    {
        private readonly ScreenCaptureService _capture = new();
        private readonly WindowService _windows = new();
        private readonly FocusAwareGrabber _grabber;
        private readonly CaptionFrameProcessor _frames;
        private readonly CaptureLoopRunner _loopRunner;
        private readonly TeamsPresenceGate _teams;
        private readonly AppSettings _settings;
        private readonly ILog _log;
        private readonly Func<CancellationToken, Task>? _captureCycle;
        private readonly bool _allowStartWithoutOcr;

        private volatile CaptureSettings _snapshot;

        private readonly object _lifecycle = new();
        private readonly AutosaveScheduler _autosave;
        private readonly AudioTimeline _audioTimeline = new();
        private AudioDiskBudget _audioBudget = null!;
        private readonly WasapiLoopbackFactory? _playbackFactory;
        private readonly LoopbackAudioSession _audio;
        private readonly LoopbackAudioSession _mic;
        private volatile CancellationTokenSource? _cts;
        private Task? _loop;
        private volatile bool _running;
        private volatile bool _startQueued;
        private int _lifecycleEpoch;
        private int _sampleEpoch;

        private DateTime? _sessionStartedAt;
        private bool _lastAudioEnabled;
        private bool _lastMicrophoneEnabled;

        public event EventHandler? TranscriptUpdated
        {
            add => _frames.TranscriptUpdated += value;
            remove => _frames.TranscriptUpdated -= value;
        }

        public event EventHandler<string>? CaptureError;

        public event EventHandler? CaptureStateChanged;

        public bool IsRunning => _running;
        public bool HasRecordedAudio => _audio.HasRecordedAudio || _mic.HasRecordedAudio;
        public bool IsAudioCapturing => (_audio.IsCapturing && !_audio.ApparentlySilent) || _mic.IsCapturing;
        public PlaybackSource Playback => _audio.IsCapturing
            ? _playbackFactory?.Source ?? PlaybackSource.None : PlaybackSource.None;
        public bool IsMicCapturing => _mic.IsCapturing;
        public bool AudioFailed => (_audio.Failed || _audio.ApparentlySilent) && !_mic.IsCapturing;
        public bool AudioBudgetNearLimit => _audioBudget.NearLimit;
        public AudioStopReason AudioStopReason
        {
            get
            {
                if (_audio.IsCapturing || _mic.IsCapturing)
                    return AudioStopReason.None;
                return _audio.StopReason != AudioStopReason.None ? _audio.StopReason : _mic.StopReason;
            }
        }
        public float AudioLevel => _audio.Level > _mic.Level ? _audio.Level : _mic.Level;
        public bool OcrAvailable => _frames.OcrAvailable;
        public string AutoSavePath => _autosave.CurrentPath;
        public DateTime? SessionStartedAt => _sessionStartedAt;

        public CaptureController(AppSettings settings, ILog log, IFrameObserver? frameObserver = null)
            : this(settings, log, frameObserver, null, null, null, allowStartWithoutOcr: false,
                audioBudgetBytes: 0)
        {
        }

        internal CaptureController(AppSettings settings, ILog log, ILoopbackCaptureFactory loopbackFactory,
            ILoopbackCaptureFactory microphoneFactory, Func<CancellationToken, Task> captureCycle,
            long audioBudgetBytes = 0)
            : this(settings, log, null, loopbackFactory, microphoneFactory, captureCycle,
                allowStartWithoutOcr: true, audioBudgetBytes)
        {
        }

        private CaptureController(AppSettings settings, ILog log, IFrameObserver? frameObserver,
            ILoopbackCaptureFactory? loopbackFactory, ILoopbackCaptureFactory? microphoneFactory,
            Func<CancellationToken, Task>? captureCycle, bool allowStartWithoutOcr, long audioBudgetBytes)
        {
            _settings = settings;
            _log = log;
            _captureCycle = captureCycle;
            _allowStartWithoutOcr = allowStartWithoutOcr;
            _snapshot = CaptureSettings.From(settings);
            _grabber = new FocusAwareGrabber(_capture, _windows);
            var aggregator = new TranscriptAggregator(settings.SimilarityThreshold);
            _frames = new CaptionFrameProcessor(_capture, aggregator, log, frameObserver);
            _loopRunner = new CaptureLoopRunner(log, msg => CaptureError?.Invoke(this, msg));
            _teams = new TeamsPresenceGate(_windows, log);
            _autosave = new AutosaveScheduler(
                new TranscriptAutoSaver(aggregator.GetLinesFrom, () => _settings.AutoSaveDirectory, log),
                log);
            _audioBudget = NewAudioBudget(settings.AudioDiskBudgetGb, audioBudgetBytes);
            loopbackFactory ??= new WasapiLoopbackFactory(
                () => _windows.TryGetTeamsProcessId(_snapshot.TeamsWindowTitleHint), log);
            _playbackFactory = loopbackFactory as WasapiLoopbackFactory;
            _audio = new LoopbackAudioSession(log, loopbackFactory, timeline: _audioTimeline);
            _mic = new LoopbackAudioSession(log, microphoneFactory ?? new WasapiMicFactory(), "Microphone",
                destinationChannels: 1, timeline: _audioTimeline);
        }

        public void UpdateRegion(CaptureRegion region)
        {
            _settings.Region = region;
            _snapshot = CaptureSettings.From(_settings);
        }

        public void ApplySettings()
        {
            _snapshot = CaptureSettings.From(_settings);
            _audioBudget.SetLimit(AudioBudgetBytes(_settings.AudioDiskBudgetGb));
            _frames.ApplySimilarity(_settings.SimilarityThreshold);
            lock (_lifecycle)
            {
                if (_running)
                    SyncAudio();
            }
        }

        public void Start()
        {
            Task? loop;
            int epoch;
            lock (_lifecycle)
            {
                if (_running || _startQueued)
                    return;
                try { _cts?.Cancel(); } catch { /* already disposed */ }
                loop = _loop;
                epoch = _lifecycleEpoch;
                _startQueued = true;
            }

            void AfterJoin()
            {
                try
                {
                    ObserveLoop(loop);
                    lock (_lifecycle)
                    {
                        if (ReferenceEquals(_loop, loop))
                        {
                            _loop = null;
                            _cts = null;
                        }
                        if (epoch != _lifecycleEpoch)
                            return;
                    }
                    BeginCapture(epoch);
                }
                catch (Exception ex)
                {
                    _log.Warning("Capture start after join failed: " + ex.Message);
                }
                finally
                {
                    lock (_lifecycle)
                        if (epoch == _lifecycleEpoch)
                            _startQueued = false;
                    CaptureStateChanged?.Invoke(this, EventArgs.Empty);
                }
            }

            if (loop is null || loop.IsCompleted)
            {
                AfterJoin();
                return;
            }

            loop.ContinueWith(_ => AfterJoin(), TaskScheduler.Default);
        }

        private void BeginCapture(int epoch)
        {
            lock (_lifecycle)
            {
                if (_running || epoch != _lifecycleEpoch)
                    return;
                if (_snapshot.Region is null)
                    return;
                if (!_frames.OcrAvailable && !_allowStartWithoutOcr)
                {
                    _log.Warning("Start aborted: no OCR language pack is available.");
                    CaptureError?.Invoke(this, "No OCR language pack is available on this system.");
                    return;
                }

                _teams.Reset();
                _loopRunner.Reset();
                _capture.ResetChangeDetection();
                _frames.ResetParticipantClock();
                _sessionStartedAt ??= DateTime.Now;
                var cts = new CancellationTokenSource();
                _cts = cts;
                _running = true;
                _loop = Task.Run(() => _loopRunner.RunAsync(
                    cts,
                    () => Math.Max(AppSettings.MinCaptureIntervalMs, _snapshot.CaptureIntervalMs),
                    token => _captureCycle is null ? RunCycleAsync(token) : _captureCycle(token),
                    c => ReferenceEquals(_cts, c),
                    _capture.ReleaseBuffers,
                    () => _running = false,
                    AutoPause));
                var interval = TimeSpan.FromMinutes(Math.Max(AppSettings.MinAutoSaveIntervalMinutes, _settings.AutoSaveIntervalMinutes));
                _autosave.EnqueueStart(interval, () => Volatile.Read(ref _lifecycleEpoch) == epoch && _running);
                SyncAudio(force: true);
            }
            _log.Info("Capture started.");
        }

        private void SyncAudio(bool force = false)
        {
            bool audioEnabled = _settings.EnableCaptureAudio;
            bool microphoneEnabled = audioEnabled && _settings.EnableMicrophoneCapture;
            if (!force && audioEnabled == _lastAudioEnabled && microphoneEnabled == _lastMicrophoneEnabled)
                return;
            bool startLoopback = force || !_lastAudioEnabled;
            _lastAudioEnabled = audioEnabled;
            _lastMicrophoneEnabled = microphoneEnabled;
            if (!audioEnabled)
            {
                _audioTimeline.Pause();
                _audio.EnqueueBudgetAction(_audioBudget.StopReconcileTimer);
                _audio.EnqueuePause();
                _mic.EnqueuePause();
                return;
            }
            string txt = _autosave.CurrentPath;
            if (startLoopback)
            {
                _audioTimeline.Resume(LoopbackAudioSession.PauseSilence);
                var budget = _audioBudget;
                _audio.EnqueueBudgetAction(() => budget.StartReconcileTimer());
                _audio.EnqueueStart(AudioAutoSave.WavPathForTranscript(txt), _audioBudget);
            }
            if (microphoneEnabled)
                _mic.EnqueueStart(AudioAutoSave.MicWavPathForTranscript(txt), _audioBudget);
            else
                _mic.EnqueuePause();
        }

        public void Stop()
        {
            bool wasActive;
            lock (_lifecycle)
            {
                wasActive = _running || _startQueued;
                _lifecycleEpoch++;
                _running = false;
                _startQueued = false;
                try { _cts?.Cancel(); } catch { /* already disposed */ }
                if (!wasActive)
                    return;
                _log.Info("Capture stopped.");
                _autosave.EnqueueStop();
                _audioTimeline.Pause();
                _audio.EnqueueBudgetAction(_audioBudget.StopReconcileTimer);
                _audio.EnqueuePause();
                _mic.EnqueuePause();
            }
        }

        private void ObserveLoop(Task? loop)
        {
            if (loop is null)
                return;
            try { loop.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { /* normal stop */ }
            catch (Exception ex) { _log.Warning("Capture loop ended with an error: " + ex.Message); }
        }

        private void JoinPending()
        {
            Task? loop;
            lock (_lifecycle)
            {
                _running = false;
                try { _cts?.Cancel(); } catch { /* already disposed */ }
                loop = _loop;
                _loop = null;
            }
            ObserveLoop(loop);
            lock (_lifecycle)
            {
                if (_loop is null)
                    _cts = null;
            }
        }

        private async Task RunCycleAsync(CancellationToken token)
        {
            var s = _snapshot;
            if (s.Region is not null && _teams.Allow(s, msg => CaptureError?.Invoke(this, msg)))
            {
                int epoch = _frames.Epoch;
                // Reset on the capture thread so a stale frame cannot repopulate
                // the change detector after Clear.
                if (_sampleEpoch != epoch)
                {
                    _capture.ResetChangeDetection();
                    _sampleEpoch = epoch;
                }
                var raw = await _grabber.GrabAsync(s, token);
                if (_capture.HasMeaningfulChange(raw))
                    await _frames.RecognizeAsync(raw, s, epoch, token);
            }
        }

        private void AutoPause()
        {
            Stop();
            _log.Warning($"Capture auto-paused after {CaptureLoopRunner.MaxConsecutiveCaptureFailures} consecutive failures.");
            CaptureError?.Invoke(this,
                "Capture paused after repeated errors. Check the capture region, then press Play to resume.");
            CaptureStateChanged?.Invoke(this, EventArgs.Empty);
        }

        public string GetCaptureDiagnostics() => _windows.BuildCaptureDiagnostics(_snapshot.TeamsWindowTitleHint, _snapshot.Region);

        public string GetTranscriptText() => _frames.GetText();
        public int TranscriptLineCount => _frames.LineCount;
        public string GetTranscriptTailText(int maxLines) => _frames.GetTailText(maxLines);
        public IReadOnlyList<TimedLine> GetTimedTranscript() => _frames.GetTimedLines();
        public IReadOnlyList<TimedLine> GetTimedTail(int maxLines) => _frames.GetTimedTail(maxLines);

        public TranscriptSnapshot GetExportSnapshot(IParticipantCollector? participants = null)
        {
            _audio.WaitForIdle();
            _mic.WaitForIdle();
            var (timed, plain, attachments) = _frames.GetExportSnapshot(() =>
                (Tracks: LoopbackAudioSession.SnapshotTracks(_audio, _mic),
                 People: participants?.Snapshot() ?? Array.Empty<Participant>()));
            var (playback, mic) = attachments.Tracks;
            return new TranscriptSnapshot(timed, plain, _sessionStartedAt ?? DateTime.Now,
                playback.Paths, mic.Paths)
            {
                Participants = attachments.People,
                PlaybackLengths = playback.DataBytes,
                MicLengths = mic.DataBytes,
                AudioBudget = _audioBudget,
                SealPausedAudio = SealPausedAudio
            };
        }

        private void SealPausedAudio()
        {
            _audio.SealPausedWriter();
            _mic.SealPausedWriter();
        }

        public bool ClearTranscript(Action? resetParticipants = null)
        {
            if (!_frames.TryClear(_autosave, resetParticipants))
                return false;
            lock (_lifecycle)
            {
                _audio.EnqueueBudgetAction(_audioBudget.Dispose);
                _audio.EnqueueClose();
                _mic.EnqueueClose();
                _audioBudget = NewAudioBudget(_settings.AudioDiskBudgetGb);
                _audioTimeline.Reset();
                if (_running)
                {
                    SyncAudio(force: true);
                }
            }
            _sessionStartedAt = _running ? DateTime.Now : null;
            _log.Info("Transcript cleared.");
            return true;
        }

        public void Dispose()
        {
            // Stop both devices before waiting on OCR or the transcript disk flush.
            Stop();
            JoinPending();
            _audioTimeline.Pause();
            _autosave.Dispose();
            _audio.EnqueueBudgetAction(_audioBudget.Dispose);
            _audio.Dispose();
            _mic.Dispose();
            _frames.Dispose();
            _capture.Dispose();
        }

        private AudioDiskBudget NewAudioBudget(int gigabytes, long overrideBytes = 0)
        {
            string? directory = System.IO.Path.GetDirectoryName(_autosave.CurrentPath);
            return new AudioDiskBudget(() => directory,
                overrideBytes > 0 ? overrideBytes : AudioBudgetBytes(gigabytes), _log);
        }

        private static long AudioBudgetBytes(int gigabytes) => gigabytes * AudioAutoSave.BytesPerGb;
    }
}
