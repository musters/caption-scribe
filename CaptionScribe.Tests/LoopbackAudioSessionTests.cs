using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using CaptionScribe.Core.Logging;
using CaptionScribe.Services;
using Xunit;

namespace CaptionScribe.Tests
{
    public class LoopbackAudioSessionTests : IDisposable
    {
        private readonly string _dir =
            Path.Combine(Path.GetTempPath(), "CaptionScribeLoopback", Guid.NewGuid().ToString("N"));

        public LoopbackAudioSessionTests() => Directory.CreateDirectory(_dir);

        [Fact]
        public void DefaultSilenceDetectionWindow_IsThreeMinutes()
        {
            Assert.Equal(TimeSpan.FromMinutes(3), LoopbackAudioSession.DefaultSilentAfter);
        }

        [Fact]
        public void Start_CreatesWav_PauseKeepsFile_ResumeAddsSilence()
        {
            string path = Path.Combine(_dir, "scribe-1.wav");
            using var session = new LoopbackAudioSession(NullLog.Instance, new SilentLoopbackFactory());
            session.EnqueueStart(path);
            session.WaitForIdle();
            WaitForFile(path);

            long afterStart = new FileInfo(path).Length;
            Assert.True(afterStart >= PcmWavWriter.HeaderSize);

            session.EnqueuePause();
            session.WaitForIdle();
            long afterPause = new FileInfo(path).Length;

            session.EnqueueStart(path);
            session.WaitForIdle();
            Thread.Sleep(50);

            Assert.True(new FileInfo(path).Length >= afterPause + 12_000);
            Assert.True(afterPause >= afterStart);
        }

        [Fact]
        public void Pause_DoesNotStartAnUnboundedFinalGapFill()
        {
            string path = Path.Combine(_dir, "scribe-gap.wav");
            var timeline = new AudioTimeline();
            timeline.Resume(TimeSpan.Zero);
            using var session = new LoopbackAudioSession(NullLog.Instance, new OneShotLoudFactory(),
                destinationSampleRate: 8000, destinationChannels: 1, timeline: timeline);
            session.EnqueueStart(path);
            Assert.True(WaitUntil(() => session.HasRecordedAudio));
            timeline.Pause();
            timeline.Resume(TimeSpan.FromMinutes(1));
            timeline.Pause();
            session.EnqueuePause();
            session.WaitForIdle();
            Assert.True(new FileInfo(path).Length < 8000 * sizeof(short) * 2);
            session.EnqueueClose();
            Assert.False(session.HasRecordedAudio);
        }

        [Fact]
        public void DisabledStream_LaterStopDoesNotPadInactiveTime()
        {
            string path = Path.Combine(_dir, "scribe-off.wav");
            var timeline = new AudioTimeline();
            timeline.Resume(TimeSpan.Zero);
            using var session = new LoopbackAudioSession(NullLog.Instance, new OneShotLoudFactory(),
                destinationSampleRate: 8000, destinationChannels: 1, timeline: timeline);
            session.EnqueueStart(path);
            Assert.True(WaitUntil(() => session.HasRecordedAudio));
            session.EnqueuePause();
            session.WaitForIdle();
            long length = new FileInfo(path).Length;
            timeline.Pause();
            timeline.Resume(TimeSpan.FromMilliseconds(700));
            timeline.Pause();
            session.EnqueuePause();
            session.WaitForIdle();
            Assert.Equal(length, new FileInfo(path).Length);
        }

        [Fact]
        public void Close_ThenStart_UsesAFreshWriter()
        {
            string first = Path.Combine(_dir, "scribe-a.wav");
            string second = Path.Combine(_dir, "scribe-b.wav");
            using var session = new LoopbackAudioSession(NullLog.Instance, new SilentLoopbackFactory());
            session.EnqueueStart(first);
            session.WaitForIdle();
            WaitForFile(first);

            session.EnqueueClose();
            session.WaitForIdle();
            session.EnqueueStart(second);
            session.WaitForIdle();
            WaitForFile(second);
            Assert.True(File.Exists(second));
        }

        [Fact]
        public void SilentCapture_MarksApparentlySilent()
        {
            string path = Path.Combine(_dir, "scribe-silent.wav");
            using var session = new LoopbackAudioSession(NullLog.Instance, new SilentLoopbackFactory(),
                silentAfter: TimeSpan.FromMilliseconds(80));
            session.EnqueueStart(path);
            session.WaitForIdle();
            WaitForFile(path);
            Thread.Sleep(150);
            Assert.True(session.ApparentlySilent);
        }

        [Fact]
        public void HeardSound_DoesNotMarkSilentDuringQuiet()
        {
            string path = Path.Combine(_dir, "scribe-heard.wav");
            using var session = new LoopbackAudioSession(NullLog.Instance, new OneShotLoudFactory(),
                silentAfter: TimeSpan.FromMilliseconds(80));
            session.EnqueueStart(path);
            session.WaitForIdle();
            WaitForFile(path);
            Thread.Sleep(150);
            Assert.False(session.ApparentlySilent);
        }

        [Fact]
        public void QuietButNonZero_DoesNotMarkUnavailable()
        {
            string path = Path.Combine(_dir, "scribe-quiet.wav");
            using var session = new LoopbackAudioSession(NullLog.Instance, new OneShotLoudFactory(sample: 100),
                silentAfter: TimeSpan.FromMilliseconds(80));
            session.EnqueueStart(path);
            session.WaitForIdle();
            WaitForFile(path);
            Thread.Sleep(150);
            Assert.False(session.ApparentlySilent);
        }

        [Fact]
        public void ResumeAfterHeardSound_DoesNotRearmSilenceDetection()
        {
            string path = Path.Combine(_dir, "scribe-resume-heard.wav");
            using var session = new LoopbackAudioSession(NullLog.Instance, new OneShotThenSilentFactory(),
                silentAfter: TimeSpan.FromMilliseconds(80));
            session.EnqueueStart(path);
            session.WaitForIdle();
            WaitForFile(path);
            session.EnqueuePause();
            session.WaitForIdle();
            session.EnqueueStart(path);
            session.WaitForIdle();
            Thread.Sleep(150);
            Assert.False(session.ApparentlySilent);
        }

        [Fact]
        public void Start_WhenFactoryThrows_FailsSoft()
        {
            using var session = new LoopbackAudioSession(NullLog.Instance, new ThrowingLoopbackFactory());
            session.EnqueueStart(Path.Combine(_dir, "scribe-x.wav"));
            session.WaitForIdle();
            Thread.Sleep(50);
            Assert.True(session.Failed);
            Assert.False(session.IsCapturing);
        }

        [Fact]
        public void LoopbackGap_IsFilledWithSilence()
        {
            const int rate = 8000;
            var timeline = new AudioTimeline();
            timeline.Resume(TimeSpan.Zero);
            long qpcStart = AudioTimeline.Now100ns();
            var first = Enumerable.Repeat((short)12000, 100).ToArray();
            var second = Enumerable.Repeat((short)14000, 100).ToArray();
            string path = Path.Combine(_dir, "scribe-gap.wav");
            var factory = new PacketFactory(new PacketCapture(rate, first, qpcStart,
                second, qpcStart + TimeSpan.FromMilliseconds(500).Ticks));
            using var session = new LoopbackAudioSession(NullLog.Instance, factory,
                destinationSampleRate: rate, destinationChannels: 1, timeline: timeline);

            session.EnqueueStart(path);
            WaitForLength(path, PcmWavWriter.HeaderSize + 4000 * sizeof(short));
            session.EnqueuePause();
            session.WaitForIdle();

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new BinaryReader(stream);
            stream.Position = 40;
            uint dataBytes = reader.ReadUInt32();
            Assert.InRange(dataBytes / sizeof(short), 4000u - 160, 4000u + 160);
            stream.Position = PcmWavWriter.HeaderSize + 100 * sizeof(short);
            var gap = new byte[3800 * sizeof(short)];
            Assert.Equal(gap.Length, stream.Read(gap));
            Assert.All(gap, value => Assert.Equal((byte)0, value));
            int firstAudibleFrame = -1;
            for (int frame = 3900; frame < dataBytes / sizeof(short); frame++)
            {
                stream.Position = PcmWavWriter.HeaderSize + frame * sizeof(short);
                if (reader.ReadInt16() != 0)
                {
                    firstAudibleFrame = frame;
                    break;
                }
            }
            Assert.InRange(firstAudibleFrame, 3900, 4160);
        }

        [Fact]
        public void MicrophoneStartedLate_GetsHeadSilence()
        {
            const int rate = 8000;
            var timeline = new AudioTimeline();
            timeline.Resume(TimeSpan.Zero);
            long qpcStart = AudioTimeline.Now100ns();
            string path = Path.Combine(_dir, "scribe-late-mic.wav");
            var samples = Enumerable.Repeat((short)5000, 100).ToArray();
            var factory = new PacketFactory(new PacketCapture(rate, samples,
                qpcStart + TimeSpan.FromMilliseconds(500).Ticks, Array.Empty<short>(), -1));
            using var session = new LoopbackAudioSession(NullLog.Instance, factory,
                destinationSampleRate: rate, destinationChannels: 1, timeline: timeline);

            session.EnqueueStart(path);
            WaitForLength(path, PcmWavWriter.HeaderSize + 4100 * sizeof(short));
            session.EnqueuePause();
            session.WaitForIdle();

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new BinaryReader(stream);
            stream.Position = PcmWavWriter.HeaderSize;
            for (int frame = 0; frame < 4000; frame++)
                Assert.Equal((short)0, reader.ReadInt16());
            Assert.InRange(reader.ReadInt16(), (short)4998, (short)5000);
        }

        [Fact]
        public void PauseResume_LoopbackAndMicRemainAligned()
        {
            const int rate = 8000;
            var timeline = new AudioTimeline();
            timeline.Resume(TimeSpan.Zero);
            string loopPath = Path.Combine(_dir, "scribe-aligned.wav");
            string micPath = Path.Combine(_dir, "scribe-aligned-mic.wav");
            using var loop = new LoopbackAudioSession(NullLog.Instance, new ClockedCaptureFactory(rate),
                destinationSampleRate: rate, destinationChannels: 1, timeline: timeline);
            using var mic = new LoopbackAudioSession(NullLog.Instance, new ClockedCaptureFactory(rate), "Microphone",
                destinationSampleRate: rate, destinationChannels: 1, timeline: timeline);

            loop.EnqueueStart(loopPath);
            mic.EnqueueStart(micPath);
            Assert.True(WaitUntil(() => loop.IsCapturing && mic.IsCapturing));
            Thread.Sleep(100);
            timeline.Pause();
            loop.EnqueuePause();
            mic.EnqueuePause();
            loop.WaitForIdle();
            mic.WaitForIdle();

            timeline.Resume(LoopbackAudioSession.PauseSilence);
            loop.EnqueueStart(loopPath);
            mic.EnqueueStart(micPath);
            Assert.True(WaitUntil(() => loop.IsCapturing && mic.IsCapturing));
            Thread.Sleep(100);
            timeline.Pause();
            loop.EnqueuePause();
            mic.EnqueuePause();
            loop.WaitForIdle();
            mic.WaitForIdle();

            long loopFrames = ReadDataBytes(loopPath) / sizeof(short);
            long micFrames = ReadDataBytes(micPath) / sizeof(short);
            Assert.InRange(Math.Abs(loopFrames - micFrames), 0, rate / 50);
        }

        [Fact]
        public void SizeCap_SetsStopReason_AndLeavesBoundedWav()
        {
            const uint capBytes = 160_000;
            string path = Path.Combine(_dir, "scribe-cap.wav");
            using var session = new LoopbackAudioSession(NullLog.Instance, new RepeatingToneFactory(8000),
                destinationSampleRate: 8000, destinationChannels: 1, writerMaxDataBytes: capBytes);

            session.EnqueueStart(path);
            for (int i = 0; i < 200 && session.StopReason != AudioStopReason.SizeCap; i++)
                Thread.Sleep(5);
            session.EnqueuePause();
            session.WaitForIdle();

            Assert.Equal(AudioStopReason.SizeCap, session.StopReason);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new BinaryReader(stream);
            stream.Position = 40;
            Assert.InRange(reader.ReadUInt32(), 1u, capBytes);
        }

        [Fact]
        public void SegmentLimit_RollsToPart2WithPlayableHeaders()
        {
            string path = Path.Combine(_dir, "scribe-roll.wav");
            using var session = new LoopbackAudioSession(NullLog.Instance, new RepeatingToneFactory(8000),
                destinationSampleRate: 8000, destinationChannels: 1, segmentBytes: 3200);

            session.EnqueueStart(path);
            string second = Path.Combine(_dir, "scribe-roll-part2.wav");
            Assert.True(WaitUntil(() => File.Exists(second)));
            session.EnqueuePause();
            session.WaitForIdle();

            Assert.Contains(path, session.SnapshotWavPaths());
            Assert.Contains(second, session.SnapshotWavPaths());
            Assert.True(new FileInfo(path).Length <= PcmWavWriter.HeaderSize + 3200);
            Assert.True(new FileInfo(second).Length > PcmWavWriter.HeaderSize);
            Assert.Equal(0u, ReadDataBytes(path) % 2);
            Assert.Equal(0u, ReadDataBytes(second) % 2);
        }

        [Fact]
        public void Budget_ExhaustedAtStart_SkipsDeviceAndResumesAfterSpaceFreed()
        {
            int scans = 0;
            long used = 1_000_000;
            using var budget = new AudioDiskBudget(() => _dir, used, NullLog.Instance, _ =>
            {
                Interlocked.Increment(ref scans);
                return used;
            });
            var factory = new ChangingFormatFactory();
            using var session = new LoopbackAudioSession(NullLog.Instance, factory);
            string path = Path.Combine(_dir, "scribe-play.wav");
            session.EnqueueStart(path, budget);
            session.WaitForIdle();
            Assert.Equal(0, factory.StartCount);
            Assert.Equal(AudioStopReason.Budget, session.StopReason);

            used = 0;
            session.EnqueueStart(path, budget);
            Assert.True(WaitUntil(() => session.IsCapturing && budget.UsedBytes > 1000));
            Assert.Equal(AudioStopReason.None, session.StopReason);
            Assert.Equal(2, scans);
        }

        [Fact]
        public void Budget_RolloverRejected_ResumePreservesFirstPart()
        {
            string path = Path.Combine(_dir, "scribe-resume.wav");
            using var budget = new AudioDiskBudget(() => _dir, 3200 + PcmWavWriter.HeaderSize, NullLog.Instance);
            using var session = new LoopbackAudioSession(NullLog.Instance, new RepeatingToneFactory(8000),
                destinationSampleRate: 8000, destinationChannels: 1, segmentBytes: 3200);
            session.EnqueueStart(path, budget);
            Assert.True(WaitUntil(() => session.StopReason == AudioStopReason.Budget));
            session.EnqueuePause();
            session.WaitForIdle();
            Assert.Equal(3200u, ReadDataBytes(path));
            budget.SetLimit(1_000_000);
            session.EnqueueStart(path, budget);
            Assert.True(WaitUntil(() => File.Exists(Path.Combine(_dir, "scribe-resume-part2.wav"))));
            Assert.Equal(3200u, ReadDataBytes(path));
        }

        [Fact]
        public void DiskBudget_StopsWritesAtOrBelowBudget()
        {
            const long budgetBytes = 10_000;
            string path = Path.Combine(_dir, "scribe-budget.wav");
            var budget = new AudioDiskBudget(() => _dir, budgetBytes, NullLog.Instance, _ => 0);
            using var session = new LoopbackAudioSession(NullLog.Instance, new RepeatingToneFactory(8000),
                destinationSampleRate: 8000, destinationChannels: 1);

            session.EnqueueStart(path, budget);
            for (int i = 0; i < 200 && session.StopReason != AudioStopReason.Budget; i++)
                Thread.Sleep(5);
            session.EnqueuePause();
            session.WaitForIdle();

            Assert.Equal(AudioStopReason.Budget, session.StopReason);
            Assert.False(session.Failed);
            Assert.InRange(budget.UsedBytes, 1, budgetBytes);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new BinaryReader(stream);
            stream.Position = 40;
            Assert.InRange(reader.ReadUInt32(), 1u, (uint)budgetBytes);
        }

        [Fact]
        public void DeviceInvalidation_ReopensCaptureAndContinuesSameWav()
        {
            string path = Path.Combine(_dir, "scribe-device-retry.wav");
            var factory = new InvalidateThenRecoverFactory();
            using var session = new LoopbackAudioSession(NullLog.Instance, factory,
                destinationSampleRate: 8000, destinationChannels: 1);

            session.EnqueueStart(path);
            Assert.True(WaitUntil(() => factory.StartCount >= 2 && session.IsCapturing));
            long beforePause = new FileInfo(path).Length;
            session.EnqueuePause();
            session.WaitForIdle();

            Assert.False(session.Failed);
            Assert.Equal(AudioStopReason.None, session.StopReason);
            Assert.True(factory.StartCount >= 2);
            Assert.True(new FileInfo(path).Length >= beforePause);
        }

        [Fact]
        public void PauseThenStart_WithSlowPumpNeverOverlapsCaptures()
        {
            var factory = new SlowCaptureFactory();
            using var session = new LoopbackAudioSession(NullLog.Instance, factory);
            string path = Path.Combine(_dir, "scribe-slow-pump.wav");

            session.EnqueueStart(path);
            Assert.True(WaitUntil(() => factory.StartCount == 1));
            session.EnqueuePause();
            session.EnqueueStart(path);
            session.WaitForIdle();
            Assert.True(WaitUntil(() => factory.StartCount == 2));

            Assert.Equal(1, factory.MaxLiveCaptures);
            session.EnqueuePause();
            session.WaitForIdle();
        }

        [Fact]
        public void ResumeWithDifferentRateAndChannels_KeepsOriginalWavFormat()
        {
            string path = Path.Combine(_dir, "scribe-format-change.wav");
            var factory = new ChangingFormatFactory();
            using var session = new LoopbackAudioSession(NullLog.Instance, factory,
                destinationSampleRate: 8000, destinationChannels: 1);

            session.EnqueueStart(path);
            Assert.True(WaitUntil(() => File.Exists(path) && new FileInfo(path).Length > PcmWavWriter.HeaderSize));
            session.EnqueuePause();
            session.WaitForIdle();
            long firstLength = new FileInfo(path).Length;

            session.EnqueueStart(path);
            Assert.True(WaitUntil(() => factory.StartCount == 2 && new FileInfo(path).Length > firstLength));
            session.EnqueuePause();
            session.WaitForIdle();

            Assert.False(session.Failed);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new BinaryReader(stream);
            stream.Position = 22;
            Assert.Equal((ushort)1, reader.ReadUInt16());
            Assert.Equal(8000, reader.ReadInt32());
        }

        private static void WaitForFile(string path)
        {
            for (int i = 0; i < 50; i++)
            {
                if (File.Exists(path) && new FileInfo(path).Length >= PcmWavWriter.HeaderSize)
                    return;
                Thread.Sleep(20);
            }
            Assert.Fail("WAV was not created.");
        }

        private static void WaitForLength(string path, long length)
        {
            for (int i = 0; i < 100; i++)
            {
                if (File.Exists(path) && new FileInfo(path).Length >= length)
                    return;
                Thread.Sleep(10);
            }
            Assert.Fail("WAV did not reach the expected timeline length.");
        }

        private static bool WaitUntil(Func<bool> condition)
        {
            for (int i = 0; i < 1000; i++)
            {
                if (condition()) return true;
                Thread.Sleep(5);
            }
            return condition();
        }

        private static uint ReadDataBytes(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new BinaryReader(stream);
            stream.Position = 40;
            return reader.ReadUInt32();
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
        }

        private sealed class SilentLoopbackFactory : ILoopbackCaptureFactory
        {
            public ILoopbackCapture Start() => new SilentLoopback();
        }

        private sealed class OneShotLoudFactory : ILoopbackCaptureFactory
        {
            private readonly short _sample;
            public OneShotLoudFactory(short sample = 20000) => _sample = sample;
            public ILoopbackCapture Start() => new OneShotLoud(_sample);
        }

        private sealed class OneShotLoud : ILoopbackCapture
        {
            private readonly short _sample;
            private int _reads;
            public OneShotLoud(short sample) => _sample = sample;
            public int SampleRate => 8000;
            public int Channels => 1;
            public bool IsFloat => false;
            public int BitsPerSample => 16;
            public int MaxPacketBytes => 4096;

            public int Read(byte[] buffer, out int frames, out long qpc100ns, out bool discontinuity)
            {
                qpc100ns = -1;
                discontinuity = false;
                if (_reads++ == 0)
                {
                    frames = 1;
                    BitConverter.GetBytes(_sample).CopyTo(buffer, 0);
                    return 2;
                }
                frames = 0;
                Thread.Sleep(15);
                return 0;
            }

            public void Dispose() { }
        }

        private sealed class OneShotThenSilentFactory : ILoopbackCaptureFactory
        {
            private int _starts;
            public ILoopbackCapture Start()
                => Interlocked.Increment(ref _starts) == 1 ? new OneShotLoud(20000) : new SilentLoopback();
        }

        private sealed class ThrowingLoopbackFactory : ILoopbackCaptureFactory
        {
            public ILoopbackCapture Start() => throw new InvalidOperationException("no device");
        }

        private sealed class PacketFactory : ILoopbackCaptureFactory
        {
            private readonly ILoopbackCapture _capture;
            public PacketFactory(ILoopbackCapture capture) => _capture = capture;
            public ILoopbackCapture Start() => _capture;
        }

        private sealed class RepeatingToneFactory : ILoopbackCaptureFactory
        {
            private readonly int _sampleRate;
            public RepeatingToneFactory(int sampleRate) => _sampleRate = sampleRate;
            public ILoopbackCapture Start() => new RepeatingToneCapture(_sampleRate);
        }

        private sealed class InvalidateThenRecoverFactory : ILoopbackCaptureFactory
        {
            private int _startCount;
            public int StartCount => Volatile.Read(ref _startCount);
            public ILoopbackCapture Start()
                => Interlocked.Increment(ref _startCount) == 1
                    ? new InvalidateAfterOnePacketCapture()
                    : new RepeatingToneCapture(8000);
        }

        private sealed class InvalidateAfterOnePacketCapture : ILoopbackCapture
        {
            private bool _sentPacket;
            public int SampleRate => 8000;
            public int Channels => 1;
            public bool IsFloat => false;
            public int BitsPerSample => 16;
            public int MaxPacketBytes => 160;
            public int Read(byte[] buffer, out int frames, out long qpc100ns, out bool discontinuity)
            {
                if (_sentPacket)
                    throw new COMException("device removed", unchecked((int)0x88890004));
                _sentPacket = true;
                frames = 80;
                qpc100ns = -1;
                discontinuity = false;
                Array.Clear(buffer, 0, MaxPacketBytes);
                return MaxPacketBytes;
            }
            public void Dispose() { }
        }

        private sealed class ClockedCaptureFactory : ILoopbackCaptureFactory
        {
            private readonly int _sampleRate;
            public ClockedCaptureFactory(int sampleRate) => _sampleRate = sampleRate;
            public ILoopbackCapture Start() => new ClockedCapture(_sampleRate);
        }

        private sealed class SlowCaptureFactory : ILoopbackCaptureFactory
        {
            private int _startCount;
            private int _liveCaptures;
            private int _maxLiveCaptures;
            public int StartCount => Volatile.Read(ref _startCount);
            public int MaxLiveCaptures => Volatile.Read(ref _maxLiveCaptures);
            public ILoopbackCapture Start()
            {
                Interlocked.Increment(ref _startCount);
                int live = Interlocked.Increment(ref _liveCaptures);
                int observed;
                while (live > (observed = Volatile.Read(ref _maxLiveCaptures))
                    && Interlocked.CompareExchange(ref _maxLiveCaptures, live, observed) != observed) { }
                return new SlowCapture(() => Interlocked.Decrement(ref _liveCaptures));
            }
        }

        private sealed class SlowCapture : ILoopbackCapture
        {
            private readonly Action _onDispose;
            private bool _disposed;
            public SlowCapture(Action onDispose) => _onDispose = onDispose;
            public int SampleRate => 8000;
            public int Channels => 1;
            public bool IsFloat => false;
            public int BitsPerSample => 16;
            public int MaxPacketBytes => 4096;
            public int Read(byte[] buffer, out int frames, out long qpc100ns, out bool discontinuity)
            {
                Thread.Sleep(300);
                frames = 0;
                qpc100ns = -1;
                discontinuity = false;
                return 0;
            }
            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                _onDispose();
            }
        }

        private sealed class ChangingFormatFactory : ILoopbackCaptureFactory
        {
            private int _startCount;
            public int StartCount => Volatile.Read(ref _startCount);
            public ILoopbackCapture Start()
                => Interlocked.Increment(ref _startCount) == 1
                    ? new FormatPacketCapture(8000, 1)
                    : new FormatPacketCapture(16000, 6);
        }

        private sealed class FormatPacketCapture : ILoopbackCapture
        {
            private readonly byte[] _packet;
            private bool _sent;
            public FormatPacketCapture(int sampleRate, int channels)
            {
                SampleRate = sampleRate;
                Channels = channels;
                IsFloat = channels > 2;
                BitsPerSample = IsFloat ? 32 : 16;
                int frames = 100;
                _packet = new byte[frames * channels * (BitsPerSample / 8)];
                if (IsFloat)
                {
                    for (int frame = 0; frame < frames; frame++)
                        for (int channel = 0; channel < channels; channel++)
                            BitConverter.GetBytes(channel < 2 ? 0.1f : 0f)
                                .CopyTo(_packet, (frame * channels + channel) * sizeof(float));
                }
                else
                {
                    for (int frame = 0; frame < frames; frame++)
                        BitConverter.GetBytes((short)1000).CopyTo(_packet, frame * sizeof(short));
                }
                MaxPacketBytes = _packet.Length;
            }
            public int SampleRate { get; }
            public int Channels { get; }
            public bool IsFloat { get; }
            public int BitsPerSample { get; }
            public int MaxPacketBytes { get; }
            public int Read(byte[] buffer, out int frames, out long qpc100ns, out bool discontinuity)
            {
                qpc100ns = -1;
                discontinuity = false;
                if (_sent)
                {
                    frames = 0;
                    Thread.Sleep(5);
                    return 0;
                }
                _sent = true;
                frames = _packet.Length / (Channels * (BitsPerSample / 8));
                Buffer.BlockCopy(_packet, 0, buffer, 0, _packet.Length);
                return _packet.Length;
            }
            public void Dispose() { }
        }

        private sealed class ClockedCapture : ILoopbackCapture
        {
            private readonly short[] _samples;
            public ClockedCapture(int sampleRate)
            {
                SampleRate = sampleRate;
                _samples = Enumerable.Repeat((short)3000, sampleRate / 100).ToArray();
            }
            public int SampleRate { get; }
            public int Channels => 1;
            public bool IsFloat => false;
            public int BitsPerSample => 16;
            public int MaxPacketBytes => _samples.Length * sizeof(short);
            public int Read(byte[] buffer, out int frames, out long qpc100ns, out bool discontinuity)
            {
                frames = _samples.Length;
                qpc100ns = AudioTimeline.Now100ns();
                discontinuity = false;
                Buffer.BlockCopy(_samples, 0, buffer, 0, MaxPacketBytes);
                Thread.Sleep(5);
                return MaxPacketBytes;
            }
            public void Dispose() { }
        }

        private sealed class RepeatingToneCapture : ILoopbackCapture
        {
            private readonly short[] _samples;
            public RepeatingToneCapture(int sampleRate)
            {
                SampleRate = sampleRate;
                _samples = Enumerable.Repeat((short)1000, sampleRate / 10).ToArray();
            }
            public int SampleRate { get; }
            public int Channels => 1;
            public bool IsFloat => false;
            public int BitsPerSample => 16;
            public int MaxPacketBytes => _samples.Length * sizeof(short);
            public int Read(byte[] buffer, out int frames, out long qpc100ns, out bool discontinuity)
            {
                frames = _samples.Length;
                qpc100ns = -1;
                discontinuity = false;
                Buffer.BlockCopy(_samples, 0, buffer, 0, MaxPacketBytes);
                return MaxPacketBytes;
            }
            public void Dispose() { }
        }

        private sealed class PacketCapture : ILoopbackCapture
        {
            private readonly short[][] _samples;
            private readonly long[] _qpc;
            private int _index;

            public PacketCapture(int sampleRate, short[] first, long firstQpc, short[] second, long secondQpc)
            {
                SampleRate = sampleRate;
                _samples = new[] { first, second };
                _qpc = new[] { firstQpc, secondQpc };
            }

            public int SampleRate { get; }
            public int Channels => 1;
            public bool IsFloat => false;
            public int BitsPerSample => 16;
            public int MaxPacketBytes => 4096;

            public int Read(byte[] buffer, out int frames, out long qpc100ns, out bool discontinuity)
            {
                discontinuity = false;
                if (_index >= _samples.Length)
                {
                    frames = 0;
                    qpc100ns = -1;
                    Thread.Sleep(2);
                    return 0;
                }
                var samples = _samples[_index];
                qpc100ns = _qpc[_index++];
                frames = samples.Length;
                Buffer.BlockCopy(samples, 0, buffer, 0, samples.Length * sizeof(short));
                return samples.Length * sizeof(short);
            }

            public void Dispose() { }
        }

        private sealed class SilentLoopback : ILoopbackCapture
        {
            public int SampleRate => 8000;
            public int Channels => 1;
            public bool IsFloat => false;
            public int BitsPerSample => 16;
            public int MaxPacketBytes => 4096;

            public int Read(byte[] buffer, out int frames, out long qpc100ns, out bool discontinuity)
            {
                qpc100ns = -1;
                discontinuity = false;
                frames = 0;
                Thread.Sleep(15);
                return 0;
            }

            public void Dispose() { }
        }
    }
}
