using System;
using System.Threading;
using CaptionScribe.Core.Logging;

namespace CaptionScribe.Services
{
    internal sealed class AudioDiskBudget : IDisposable
    {
        internal static readonly TimeSpan ReconcileInterval = TimeSpan.FromSeconds(60);
        internal const double WarnFraction = 0.90;

        private readonly Func<string?> _configuredDir;
        private readonly ILog _log;
        private readonly Func<string?, long> _scan;
        private readonly object _reconcileGate = new();
        private long _limitBytes;
        private long _usedBytes;
        private long _inFlightBytes;
        private long _writeGeneration;
        private string? _exportPrefix;
        private long _exportBytes;
        private Timer? _timer;
        private int _warnedNearLimit;
        private int _captureStopped;

        public AudioDiskBudget(Func<string?> configuredDir, long limitBytes, ILog log,
            Func<string?, long>? scan = null)
        {
            _configuredDir = configuredDir;
            _log = log;
            _scan = scan ?? (dir => AudioAutoSave.AudioUsageBytes(dir));
            SetLimit(limitBytes);
        }

        public long LimitBytes => Interlocked.Read(ref _limitBytes);
        public long UsedBytes => Interlocked.Read(ref _usedBytes);
        public bool NearLimit => UsedBytes >= LimitBytes * WarnFraction;
        public bool Exhausted => UsedBytes >= LimitBytes;

        public void PrepareCapture()
        {
            Reconcile();
            Interlocked.Exchange(ref _captureStopped, 0);
        }

        public bool TryReserveCapture(long bytes)
        {
            if (Volatile.Read(ref _captureStopped) != 0)
                return false;
            Interlocked.Add(ref _inFlightBytes, bytes);
            Interlocked.Increment(ref _writeGeneration);
            if (TryReserve(bytes))
                return true;
            CompleteCaptureWrite(bytes);
            // Even a smaller mic packet must stop after loopback hit the limit.
            Interlocked.Exchange(ref _captureStopped, 1);
            return false;
        }

        public void CompleteCaptureWrite(long bytes) => Interlocked.Add(ref _inFlightBytes, -bytes);

        public bool TryReserve(long bytes)
        {
            if (bytes < 0)
                throw new ArgumentOutOfRangeException(nameof(bytes));
            if (bytes == 0)
                return true;

            while (true)
            {
                long used = UsedBytes;
                long limit = Interlocked.Read(ref _limitBytes);
                if (bytes > limit - used)
                    return false;
                if (Interlocked.CompareExchange(ref _usedBytes, used + bytes, used) != used)
                    continue;

                LogNearLimitIfNeeded(used + bytes, limit);
                return true;
            }
        }

        public void SetLimit(long bytes)
        {
            if (bytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(bytes));
            Interlocked.Exchange(ref _limitBytes, bytes);
            if (UsedBytes < bytes * WarnFraction)
                Interlocked.Exchange(ref _warnedNearLimit, 0);
        }

        public void Reconcile()
        {
            lock (_reconcileGate)
            {
                // A scan overlapping a capture write cannot tell whether the
                // file length already includes the packet. Keep the reservation
                // ledger intact and defer that scan instead of counting it twice.
                long generation = Interlocked.Read(ref _writeGeneration);
                if (Interlocked.Read(ref _inFlightBytes) != 0)
                    return;
                long before = UsedBytes;
                long scanned = _exportPrefix is null ? _scan(_configuredDir())
                    : AudioAutoSave.AudioUsageBytes(_configuredDir(), _exportPrefix);
                if (generation != Interlocked.Read(ref _writeGeneration))
                    return;
                Interlocked.Add(ref _usedBytes, Math.Max(0, scanned) + _exportBytes - before);
                if (UsedBytes < LimitBytes * WarnFraction)
                    Interlocked.Exchange(ref _warnedNearLimit, 0);
                else
                    LogNearLimitIfNeeded(UsedBytes, LimitBytes);
            }
        }

        // One Save at a time. Exclude this export's files from scans while the
        // full reservation covers both existing and yet-to-be-written bytes.
        public bool TryBeginExport(string prefix, long bytes)
        {
            lock (_reconcileGate)
            {
                Reconcile();
                if (_exportPrefix is not null || !TryReserve(bytes))
                    return false;
                _exportPrefix = prefix;
                _exportBytes = bytes;
                return true;
            }
        }

        public void EndExport()
        {
            lock (_reconcileGate)
            {
                _exportPrefix = null;
                Interlocked.Add(ref _usedBytes, -_exportBytes);
                _exportBytes = 0;
                Reconcile();
            }
        }

        public void StartReconcileTimer(TimeSpan? interval = null)
        {
            TimeSpan timerInterval = interval ?? ReconcileInterval;
            var timer = new Timer(_ =>
                {
                    try { Reconcile(); }
                    catch (Exception ex) { _log.Warning("Audio disk budget reconciliation failed: " + ex.Message); }
                }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            if (Interlocked.CompareExchange(ref _timer, timer, null) is not null)
            {
                timer.Dispose();
                return;
            }
            timer.Change(timerInterval, timerInterval);
        }

        public void StopReconcileTimer()
            => Interlocked.Exchange(ref _timer, null)?.Dispose();

        public void Dispose() => StopReconcileTimer();

        private void LogNearLimitIfNeeded(long used, long limit)
        {
            if (used >= limit * WarnFraction && Interlocked.Exchange(ref _warnedNearLimit, 1) == 0)
                _log.Warning($"Audio autosave is near its {limit / (double)AudioAutoSave.BytesPerGb:0.##} GB disk budget.");
        }
    }
}