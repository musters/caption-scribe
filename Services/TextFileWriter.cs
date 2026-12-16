using System.IO;

namespace CaptionScribe.Services
{
    public sealed class TextFileWriter : ITextFileWriter
    {
        public void Write(string path, string content, bool overwrite = false)
            => ExportDestination.Publish(path, overwrite, pending => File.WriteAllText(pending, content));
    }
}
