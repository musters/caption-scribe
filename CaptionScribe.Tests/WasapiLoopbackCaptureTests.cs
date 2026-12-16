using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using CaptionScribe.Core.Logging;
using CaptionScribe.Services;
using Xunit;

namespace CaptionScribe.Tests
{
    public class WasapiLoopbackCaptureTests
    {
        [Fact]
        public void PreferProcess_UsesProcessWhenPidKnown()
        {
            var used = WasapiLoopbackCapture.PreferProcess(42, pid => new Marker(pid), () => new Marker(0));
            Assert.Equal(42u, ((Marker)used).Pid);
        }

        [Fact]
        public void PreferProcess_FallsBackToDeviceWhenProcessThrows()
        {
            var used = WasapiLoopbackCapture.PreferProcess(9, _ => throw new InvalidOperationException("no"),
                () => new Marker(0));
            Assert.Equal(0u, ((Marker)used).Pid);
        }

        [Fact]
        public void PreferProcess_UsesDeviceWhenPidIsZero()
        {
            var used = WasapiLoopbackCapture.PreferProcess(0, pid => new Marker(pid), () => new Marker(7));
            Assert.Equal(7u, ((Marker)used).Pid);
        }

        [Fact]
        public void ProductionFactory_UsesProcessAndLogsPid()
        {
            var log = new RecordingLog();
            var factory = new WasapiLoopbackFactory(() => 42, log,
                pid => new Marker(pid), () => new Marker(0));

            var capture = factory.Start();

            Assert.Equal(42u, ((Marker)capture).Pid);
            Assert.Equal(PlaybackSource.Teams, factory.Source);
            Assert.Contains(log.Infos, message => message.Contains("pid 42", StringComparison.Ordinal));
        }

        [Fact]
        public void ProductionFactory_LogsMissingTeamsOnlyOnce()
        {
            var log = new RecordingLog();
            var factory = new WasapiLoopbackFactory(() => 0, log,
                _ => new Marker(1), () => new Marker(0));

            factory.Start();
            factory.Start();

            Assert.Equal(PlaybackSource.DefaultDevice, factory.Source);
            Assert.Single(log.Infos);
            Assert.Contains("Teams window not found", log.Infos[0], StringComparison.Ordinal);
        }

        [Fact]
        public void ProductionFactory_LogsProcessFailureAndFallsBack()
        {
            var log = new RecordingLog();
            var factory = new WasapiLoopbackFactory(() => 9, log,
                _ => throw new InvalidOperationException("activation failed"), () => new Marker(0));

            var capture = factory.Start();

            Assert.Equal(0u, ((Marker)capture).Pid);
            Assert.Equal(PlaybackSource.DefaultDevice, factory.Source);
            Assert.Contains(log.Warnings, message => message.Contains("activation failed", StringComparison.Ordinal));
        }

        [Fact]
        public void DiscontinuityPreservesSamples_AndSilentPacketClearsReusedBuffer()
        {
            byte[] samples = { 5, 6, 7, 8 };
            byte[] buffer = new byte[samples.Length];
            IntPtr data = Marshal.AllocHGlobal(samples.Length);
            try
            {
                Marshal.Copy(samples, 0, data, samples.Length);
                WasapiLoopbackCapture.CopyPacket(data, WasapiLoopbackCapture.BufferFlagDataDiscontinuity,
                    buffer, buffer.Length);
                Assert.Equal(samples, buffer);
                WasapiLoopbackCapture.CopyPacket(data, WasapiLoopbackCapture.BufferFlagSilent, buffer, buffer.Length);
                Assert.Equal(new byte[buffer.Length], buffer);
            }
            finally { Marshal.FreeHGlobal(data); }
        }

        [Fact]
        public void WasapiBufferFlags_MatchAudioClientDefinitions()
        {
            Assert.Equal(0x1u, WasapiLoopbackCapture.BufferFlagDataDiscontinuity);
            Assert.Equal(0x2u, WasapiLoopbackCapture.BufferFlagSilent);
            Assert.Equal(0x4u, WasapiLoopbackCapture.BufferFlagTimestampError);
        }

        private sealed class Marker : ILoopbackCapture
        {
            public Marker(uint pid) => Pid = pid;
            public uint Pid { get; }
            public int SampleRate => 8000;
            public int Channels => 1;
            public bool IsFloat => false;
            public int BitsPerSample => 16;
            public int MaxPacketBytes => 4096;
            public int Read(byte[] buffer, out int frames, out long qpc100ns, out bool discontinuity)
            {
                frames = 0;
                qpc100ns = -1;
                discontinuity = false;
                return 0;
            }
            public void Dispose() { }
        }

        private sealed class RecordingLog : ILog
        {
            public List<string> Infos { get; } = new();
            public List<string> Warnings { get; } = new();
            public bool IsDebugEnabled => false;
            public void Debug(string message) { }
            public void Info(string message) => Infos.Add(message);
            public void Warning(string message) => Warnings.Add(message);
            public void Error(string message, Exception? exception = null) { }
        }
    }
}
