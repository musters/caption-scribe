using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CaptionScribe.Core.Logging;
using CaptionScribe.Services;
using Xunit;

namespace CaptionScribe.Tests
{
    public class CaptionFrameProcessorTests
    {
        [Fact]
        public void SameTexts_NullPrevious_IsNotEqual()
        {
            Assert.False(CaptionFrameProcessor.SameTexts(new List<string> { "a" }, null));
        }

        [Fact]
        public void SameTexts_MatchingLists_AreEqual()
        {
            Assert.True(CaptionFrameProcessor.SameTexts(new List<string> { "a", "b" }, new[] { "a", "b" }));
        }

        [Fact]
        public void SameTexts_DifferentLengthOrContent_AreNotEqual()
        {
            Assert.False(CaptionFrameProcessor.SameTexts(new List<string> { "a" }, new[] { "a", "b" }));
            Assert.False(CaptionFrameProcessor.SameTexts(new List<string> { "a" }, new[] { "b" }));
        }

        [Fact]
        public void TryClear_FailedFlushPreservesEpochThenRejectsStaleFrameAfterRetry()
        {
            var folder = Directory.CreateTempSubdirectory();
            try
            {
                var aggregator = new TranscriptAggregator(0.71);
                using var capture = new ScreenCaptureService();
                var roster = new ParticipantCollector();
                roster.Start();
                using var processor = new CaptionFrameProcessor(capture, aggregator, NullLog.Instance, roster);
                using var saver = new AutosaveScheduler(new TranscriptAutoSaver(aggregator.GetLinesFrom,
                    () => folder.FullName, NullLog.Instance), NullLog.Instance);
                using var raw = new Bitmap(16, 16);
                int epoch = processor.Epoch;
                var layout = new[] { new RecognizedLine("old text", 0, 0, 10, 2) };
                processor.ApplyLayout(raw, layout, epoch, 1, 1, default);
                string path = saver.CurrentPath;
                using (File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    Assert.False(processor.TryClear(saver, roster.Reset));
                Assert.Equal(epoch, processor.Epoch);
                Assert.Equal("old text", processor.GetText());
                Assert.Equal(path, saver.CurrentPath);
                Assert.True(processor.TryClear(saver, roster.Reset));
                Assert.Equal("old text", Assert.Single(File.ReadAllLines(path)));
                Assert.NotEqual(path, saver.CurrentPath);
                processor.ApplyLayout(raw, layout, epoch, 1, 1, default);
                Assert.Empty(processor.GetText());
                processor.ApplyLayout(raw, layout, processor.Epoch, 1, 1, default);
                Assert.Equal("old text", processor.GetText());
            }
            finally { folder.Delete(true); }
        }

        [Fact]
        public async Task Clear_FrameReturningDuringFinalWriteCannotEnterNextTranscript()
        {
            var folder = Directory.CreateTempSubdirectory();
            try
            {
                var aggregator = new TranscriptAggregator(0.71);
                using var capture = new ScreenCaptureService();
                using var processor = new CaptionFrameProcessor(capture, aggregator, NullLog.Instance, null);
                using var entered = new ManualResetEventSlim();
                using var resume = new ManualResetEventSlim();
                using var saver = new AutosaveScheduler(new TranscriptAutoSaver(start =>
                {
                    var lines = aggregator.GetLinesFrom(start);
                    entered.Set();
                    if (!resume.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                    return lines;
                }, () => folder.FullName, NullLog.Instance), NullLog.Instance);
                using var raw = new Bitmap(16, 16);
                aggregator.AddSnapshot(new[] { "before" });
                string path = saver.CurrentPath;
                int epoch = processor.Epoch;
                var clear = Task.Run(() => processor.TryClear(saver, null));
                Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
                var late = Task.Run(() =>
                {
                    resume.Set();
                    processor.ApplyLayout(raw, new[] { new RecognizedLine("late", 0, 0, 10, 2) },
                        epoch, 1, 1, default);
                });
                Assert.True(await clear);
                await late;
                Assert.Equal("before", Assert.Single(File.ReadAllLines(path)));
                Assert.Empty(processor.GetText());
            }
            finally { folder.Delete(true); }
        }

        [Fact]
        public void ScaleLayout_MapsDownscaledCoordinatesOnBothAxes()
        {
            var scaled = CaptionFrameProcessor.ScaleLayout(
                new[] { new RecognizedLine("hi", 10, 20, 30, 40) }, 0.5, 0.25);
            Assert.Equal(new RecognizedLine("hi", 20, 80, 60, 160), Assert.Single(scaled));
        }

        [Fact]
        public void ScaleLayout_DividesBoxesByScale()
        {
            var scaled = CaptionFrameProcessor.ScaleLayout(
                new[] { new RecognizedLine("hi", 10, 20, 30, 40) }, 2, 2);
            Assert.Single(scaled);
            Assert.Equal("hi", scaled[0].Text);
            Assert.Equal(5, scaled[0].X);
            Assert.Equal(10, scaled[0].Y);
            Assert.Equal(15, scaled[0].Width);
            Assert.Equal(20, scaled[0].Height);
        }
    }
}
