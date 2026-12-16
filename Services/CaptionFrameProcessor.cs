using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using CaptionScribe.Core.Logging;
using CaptionScribe.Models;

namespace CaptionScribe.Services
{
    /// <summary>
    /// Upscale/OCR a captured frame, apply it to the transcript under the epoch lock, and
    /// optionally notify a frame observer. Pooled bitmaps stay owned by <see cref="ScreenCaptureService"/>.
    /// </summary>
    internal sealed class CaptionFrameProcessor : IDisposable
    {
        private static readonly TimeSpan ParticipantSampleInterval = TimeSpan.FromSeconds(4);

        private readonly ScreenCaptureService _capture;
        private readonly OcrService _ocr = new();
        private readonly TranscriptAggregator _aggregator;
        private readonly IFrameObserver? _frameObserver;
        private readonly ILog _log;
        private readonly object _gate = new();
        private int _epoch;
        private string[]? _lastOcrTexts;
        private DateTime _lastParticipantSampleUtc;

        public event EventHandler? TranscriptUpdated;

        public CaptionFrameProcessor(ScreenCaptureService capture, TranscriptAggregator aggregator, ILog log,
            IFrameObserver? frameObserver)
        {
            _capture = capture;
            _aggregator = aggregator;
            _log = log;
            _frameObserver = frameObserver;
        }

        public bool OcrAvailable => _ocr.IsAvailable;
        public int LineCount => _aggregator.Count;

        public void ApplySimilarity(double threshold) => _aggregator.SimilarityThreshold = threshold;

        public void ResetParticipantClock() => _lastParticipantSampleUtc = DateTime.MinValue;

        public string GetText() => _aggregator.GetText();
        public string GetTailText(int maxLines) => _aggregator.GetTailText(maxLines);
        public IReadOnlyList<TimedLine> GetTimedLines() => _aggregator.GetTimedLines();
        public IReadOnlyList<TimedLine> GetTimedTail(int maxLines) => _aggregator.GetTimedTail(maxLines);
        public (IReadOnlyList<TimedLine> Timed, string Plain, T Attachments) GetExportSnapshot<T>(
            Func<T> captureAttachments)
        {
            lock (_gate)
            {
                var attachments = captureAttachments();
                var (timed, plain) = _aggregator.GetExportSnapshot();
                return (timed, plain, attachments);
            }
        }

        public int Epoch => Volatile.Read(ref _epoch);

        public bool TryClear(AutosaveScheduler autosave, Action? resetParticipants)
        {
            lock (_gate)
            {
                if (!autosave.TryFinalizeAndRoll(() =>
                {
                    _lastOcrTexts = null;
                    _aggregator.Clear();
                    resetParticipants?.Invoke();
                    ResetParticipantClock();
                    Interlocked.Increment(ref _epoch);
                }))
                    return false;
            }
            TranscriptUpdated?.Invoke(this, EventArgs.Empty);
            return true;
        }

        public async Task RecognizeAsync(Bitmap raw, CaptureSettings s, int epoch, CancellationToken token)
        {
            if (epoch != Epoch) return;
            int scale = Math.Max(1, s.UpscaleFactor);
            ScreenCaptureService.ClampProcessedSize(raw.Width, raw.Height, scale, out int width, out int height);
            Bitmap ocrImage = (width != raw.Width || height != raw.Height || s.EnhanceForOcr)
                ? _capture.Process(raw, scale, s.EnhanceForOcr)
                : raw;
            if (!ReferenceEquals(ocrImage, raw) && !_capture.HasMeaningfulProcessedChange(ocrImage))
                return;

            var layout = await _ocr.RecognizeLayoutAsync(ocrImage,
                includeBoxes: _frameObserver is { WantsFrames: true }, token);
            ApplyLayout(raw, layout, epoch, (double)ocrImage.Width / raw.Width,
                (double)ocrImage.Height / raw.Height, token);
        }

        internal void ApplyLayout(Bitmap raw, IReadOnlyList<RecognizedLine> layout, int epoch,
            double scaleX, double scaleY, CancellationToken token)
        {
            List<string>? texts = null;
            if (layout.Count > 0)
            {
                texts = new List<string>(layout.Count);
                foreach (var line in layout)
                    texts.Add(line.Text);
            }

            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (epoch != _epoch)
                    return;
                if (_log.IsDebugEnabled)
                    _log.Debug($"OCR produced {layout.Count} line(s).");
                if (texts is not null && !SameTexts(texts, _lastOcrTexts))
                {
                    _lastOcrTexts = texts.ToArray();
                    _aggregator.AddSnapshot(texts);
                    TranscriptUpdated?.Invoke(this, EventArgs.Empty);
                }
                NotifyParticipants(raw, layout, scaleX, scaleY, token);
            }
        }

        public void Dispose() => _ocr.Dispose();

        internal static bool SameTexts(List<string> texts, string[]? previous)
        {
            if (previous is null || previous.Length != texts.Count)
                return false;
            for (int i = 0; i < texts.Count; i++)
            {
                if (!string.Equals(texts[i], previous[i], StringComparison.Ordinal))
                    return false;
            }
            return true;
        }

        internal static IReadOnlyList<RecognizedLine> ScaleLayout(IReadOnlyList<RecognizedLine> layout, double scaleX, double scaleY)
        {
            var scaled = new List<RecognizedLine>(layout.Count);
            foreach (var line in layout)
                scaled.Add(new RecognizedLine(line.Text, line.X / scaleX, line.Y / scaleY, line.Width / scaleX, line.Height / scaleY));
            return scaled;
        }

        private void NotifyParticipants(Bitmap raw, IReadOnlyList<RecognizedLine> layout, double scaleX, double scaleY,
            CancellationToken token)
        {
            if (_frameObserver is not { WantsFrames: true })
                return;

            var now = DateTime.UtcNow;
            if (now - _lastParticipantSampleUtc < ParticipantSampleInterval)
                return;
            token.ThrowIfCancellationRequested();
            _lastParticipantSampleUtc = now;
            _frameObserver.OnFrame(raw, scaleX == 1 && scaleY == 1 ? layout : ScaleLayout(layout, scaleX, scaleY));
        }
    }
}
