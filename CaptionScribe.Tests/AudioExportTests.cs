using System;
using System.IO;
using CaptionScribe.Services;
using Xunit;

namespace CaptionScribe.Tests
{
    // The long-mix test measures process-wide allocations, including other test classes.
    [CollectionDefinition(nameof(AudioExportTests), DisableParallelization = true)]
    public sealed class AudioExportCollection { }

    [Collection(nameof(AudioExportTests))]
    public class AudioExportTests
    {
        [Fact]
        public void Export_RejectsTruncatedRecordedPartAndSkipsEmptySealedPart()
        {
            var dir = Directory.CreateTempSubdirectory();
            try
            {
                using var segments = new WavSegmentWriter(8000, 1, PcmWavWriter.MaxDataBytes, 400);
                string path = Path.Combine(dir.FullName, "scribe-20261020-143000.wav");
                segments.Open(path, null);
                segments.Seal();
                Assert.Empty(segments.Snapshot().Paths);
                segments.Open(path, null);
                segments.Write(new byte[160], null);
                segments.Seal();
                var frozen = segments.Snapshot();
                using (var file = File.OpenWrite(Assert.Single(frozen.Paths)))
                    file.SetLength(PcmWavWriter.HeaderSize + 80);
                using var audio = new AudioExport(frozen.Paths, Array.Empty<string>(), frozen.DataBytes);
                var result = audio.SaveListeningFiles(Path.Combine(dir.FullName, "saved"), dir.FullName, (_, _) => false);
                Assert.Null(result.Path);
                Assert.NotNull(result.Warning);
            }
            finally { dir.Delete(true); }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void LiveExport_UsesOriginalLengthEvenAfterRollover(bool tightBudget)
        {
            var dir = Directory.CreateTempSubdirectory();
            try
            {
                using var segments = new WavSegmentWriter(8000, 1, PcmWavWriter.MaxDataBytes, 400);
                Assert.True(segments.Open(Path.Combine(dir.FullName, "scribe-20261020-143000.wav"), null));
                segments.Write(new byte[160], null);
                var frozen = segments.Snapshot();
                segments.Write(new byte[200], null);
                segments.Write(new byte[200], null);
                Assert.Equal(2, segments.Paths().Length);
                using var audio = new AudioExport(frozen.Paths, Array.Empty<string>(), frozen.DataBytes);
                using var budget = new AudioDiskBudget(() => dir.FullName, tightBudget ? 1 : 10000,
                    Core.Logging.NullLog.Instance);
                var result = audio.SaveListeningFiles(Path.Combine(dir.FullName, "saved"), dir.FullName,
                    (_, _) => false, budget);
                if (tightBudget)
                {
                    Assert.Null(result.Path);
                    Assert.Contains("budget", result.Warning);
                }
                else
                    Assert.Equal(PcmWavWriter.HeaderSize + 160, new FileInfo(result.Path!).Length);
                Assert.Equal(AudioStopReason.None, segments.Write(new byte[40], null));
            }
            finally { dir.Delete(true); }
        }

        [Fact]
        public void HasUsefulWav_FalseForMissingOrHeaderOnly()
        {
            Assert.False(AudioExport.HasUsefulWav(null));
            Assert.False(AudioExport.HasUsefulWav(@"C:\no-such-scribe.wav"));
            string path = Path.Combine(Path.GetTempPath(), "CaptionScribeHdr-" + Path.GetRandomFileName() + ".wav");
            try
            {
                using (new PcmWavWriter(path, 8000, 1)) { }
                Assert.False(AudioExport.HasUsefulWav(path));
            }
            finally { try { File.Delete(path); } catch { /* ignore */ } }
        }

        [Fact]
        public void HasUsefulWav_TrueWhenPcmPresent()
        {
            string path = Path.Combine(Path.GetTempPath(), "CaptionScribePcm-" + Path.GetRandomFileName() + ".wav");
            try
            {
                using (var writer = new PcmWavWriter(path, 8000, 1))
                    writer.Write(new byte[80]);
                Assert.True(AudioExport.HasUsefulWav(path));
            }
            finally { try { File.Delete(path); } catch { /* ignore */ } }
        }

        [Fact]
        public void MixPcm16_AddsMicIntoEveryLoopbackChannel_ClipSafe()
        {
            var loop = new byte[8];
            BitConverter.GetBytes((short)20000).CopyTo(loop, 0);
            BitConverter.GetBytes((short)20000).CopyTo(loop, 2);
            BitConverter.GetBytes((short)100).CopyTo(loop, 4);
            BitConverter.GetBytes((short)100).CopyTo(loop, 6);
            var mic = new byte[4];
            BitConverter.GetBytes((short)20000).CopyTo(mic, 0);
            BitConverter.GetBytes((short)50).CopyTo(mic, 2);

            byte[] mixed = AudioExport.MixPcm16(loop, loopCh: 2, loopRate: 8000, mic, micCh: 1, micRate: 8000);

            Assert.Equal(32767, BitConverter.ToInt16(mixed, 0));
            Assert.Equal(32767, BitConverter.ToInt16(mixed, 2));
            Assert.Equal(150, BitConverter.ToInt16(mixed, 4));
            Assert.Equal(150, BitConverter.ToInt16(mixed, 6));
        }

        [Fact]
        public void TryMixWav_StreamsWithoutRequiringWholeFileInCaller()
        {
            string dir = Path.Combine(Path.GetTempPath(), "CaptionScribeMix-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string loop = Path.Combine(dir, "loop.wav");
                string mic = Path.Combine(dir, "mic.wav");
                string dest = Path.Combine(dir, "mix.wav");
                using (var w = new PcmWavWriter(loop, 8000, 1))
                    w.Write(new byte[] { 0x10, 0x00, 0x20, 0x00 });
                using (var w = new PcmWavWriter(mic, 8000, 1))
                    w.Write(new byte[] { 0x05, 0x00, 0x01, 0x00 });
                Assert.True(AudioExport.TryMixWav(loop, mic, dest));
                Assert.True(new FileInfo(dest).Length > PcmWavWriter.HeaderSize);
            }
            finally { try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ } }
        }

        [Fact]
        public void TryMixWav_MicLongerThanLoop_OutputCoversMicTail()
        {
            string dir = Path.Combine(Path.GetTempPath(), "CaptionScribeMixTail-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string loop = Path.Combine(dir, "loop.wav");
                string mic = Path.Combine(dir, "mic.wav");
                string dest = Path.Combine(dir, "mix.wav");
                using (var writer = new PcmWavWriter(loop, 8000, 1))
                    writer.Write(PcmSamples(100, 200));
                using (var writer = new PcmWavWriter(mic, 8000, 1))
                    writer.Write(PcmSamples(8000, 1000));

                Assert.True(AudioExport.TryMixWav(loop, mic, dest));
                using var stream = File.OpenRead(dest);
                using var reader = new BinaryReader(stream);
                stream.Position = 40;
                Assert.Equal(16_000u, reader.ReadUInt32());
                stream.Position = PcmWavWriter.HeaderSize + 100 * sizeof(short);
                Assert.Equal(1000, reader.ReadInt16());
                stream.Position = PcmWavWriter.HeaderSize + 7999 * sizeof(short);
                Assert.Equal(1000, reader.ReadInt16());
            }
            finally { try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ } }
        }

        [Fact]
        public void TryMixWav_LoopLongerThanMic_PreservesLoopTail()
        {
            string dir = Path.Combine(Path.GetTempPath(), "CaptionScribeMixLoopTail-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string loop = Path.Combine(dir, "loop.wav");
                string mic = Path.Combine(dir, "mic.wav");
                string dest = Path.Combine(dir, "mix.wav");
                using (var writer = new PcmWavWriter(loop, 8000, 1))
                    writer.Write(PcmSamples(8000, 333));
                using (var writer = new PcmWavWriter(mic, 8000, 1))
                    writer.Write(PcmSamples(100, 100));

                Assert.True(AudioExport.TryMixWav(loop, mic, dest));
                using var stream = File.OpenRead(dest);
                using var reader = new BinaryReader(stream);
                stream.Position = PcmWavWriter.HeaderSize + 7999 * sizeof(short);
                Assert.Equal(333, reader.ReadInt16());
            }
            finally { try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ } }
        }

        [Fact]
        public void UsefulWavs_IgnoresEmptyTailWithoutSplicingAcrossMissingParts()
        {
            string dir = Directory.CreateTempSubdirectory("CaptionScribeParts-").FullName;
            try
            {
                string first = Path.Combine(dir, "scribe.wav");
                string missing = Path.Combine(dir, "scribe-part2.wav");
                string last = Path.Combine(dir, "scribe-part3.wav");
                using (var writer = new PcmWavWriter(first, 8000, 1))
                    writer.Write(PcmSamples(10, 100));
                using (var writer = new PcmWavWriter(last, 8000, 1)) { }
                Assert.Equal(new[] { first }, AudioExport.UsefulWavs(new[] { first, last }));
                using (var writer = new PcmWavWriter(last, 8000, 1))
                    writer.Write(PcmSamples(10, 200));
                var paths = AudioExport.UsefulWavs(new[] { first, missing, last });
                var result = AudioExport.TrySaveListeningFiles(paths, Array.Empty<string>(),
                    Path.Combine(dir, "meeting"), dir);
                Assert.Null(result.Path);
                Assert.NotNull(result.Warning);
            }
            finally { Directory.Delete(dir, recursive: true); }
        }

        [Fact]
        public void TryMixWav_DifferentRates_MatchesReferenceAcrossChunks()
        {
            string dir = Directory.CreateTempSubdirectory("CaptionScribeRates-").FullName;
            try
            {
                string loop = Path.Combine(dir, "loop.wav");
                string mic = Path.Combine(dir, "mic.wav");
                string mix = Path.Combine(dir, "mix.wav");
                const int frames = 20_000;
                using (var writer = new PcmWavWriter(loop, 48_000, 2))
                    writer.Write(PcmSamples(frames * 2, 100));
                short[] samples = new short[frames / 3];
                for (int i = 0; i < samples.Length; i++)
                    samples[i] = (short)i;
                using (var writer = new PcmWavWriter(mic, 16_000, 1))
                    writer.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(samples.AsSpan()));

                Assert.True(AudioExport.TryMixWav(loop, mic, mix));
                using var reader = new BinaryReader(File.OpenRead(mix));
                reader.BaseStream.Position = PcmWavWriter.HeaderSize;
                for (int i = 0; i < frames; i++)
                {
                    short expected = (short)(100 + (i / 3 < samples.Length ? i / 3 : 0));
                    Assert.Equal(expected, reader.ReadInt16());
                    Assert.Equal(expected, reader.ReadInt16());
                }
            }
            finally { Directory.Delete(dir, recursive: true); }
        }

        [Fact]
        public void TryMixWavSegments_ReadsAcrossLoopAndMicParts()
        {
            string dir = Path.Combine(Path.GetTempPath(), "CaptionScribeSegmentMix-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string loop1 = Path.Combine(dir, "loop.wav");
                string loop2 = Path.Combine(dir, "loop-part2.wav");
                string mic1 = Path.Combine(dir, "mic.wav");
                string mic2 = Path.Combine(dir, "mic-part2.wav");
                using (var writer = new PcmWavWriter(loop1, 8000, 1)) writer.Write(PcmSamples(50, 100));
                using (var writer = new PcmWavWriter(loop2, 8000, 1)) writer.Write(PcmSamples(50, 200));
                using (var writer = new PcmWavWriter(mic1, 8000, 1)) writer.Write(PcmSamples(20, 10));
                using (var writer = new PcmWavWriter(mic2, 8000, 1)) writer.Write(PcmSamples(80, 20));
                Assert.True(AudioExport.HasUsefulWav(loop1));
                Assert.True(AudioExport.HasUsefulWav(loop2));
                Assert.True(AudioExport.HasUsefulWav(mic1));
                Assert.True(AudioExport.HasUsefulWav(mic2));
                Assert.True(AudioExport.TryOpenPcm16Sequence(new[] { loop1, loop2 }, FileShare.Read, out var sequence));
                using (sequence)
                {
                    Assert.Equal(200, sequence.TotalDataBytes);
                    var bytes = new byte[200];
                    Assert.Equal(200, sequence.ReadAtBytes(0, bytes, bytes.Length));
                }

                Assert.True(AudioExport.TryMixWavSegments(new[] { loop1, loop2 }, new[] { mic1, mic2 }, dir,
                    out var outputs));
                Assert.Single(outputs);
                using var stream = File.OpenRead(outputs[0]);
                using var reader = new BinaryReader(stream);
                stream.Position = PcmWavWriter.HeaderSize;
                Assert.Equal(110, reader.ReadInt16());
                stream.Position = PcmWavWriter.HeaderSize + 50 * sizeof(short);
                Assert.Equal(220, reader.ReadInt16());
                stream.Position = PcmWavWriter.HeaderSize + 99 * sizeof(short);
                Assert.Equal(220, reader.ReadInt16());
            }
            finally { try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ } }
        }

        [Fact]
        [Trait("Category", "Slow")]
        public void TryMixWav_MemoryIsBoundedForLongFiles()
        {
            const int sampleRate = 48_000;
            const int channels = 2;
            const int bytesPerFile = 200 * 1024 * 1024;
            string dir = Path.Combine(Path.GetTempPath(), "CaptionScribeLargeMix-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string loop = Path.Combine(dir, "loop.wav");
                string mic = Path.Combine(dir, "mic.wav");
                string dest = Path.Combine(dir, "mix.wav");
                WriteLargePcm(loop, sampleRate, channels, bytesPerFile);
                WriteLargePcm(mic, sampleRate, 1, bytesPerFile / 2);
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                long allocatedBefore = GC.GetTotalAllocatedBytes(true);

                Assert.True(AudioExport.TryMixWav(loop, mic, dest));

                long allocated = GC.GetTotalAllocatedBytes(true) - allocatedBefore;
                Assert.True(allocated < 16 * 1024 * 1024, $"Allocated {allocated:N0} bytes while mixing.");
            }
            finally { try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ } }
        }

        [Fact]
        public void TrySaveListeningFile_TempFilesStayOutsideDestination()
        {
            string dir = Path.Combine(Path.GetTempPath(), "CaptionScribeExportTemps-" + Guid.NewGuid().ToString("N"));
            string tempDir = Path.Combine(dir, "autosave");
            string destDir = Path.Combine(dir, "destination");
            Directory.CreateDirectory(tempDir);
            Directory.CreateDirectory(destDir);
            try
            {
                string loop = Path.Combine(tempDir, "scribe-live.wav");
                string mic = Path.Combine(tempDir, "scribe-live-mic.wav");
                using (var writer = new PcmWavWriter(loop, 8000, 1))
                    writer.Write(PcmSamples(80, 100));
                using (var writer = new PcmWavWriter(mic, 8000, 1))
                    writer.Write(PcmSamples(80, 50));
                string? encodedSource = null;
                string destBase = Path.Combine(destDir, "meeting");

                AudioSaveResult result = AudioExport.TrySaveListeningFile(loop, destBase, mic, tempDir,
                    (source, destination) =>
                    {
                        encodedSource = source;
                        File.Copy(source, destination, overwrite: true);
                        return true;
                    });

                Assert.NotNull(result.Path);
                Assert.StartsWith(tempDir, encodedSource, StringComparison.OrdinalIgnoreCase);
                Assert.Empty(Directory.GetFiles(destDir, "*.tmp.wav"));
                Assert.Empty(Directory.GetFiles(tempDir, "export-*.tmp.wav"));
            }
            finally { try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ } }
        }

        [Fact]
        public void TrySaveListeningFile_MalformedMicReturnsWarningAndSavesLoopback()
        {
            string dir = Path.Combine(Path.GetTempPath(), "CaptionScribeExportWarning-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string loop = Path.Combine(dir, "loop.wav");
                string mic = Path.Combine(dir, "bad-mic.wav");
                using (var writer = new PcmWavWriter(loop, 8000, 1))
                    writer.Write(PcmSamples(80, 100));
                File.WriteAllBytes(mic, new byte[PcmWavWriter.HeaderSize + 10]);

                AudioSaveResult result = AudioExport.TrySaveListeningFile(loop,
                    Path.Combine(dir, "meeting"), mic, dir,
                    (source, destination) =>
                    {
                        File.Copy(source, destination, overwrite: true);
                        return true;
                    });

                Assert.NotNull(result.Path);
                Assert.Equal("Microphone audio could not be included in the saved file.", result.Warning);
            }
            finally { try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ } }
        }

        [Fact]
        public void TrySaveListeningFile_MissingSourcesReturnsWarning()
        {
            AudioSaveResult result = AudioExport.TrySaveListeningFile(
                Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".wav"),
                Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));

            Assert.Null(result.Path);
            Assert.Equal("Audio could not be saved.", result.Warning);
        }

        [Fact]
        public void TryCreateStableSnapshot_CapturesFixedPrefixOfOpenWriter()
        {
            string dir = Path.Combine(Path.GetTempPath(), "CaptionScribeSnapshot-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string source = Path.Combine(dir, "live.wav");
                string snapshot = Path.Combine(dir, "snapshot.wav");
                using (var writer = new PcmWavWriter(source, 8000, 1))
                {
                    Assert.True(writer.Write(new byte[] { 0x10, 0x00, 0x20, 0x00 }));
                    writer.FlushHeader();
                    Assert.Equal(48, new FileInfo(source).Length);
                    Assert.True(AudioExport.TryCreateStableSnapshot(source, snapshot));
                    Assert.True(writer.Write(new byte[] { 0x30, 0x00, 0x40, 0x00 }));
                }

                using var fs = File.OpenRead(snapshot);
                using var reader = new BinaryReader(fs);
                Assert.Equal("RIFF", new string(reader.ReadChars(4)));
                reader.ReadUInt32();
                Assert.Equal("WAVE", new string(reader.ReadChars(4)));
                fs.Position = 40;
                Assert.Equal(4u, reader.ReadUInt32());
                Assert.Equal(48, fs.Length);
            }
            finally { try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ } }
        }

        private static byte[] PcmSamples(int frames, short value)
        {
            var bytes = new byte[frames * sizeof(short)];
            for (int frame = 0; frame < frames; frame++)
                BitConverter.GetBytes(value).CopyTo(bytes, frame * sizeof(short));
            return bytes;
        }

        private static void WriteLargePcm(string path, int sampleRate, int channels, int byteCount)
        {
            const int chunkBytes = 1024 * 1024;
            var chunk = new byte[chunkBytes];
            using var writer = new PcmWavWriter(path, sampleRate, channels);
            int remaining = byteCount;
            while (remaining > 0)
            {
                int count = Math.Min(chunk.Length, remaining);
                Assert.True(writer.Write(chunk.AsSpan(0, count)));
                remaining -= count;
            }
        }
    }
}
