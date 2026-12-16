using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using CaptionScribe.Core.Logging;

namespace CaptionScribe.Services
{
    /// <summary>
    /// Owns the rolling autosave file for a transcript: resolves the target folder, appends
    /// newly-finalized lines on a timer, prunes old files, and rolls to a fresh file on demand.
    /// Lines near the growing end are held back until they are unlikely to be revised.
    /// </summary>
    public sealed class TranscriptAutoSaver : IDisposable
    {
        // Lines within this many of the end may still be revised by later frames, so hold them back.
        private const int StableMargin = 20;
        private static readonly TimeSpan TimerStopWait = TimeSpan.FromSeconds(5);
        public static readonly TimeSpan DefaultRetention = TimeSpan.FromDays(30);

        private readonly Func<int, IReadOnlyList<string>> _linesFrom;
        private readonly Func<string?> _configuredDir;
        private readonly ILog _log;
        private readonly object _gate = new();

        private volatile string _path;
        private int _appendedCount;
        private string[] _writtenTail = Array.Empty<string>();
        private bool _rewriteRequired;
        private Timer? _timer;
        private bool _disposed;

        public TranscriptAutoSaver(Func<int, IReadOnlyList<string>> linesFrom, Func<string?> configuredDir, ILog log)
        {
            _linesFrom = linesFrom;
            _configuredDir = configuredDir;
            _log = log;
            _path = NewPath();
        }

        /// <summary>Path of the file currently being appended to.</summary>
        public string CurrentPath => _path;

        /// <summary>Starts (or restarts) the periodic append timer.</summary>
        public void Start(TimeSpan interval)
        {
            WaitAndDropTimer();
            lock (_gate)
            {
                if (_disposed)
                    return;
                _timer = new Timer(_ => Flush(final: false), null, interval, interval);
            }
        }

        /// <summary>Stops the timer and flushes what is safely finalized.</summary>
        public void Stop()
        {
            WaitAndDropTimer();
            Flush(final: false);
        }

        public void Roll()
        {
            lock (_gate) SetPath(NewPath());
        }

        private void SetPath(string path)
        {
            _path = path;
            _appendedCount = 0;
            _writtenTail = Array.Empty<string>();
            _rewriteRequired = false;
        }

        // The caller holds the frame lock. Keep the timer out until both the
        // transcript and the append cursor belong to the new scribe.
        internal bool TryFinalizeAndRoll(Action reset)
        {
            lock (_gate)
            {
                if (_disposed || !Flush(final: true))
                    return false;
                string next = NewPath();
                reset();
                SetPath(next);
                return true;
            }
        }

        public bool Flush(bool final)
        {
            lock (_gate)
            {
                try
                {
                    // OCR can still revise some lines behind the append cursor.
                    // Compare just that window. Rebuild only for a correction or
                    // a failed append that might have written a partial line.
                    int start = _appendedCount - _writtenTail.Length;
                    var tail = _linesFrom(start);
                    bool rewrite = _rewriteRequired || !_writtenTail.SequenceEqual(tail.Take(_writtenTail.Length))
                        || (_appendedCount > 0 && !File.Exists(_path));
                    if (rewrite)
                    {
                        start = 0;
                        tail = _linesFrom(0);
                    }
                    int take = Math.Max(0, tail.Count - (final ? 0 : StableMargin));
                    // A failed rollover may already have finalized the current tail.
                    take = Math.Max(take, Math.Min(tail.Count, _appendedCount - start));
                    if (take == 0 || (!rewrite && start + take == _appendedCount))
                        return true;

                    if (rewrite)
                        ExportDestination.Publish(_path, overwrite: true, temp => File.WriteAllLines(temp, tail.Take(take)));
                    else
                        File.AppendAllLines(_path, tail.Take(take).Skip(_writtenTail.Length));

                    _appendedCount = start + take;
                    _writtenTail = tail.Take(take).TakeLast(TranscriptAggregator.RevisionWindow).ToArray();
                    _rewriteRequired = false;
                    return true;
                }
                catch (Exception ex)
                {
                    _rewriteRequired = true;
                    _log.Warning("Autosave failed: " + ex.Message);
                    return false;
                }
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                    return;
                _disposed = true;
            }
            WaitAndDropTimer();
            Flush(final: true);
        }

        private void WaitAndDropTimer()
        {
            Timer? timer;
            lock (_gate)
            {
                timer = _timer;
                _timer = null;
            }
            if (timer is null)
                return;
            using var done = new ManualResetEvent(false);
            timer.Dispose(done);
            if (!done.WaitOne(TimerStopWait))
                _log.Warning("Timed out waiting for the autosave timer to finish.");
        }

        private string NewPath()
        {
            var dir = ResolveDir();

            var stamp = DateTime.Now.ToString("'scribe-'yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var path = Path.Combine(dir, stamp + ".txt");
            // Guard against two rolls within the same second landing on one file.
            for (int n = 2; File.Exists(path) || File.Exists(AudioAutoSave.WavPathForTranscript(path)) ||
                File.Exists(AudioAutoSave.MicWavPathForTranscript(path)) ||
                string.Equals(path, _path, StringComparison.OrdinalIgnoreCase); n++)
                path = Path.Combine(dir, $"{stamp}-{n}.txt");
            return path;
        }

        private string ResolveDir()
        {
            var dir = _configuredDir();
            if (!string.IsNullOrWhiteSpace(dir))
            {
                try
                {
                    Directory.CreateDirectory(dir);
                    return dir;
                }
                catch (Exception ex)
                {
                    _log.Warning($"Autosave folder '{dir}' is unusable ({ex.Message}); using the default.");
                }
            }

            var fallback = DirectoryFor(null);
            Directory.CreateDirectory(fallback);
            return fallback;
        }

        /// <summary>The folder autosaves go to for a configured setting (pure path; no side effects).</summary>
        public static string DirectoryFor(string? configuredDir)
        {
            if (string.IsNullOrWhiteSpace(configuredDir))
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "CaptionScribe", "autosave");
            }
            return configuredDir.Trim();
        }

        /// <summary>Deletes autosaved transcripts in the folder; returns how many were removed.</summary>
        public static int ClearDirectory(string? configuredDir, string? currentTranscript = null)
        {
            var dir = DirectoryFor(configuredDir);
            if (!Directory.Exists(dir))
                return 0;

            int deleted = 0;
            foreach (var file in AutosaveFiles.Enumerate(dir, AutosaveKind.Text))
            {
                if (string.Equals(Path.GetFileName(file), Path.GetFileName(currentTranscript), StringComparison.OrdinalIgnoreCase))
                    continue;
                try { File.Delete(file); deleted++; } catch { /* skip a locked file */ }
            }
            return deleted;
        }

        /// <summary>Number of autosaved transcripts currently in the folder.</summary>
        public static int CountSaves(string? configuredDir)
        {
            var dir = DirectoryFor(configuredDir);
            return Directory.Exists(dir) ? AutosaveFiles.Enumerate(dir, AutosaveKind.Text).Count() : 0;
        }

        /// <summary>Total bytes held by autosaved transcripts in the folder.</summary>
        public static long TotalBytes(string? configuredDir)
        {
            var dir = DirectoryFor(configuredDir);
            if (!Directory.Exists(dir))
                return 0;
            long total = 0;
            foreach (var file in AutosaveFiles.Enumerate(dir, AutosaveKind.Text))
            {
                try { total += new FileInfo(file).Length; }
                catch { /* skip an unreadable file */ }
            }
            return total;
        }

        /// <summary>Deletes autosaved transcripts older than the given age; returns how many were removed.</summary>
        public static int DeleteSavesOlderThan(string? configuredDir, TimeSpan age)
        {
            var dir = DirectoryFor(configuredDir);
            if (!Directory.Exists(dir))
                return 0;

            var cutoff = DateTime.UtcNow - age;
            int deleted = 0;
            foreach (var file in AutosaveFiles.Enumerate(dir, AutosaveKind.Text))
            {
                try { if (File.GetLastWriteTimeUtc(file) < cutoff) { File.Delete(file); deleted++; } }
                catch { /* skip a locked file */ }
            }
            return deleted;
        }
    }
}
