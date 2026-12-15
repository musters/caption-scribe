using System;
using System.Buffers.Binary;

namespace CaptionScribe.Services
{
    internal sealed class PcmFormatAdapter
    {
        private const float CenterWeight = 0.70710678f;

        private readonly int _sourceChannels;
        private readonly int _sourceBits;
        private readonly bool _sourceFloat;
        private readonly int _destinationChannels;
        private readonly int _sourceBytesPerSample;
        private readonly double _sourceFramesPerOutput;
        private double _phase;
        private float _previousLeft;
        private float _previousRight;
        private bool _hasPrevious;

        public PcmFormatAdapter(int srcRate, int srcChannels, bool srcFloat, int srcBits, int dstRate, int dstChannels)
        {
            if (srcRate <= 0) throw new ArgumentOutOfRangeException(nameof(srcRate));
            if (srcChannels is < 1 or > 8) throw new ArgumentOutOfRangeException(nameof(srcChannels));
            if (srcBits is not (16 or 24 or 32)) throw new ArgumentOutOfRangeException(nameof(srcBits));
            if (srcFloat && srcBits != 32) throw new ArgumentException("Only float32 input is supported.", nameof(srcBits));
            if (dstRate <= 0) throw new ArgumentOutOfRangeException(nameof(dstRate));
            if (dstChannels is not (1 or 2)) throw new ArgumentOutOfRangeException(nameof(dstChannels));

            _sourceChannels = srcChannels;
            _sourceFloat = srcFloat;
            _sourceBits = srcBits;
            _destinationChannels = dstChannels;
            _sourceBytesPerSample = srcBits / 8;
            _sourceFramesPerOutput = srcRate / (double)dstRate;
        }

        public static int MaxOutputBytes(int srcFrames, int srcRate, int dstRate, int dstChannels)
        {
            if (srcFrames < 0 || srcRate <= 0 || dstRate <= 0 || dstChannels is not (1 or 2))
                throw new ArgumentOutOfRangeException();
            long frames = ((long)(srcFrames + 2) * dstRate + srcRate - 1) / srcRate + 1;
            long bytes = frames * dstChannels * sizeof(short);
            return checked((int)bytes);
        }

        public int Convert(ReadOnlySpan<byte> src, int frames, Span<byte> dst)
        {
            if (frames < 0) throw new ArgumentOutOfRangeException(nameof(frames));
            if (frames == 0) return 0;
            int sourceBlockAlign = _sourceChannels * _sourceBytesPerSample;
            if (src.Length < checked(frames * sourceBlockAlign))
                throw new ArgumentException("Source buffer is too small.", nameof(src));

            int combinedFrames = frames + (_hasPrevious ? 1 : 0);
            int writtenFrames = 0;
            int lastFrame = combinedFrames - 1;
            while (_phase <= lastFrame)
            {
                int firstFrame = (int)_phase;
                float fraction = (float)(_phase - firstFrame);
                if (firstFrame == lastFrame && fraction > 0f)
                    break;
                MapFrame(src, firstFrame, out float left0, out float right0);
                int secondFrame = Math.Min(firstFrame + 1, lastFrame);
                MapFrame(src, secondFrame, out float left1, out float right1);
                float left = left0 + (left1 - left0) * fraction;
                float right = right0 + (right1 - right0) * fraction;

                int destinationOffset = writtenFrames * _destinationChannels * sizeof(short);
                int required = destinationOffset + _destinationChannels * sizeof(short);
                if (required > dst.Length)
                    throw new ArgumentException("Destination buffer is too small.", nameof(dst));
                if (_destinationChannels == 1)
                    WriteSample(dst, destinationOffset, (left + right) * 0.5f);
                else
                {
                    WriteSample(dst, destinationOffset, left);
                    WriteSample(dst, destinationOffset + sizeof(short), right);
                }
                writtenFrames++;
                _phase += _sourceFramesPerOutput;
            }

            MapFrame(src, _hasPrevious ? frames : frames - 1, out _previousLeft, out _previousRight);
            _phase -= _hasPrevious ? frames : frames - 1;
            _hasPrevious = true;
            return writtenFrames * _destinationChannels * sizeof(short);
        }

        private void MapFrame(ReadOnlySpan<byte> src, int combinedFrame, out float left, out float right)
        {
            if (_hasPrevious && combinedFrame == 0)
            {
                left = _previousLeft;
                right = _previousRight;
                return;
            }

            int sourceFrame = combinedFrame - (_hasPrevious ? 1 : 0);
            int sampleOffset = sourceFrame * _sourceChannels * _sourceBytesPerSample;
            if (_sourceChannels == 1)
            {
                left = right = ReadSample(src, sampleOffset);
                return;
            }

            left = ReadSample(src, sampleOffset);
            right = ReadSample(src, sampleOffset + _sourceBytesPerSample);
            if (_sourceChannels > 2)
            {
                float center = ReadSample(src, sampleOffset + 2 * _sourceBytesPerSample);
                left += center * CenterWeight;
                right += center * CenterWeight;
                int rearChannels = 0;
                if (_sourceChannels > 4)
                {
                    left += ReadSample(src, sampleOffset + 4 * _sourceBytesPerSample) * CenterWeight;
                    rearChannels++;
                    if (_sourceChannels > 5)
                    {
                        right += ReadSample(src, sampleOffset + 5 * _sourceBytesPerSample) * CenterWeight;
                        rearChannels++;
                    }
                }
                if (_sourceChannels > 6)
                {
                    left += ReadSample(src, sampleOffset + 6 * _sourceBytesPerSample) * CenterWeight;
                    rearChannels++;
                    if (_sourceChannels > 7)
                    {
                        right += ReadSample(src, sampleOffset + 7 * _sourceBytesPerSample) * CenterWeight;
                        rearChannels++;
                    }
                }
                float scale = 1f / (1f + CenterWeight * (1 + rearChannels));
                left *= scale;
                right *= scale;
            }
        }

        private float ReadSample(ReadOnlySpan<byte> src, int offset)
        {
            if (_sourceFloat)
                return BinaryPrimitives.ReadSingleLittleEndian(src.Slice(offset, sizeof(float)));
            return _sourceBits switch
            {
                16 => BinaryPrimitives.ReadInt16LittleEndian(src.Slice(offset, sizeof(short))) / 32768f,
                24 => ReadInt24(src, offset) / 8388608f,
                32 => BinaryPrimitives.ReadInt32LittleEndian(src.Slice(offset, sizeof(int))) / 2147483648f,
                _ => 0f,
            };
        }

        private static int ReadInt24(ReadOnlySpan<byte> src, int offset)
            => src[offset] | src[offset + 1] << 8 | (sbyte)src[offset + 2] << 16;

        private static void WriteSample(Span<byte> dst, int offset, float value)
        {
            if (value > 1f) value = 1f;
            if (value < -1f) value = -1f;
            short sample = (short)(value * 32767f);
            BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(offset, sizeof(short)), sample);
        }
    }
}