using System;
using System.IO;
using CaptionScribe.Services;
using Xunit;

namespace CaptionScribe.Tests
{
    public class ExportDestinationTests : IDisposable
    {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();
        private string FileInFolder(string name) => Path.Combine(_folder.FullName, name);
        public void Dispose() => _folder.Delete(true);

        [Fact]
        public void Check_ListsExistingFallbackPartsBeforeWriting()
        {
            string second = FileInFolder("meeting-part2.wav");
            File.WriteAllText(second, "old");
            var destination = new ExportDestination(FileInFolder("meeting.txt"), null, false, false, 3,
                FileInFolder("scribe-20261020-143000.txt"));
            Assert.Equal(second, Assert.Single(destination.Existing));
        }

        [Fact]
        public void Check_RejectsAnExportThatWouldOverwriteAnAutosave()
        {
            string current = FileInFolder("scribe-20261020-143000.txt");
            Assert.Throws<IOException>(() => new ExportDestination(current, null, false, false, 1, current));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void AudioExport_NoApprovalForNewCollision_KeepsTheOtherFile(bool encoded)
        {
            string input = FileInFolder("sound.wav");
            using (var writer = new PcmWavWriter(input, 8000, 1)) writer.Write(new byte[160]);
            var destination = new ExportDestination(FileInFolder("meeting.txt"), null, false, false, 1,
                FileInFolder("scribe-20261020-143000.txt"));
            string path = destination.BasePath + (encoded ? ".mp3" : ".wav");
            File.WriteAllText(path, "created after check");
            using var audio = new AudioExport(new[] { input }, Array.Empty<string>());
            Assert.ThrowsAny<IOException>(() => audio.SaveListeningFiles(destination.BasePath, _folder.FullName,
                (_, pending) =>
                {
                    if (encoded) File.WriteAllText(pending, "new");
                    return encoded;
                }, replacements: destination.Existing));
            Assert.Equal("created after check", File.ReadAllText(path));
            Assert.Equal(2, _folder.GetFiles().Length);
        }
    }
}
