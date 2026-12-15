using System;
using System.IO;
using System.Linq;
using System.Text;

namespace CaptionScribe.Core.Logging
{
    /// <summary>
    /// Thread-safe rolling file log under %APPDATA%\CaptionScribe\logs. Info/Warning/Error are always
    /// written; Debug is written only while <paramref name="debugEnabled"/> returns true, so it can be
    /// toggled at runtime. A new file is created per launch and old ones are pruned.
    /// </summary>
    public sealed class FileLog : ILog
    {
        private const int MaxLogFiles = 10;

        private readonly object _gate = new();
        private readonly Func<bool> _debugEnabled;
        internal const int MaxLogBytes = 10 * 1024 * 1024;
        private readonly string _directory;
        private readonly int _maxBytes;
        private string _path;

        public FileLog(Func<bool> debugEnabled, string? directory = null)
            : this(debugEnabled, directory, MaxLogBytes) { }

        internal FileLog(Func<bool> debugEnabled, string? directory, int maxBytes)
        {
            _maxBytes = maxBytes;
            _debugEnabled = debugEnabled;
            var dir = directory ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "CaptionScribe", "logs");
            Directory.CreateDirectory(dir);
            Prune(dir);
            _directory = dir;
            _path = NextPath();
        }

        /// <summary>Full path of the file this instance writes to.</summary>
        public string FilePath { get { lock (_gate) return _path; } }

        private string NextPath() => Path.Combine(_directory, $"log-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.txt");

        public bool IsDebugEnabled => _debugEnabled();

        public void Debug(string message)
        {
            if (_debugEnabled())
                Write(LogLevel.Debug, message, null);
        }

        public void Info(string message) => Write(LogLevel.Info, message, null);
        public void Warning(string message) => Write(LogLevel.Warning, message, null);
        public void Error(string message, Exception? exception = null) => Write(LogLevel.Error, message, exception);

        private void Write(LogLevel level, string message, Exception? exception)
        {
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{Tag(level)}] {message}";
            if (exception is not null)
                line += Environment.NewLine + exception;

            lock (_gate)
            {
                try
                {
                    int bytes = Encoding.UTF8.GetByteCount(line + Environment.NewLine);
                    if (bytes > _maxBytes)
                    {
                        line = line[..Math.Min(line.Length, (_maxBytes - 8) / 3)] + "...";
                        bytes = Encoding.UTF8.GetByteCount(line + Environment.NewLine);
                    }
                    if (File.Exists(_path) && new FileInfo(_path).Length + bytes > _maxBytes)
                    {
                        Prune(_directory);
                        _path = NextPath();
                    }
                    File.AppendAllText(_path, line + Environment.NewLine);
                }
                catch { /* logging must never throw */ }
            }
        }

        private static string Tag(LogLevel level) => level switch
        {
            LogLevel.Debug => "DBG",
            LogLevel.Info => "INF",
            LogLevel.Warning => "WRN",
            _ => "ERR",
        };

        private static void Prune(string dir)
        {
            try
            {
                var stale = new DirectoryInfo(dir)
                    .GetFiles("log-*.txt")
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .Skip(MaxLogFiles - 1);
                foreach (var file in stale)
                {
                    try { file.Delete(); } catch { /* ignore a locked/removed file */ }
                }
            }
            catch { /* best-effort housekeeping */ }
        }
    }
}
