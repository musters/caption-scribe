using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CaptionScribe.Core.Logging;
using CaptionScribe.Services;
using Xunit;

namespace CaptionScribe.Tests
{
    public class AudioDiskBudgetTests : IDisposable
    {
        private static readonly TimeSpan TestReconcileInterval = TimeSpan.FromMilliseconds(20);
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "CaptionScribeBudget-" + Guid.NewGuid().ToString("N"));

        public AudioDiskBudgetTests() => Directory.CreateDirectory(_dir);

        [Fact]
        public void TryReserve_StopsAtLimit_Atomic()
        {
            var budget = New(1_000_000);
            int accepted = 0;
            Parallel.For(0, 512, _ =>
            {
                if (budget.TryReserve(4000))
                    Interlocked.Increment(ref accepted);
            });

            Assert.Equal(250, accepted);
            Assert.Equal(1_000_000, budget.UsedBytes);
            Assert.False(budget.TryReserve(1));
        }

        [Fact]
        public void Reconcile_CountsAudioAndTempsButIgnoresTextAndOtherFiles()
        {
            File.WriteAllBytes(Path.Combine(_dir, "scribe-20261020-143004.wav"), new byte[3]);
            File.WriteAllBytes(Path.Combine(_dir, "scribe-20261020-143004-mic.wav"), new byte[5]);
            File.WriteAllBytes(Path.Combine(_dir, "scribe-20261020-143004-part2.wav"), new byte[7]);
            File.WriteAllBytes(Path.Combine(_dir, "export-bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb.tmp.wav"), new byte[11]);
            File.WriteAllBytes(Path.Combine(_dir, "scribe-20261020-143004.txt"), new byte[13]);
            File.WriteAllBytes(Path.Combine(_dir, "other.wav"), new byte[17]);
            var budget = New(1_000_000);

            budget.Reconcile();

            Assert.Equal(26, budget.UsedBytes);
        }

        [Fact]
        public void NearLimit_AtNinetyPercent_AndSetLimitCanExhaust()
        {
            var budget = New(1000);
            Assert.True(budget.TryReserve(900));
            Assert.True(budget.NearLimit);
            budget.SetLimit(800);
            Assert.True(budget.Exhausted);
        }

        [Fact]
        public void ReconcileTimer_RunsScanOnWorkerThread()
        {
            int callerThread = Environment.CurrentManagedThreadId;
            using var observed = new ManualResetEventSlim();
            int scanThread = callerThread;
            using var budget = new AudioDiskBudget(() => _dir, 1_000_000, NullLog.Instance, _ =>
            {
                scanThread = Environment.CurrentManagedThreadId;
                observed.Set();
                return 0;
            });

            budget.StartReconcileTimer(TestReconcileInterval);
            Assert.True(observed.Wait(TimeSpan.FromSeconds(2)));
            Assert.NotEqual(callerThread, scanThread);
        }

        [Fact]
        public void Export_ReservesBothSnapshotsAndLongerMixThroughReconcile()
        {
            string loop = Path.Combine(_dir, "scribe-20261020-143006.wav");
            string mic = Path.Combine(_dir, "scribe-20261020-143006-mic.wav");
            using (var writer = new PcmWavWriter(loop, 48000, 2)) writer.Write(new byte[400]);
            using (var writer = new PcmWavWriter(mic, 16000, 1)) writer.Write(new byte[200]);
            const int originals = 600 + 2 * PcmWavWriter.HeaderSize;
            const int total = 2 * originals + 1200 + PcmWavWriter.HeaderSize;
            using var budget = New(total);
            Assert.Throws<IOException>(() => AudioExport.TrySaveListeningFiles(new[] { loop }, new[] { mic },
                Path.Combine(_dir, "meeting"), _dir, (paths, pending) =>
                {
                    budget.Reconcile();
                    Assert.Equal(total, budget.UsedBytes);
                    Assert.False(budget.TryReserve(1));
                    Assert.Equal(1200 + PcmWavWriter.HeaderSize, new FileInfo(Assert.Single(paths)).Length);
                    File.WriteAllText(pending, "failed");
                    throw new IOException("Simulated failure");
                }, budget));
            Assert.Equal(originals, budget.UsedBytes);
            Assert.Equal(2, Directory.GetFiles(_dir).Length);
        }

        [Fact]
        public void Export_ClosedPartsAtLimit_EncodesDirectlyOrFallsBackToNumberedWavs()
        {
            string[] paths = { Path.Combine(_dir, "scribe-20261020-143007.wav"), Path.Combine(_dir, "scribe-20261020-143007-part2.wav") };
            foreach (string path in paths)
            {
                using var writer = new PcmWavWriter(path, 8000, 1);
                writer.Write(new byte[200]);
            }
            using var budget = New(1);
            var result = AudioExport.TrySaveListeningFiles(paths, Array.Empty<string>(), Path.Combine(_dir, "meeting"),
                _dir, (sources, pending) =>
                {
                    Assert.Equal(paths, sources);
                    Assert.Empty(Directory.GetFiles(_dir, "export-*.tmp.wav"));
                    File.WriteAllText(pending, "incomplete");
                    return false;
                }, budget);
            Assert.Equal(Path.Combine(_dir, "meeting.wav"), result.Path);
            Assert.Contains("numbered", result.Warning);
            Assert.True(File.Exists(Path.Combine(_dir, "meeting-part2.wav")));
            Assert.Equal(4, Directory.GetFiles(_dir).Length);
        }

        [Fact]
        public void Reconcile_PreservesReservationsUntilPacketIsWritten()
        {
            using var budget = New(1000);
            Assert.True(budget.TryReserveCapture(900));
            budget.Reconcile();
            Assert.False(budget.TryReserve(101));
            File.WriteAllBytes(Path.Combine(_dir, "scribe-20261020-143008.wav"), new byte[900]);
            budget.CompleteCaptureWrite(900);
            budget.Reconcile();
            Assert.Equal(900, budget.UsedBytes);
        }

        [Fact]
        public void Reconcile_DoesNotCountVisibleUncommittedPacketTwice()
        {
            using var budget = New(1000);
            Assert.True(budget.TryReserveCapture(500));
            File.WriteAllBytes(Path.Combine(_dir, "scribe-20261020-143009.wav"), new byte[500]);
            budget.Reconcile();
            budget.CompleteCaptureWrite(500);
            Assert.Equal(500, budget.UsedBytes);
            Assert.True(budget.TryReserveCapture(500));
            budget.CompleteCaptureWrite(500);
        }

        [Fact]
        public void Reconcile_ConcurrentReservationRetainsCorrectTotal()
        {
            AudioDiskBudget? active = null;
            using var budget = new AudioDiskBudget(() => _dir, 1000, NullLog.Instance, _ =>
            {
                Assert.True(active!.TryReserveCapture(500));
                active.CompleteCaptureWrite(500);
                return 500;
            });
            active = budget;
            budget.Reconcile();
            Assert.Equal(500, budget.UsedBytes);
        }

        [Fact]
        public void Capture_StopsBothStreamsOnFirstRejectedPacket()
        {
            using var budget = New(1000);
            Assert.True(budget.TryReserveCapture(950));
            Assert.False(budget.TryReserveCapture(100));
            Assert.False(budget.TryReserveCapture(10));
        }

        private AudioDiskBudget New(long limit) => new(() => _dir, limit, NullLog.Instance);

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
        }
    }
}
