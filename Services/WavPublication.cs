using System;
using System.Collections.Generic;
using System.IO;

namespace CaptionScribe.Services
{
    internal static class WavPublication
    {
        private sealed record Part(string Target, string Staged, string Backup);

        public static void Publish(IReadOnlyList<string> sources, string destinationBase)
        {
            var parts = new List<Part>(sources.Count);
            string id = Guid.NewGuid().ToString("N");
            int published = 0;
            try
            {
                for (int i = 0; i < sources.Count; i++)
                {
                    string target = destinationBase + (i == 0 ? "" : "-part" + (i + 1)) + ".wav";
                    string temp = target + "." + id;
                    var part = new Part(target, temp + ".pending", temp + ".backup");
                    parts.Add(part);
                    File.Copy(sources[i], part.Staged);
                }
                foreach (var part in parts)
                {
                    if (File.Exists(part.Target))
                        File.Replace(part.Staged, part.Target, part.Backup);
                    else
                        File.Move(part.Staged, part.Target);
                    published++;
                }
            }
            catch (Exception failure)
            {
                var errors = new List<Exception> { failure };
                for (int i = published - 1; i >= 0; i--)
                {
                    var part = parts[i];
                    try
                    {
                        if (File.Exists(part.Backup))
                            File.Move(part.Backup, part.Target, overwrite: true);
                        else
                            File.Delete(part.Target);
                    }
                    catch (Exception rollback) { errors.Add(rollback); }
                }
                if (errors.Count > 1)
                    throw new AggregateException("Audio rollback was incomplete. Check the destination for .backup files.", errors);
                throw;
            }
            finally
            {
                foreach (var part in parts)
                    TryDelete(part.Staged);
            }

            foreach (var part in parts)
                TryDelete(part.Backup);
        }

        private static void TryDelete(string path)
        {
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
