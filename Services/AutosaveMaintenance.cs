using System;
using System.IO;

namespace CaptionScribe.Services
{
    internal readonly record struct AutosaveSummary(int Count, long TotalBytes, long AudioBytes,
        int Removed, int Repaired);

    internal static class AutosaveMaintenance
    {
        public static AutosaveSummary Run(string? directory, bool expireText)
        {
            var folder = new DirectoryInfo(TranscriptAutoSaver.DirectoryFor(directory));
            if (!folder.Exists) return default;
            var now = DateTime.UtcNow;
            int count = 0, removed = 0, repaired = 0;
            long total = 0, audio = 0;
            foreach (var file in folder.EnumerateFiles())
            {
                bool scribe = file.Name.StartsWith("scribe-", StringComparison.OrdinalIgnoreCase);
                bool wav = scribe && file.Extension.Equals(".wav", StringComparison.OrdinalIgnoreCase);
                bool text = scribe && file.Extension.Equals(".txt", StringComparison.OrdinalIgnoreCase);
                bool temp = file.Name.StartsWith("export-", StringComparison.OrdinalIgnoreCase)
                    && file.Name.EndsWith(".tmp.wav", StringComparison.OrdinalIgnoreCase);
                if (!wav && !text && !temp) continue;
                long length = file.Length;
                var age = now - file.LastWriteTimeUtc;
                try
                {
                    if ((wav && age > AudioAutoSave.Retention) ||
                        (text && expireText && age > TranscriptAutoSaver.DefaultRetention) ||
                        (temp && age > AudioAutoSave.ExportTempRetention))
                    {
                        file.Delete();
                        removed++;
                        continue;
                    }
                    if (wav && AudioAutoSave.TryRepairHeader(file.FullName)) repaired++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Locked files still count toward disk usage.
                }
                if (!temp) { count++; total += length; }
                if (!text) audio += length;
            }
            return new(count, total, audio, removed, repaired);
        }
    }
}
