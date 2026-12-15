using System;
using System.Diagnostics;

namespace CaptionScribe.Services
{
    internal sealed class AudioTimeline
    {
        private readonly object _gate = new();
        private long _accumulated100ns;
        private long _segmentStartQpc100ns = -1;
        private bool _everStarted;

        public static long Now100ns()
            => (long)(Stopwatch.GetTimestamp() * (TimeSpan.TicksPerSecond / (double)Stopwatch.Frequency));

        public void Resume(TimeSpan pauseGap)
        {
            lock (_gate)
            {
                if (_segmentStartQpc100ns >= 0)
                    return;
                if (_everStarted)
                    _accumulated100ns += pauseGap.Ticks;
                _everStarted = true;
                _segmentStartQpc100ns = Now100ns();
            }
        }

        public void Pause()
        {
            lock (_gate)
            {
                if (_segmentStartQpc100ns < 0)
                    return;
                _accumulated100ns += Math.Max(0, Now100ns() - _segmentStartQpc100ns);
                _segmentStartQpc100ns = -1;
            }
        }

        public long? ToTimeline(long qpc100ns)
        {
            lock (_gate)
            {
                if (_segmentStartQpc100ns < 0)
                    return null;
                return _accumulated100ns + Math.Max(0, qpc100ns - _segmentStartQpc100ns);
            }
        }

        public long PausedLength100ns
        {
            get { lock (_gate) return _accumulated100ns; }
        }

        public void Reset()
        {
            lock (_gate)
            {
                _accumulated100ns = 0;
                _segmentStartQpc100ns = -1;
                _everStarted = false;
            }
        }
    }
}