using System;
using System.IO;
using CaptionScribe.Core.Logging;
using Xunit;

namespace CaptionScribe.Tests
{
    public class FileLogTests : IDisposable
    {
        private readonly string _dir =
            Path.Combine(Path.GetTempPath(), "CaptionScribeTests", Guid.NewGuid().ToString("N"));

        [Fact]
        public void Info_IsAlwaysWritten()
        {
            var log = new FileLog(() => false, _dir);
            log.Info("hello");
            Assert.Contains("[INF] hello", File.ReadAllText(log.FilePath));
        }

        [Fact]
        public void Debug_IsSuppressed_WhenDisabled()
        {
            var log = new FileLog(() => false, _dir);
            log.Info("kept");
            log.Debug("secret");

            Assert.False(log.IsDebugEnabled);
            var text = File.ReadAllText(log.FilePath);   // the Info write guarantees the file exists
            Assert.Contains("[INF] kept", text);
            Assert.DoesNotContain("secret", text);
        }

        [Fact]
        public void Debug_IsWritten_WhenEnabled()
        {
            var log = new FileLog(() => true, _dir);
            log.Debug("verbose");

            Assert.True(log.IsDebugEnabled);
            Assert.Contains("[DBG] verbose", File.ReadAllText(log.FilePath));
        }

        [Fact]
        public void Error_WritesException()
        {
            var log = new FileLog(() => false, _dir);
            log.Error("boom", new InvalidOperationException("detail"));
            var text = File.ReadAllText(log.FilePath);
            Assert.Contains("[ERR] boom", text);
            Assert.Contains("detail", text);
        }

        [Fact]
        public void PrunesOldLogFiles()
        {
            for (int i = 0; i < 12; i++)
            {
                var log = new FileLog(() => false, _dir);
                log.Info("n" + i);
            }
            Assert.True(Directory.GetFiles(_dir, "log-*.txt").Length <= 10);
        }

        [Fact]
        public void LongRunningInstance_RotatesAndCapsOversizedMessages()
        {
            const int maxBytes = 256;
            var log = new FileLog(() => true, _dir, maxBytes);
            for (int i = 0; i < 30; i++)
                log.Info(new string('界', 180));
            var files = Directory.GetFiles(_dir, "log-*.txt");
            Assert.Equal(10, files.Length);
            Assert.All(files, file => Assert.InRange(new FileInfo(file).Length, 1, maxBytes));
            Assert.True(File.Exists(log.FilePath));
        }

        [Fact]
        public void NullLog_WritesNothing_AndNeverThrows()
        {
            ILog log = NullLog.Instance;
            Assert.False(log.IsDebugEnabled);
            log.Info("a");
            log.Debug("b");
            log.Warning("c");
            log.Error("d", new InvalidOperationException());
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }
}
