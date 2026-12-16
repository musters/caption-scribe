using System;
using System.IO;
using CaptionScribe.Services;
using Xunit;

namespace CaptionScribe.Tests
{
    public class AudioAutoSaveTests : IDisposable
    {
        private readonly string _dir =
            Path.Combine(Path.GetTempPath(), "CaptionScribeAudioAuto", Guid.NewGuid().ToString("N"));

        public AudioAutoSaveTests() => Directory.CreateDirectory(_dir);

        [Theory]
        [InlineData("scribe-interview.wav")]
        [InlineData("scribe-20260230-000000.wav")]
        [InlineData("scribe-20261020-143001-part1.wav")]
        [InlineData("scribe-20261020-143001-notes.txt")]
        [InlineData("export-personal.tmp.wav")]
        public void Cleanup_IgnoresUnrelatedFilesEvenWithMatchingPrefix(string name)
        {
            string path = Path.Combine(_dir, name);
            File.WriteAllText(path, "keep");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-40));
            Assert.Equal(default, AutosaveMaintenance.Run(_dir, true));
            Assert.Equal(0, AudioAutoSave.ClearDirectory(_dir));
            Assert.Equal(0, TranscriptAutoSaver.ClearDirectory(_dir));
            Assert.Equal(0, AudioAutoSave.DeleteStaleExportTemps(_dir));
            Assert.Equal("keep", File.ReadAllText(path));
        }

        [Fact]
        public void Maintenance_RecognizesRolloverAndExportNames()
        {
            Assert.Equal(AutosaveKind.Audio, AutosaveFiles.Classify("scribe-20261020-143001-12-mic-part10.wav"));
            Assert.Equal(AutosaveKind.ExportTemp, AutosaveFiles.Classify($"export-{Guid.NewGuid():N}-{Guid.NewGuid():N}-part2.tmp.wav"));
        }

        [Fact]
        public void Maintenance_AppliesRetentionRepairsAndCountsInOnePass()
        {
            string path = Path.Combine(_dir, "scribe-20261020-143006.wav");
            using (var writer = new PcmWavWriter(path, 8000, 1))
                writer.Write(new byte[100]);
            using (var stream = File.OpenWrite(path))
            {
                stream.Position = 40;
                stream.Write(new byte[4]);
            }
            File.WriteAllBytes(Path.Combine(_dir, "scribe-20261020-143006.txt"), new byte[20]);
            File.WriteAllBytes(Path.Combine(_dir, "export-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.tmp.wav"), new byte[10]);
            File.WriteAllBytes(Path.Combine(_dir, "unrelated.wav"), new byte[10]);
            foreach (var name in new[] { "scribe-20261020-143001.wav", "scribe-20261020-143001.txt", "export-cccccccccccccccccccccccccccccccc.tmp.wav" })
            {
                string file = Path.Combine(_dir, name);
                File.WriteAllBytes(file, new byte[5]);
                File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-35));
            }
            var result = AutosaveMaintenance.Run(_dir, expireText: false);
            Assert.Equal(new AutosaveSummary(3, 169, 154, 2, 1), result);
            Assert.Equal(new AutosaveSummary(2, 164, 154, 1, 0), AutosaveMaintenance.Run(_dir, true));
            Assert.True(File.Exists(Path.Combine(_dir, "unrelated.wav")));
        }

        [Fact]
        public void WavPublication_LockedSecondPart_RestoresFirstAndRemovesStaging()
        {
            string[] sources = { Path.Combine(_dir, "a.wav"), Path.Combine(_dir, "b.wav") };
            foreach (var source in sources) File.WriteAllText(source, "new");
            string dest = Path.Combine(_dir, "meeting");
            File.WriteAllText(dest + ".wav", "original");
            using var locked = File.Create(dest + "-part2.wav");
            Assert.ThrowsAny<IOException>(() => WavPublication.Publish(sources, dest,
                new System.Collections.Generic.HashSet<string> { dest + ".wav", dest + "-part2.wav" }));
            Assert.Equal("original", File.ReadAllText(dest + ".wav"));
            Assert.Equal(4, Directory.GetFiles(_dir).Length);
        }

        [Fact]
        public void Sequence_ClosesEarlierPartsAndPreservesSnapshotBoundaries()
        {
            string[] paths = new string[50];
            for (int i = 0; i < paths.Length; i++)
            {
                paths[i] = Path.Combine(_dir, $"scribe-20261020-143007-part{i + 1}.wav");
                using var writer = new PcmWavWriter(paths[i], 8000, 1);
                writer.Write(new byte[] { (byte)i, 0 });
            }
            Assert.True(Pcm16Sequence.TryOpen(paths, FileShare.Read, out var sequence));
            using (sequence)
            {
                using (var append = File.Open(paths[0], FileMode.Append, FileAccess.Write))
                    append.Write(new byte[4]);
                byte[] data = new byte[100];
                Assert.Equal(100, sequence.ReadAtBytes(0, data, data.Length));
                for (int i = 0; i < paths.Length; i++) Assert.Equal((byte)i, data[2 * i]);
                using var exclusive = File.Open(paths[0], FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
        }

        [Fact]
        public void MissingRecordedTail_RemainsInSnapshotSoSaveCanReportFailure()
        {
            string first = Path.Combine(_dir, "scribe-live.wav");
            using (var writer = new PcmWavWriter(first, 8000, 1))
                writer.Write(new byte[160]);
            string[] parts = { first, Path.Combine(_dir, "scribe-live-part2.wav") };
            var snapshot = AudioExport.UsefulWavs(parts, recorded: true);
            Assert.Equal(parts, snapshot);
            var result = AudioExport.TrySaveListeningFiles(snapshot, Array.Empty<string>(), Path.Combine(_dir, "meeting"), _dir);
            Assert.Null(result.Path);
            Assert.NotNull(result.Warning);
        }

        [Fact]
        public void WavPathForTranscript_UsesSameStem()
        {
            Assert.Equal(@"C:\a\scribe-20261020-143004.wav", AudioAutoSave.WavPathForTranscript(@"C:\a\scribe-20261020-143004.txt"));
            Assert.Equal(@"C:\a\scribe-20261020-143004-mic.wav", AudioAutoSave.MicWavPathForTranscript(@"C:\a\scribe-20261020-143004.txt"));
        }

        [Fact]
        public void TryRepairHeader_RewritesStaleDataSize()
        {
            string path = Path.Combine(_dir, "scribe-broken.wav");
            byte[] pcm = new byte[200];
            using (var writer = new PcmWavWriter(path, 8000, 1))
                writer.Write(pcm);

            using (var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
            {
                fs.Position = 4;
                fs.Write(BitConverter.GetBytes(36u));
                fs.Position = 40;
                fs.Write(BitConverter.GetBytes(0u));
            }

            Assert.True(AudioAutoSave.TryRepairHeader(path));
            using var read = File.OpenRead(path);
            using var r = new BinaryReader(read);
            Assert.Equal("RIFF", new string(r.ReadChars(4)));
            Assert.Equal((uint)(read.Length - 8), r.ReadUInt32());
            read.Position = 40;
            Assert.Equal((uint)pcm.Length, r.ReadUInt32());
        }

        [Fact]
        public void TryRepairHeader_AlreadyValid_ReturnsFalse()
        {
            string path = Path.Combine(_dir, "scribe-ok.wav");
            using (var writer = new PcmWavWriter(path, 8000, 1))
                writer.Write(new byte[40]);
            Assert.False(AudioAutoSave.TryRepairHeader(path));
        }

        [Fact]
        public void TryRepairHeader_AlignsPartialStereoFrame()
        {
            string path = Path.Combine(_dir, "scribe-partial.wav");
            using (var writer = new PcmWavWriter(path, 8000, 2))
                writer.Write(new byte[400]);
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
            {
                stream.Position = 40;
                stream.Write(BitConverter.GetBytes(0u));
                stream.Position = stream.Length;
                stream.WriteByte(1);
            }

            Assert.True(AudioAutoSave.TryRepairHeader(path));
            using var repaired = File.OpenRead(path);
            using var reader = new BinaryReader(repaired);
            repaired.Position = 40;
            uint dataBytes = reader.ReadUInt32();
            Assert.Equal(400u, dataBytes);
            Assert.Equal(0u, dataBytes % 4);
            Assert.Equal(PcmWavWriter.HeaderSize + 401, repaired.Length);
        }

        [Fact]
        public void ClearDirectory_DeletesScribeWav_KeepsOthers()
        {
            File.WriteAllBytes(Path.Combine(_dir, "scribe-20261020-143004.wav"), new byte[8]);
            File.WriteAllBytes(Path.Combine(_dir, "scribe-20261020-143004-mic.wav"), new byte[8]);
            File.WriteAllText(Path.Combine(_dir, "notes.wav"), "keep");

            int removed = AudioAutoSave.ClearDirectory(_dir);

            Assert.Equal(2, removed);
            Assert.True(File.Exists(Path.Combine(_dir, "notes.wav")));
        }

        [Fact]
        public void CountFiles_CountsOnlyScribeWav()
        {
            File.WriteAllBytes(Path.Combine(_dir, "scribe-20261020-143004.wav"), new byte[4]);
            File.WriteAllText(Path.Combine(_dir, "notes.wav"), "x");
            Assert.Equal(1, AudioAutoSave.CountFiles(_dir));
        }

        [Fact]
        public void TotalBytes_CountsOnlyScribeWav()
        {
            File.WriteAllBytes(Path.Combine(_dir, "scribe-20261020-143004.wav"), new byte[4]);
            File.WriteAllBytes(Path.Combine(_dir, "scribe-20261020-143004-mic.wav"), new byte[3]);
            File.WriteAllText(Path.Combine(_dir, "notes.wav"), "unrelated");
            Assert.Equal(7, AudioAutoSave.TotalBytes(_dir));
        }

        [Fact]
        public void DeleteOlderThan_RemovesOld_KeepsRecent()
        {
            var old = Path.Combine(_dir, "scribe-20261020-143001.wav");
            var recent = Path.Combine(_dir, "scribe-20261020-143002.wav");
            File.WriteAllBytes(old, new byte[4]);
            File.WriteAllBytes(recent, new byte[4]);
            File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-8));

            int removed = AudioAutoSave.DeleteOlderThan(_dir, AudioAutoSave.Retention);

            Assert.Equal(1, removed);
            Assert.False(File.Exists(old));
            Assert.True(File.Exists(recent));
        }

        [Fact]
        public void DeleteStaleExportTemps_RemovesOnlyOldExportTemps()
        {
            string stale = Path.Combine(_dir, "export-cccccccccccccccccccccccccccccccc.tmp.wav");
            string recent = Path.Combine(_dir, "export-dddddddddddddddddddddddddddddddd.tmp.wav");
            string autosave = Path.Combine(_dir, "scribe-20261020-143004.wav");
            File.WriteAllBytes(stale, new byte[4]);
            File.WriteAllBytes(recent, new byte[4]);
            File.WriteAllBytes(autosave, new byte[4]);
            File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddDays(-2));

            int deleted = AudioAutoSave.DeleteStaleExportTemps(_dir);

            Assert.Equal(1, deleted);
            Assert.False(File.Exists(stale));
            Assert.True(File.Exists(recent));
            Assert.True(File.Exists(autosave));
        }

        [Fact]
        public void RepairHeaders_RepairsMatchingFiles()
        {
            string path = Path.Combine(_dir, "scribe-20261020-143003.wav");
            using (var writer = new PcmWavWriter(path, 8000, 1))
                writer.Write(new byte[60]);
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
            {
                fs.Position = 40;
                fs.Write(BitConverter.GetBytes(0u));
            }

            Assert.Equal(1, AudioAutoSave.RepairHeaders(_dir));
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
        }
    }
}
