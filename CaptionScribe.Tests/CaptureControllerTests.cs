using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CaptionScribe.Core.Logging;
using CaptionScribe.Models;
using CaptionScribe.Services;
using Xunit;

namespace CaptionScribe.Tests
{
    public class CaptureControllerTests : IDisposable
    {
        private readonly string _dir = Directory.CreateTempSubdirectory("CaptionScribeCapture-").FullName;

        public void Dispose() => Directory.Delete(_dir, recursive: true);

        [Fact]
        public void Start_WithoutRegion_DoesNotRun()
        {
            using var controller = new CaptureController(new AppSettings(), NullLog.Instance);
            controller.Start();
            Assert.False(controller.IsRunning);
        }

        [Fact]
        public void UpdateRegion_AndApplySettings_DoNotThrow()
        {
            var settings = new AppSettings { SimilarityThreshold = 0.8 };
            using var controller = new CaptureController(settings, NullLog.Instance);
            controller.UpdateRegion(new CaptureRegion(1, 2, 10, 10));
            settings.SimilarityThreshold = 0.5;
            controller.ApplySettings();
            Assert.False(controller.IsRunning);
        }

        [Fact]
        public void ClearTranscript_OnEmpty_StaysEmpty()
        {
            using var controller = new CaptureController(new AppSettings(), NullLog.Instance);
            controller.ClearTranscript();
            Assert.Equal(0, controller.TranscriptLineCount);
            Assert.Equal("", controller.GetTranscriptText());
        }

        [Fact]
        public void Stop_WhenIdle_IsIdempotent()
        {
            using var controller = new CaptureController(new AppSettings(), NullLog.Instance);
            controller.Stop();
            controller.Stop();
            Assert.False(controller.IsRunning);
        }

        [Fact]
        public void GetCaptureDiagnostics_ReturnsText()
        {
            using var controller = new CaptureController(new AppSettings(), NullLog.Instance);
            Assert.False(string.IsNullOrWhiteSpace(controller.GetCaptureDiagnostics()));
        }

        [Fact]
        public void GetCaptureDiagnostics_IncludesUpdatedRegion()
        {
            using var controller = new CaptureController(new AppSettings(), NullLog.Instance);
            controller.UpdateRegion(new CaptureRegion(10, 20, 30, 40));
            string report = controller.GetCaptureDiagnostics();
            Assert.Contains("30", report);
            Assert.Contains("40", report);
        }

        [Fact]
        public void Clear_WhileRunning_RestartsAudioOnNewStem()
        {
            var settings = new AppSettings
            {
                Region = new CaptureRegion(1, 2, 10, 10),
                EnableCaptureAudio = true,
                AutoSaveDirectory = _dir,
            };
            var loopback = new CountingLoopbackFactory();
            using var controller = new CaptureController(settings, NullLog.Instance, loopback,
                new CountingLoopbackFactory(), _ => Task.CompletedTask);
            controller.Start();
            Assert.True(WaitUntil(() => loopback.StartCount >= 1));
            string oldStem = controller.AutoSavePath;

            controller.ClearTranscript();

            Assert.NotEqual(oldStem, controller.AutoSavePath);
            string newWav = AudioAutoSave.WavPathForTranscript(controller.AutoSavePath);
            Assert.True(WaitUntil(() => File.Exists(newWav) && new FileInfo(newWav).Length >= PcmWavWriter.HeaderSize));
            Assert.True(loopback.StartCount >= 2);
            Assert.True(controller.IsAudioCapturing);
            controller.Stop();
        }

        [Fact]
        public void ApplySettings_UnchangedAudioToggles_DoNotRestartCapture()
        {
            var settings = new AppSettings
            {
                Region = new CaptureRegion(1, 2, 10, 10),
                EnableCaptureAudio = true,
                AutoSaveDirectory = _dir,
            };
            var loopback = new CountingLoopbackFactory();
            var microphone = new CountingLoopbackFactory();
            using var controller = new CaptureController(settings, NullLog.Instance, loopback,
                microphone, _ => Task.CompletedTask);
            controller.Start();
            Assert.True(WaitUntil(() => loopback.StartCount == 1));

            settings.SimilarityThreshold = 0.7;
            controller.ApplySettings();
            Thread.Sleep(50);

            Assert.Equal(1, loopback.StartCount);
            settings.EnableMicrophoneCapture = true;
            controller.ApplySettings();
            Assert.True(WaitUntil(() => microphone.StartCount == 1));
            Assert.Equal(1, loopback.StartCount);
            controller.Stop();
            controller.Start();
            Assert.True(WaitUntil(() => loopback.StartCount == 2));
            Assert.True(WaitUntil(() => microphone.StartCount == 2));
            controller.Stop();
        }

        [Fact]
        public void AudioBudgetReached_StopsAudioButKeepsCaptionLoopRunning()
        {
            var settings = new AppSettings
            {
                Region = new CaptureRegion(1, 2, 10, 10),
                EnableCaptureAudio = true,
                AutoSaveDirectory = _dir,
            };
            using var controller = new CaptureController(settings, NullLog.Instance,
                new BudgetCaptureFactory(), new CountingLoopbackFactory(), _ => Task.CompletedTask,
                audioBudgetBytes: 10_000);

            controller.Start();
            Assert.True(WaitUntil(() => controller.AudioStopReason == AudioStopReason.Budget));

            Assert.True(controller.IsRunning);
            Assert.False(controller.IsAudioCapturing);
            controller.Stop();
        }

        [Fact]
        public void GetExportSnapshot_FreezesBothStreamsWhileCaptureContinues()
        {
            var settings = new AppSettings
            {
                Region = new CaptureRegion(1, 2, 10, 10),
                EnableCaptureAudio = true,
                EnableMicrophoneCapture = true,
                AutoSaveDirectory = _dir
            };
            using var controller = new CaptureController(settings, NullLog.Instance,
                new BudgetCaptureFactory(), new BudgetCaptureFactory(), _ => Task.CompletedTask);
            controller.Start();
            var roster = new FakeParticipantCollector { Count = 2 };
            TranscriptSnapshot snapshot = default;
            Assert.True(WaitUntil(() =>
            {
                snapshot = controller.GetExportSnapshot(roster);
                return snapshot.AudioWavPaths.Count > 0 && snapshot.MicWavPaths.Count > 0;
            }));
            roster.Count = 3;
            long playback = Assert.Single(snapshot.PlaybackLengths!);
            long mic = Assert.Single(snapshot.MicLengths!);
            Assert.True(WaitUntil(() => new FileInfo(snapshot.AudioWavPath!).Length > playback + PcmWavWriter.HeaderSize
                && new FileInfo(snapshot.MicWavPath!).Length > mic + PcmWavWriter.HeaderSize));
            using var export = new AudioExport(snapshot.AudioWavPaths, snapshot.MicWavPaths,
                snapshot.PlaybackLengths, snapshot.MicLengths);
            var result = export.SaveListeningFiles(Path.Combine(_dir, "meeting"), _dir, (_, _) => false);
            Assert.Equal(Math.Max(playback, mic * 2) + PcmWavWriter.HeaderSize, new FileInfo(result.Path!).Length);
            Assert.Equal(2, snapshot.Participants.Count);
            Assert.True(controller.IsRunning);
        }

        [Fact]
        public void Dispose_ActiveRecording_FinalizesAndReleasesBothWavs()
        {
            var settings = new AppSettings
            {
                Region = new CaptureRegion(1, 2, 10, 10),
                EnableCaptureAudio = true,
                EnableMicrophoneCapture = true,
                AutoSaveDirectory = _dir,
            };
            using (var controller = new CaptureController(settings, NullLog.Instance,
                new BudgetCaptureFactory(), new BudgetCaptureFactory(), _ => Task.CompletedTask))
            {
                controller.Start();
                Assert.True(WaitUntil(() => Directory.GetFiles(_dir, "*.wav").Length == 2 &&
                    Array.TrueForAll(Directory.GetFiles(_dir, "*.wav"), p => new FileInfo(p).Length > PcmWavWriter.HeaderSize)));
            }
            foreach (string path in Directory.GetFiles(_dir, "*.wav"))
            {
                using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
                stream.Position = 40;
                using var reader = new BinaryReader(stream);
                Assert.Equal(stream.Length - PcmWavWriter.HeaderSize, reader.ReadUInt32());
            }
        }

        private static bool WaitUntil(Func<bool> condition)
        {
            for (int i = 0; i < 200; i++)
            {
                if (condition()) return true;
                Thread.Sleep(5);
            }
            return condition();
        }

        private sealed class CountingLoopbackFactory : ILoopbackCaptureFactory
        {
            private int _startCount;
            public int StartCount => Volatile.Read(ref _startCount);
            public ILoopbackCapture Start()
            {
                Interlocked.Increment(ref _startCount);
                return new SilentCapture();
            }
        }

        private sealed class SilentCapture : ILoopbackCapture
        {
            public int SampleRate => 8000;
            public int Channels => 1;
            public bool IsFloat => false;
            public int BitsPerSample => 16;
            public int MaxPacketBytes => 4096;
            public int Read(byte[] buffer, out int frames, out long qpc100ns, out bool discontinuity)
            {
                frames = 0;
                qpc100ns = -1;
                discontinuity = false;
                Thread.Sleep(2);
                return 0;
            }
            public void Dispose() { }
        }

        private sealed class BudgetCaptureFactory : ILoopbackCaptureFactory
        {
            public ILoopbackCapture Start() => new BudgetCapture();
        }

        private sealed class BudgetCapture : ILoopbackCapture
        {
            private readonly byte[] _packet = new byte[1600];
            public int SampleRate => 8000;
            public int Channels => 1;
            public bool IsFloat => false;
            public int BitsPerSample => 16;
            public int MaxPacketBytes => _packet.Length;
            public int Read(byte[] buffer, out int frames, out long qpc100ns, out bool discontinuity)
            {
                Buffer.BlockCopy(_packet, 0, buffer, 0, _packet.Length);
                frames = _packet.Length / sizeof(short);
                qpc100ns = -1;
                discontinuity = false;
                Thread.Sleep(1);
                return _packet.Length;
            }
            public void Dispose() { }
        }
    }
}
