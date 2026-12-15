using System;
using System.IO;
using CaptionScribe.Services;
using Xunit;

namespace CaptionScribe.Tests
{
    public class PcmWavWriterTests : IDisposable
    {
        private readonly string _dir =
            Path.Combine(Path.GetTempPath(), "CaptionScribeWav", Guid.NewGuid().ToString("N"));

        public PcmWavWriterTests() => Directory.CreateDirectory(_dir);

        [Fact]
        public void Dispose_WritesHeaderMatchingFileLength()
        {
            string path = Path.Combine(_dir, "scribe-1.wav");
            byte[] pcm = new byte[400];
            using (var writer = new PcmWavWriter(path, sampleRate: 8000, channels: 1))
                writer.Write(pcm);

            using var fs = File.OpenRead(path);
            using var r = new BinaryReader(fs);
            Assert.Equal("RIFF", new string(r.ReadChars(4)));
            Assert.Equal(fs.Length - 8, r.ReadUInt32());
            Assert.Equal("WAVE", new string(r.ReadChars(4)));
            fs.Position = 40;
            Assert.Equal((uint)pcm.Length, r.ReadUInt32());
            Assert.Equal(PcmWavWriter.HeaderSize + pcm.Length, fs.Length);
        }

        [Fact]
        public void FlushHeader_MakesPartialFilePlayable()
        {
            string path = Path.Combine(_dir, "scribe-2.wav");
            using var writer = new PcmWavWriter(path, 8000, 1);
            writer.Write(new byte[80]);
            writer.FlushHeader();

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var r = new BinaryReader(fs);
            fs.Position = 40;
            Assert.Equal(80u, r.ReadUInt32());
        }

        [Fact]
        public void Write_StopsAtInjectedCap_AndKeepsHeaderValid()
        {
            string path = Path.Combine(_dir, "scribe-cap.wav");
            using (var writer = new PcmWavWriter(path, 8000, 2, maxDataBytes: 16))
            {
                Assert.True(writer.Write(new byte[16]));
                Assert.False(writer.Write(new byte[4]));
            }

            using var stream = File.OpenRead(path);
            using var reader = new BinaryReader(stream);
            stream.Position = 40;
            Assert.Equal(16u, reader.ReadUInt32());
            Assert.Equal(PcmWavWriter.HeaderSize + 16, stream.Length);
        }

        [Trait("Category", "Manual")]
        [LargeWavFact]
        public void SevenHoursAt48KhzStereo_StopsAtRealRiffGuard()
        {
            const int bytesPerSecond = 48_000 * 2 * sizeof(short);
            const long requested = 7L * 3600 * bytesPerSecond;
            string path = Path.Combine(_dir, "scribe-cap.wav");
            var block = new byte[1_000_000];
            using (var writer = new PcmWavWriter(path, 48_000, 2))
            {
                for (long offset = 0; offset < requested && writer.Write(block); offset += block.Length) { }
                Assert.Equal(4_000_000_000L, writer.DataBytes);
                Assert.False(writer.Write(new byte[4]));
            }
            Assert.Equal(4_000_000_000L + PcmWavWriter.HeaderSize, new FileInfo(path).Length);
            Assert.False(AudioAutoSave.TryRepairHeader(path));
            using var reader = new BinaryReader(File.OpenRead(path));
            reader.BaseStream.Position = 40;
            Assert.Equal(4_000_000_000u, reader.ReadUInt32());
        }

        private sealed class LargeWavFactAttribute : FactAttribute
        {
            public LargeWavFactAttribute()
            {
                if (Environment.GetEnvironmentVariable("CAPTIONSCRIBE_TEST_LARGE_WAV") != "1")
                    Skip = "Set CAPTIONSCRIBE_TEST_LARGE_WAV=1 to write a 4 GB test file.";
            }
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
        }
    }
}
