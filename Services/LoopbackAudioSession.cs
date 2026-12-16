using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using CaptionScribe.Core.Logging;

namespace CaptionScribe.Services
{
    public enum AudioStopReason
    {
        None,
        Failed,
        SizeCap,
        Budget,
    }

    /// <summary>
    /// Device-loopback recording into a crash-safe WAV. Pause keeps the file; Play inserts a short silence.
    /// All WASAPI and disk work runs on a worker chain so the UI is not blocked.
    /// </summary>
    internal sealed class LoopbackAudioSession : IDisposable
    {
        internal static readonly TimeSpan PauseSilence = TimeSpan.FromMilliseconds(750);
        internal static readonly TimeSpan DefaultSilentAfter = TimeSpan.FromMinutes(3);
        private const float ExclusiveModeSilencePeak = 2f / 32768f;
        private const int PacketPollMs = 10;
        private const int MixBufferBytes = 192_000;
        private const int TimelinePadIntervalMs = 1000;
        private const int TimelineLatencyAllowanceMs = 200;
        private const int GapToleranceMs = 20;
        private const int DriftDropMs = 100;
        private const int DeviceRetryDelayMs = 1000;
        private const int MaxDeviceRetries = 5;
        private const int AudclntDeviceInvalidated = unchecked((int)0x88890004);
        private const int AudclntResourcesInvalidated = unchecked((int)0x88890026);

        private readonly ILog _log;
        private readonly ILoopbackCaptureFactory _factory;
        private readonly string _label;
        private readonly AudioTimeline _timeline;
        private readonly bool _ownsTimeline;
        private readonly int _destinationSampleRate;
        private readonly int _destinationChannels;
        private readonly long _silentAfterMs;
        private readonly byte[] _silenceBuffer;
        private readonly WavSegmentWriter _segments;
        private AudioDiskBudget? _budget;
        private readonly object _gate = new();
        // Queueing Pause from the dispatcher must never wait for a WAV write or fsync.
        private readonly object _queueGate = new();
        private Task _chain = Task.CompletedTask;
        private PcmWavWriter? _writer => _segments.Current;
        private CancellationTokenSource? _cts;
        private Task? _pump;
        private int _epoch;
        private int _pumpEpoch;
        private volatile bool _capturing;
        private volatile bool _failed;
        private volatile float _level;
        private volatile bool _apparentlySilent;
        private bool _heardSound;
        private long _lastSoundMs;
        private bool _loggedSizeCap;
        private bool _loggedBudget;
        private int _stopReason;
        private long _framesWritten;
        private int _lastWriteEpoch = -1;
        private string? _wavPath;
        private bool _disposed;

        public LoopbackAudioSession(ILog log, ILoopbackCaptureFactory? factory = null, string label = "Meeting audio",
            TimeSpan? silentAfter = null, int destinationSampleRate = 48_000, int destinationChannels = 2,
            AudioTimeline? timeline = null, uint writerMaxDataBytes = PcmWavWriter.MaxDataBytes,
            long segmentBytes = AudioAutoSave.SegmentBytes)
        {
            _log = log;
            _factory = factory ?? new WasapiLoopbackFactory();
            _label = label;
            _timeline = timeline ?? new AudioTimeline();
            _ownsTimeline = timeline is null;
            _destinationSampleRate = destinationSampleRate;
            _destinationChannels = destinationChannels;
            _segments = new WavSegmentWriter(destinationSampleRate, destinationChannels, writerMaxDataBytes, segmentBytes);
            _silenceBuffer = new byte[destinationSampleRate * destinationChannels * sizeof(short)];
            _silentAfterMs = (long)(silentAfter ?? DefaultSilentAfter).TotalMilliseconds;
        }

        public bool HasRecordedAudio => Volatile.Read(ref _lastWriteEpoch) == Volatile.Read(ref _epoch);
        public bool IsCapturing => _capturing;
        public bool Failed => _failed;
        public bool ApparentlySilent => _apparentlySilent;
        public float Level => _level;
        public AudioStopReason StopReason => (AudioStopReason)Volatile.Read(ref _stopReason);

        public static (AudioTrackSnapshot Playback, AudioTrackSnapshot Mic) SnapshotTracks(
            LoopbackAudioSession playback, LoopbackAudioSession mic)
        {
            // Always acquire playback first. Release both before any disk reads.
            lock (playback._gate)
            lock (mic._gate)
                return (playback._segments.Snapshot(), mic._segments.Snapshot());
        }

        public string? SnapshotWavPath()
        {
            FlushForSnapshot();
            lock (_gate)
                return _segments.First ?? _wavPath;
        }

        public IReadOnlyList<string> SnapshotWavPaths()
        {
            FlushForSnapshot();
            lock (_gate)
                return _segments.First != null ? _segments.Paths()
                    : _wavPath is null ? Array.Empty<string>() : new[] { _wavPath };
        }

        public void FlushForSnapshot()
        {
            lock (_gate)
            {
                try { _writer?.FlushHeader(); }
                catch { /* snapshot remains best-effort */ }
            }
        }

        public void EnqueueStart(string wavPath, AudioDiskBudget? budget = null)
            => Enqueue(() => StartOrResume(wavPath, budget));
        public void EnqueuePause() => Enqueue(() =>
        {
            if (_ownsTimeline)
                _timeline.Pause();
            PauseCore();
        });
        public void EnqueueClose()
        {
            Interlocked.Increment(ref _epoch);
            Enqueue(CloseCore);
        }

        // Called on the export worker only. A resumed session must open a new
        // part so the encoder can keep reading the sealed files.
        public void SealPausedWriter()
        {
            WaitForIdle();
            lock (_gate)
            {
                if (_pump != null || _writer == null)
                    return;
                _segments.Seal();
            }
        }

        public void EnqueueBudgetAction(Action action) => Enqueue(action);

        public void WaitForIdle()
        {
            Task chain;
            lock (_queueGate) chain = _chain;
            chain.GetAwaiter().GetResult();
        }

        public void Dispose()
        {
            lock (_queueGate)
            {
                if (_disposed) return;
                EnqueueClose();
                _disposed = true;
            }
            WaitForIdle();
            _segments.Dispose();
        }

        private void Enqueue(Action action)
        {
            lock (_queueGate)
            {
                if (_disposed)
                    return;
                _chain = _chain.ContinueWith(_ =>
                {
                    try { action(); }
                    catch (Exception ex) { _log.Warning("Audio session operation failed: " + ex.Message); }
                }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            }
        }

        private void StartOrResume(string wavPath, AudioDiskBudget? budget)
        {
            lock (_gate)
            {
                if (_pump is { IsCompleted: false } && string.Equals(_wavPath, wavPath, StringComparison.OrdinalIgnoreCase))
                {
                    _budget = budget;
                    return;
                }
            }
            if (_ownsTimeline)
                _timeline.Resume(PauseSilence);
            _failed = false;
            _apparentlySilent = false;
            PauseCore();
            budget?.PrepareCapture();
            lock (_gate)
            {
                _wavPath = wavPath;
                _budget = budget;
                if (_budget?.Exhausted == true)
                {
                    StopAtBudgetUnlocked();
                    return;
                }
                Volatile.Write(ref _stopReason, (int)AudioStopReason.None);
                var cts = new CancellationTokenSource();
                _cts = cts;
                int epoch = _pumpEpoch = Volatile.Read(ref _epoch);
                _pump = Task.Run(() => Pump(wavPath, epoch, cts.Token));
            }
        }

        private void PauseCore()
        {
            CancellationTokenSource? cts;
            Task? pump;
            // Cancel before acquiring the writer lock. A gap fill can hold it
            // for multiple writes and must be able to observe this request.
            _cts?.Cancel();
            lock (_gate)
            {
                cts = _cts;
                pump = _pump;
                _cts = null;
                _pump = null;
                _capturing = false;
                _level = 0;
            }
            if (pump is not null)
            {
                try { pump.Wait(); }
                catch { /* cancelled or failed */ }
            }
            cts?.Dispose();
            lock (_gate)
            {
                try
                {
                    if (pump != null && !_failed && StopReason == AudioStopReason.None)
                        PadToTimelineUnlocked(_timeline.PausedLength100ns, CancellationToken.None, final: true);
                    _writer?.FlushToDisk();
                }
                catch (Exception ex)
                {
                    _failed = true;
                    _log.Warning(_label + " final audio flush failed: " + ex.Message);
                }
            }
        }

        private void CloseCore()
        {
            Interlocked.Increment(ref _epoch);
            PauseCore();
            lock (_gate)
            {
                try { _segments.Reset(); }
                catch (IOException ex) { _log.Warning(_label + " close failed: " + ex.Message); }
                _wavPath = null;
                _failed = false;
                Volatile.Write(ref _stopReason, (int)AudioStopReason.None);
                _apparentlySilent = false;
                _heardSound = false;
                _lastSoundMs = 0;
                _loggedSizeCap = false;
                _loggedBudget = false;
                _framesWritten = 0;
                _budget = null;
            }
        }

        private bool PadToTimeline(int epoch, long? timeline100ns, CancellationToken token)
        {
            if (timeline100ns is not long target)
                return true;
            lock (_gate)
                return epoch == Volatile.Read(ref _epoch) && PadToTimelineUnlocked(target, token);
        }

        private bool PadToTimelineUnlocked(long timeline100ns, CancellationToken token, bool final = false)
        {
            if (_writer is null)
                return true;
            long targetFrames = timeline100ns * _writer.SampleRate / TimeSpan.TicksPerSecond;
            int toleranceFrames = Math.Max(1, _writer.SampleRate * GapToleranceMs / 1000);
            if (targetFrames - _framesWritten > toleranceFrames)
            {
                // Final padding covers normal polling latency only. Never
                // restart a large interrupted fill while stopping.
                long missing = targetFrames - _framesWritten;
                if (final && missing > _writer.SampleRate * (TimelinePadIntervalMs + TimelineLatencyAllowanceMs + GapToleranceMs) / 1000)
                    return true;
                return PadFramesUnlocked(missing, token);
            }
            return true;
        }

        private bool PadFramesUnlocked(long frames, CancellationToken token)
        {
            if (_writer is null)
                return true;
            int maxFrames = _writer.SampleRate;
            while (frames > 0)
            {
                if (token.IsCancellationRequested || _pumpEpoch != Volatile.Read(ref _epoch)) return false;
                int chunkFrames = (int)Math.Min(frames, maxFrames);
                int chunkBytes = chunkFrames * _writer.BlockAlign;
                if (!WritePacketUnlocked(_silenceBuffer.AsSpan(0, chunkBytes)))
                    return false;
                _framesWritten += chunkFrames;
                frames -= chunkFrames;
            }
            return true;
        }

        private bool WritePacketUnlocked(ReadOnlySpan<byte> pcm)
        {
            var reason = _segments.Write(pcm, _budget);
            if (reason == AudioStopReason.None)
            {
                Volatile.Write(ref _lastWriteEpoch, _pumpEpoch);
                return true;
            }
            if (reason == AudioStopReason.Budget) StopAtBudgetUnlocked();
            else StopAtSizeCapUnlocked();
            return false;
        }

        private void StopAtSizeCapUnlocked()
        {
            Volatile.Write(ref _stopReason, (int)AudioStopReason.SizeCap);
            try { _writer?.FlushHeader(); }
            catch { /* keep the last playable header */ }
            if (!_loggedSizeCap)
            {
                _loggedSizeCap = true;
                _log.Warning(_label + " recording stopped: WAV size cap reached.");
            }
        }

        private void StopAtBudgetUnlocked()
        {
            Volatile.Write(ref _stopReason, (int)AudioStopReason.Budget);
            _capturing = false;
            try { _writer?.FlushHeader(); }
            catch { /* keep the last playable header */ }
            if (_loggedBudget)
                return;
            _loggedBudget = true;
            _log.Warning($"{_label} recording stopped: audio disk budget of {_budget?.LimitBytes / (double)AudioAutoSave.BytesPerGb:0.##} GB reached.");
        }

        private void Pump(string wavPath, int epoch, CancellationToken token)
        {
            int consecutiveDeviceRetries = 0;
            while (!token.IsCancellationRequested)
            {
                ILoopbackCapture? capture = null;
                var mix = new byte[MixBufferBytes];
                bool completed = false;
                try
                {
                    capture = _factory.Start();
                    lock (_gate)
                    {
                        if (token.IsCancellationRequested || epoch != Volatile.Read(ref _epoch))
                            return;
                        if (_writer is null)
                        {
                            if (!_segments.Open(wavPath, _budget))
                            {
                                StopAtBudgetUnlocked();
                                return;
                            }
                            _lastSoundMs = Environment.TickCount64;
                            _heardSound = false;
                        }
                        if (_writer!.DataBytes >= _writer.MaxDataBytesLimit)
                        {
                            StopAtSizeCapUnlocked();
                            _capturing = false;
                            return;
                        }
                        if (!PadToTimelineUnlocked(_timeline.PausedLength100ns, token))
                            return;
                        _capturing = true;
                        _apparentlySilent = false;
                    }

                    var adapter = new PcmFormatAdapter(capture.SampleRate, capture.Channels, capture.IsFloat,
                        capture.BitsPerSample, _destinationSampleRate, _destinationChannels);
                    _log.Info($"{_label}: {capture.SampleRate} Hz, {capture.Channels} ch, " +
                        $"{(capture.IsFloat ? "float" : "PCM")}{capture.BitsPerSample} → " +
                        $"{_destinationSampleRate} Hz, {_destinationChannels} ch PCM16.");
                    int mixCap = Math.Max(MixBufferBytes, capture.MaxPacketBytes);
                    if (mix.Length < mixCap)
                        mix = new byte[mixCap];
                    int sourceBlockAlign = capture.Channels * Math.Max(1, capture.BitsPerSample / 8);
                    int maxFrames = Math.Max(1, capture.MaxPacketBytes / sourceBlockAlign);
                    var pcm = new byte[PcmFormatAdapter.MaxOutputBytes(maxFrames, capture.SampleRate,
                        _destinationSampleRate, _destinationChannels)];
                    long now = Environment.TickCount64;
                    long nextTimelinePad = now + TimelinePadIntervalMs;
                    while (!token.IsCancellationRequested)
                    {
                        int bytes = capture.Read(mix, out int frames, out long qpc100ns, out bool discontinuity);
                        if (bytes <= 0 || frames <= 0)
                        {
                            _level *= 0.85f;
                            now = Environment.TickCount64;
                            if (now >= nextTimelinePad)
                            {
                                if (!PadToTimeline(epoch, _timeline.ToTimeline(AudioTimeline.Now100ns() -
                                    TimeSpan.FromMilliseconds(TimelineLatencyAllowanceMs).Ticks), token))
                                    return;
                                nextTimelinePad = now + TimelinePadIntervalMs;
                            }
                            if (!_heardSound && _silentAfterMs > 0
                                && now - _lastSoundMs >= _silentAfterMs)
                                _apparentlySilent = true;
                            Thread.Sleep(PacketPollMs);
                            continue;
                        }
                        consecutiveDeviceRetries = 0;
                        int written = adapter.Convert(mix.AsSpan(0, bytes), frames, pcm);
                        if (written <= 0)
                            continue;
                        long? packetTimeline = qpc100ns >= 0 ? _timeline.ToTimeline(qpc100ns) : null;
                        int trimFrames = 0;
                        lock (_gate)
                        {
                            if (token.IsCancellationRequested || epoch != Volatile.Read(ref _epoch) || _writer is null)
                                return;
                            if (packetTimeline is long time)
                            {
                                long targetFrames = time * _writer.SampleRate / TimeSpan.TicksPerSecond;
                                long deficit = targetFrames - _framesWritten;
                                int gapToleranceFrames = Math.Max(1, _writer.SampleRate * GapToleranceMs / 1000);
                                int driftDropFrames = Math.Max(1, _writer.SampleRate * DriftDropMs / 1000);
                                if (deficit > gapToleranceFrames && !PadFramesUnlocked(deficit, token))
                                    return;
                                else if (deficit < -driftDropFrames)
                                    trimFrames = (int)Math.Min(written / _writer.BlockAlign,
                                        -deficit - gapToleranceFrames);
                            }
                            int outputBytes = written - trimFrames * _writer.BlockAlign;
                            if (outputBytes > 0 && !WritePacketUnlocked(
                                pcm.AsSpan(trimFrames * _writer.BlockAlign, outputBytes)))
                                return;
                            _framesWritten += outputBytes / _writer.BlockAlign;
                        }
                        float peak = PcmConvert.PeakPcm16(pcm.AsSpan(trimFrames * _writer!.BlockAlign,
                            written - trimFrames * _writer.BlockAlign));
                        float cur = _level;
                        _level = peak > cur * 0.7f ? peak : cur * 0.7f;
                        now = Environment.TickCount64;
                        if (peak > ExclusiveModeSilencePeak)
                        {
                            _heardSound = true;
                            _lastSoundMs = now;
                            _apparentlySilent = false;
                        }
                        else if (!_heardSound && _silentAfterMs > 0 && now - _lastSoundMs >= _silentAfterMs)
                            _apparentlySilent = true;
                    }
                    completed = true;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (COMException ex) when (ex.HResult == AudclntDeviceInvalidated || ex.HResult == AudclntResourcesInvalidated)
                {
                    capture?.Dispose();
                    capture = null;
                    _capturing = false;
                    consecutiveDeviceRetries++;
                    if (consecutiveDeviceRetries > MaxDeviceRetries)
                    {
                        _failed = true;
                        Volatile.Write(ref _stopReason, (int)AudioStopReason.Failed);
                        _log.Warning(_label + " capture failed after device invalidation retries: " + ex.Message);
                        return;
                    }
                    _log.Warning($"{_label} device invalidated; retrying capture ({consecutiveDeviceRetries}/{MaxDeviceRetries}).");
                    if (token.WaitHandle.WaitOne(DeviceRetryDelayMs))
                        return;
                }
                catch (Exception ex)
                {
                    _failed = true;
                    Volatile.Write(ref _stopReason, (int)AudioStopReason.Failed);
                    _log.Warning(_label + " capture failed: " + ex.Message);
                    return;
                }
                finally
                {
                    _capturing = false;
                    capture?.Dispose();
                }
                if (completed)
                    return;
            }
        }
    }
}
