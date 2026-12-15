using System;
using System.Collections.Generic;
using System.IO;

namespace CaptionScribe.Services
{
    // Access is serialized by the owning audio session.
    internal sealed class WavSegmentWriter : IDisposable
    {
        private readonly int _rate;
        private readonly int _channels;
        private readonly uint _maxDataBytes;
        private readonly long _partLimit;
        private readonly List<string> _paths = new();
        public PcmWavWriter? Current { get; private set; }
        public string[] Paths() => _paths.ToArray();
        public string? First => _paths.Count == 0 ? null : _paths[0];

        public WavSegmentWriter(int rate, int channels, uint maxDataBytes, long partLimit)
        {
            _rate = rate;
            _channels = channels;
            _maxDataBytes = maxDataBytes;
            _partLimit = partLimit;
        }

        public bool Open(string basePath, AudioDiskBudget? budget)
        {
            if (Current != null) return true;
            if (budget != null && !budget.TryReserveCapture(PcmWavWriter.HeaderSize)) return false;
            try { OpenNext(basePath); }
            finally { budget?.CompleteCaptureWrite(PcmWavWriter.HeaderSize); }
            return true;
        }

        private void OpenNext(string basePath)
        {
            int part = _paths.Count + 1;
            string path = part == 1 ? basePath : Path.Combine(Path.GetDirectoryName(basePath) ?? "",
                Path.GetFileNameWithoutExtension(basePath) + "-part" + part + ".wav");
            Current = new PcmWavWriter(path, _rate, _channels, _maxDataBytes);
            _paths.Add(path);
        }

        public AudioStopReason Write(ReadOnlySpan<byte> pcm, AudioDiskBudget? budget)
        {
            bool rollover = Current!.DataBytes + pcm.Length > _partLimit;
            long bytes = pcm.Length + (rollover ? PcmWavWriter.HeaderSize : 0);
            if (budget != null && !budget.TryReserveCapture(bytes)) return AudioStopReason.Budget;
            try
            {
                if (rollover)
                {
                    var previous = Current;
                    Current = null;
                    previous.CloseForRollover();
                    OpenNext(_paths[0]);
                }
                return Current!.Write(pcm) ? AudioStopReason.None : AudioStopReason.SizeCap;
            }
            finally { budget?.CompleteCaptureWrite(bytes); }
        }

        public void Seal()
        {
            var writer = Current;
            Current = null;
            writer?.Dispose();
        }

        public void Reset()
        {
            _paths.Clear();
            Seal();
        }

        public void Dispose() => Seal();
    }
}
