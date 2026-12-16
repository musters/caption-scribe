using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace CaptionScribe.Services
{
    internal enum AutosaveKind { Other, Text, Audio, ExportTemp }

    // All folder scans, especially destructive operations, use the same naming rules.
    internal static class AutosaveFiles
    {
        private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        private const string NumberFromTwo = @"(?:[2-9]|[1-9][0-9]+)";
        private static readonly Regex Scribe = new(
            @"\Ascribe-(?<stamp>[0-9]{8}-[0-9]{6})(?:-" + NumberFromTwo +
            @")?(?:(?<text>\.txt)|(?:-mic)?(?:-part" + NumberFromTwo + @")?\.wav)\z", Options);
        private static readonly Regex Temporary = new(
            @"\Aexport-(?:[0-9a-f]{32}-)?[0-9a-f]{32}(?:-part" + NumberFromTwo + @")?\.tmp\.wav\z", Options);

        public static AutosaveKind Classify(string name)
        {
            if (Temporary.IsMatch(name)) return AutosaveKind.ExportTemp;
            var match = Scribe.Match(name);
            if (!match.Success || !DateTime.TryParseExact(match.Groups["stamp"].Value, "yyyyMMdd-HHmmss",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                return AutosaveKind.Other;
            return match.Groups["text"].Success ? AutosaveKind.Text : AutosaveKind.Audio;
        }

        public static IEnumerable<string> Enumerate(string folder, AutosaveKind kind)
        {
            foreach (var path in Directory.EnumerateFiles(folder))
                if (Classify(Path.GetFileName(path)) == kind)
                    yield return path;
        }
    }
}
