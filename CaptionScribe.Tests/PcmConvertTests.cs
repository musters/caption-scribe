using System;
using CaptionScribe.Services;
using Xunit;

namespace CaptionScribe.Tests
{
    public class PcmConvertTests
    {
        [Fact]
        public void Pcm16BytesForSilence_MatchesRateAndDuration()
        {
            Assert.Equal(12_000, PcmConvert.Pcm16BytesForSilence(8000, 1, TimeSpan.FromMilliseconds(750)));
        }

        [Fact]
        public void MixToPcm16_CopiesPcm16()
        {
            byte[] mix = { 0x00, 0x01, 0xFF, 0x7F };
            var pcm = new byte[4];
            int n = PcmConvert.MixToPcm16(mix, frames: 2, channels: 1, isFloat: false, bitsPerSample: 16, pcm);
            Assert.Equal(4, n);
            Assert.Equal(mix, pcm);
        }

        [Fact]
        public void MixToPcm16_ConvertsFloat32()
        {
            var mix = new byte[8];
            BitConverter.GetBytes(1f).CopyTo(mix, 0);
            BitConverter.GetBytes(-1f).CopyTo(mix, 4);
            var pcm = new byte[4];
            PcmConvert.MixToPcm16(mix, frames: 2, channels: 1, isFloat: true, bitsPerSample: 32, pcm);
            Assert.Equal(32767, BitConverter.ToInt16(pcm, 0));
            Assert.Equal(-32767, BitConverter.ToInt16(pcm, 2));
        }

        [Fact]
        public void PeakPcm16_UsesMaxAbsoluteSample()
        {
            var pcm = new byte[4];
            BitConverter.GetBytes((short)100).CopyTo(pcm, 0);
            BitConverter.GetBytes((short)-16384).CopyTo(pcm, 2);
            Assert.Equal(0.5f, PcmConvert.PeakPcm16(pcm), 3);
        }

        [Fact]
        public void Adapter_6chFloat_ToStereo_NoThrow_MapsCenterAndRearChannels()
        {
            var adapter = new PcmFormatAdapter(48000, 6, true, 32, 48000, 2);
            var source = new byte[6 * sizeof(float) * 2];
            for (int frame = 0; frame < 2; frame++)
            {
                float[] samples = { 0.4f, -0.4f, 0.1f, 0f, 0.2f, -0.2f };
                for (int channel = 0; channel < samples.Length; channel++)
                    BitConverter.GetBytes(samples[channel]).CopyTo(source, (frame * samples.Length + channel) * sizeof(float));
            }
            var output = new byte[PcmFormatAdapter.MaxOutputBytes(2, 48000, 48000, 2)];

            int written = adapter.Convert(source, 2, output);

            Assert.Equal(8, written);
            Assert.InRange(BitConverter.ToInt16(output, 0), 6300, 6550);
            Assert.InRange(BitConverter.ToInt16(output, 2), -5100, -4800);
        }

        [Fact]
        public void Adapter_44100To48000_PreservesPacketBoundaryContinuity()
        {
            const int packetFrames = 441;
            const int packetCount = 10;
            var adapter = new PcmFormatAdapter(44100, 1, false, 16, 48000, 1);
            var source = new byte[packetFrames * sizeof(short)];
            var output = new byte[PcmFormatAdapter.MaxOutputBytes(packetFrames, 44100, 48000, 1)];
            short previous = 0;
            int totalOutputFrames = 0;
            for (int packet = 0; packet < packetCount; packet++)
            {
                for (int frame = 0; frame < packetFrames; frame++)
                {
                    double time = (packet * packetFrames + frame) / 44100.0;
                    short sample = (short)(Math.Sin(2 * Math.PI * 1000 * time) * 12000);
                    BitConverter.GetBytes(sample).CopyTo(source, frame * sizeof(short));
                }
                int bytes = adapter.Convert(source, packetFrames, output);
                int frames = bytes / sizeof(short);
                totalOutputFrames += frames;
                for (int frame = 0; frame < frames; frame++)
                {
                    short sample = BitConverter.ToInt16(output, frame * sizeof(short));
                    Assert.InRange(Math.Abs(sample - previous), 0, 2200);
                    previous = sample;
                }
            }
            Assert.InRange(totalOutputFrames, 4798, 4800);
        }

        [Fact]
        public void Adapter_Packed24Bit_DecodesSignedPcm()
        {
            var adapter = new PcmFormatAdapter(48000, 1, false, 24, 48000, 1);
            byte[] source = { 0x00, 0x00, 0x40 };
            var output = new byte[PcmFormatAdapter.MaxOutputBytes(1, 48000, 48000, 1)];

            int written = adapter.Convert(source, 1, output);

            Assert.Equal(2, written);
            Assert.InRange(BitConverter.ToInt16(output), 16380, 16385);
        }

        [Fact]
        public void Adapter_OddChannelCount_DoesNotReadPastInput()
        {
            var adapter = new PcmFormatAdapter(48000, 5, false, 16, 48000, 2);
            var source = new byte[5 * sizeof(short)];
            var output = new byte[PcmFormatAdapter.MaxOutputBytes(1, 48000, 48000, 2)];

            int written = adapter.Convert(source, 1, output);

            Assert.Equal(4, written);
        }
    }
}
