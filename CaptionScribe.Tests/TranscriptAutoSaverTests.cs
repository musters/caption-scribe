using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CaptionScribe.Core.Logging;
using CaptionScribe.Services;
using Xunit;

namespace CaptionScribe.Tests
{
    public class TranscriptAutoSaverTests : IDisposable
    {
        private readonly string _dir =
            Path.Combine(Path.GetTempPath(), "CaptionScribeAutoSave", Guid.NewGuid().ToString("N"));

        private readonly List<string> _lines = new();

        private TranscriptAutoSaver NewSaver() =>
            new(start => start >= _lines.Count
                    ? Array.Empty<string>()
                    : _lines.GetRange(start, _lines.Count - start),
                () => _dir, NullLog.Instance);

        [Fact]
        public void NonFinalFlush_HoldsBackTheStableMargin()
        {
            for (int i = 0; i < 25; i++) _lines.Add($"line {i}");
            var saver = NewSaver();

            saver.Flush(final: false);

            // 25 lines minus the 20-line stable margin = 5 written.
            var written = File.ReadAllLines(saver.CurrentPath);
            Assert.Equal(5, written.Length);
            Assert.Equal("line 0", written[0]);
            Assert.Equal("line 4", written[^1]);
        }

        [Fact]
        public void Flush_RevisesCommittedLinesAcrossPauseAndResume()
        {
            var aggregator = new TranscriptAggregator(0.71);
            using var saver = new TranscriptAutoSaver(aggregator.GetLinesFrom, () => _dir, NullLog.Instance);
            var lines = Enumerable.Range(0, 25).Select(i => new string((char)('a' + i), 12)).ToArray();
            aggregator.AddSnapshot(lines);
            saver.Stop();
            Assert.Equal(5, File.ReadAllLines(saver.CurrentPath).Length);
            saver.Start(TimeSpan.FromMinutes(1));
            lines[0] += "b";
            aggregator.AddSnapshot(lines);
            saver.Stop();
            Assert.Equal(lines[0], File.ReadLines(saver.CurrentPath).First());
            Assert.True(saver.Flush(final: true));
            Assert.Equal(lines, File.ReadAllLines(saver.CurrentPath));
        }

        [Fact]
        public void Flush_RetryAfterPartialWriteDoesNotDuplicateLines()
        {
            using var saver = NewSaver();
            _lines.Add("one");
            Assert.True(saver.Flush(true));
            _lines.Add("two");
            using (File.Open(saver.CurrentPath, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.False(saver.Flush(true));
            File.AppendAllText(saver.CurrentPath, "tw");
            Assert.True(saver.Flush(true));
            Assert.Equal(_lines, File.ReadAllLines(saver.CurrentPath));
        }

        [Fact]
        public void FinalFlush_WritesEverything()
        {
            for (int i = 0; i < 25; i++) _lines.Add($"line {i}");
            var saver = NewSaver();

            saver.Flush(final: true);

            Assert.Equal(25, File.ReadAllLines(saver.CurrentPath).Length);
        }

        [Fact]
        public void Flush_AppendsOnlyNewLines_NotAlreadyWrittenOnes()
        {
            var saver = NewSaver();
            for (int i = 0; i < 25; i++) _lines.Add($"line {i}");
            saver.Flush(final: true);

            for (int i = 25; i < 30; i++) _lines.Add($"line {i}");
            saver.Flush(final: true);

            var written = File.ReadAllLines(saver.CurrentPath);
            Assert.Equal(30, written.Length);
            Assert.Equal("line 29", written[^1]);
        }

        [Fact]
        public void Roll_StartsANewFile_AndLeavesTheOldOneIntact()
        {
            var saver = NewSaver();
            for (int i = 0; i < 25; i++) _lines.Add($"old {i}");
            saver.Flush(final: true);
            var firstPath = saver.CurrentPath;

            _lines.Clear();
            saver.Roll();
            var secondPath = saver.CurrentPath;
            for (int i = 0; i < 3; i++) _lines.Add($"new {i}");
            saver.Flush(final: true);

            Assert.NotEqual(firstPath, secondPath);
            Assert.Equal(25, File.ReadAllLines(firstPath).Length);
            var second = File.ReadAllLines(secondPath);
            Assert.Equal(3, second.Length);
            Assert.Equal("new 0", second[0]);
        }

        [Fact]
        public void Start_AfterDispose_DoesNotThrow()
        {
            var saver = NewSaver();
            saver.Dispose();
            saver.Start(TimeSpan.FromMinutes(1));
            saver.Flush(final: true);
        }

        [Fact]
        public void Flush_WithNothingNew_DoesNotThrow_OrCreateContent()
        {
            var saver = NewSaver();
            saver.Flush(final: true);

            var written = File.Exists(saver.CurrentPath) ? File.ReadAllLines(saver.CurrentPath) : Array.Empty<string>();
            Assert.Empty(written);
        }

        // Guards the ClearTranscript ordering: finalize the old file (writing the held-back tail)
        // before rolling, so the previous transcript is complete on disk.
        [Fact]
        public void FinalFlushThenRoll_PreservesTheHeldBackTail_InTheOldFile()
        {
            var saver = NewSaver();
            for (int i = 0; i < 25; i++) _lines.Add($"line {i}");

            saver.Flush(final: false);   // periodic autosave writes 5, holds back the 20-line margin
            var oldPath = saver.CurrentPath;
            Assert.Equal(5, File.ReadAllLines(oldPath).Length);

            saver.Flush(final: true);    // finalize before clearing
            _lines.Clear();
            saver.Roll();

            Assert.Equal(25, File.ReadAllLines(oldPath).Length);   // the held-back tail is not lost
            Assert.NotEqual(oldPath, saver.CurrentPath);
        }

        [Fact]
        public void DirectoryFor_Blank_ReturnsDefaultUnderAppData()
        {
            var path = TranscriptAutoSaver.DirectoryFor("   ");
            Assert.Contains("CaptionScribe", path);
            Assert.EndsWith("autosave", path);
        }

        [Fact]
        public void DirectoryFor_Configured_ReturnsTrimmedPath()
        {
            Assert.Equal(@"C:\my saves", TranscriptAutoSaver.DirectoryFor(@"  C:\my saves  "));
        }

        [Fact]
        public void ClearDirectory_DeletesOnlyScribeFiles()
        {
            Directory.CreateDirectory(_dir);
            File.WriteAllText(Path.Combine(_dir, "scribe-20261020-143004.txt"), "a");
            File.WriteAllText(Path.Combine(_dir, "scribe-20261020-143005.txt"), "b");
            File.WriteAllText(Path.Combine(_dir, "notes.txt"), "keep");

            int removed = TranscriptAutoSaver.ClearDirectory(_dir);

            Assert.Equal(2, removed);
            Assert.Empty(Directory.GetFiles(_dir, "scribe-*.txt"));
            Assert.True(File.Exists(Path.Combine(_dir, "notes.txt")));
        }

        [Fact]
        public void ClearDirectory_MissingFolder_ReturnsZero()
        {
            Assert.Equal(0, TranscriptAutoSaver.ClearDirectory(Path.Combine(_dir, "does-not-exist")));
        }

        [Fact]
        public void CountSaves_CountsOnlyScribeFiles()
        {
            Directory.CreateDirectory(_dir);
            File.WriteAllText(Path.Combine(_dir, "scribe-20261020-143004.txt"), "a");
            File.WriteAllText(Path.Combine(_dir, "scribe-20261020-143005.txt"), "b");
            File.WriteAllText(Path.Combine(_dir, "notes.txt"), "x");

            Assert.Equal(2, TranscriptAutoSaver.CountSaves(_dir));
        }

        [Fact]
        public void TotalBytes_CountsOnlyScribeFiles()
        {
            Directory.CreateDirectory(_dir);
            File.WriteAllText(Path.Combine(_dir, "scribe-20261020-143004.txt"), "abc");
            File.WriteAllText(Path.Combine(_dir, "notes.txt"), "unrelated");
            Assert.Equal(3, TranscriptAutoSaver.TotalBytes(_dir));
        }

        [Fact]
        public void DeleteSavesOlderThan_RemovesOld_KeepsRecent()
        {
            Directory.CreateDirectory(_dir);
            var old = Path.Combine(_dir, "scribe-20261020-143001.txt");
            var recent = Path.Combine(_dir, "scribe-20261020-143002.txt");
            File.WriteAllText(old, "a");
            File.WriteAllText(recent, "b");
            File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-40));

            int removed = TranscriptAutoSaver.DeleteSavesOlderThan(_dir, TranscriptAutoSaver.DefaultRetention);

            Assert.Equal(1, removed);
            Assert.False(File.Exists(old));
            Assert.True(File.Exists(recent));
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }
}
