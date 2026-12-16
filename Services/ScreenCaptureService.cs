using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using CaptionScribe.Models;
using Windows.Media.Ocr;

namespace CaptionScribe.Services
{
    public sealed class ScreenCaptureService : IDisposable
    {
        // Reused frame buffers (the capture loop is single-threaded); avoids per-cycle LOH churn.
        private Bitmap? _rawPool;
        private Bitmap? _processedPool;
        private Graphics? _rawGraphics;
        private Graphics? _processedGraphics;

        /// <summary>
        /// Grabs the screen region at native resolution and color into a reused buffer. The returned bitmap is
        /// owned by this service — do not dispose it; it is overwritten on the next call.
        /// </summary>
        public Bitmap CaptureRaw(CaptureRegion region)
        {
            var raw = EnsurePool(ref _rawPool, ref _rawGraphics, region.Width, region.Height);
            _rawGraphics!.CopyFromScreen(region.X, region.Y, 0, 0,
                new Size(region.Width, region.Height), CopyPixelOperation.SourceCopy);
            return raw;
        }

        /// <summary>OCR input is capped so a full-screen region × upscale cannot allocate tens of megabytes per frame.</summary>
        internal const int MaxProcessedPixels = 4_000_000;

        internal static void ClampProcessedSize(int srcWidth, int srcHeight, int upscaleFactor, out int destWidth, out int destHeight)
        {
            int scale = Math.Max(1, upscaleFactor);
            srcWidth = Math.Max(1, srcWidth);
            srcHeight = Math.Max(1, srcHeight);
            double areaScale = Math.Sqrt(MaxProcessedPixels / ((double)srcWidth * srcHeight));
            double edgeScale = OcrEngine.MaxImageDimension / (double)Math.Max(srcWidth, srcHeight);
            double factor = Math.Min(scale, Math.Min(areaScale, edgeScale));
            destWidth = Math.Max(1, (int)(srcWidth * factor));
            destHeight = Math.Max(1, (int)(srcHeight * factor));
        }

        /// <summary>
        /// Upscales and optionally contrast-enhances a raw frame for OCR into a reused buffer. The returned
        /// bitmap is owned by this service — do not dispose it; it is overwritten on the next call.
        /// Destination size is clamped to <see cref="MaxProcessedPixels"/>.
        /// </summary>
        public Bitmap Process(Bitmap raw, int upscaleFactor, bool enhance)
        {
            ClampProcessedSize(raw.Width, raw.Height, upscaleFactor, out int destW, out int destH);
            var processed = EnsurePool(ref _processedPool, ref _processedGraphics, destW, destH);
            var g = _processedGraphics!;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.Half;

            if (enhance)
            {
                using var attributes = new ImageAttributes();
                attributes.SetColorMatrix(GrayscaleContrast);
                var dest = new Rectangle(0, 0, processed.Width, processed.Height);
                g.DrawImage(raw, dest, 0, 0, raw.Width, raw.Height, GraphicsUnit.Pixel, attributes);
            }
            else
            {
                g.DrawImage(raw, 0, 0, processed.Width, processed.Height);
            }
            return processed;
        }

        // Reuses the pooled bitmap when the size matches, otherwise (re)allocates it.
        private static Bitmap EnsurePool(ref Bitmap? pool, ref Graphics? graphics, int width, int height)
        {
            if (pool is null || pool.Width != width || pool.Height != height)
            {
                graphics?.Dispose();
                graphics = null;
                pool?.Dispose();
                pool = new Bitmap(width, height, PixelFormat.Format32bppArgb);
                graphics = Graphics.FromImage(pool);
            }
            return pool;
        }

        /// <summary>Frees the pooled frame buffers (called when capture stops so idle memory stays low).</summary>
        public void ReleaseBuffers()
        {
            _rawGraphics?.Dispose();
            _processedGraphics?.Dispose();
            _rawGraphics = null;
            _processedGraphics = null;
            _rawPool?.Dispose();
            _processedPool?.Dispose();
            _rawPool = null;
            _processedPool = null;
            ResetChangeDetection();
        }

        public void Dispose() => ReleaseBuffers();

        private readonly LumaSampler _rawChange = new();
        private readonly LumaSampler _processedChange = new();

        /// <summary>True when the raw frame differs enough from the last accepted one to warrant processing.</summary>
        public bool HasMeaningfulChange(Bitmap bitmap) => _rawChange.HasChange(bitmap);

        /// <summary>True when the processed/grayscale OCR image differs enough to warrant Recognize.</summary>
        public bool HasMeaningfulProcessedChange(Bitmap bitmap) => _processedChange.HasChange(bitmap);

        public void ResetChangeDetection()
        {
            _rawChange.Reset();
            _processedChange.Reset();
        }

        private sealed class LumaSampler
        {
            private const int SampleStep = 4;
            private const int BytesPerPixel = 4;
            private const int Blue = 0, Green = 1, Red = 2;
            private const int LumRed = 77, LumGreen = 150, LumBlue = 29, LumShift = 8;
            private const int MinChangedSamples = 2;
            private const int ChangedSampleDivisor = 40;
            private const int MinLumaDelta = 12;

            private readonly object _gate = new();
            private byte[]? _prevSample;
            private byte[]? _currSample;

            public unsafe bool HasChange(Bitmap bitmap)
            {
                var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
                var data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    lock (_gate)
                    {
                        int w = bitmap.Width, h = bitmap.Height;
                        int nx = (w + SampleStep - 1) / SampleStep;
                        int ny = (h + SampleStep - 1) / SampleStep;
                        int n = nx * ny;
                        if (_currSample is null || _currSample.Length != n)
                            _currSample = new byte[n];

                        byte* src = (byte*)data.Scan0;
                        int i = 0;
                        for (int y = 0; y < h; y += SampleStep)
                        {
                            byte* row = src + (long)y * data.Stride;
                            for (int x = 0; x < w; x += SampleStep)
                            {
                                byte* px = row + x * BytesPerPixel;
                                int luma = (px[Red] * LumRed + px[Green] * LumGreen + px[Blue] * LumBlue) >> LumShift;
                                _currSample[i++] = (byte)luma;
                            }
                        }

                        if (_prevSample is null || _prevSample.Length != n)
                        {
                            _prevSample = (byte[])_currSample.Clone();
                            return true;
                        }

                        int threshold = Math.Max(MinChangedSamples, n / ChangedSampleDivisor);
                        int changed = 0;
                        for (i = 0; i < n; i++)
                        {
                            int d = _currSample[i] - _prevSample[i];
                            if (d < 0) d = -d;
                            if (d > MinLumaDelta && ++changed >= threshold)
                                break;
                        }
                        if (changed < threshold)
                            return false;

                        Buffer.BlockCopy(_currSample, 0, _prevSample, 0, n);
                        return true;
                    }
                }
                finally
                {
                    bitmap.UnlockBits(data);
                }
            }

            public void Reset()
            {
                lock (_gate)
                {
                    _prevSample = null;
                    _currSample = null;
                }
            }
        }

        // Grayscale (luminance) with a mild contrast boost centred on mid-grey, to sharpen thin text.
        private static readonly ColorMatrix GrayscaleContrast = BuildGrayscaleContrast(1.4f);

        private static ColorMatrix BuildGrayscaleContrast(float contrast)
        {
            float t = 0.5f * (1f - contrast);
            float r = 0.299f * contrast;
            float g = 0.587f * contrast;
            float b = 0.114f * contrast;
            return new ColorMatrix(new[]
            {
                new[] { r, r, r, 0f, 0f },
                new[] { g, g, g, 0f, 0f },
                new[] { b, b, b, 0f, 0f },
                new[] { 0f, 0f, 0f, 1f, 0f },
                new[] { t, t, t, 0f, 1f },
            });
        }
    }
}
