using System;
using System.Collections.Generic;
using System.IO;

namespace CaptionScribe.Services
{
    internal sealed class ExportDestination
    {
        public string PathForSave { get; }
        public string BasePath { get; }
        public string ParticipantPath => BasePath + "-Participants.png";
        private readonly HashSet<string> _existing = new(StringComparer.OrdinalIgnoreCase);
        public IReadOnlySet<string> Existing => _existing;

        public ExportDestination(string selected, string? groupName, bool audioOnly, bool participants,
            int audioParts, string currentTranscript)
        {
            string parent = Path.GetDirectoryName(selected) ?? "";
            if (groupName != null)
                parent = Path.Combine(parent, Path.GetFileNameWithoutExtension(groupName));
            PathForSave = Path.Combine(parent, Path.GetFileName(selected));
            BasePath = Path.Combine(parent, Path.GetFileNameWithoutExtension(selected));

            bool inAutosave = string.Equals(Path.GetDirectoryName(Path.GetFullPath(PathForSave)),
                Path.GetDirectoryName(Path.GetFullPath(currentTranscript)), StringComparison.OrdinalIgnoreCase);
            void Check(string path)
            {
                if (inAutosave && AutosaveFiles.Classify(Path.GetFileName(path)) != AutosaveKind.Other)
                    throw new IOException("Choose a name outside the autosave naming pattern or a different folder.");
                if (File.Exists(path)) _existing.Add(path);
            }

            if (!audioOnly) Check(PathForSave);
            if (participants) Check(ParticipantPath);
            if (audioParts > 0)
            {
                if (!audioOnly && Path.GetExtension(selected).ToLowerInvariant() is ".mp3" or ".m4a" or ".wav")
                    throw new IOException("Choose a text or Markdown file for the transcript.");
                Check(BasePath + ".mp3");
                Check(BasePath + ".m4a");
                for (int i = 0; i < audioParts; i++)
                    Check(WavPublication.PartPath(BasePath, i));
            }
        }

        public static void Publish(string path, bool overwrite, Action<string> write)
        {
            string pending = path + "." + Guid.NewGuid().ToString("N") + ".pending";
            try
            {
                write(pending);
                File.Move(pending, path, overwrite);
            }
            finally
            {
                try { File.Delete(pending); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
