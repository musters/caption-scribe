using System;
using System.Collections.Generic;
using System.IO;

namespace CaptionScribe.Services
{
    internal readonly record struct AudioTrackSnapshot(string[] Paths, long[] DataBytes);

    // Access is serialized by the owning audio session.
    internal sealed class WavSegmentWriter : IDisposable
    {
        private readonly int _rate;
        private readonly int _channels;
        private readonly uint _maxDataBytes;
        private readonly long _partLimit;
        private readonly List<string> _paths = new();
        private readonly List<long> _sealedLengths = new();
        public PcmWavWriter? Current { get; private set; }
        public string[] Paths() => _paths.ToArray();
        public string? First => _paths.Count == 0 ? null : _paths[0];

        // The capture pump owns the exact PCM boundaries. No file I/O is
        // needed to freeze them, even during a rollover or a long meeting.
        public AudioTrackSnapshot Snapshot()
        {
            var paths = new List<string>(_paths.Count);
            var lengths = new List<long>(_paths.Count);
            for (int i = 0; i < _paths.Count; i++)
            {
                long length = i < _sealedLengths.Count ? _sealedLengths[i] : Current!.DataBytes;
                if (length == 0) continue;
                paths.Add(_paths[i]);
                lengths.Add(length);
            }
            return new AudioTrackSnapshot(paths.ToArray(), lengths.ToArray());
        }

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
                    _sealedLengths.Add(previous.DataBytes);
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
            if (writer != null)
            {
                _sealedLengths.Add(writer.DataBytes);
                writer.Dispose();
            }
        }

        public void Reset()
        {
            try { Seal(); }
            finally
            {
                _paths.Clear();
                _sealedLengths.Clear();
            }
        }

        public void Dispose() => Seal();
    }
}
