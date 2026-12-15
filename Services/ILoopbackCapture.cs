using System;

namespace CaptionScribe.Services
{
    internal interface ILoopbackCapture : IDisposable
    {
        int SampleRate { get; }
        int Channels { get; }
        bool IsFloat { get; }
        int BitsPerSample { get; }
        int MaxPacketBytes { get; }

        /// <summary>Copy one packet; qpc100ns is the first frame's QPC position or -1 if unavailable.</summary>
        int Read(byte[] buffer, out int frames, out long qpc100ns, out bool discontinuity);
    }

    internal interface ILoopbackCaptureFactory
    {
        ILoopbackCapture Start();
    }
}
