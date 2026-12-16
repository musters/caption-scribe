using System;
using System.Collections.Generic;
using System.IO;

namespace CaptionScribe.Services
{
    // Keep immutable frame boundaries and at most one open PCM stream per track.
    internal sealed class Pcm16Sequence : IDisposable
    {
        private sealed record Part(string Path, long Start, long Length);
        private readonly List<Part> _parts = new();
        private readonly FileShare _share;
        private FileStream? _stream;
        private int _index = -1;

        private Pcm16Sequence(FileShare share) => _share = share;
        public int SampleRate { get; private set; }
        public int Channels { get; private set; }
        public int BlockAlign => Channels * sizeof(short);
        public long TotalDataBytes { get; private set; }
        // Direct export is safe only when every closed part still ends at the
        // original capture boundary. Otherwise use a bounded snapshot or fail.
        public bool SameLengths(Pcm16Sequence other)
        {
            if (_parts.Count != other._parts.Count) return false;
            for (int i = 0; i < _parts.Count; i++)
                if (_parts[i] != other._parts[i]) return false;
            return true;
        }

        public long SnapshotBytes => TotalDataBytes + (long)_parts.Count * PcmWavWriter.HeaderSize;

        public static bool TryOpen(IReadOnlyList<string> paths, FileShare share, out Pcm16Sequence sequence,
            IReadOnlyList<long>? capturedBytes = null)
        {
            sequence = null!;
            if (paths.Count == 0 || (capturedBytes != null && capturedBytes.Count != paths.Count)) return false;
            var result = new Pcm16Sequence(share);
            try
            {
                foreach (var path in paths)
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, share);
                    using var reader = new BinaryReader(stream);
                    if (stream.Length < PcmWavWriter.HeaderSize ||
                        !reader.ReadBytes(4).AsSpan().SequenceEqual("RIFF"u8))
                        return false;
                    stream.Position = 8;
                    if (!reader.ReadBytes(8).AsSpan().SequenceEqual("WAVEfmt "u8) ||
                        reader.ReadInt32() != 16 || reader.ReadInt16() != 1)
                        return false;
                    int channels = reader.ReadInt16();
                    int rate = reader.ReadInt32();
                    stream.Position = 34;
                    if (channels is not (1 or 2) || rate <= 0 || reader.ReadInt16() != 16 ||
                        !reader.ReadBytes(4).AsSpan().SequenceEqual("data"u8))
                        return false;
                    if (result._parts.Count > 0 && (result.SampleRate != rate || result.Channels != channels))
                        return false;
                    result.SampleRate = rate;
                    result.Channels = channels;
                    long length = Math.Min(stream.Length - PcmWavWriter.HeaderSize, PcmWavWriter.MaxDataBytes);
                    length -= length % result.BlockAlign;
                    if (capturedBytes != null)
                    {
                        long limit = capturedBytes[result._parts.Count];
                        if (limit > length || limit % result.BlockAlign != 0) return false;
                        length = limit;
                    }
                    if (length <= 0) return false;
                    result._parts.Add(new Part(path, result.TotalDataBytes, length));
                    result.TotalDataBytes += length;
                }
                sequence = result;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }

        public void Snapshot(List<string> snapshots, string directory, string prefix)
        {
            var buffer = new byte[CopyBufferSize];
            foreach (var part in _parts)
            {
                string path = Path.Combine(directory, prefix + Guid.NewGuid().ToString("N") + ".tmp.wav");
                snapshots.Add(path);
                if (!CopyPart(part, path, buffer))
                    throw new IOException("Audio changed during export.");
            }
        }

        private const int CopyBufferSize = 64 * 1024;
        public bool CopySingle(string path) => CopyPart(_parts[0], path, new byte[CopyBufferSize]);

        private bool CopyPart(Part part, string path, byte[] buffer)
        {
            using var writer = new PcmWavWriter(path, SampleRate, Channels);
            for (long offset = 0; offset < part.Length;)
            {
                int count = (int)Math.Min(buffer.Length, part.Length - offset);
                if (ReadAtBytes(part.Start + offset, buffer, count) != count || !writer.Write(buffer.AsSpan(0, count)))
                    return false;
                offset += count;
            }
            return true;
        }

        public int ReadAtBytes(long offset, byte[] buffer, int count)
        {
            if (offset < 0 || count < 0 || offset > TotalDataBytes - count)
                return 0;
            int copied = 0;
            while (copied < count)
            {
                int i = _index < 0 || offset < _parts[_index].Start ? 0 : _index;
                while (offset >= _parts[i].Start + _parts[i].Length) i++;
                Part part = _parts[i];
                if (_index != i)
                {
                    _stream?.Dispose();
                    _stream = new FileStream(part.Path, FileMode.Open, FileAccess.Read, _share);
                    _index = i;
                }
                long local = offset - part.Start;
                int requested = (int)Math.Min(count - copied, part.Length - local);
                _stream!.Position = PcmWavWriter.HeaderSize + local;
                int read = _stream.ReadAtLeast(buffer.AsSpan(copied, requested), requested, throwOnEndOfStream: false);
                copied += read;
                offset += read;
                if (read != requested) break;
            }
            return copied;
        }

        public void Dispose() => _stream?.Dispose();
    }
}
