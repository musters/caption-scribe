using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using Windows.Media.Editing;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;

namespace CaptionScribe.Services
{
    internal readonly record struct AudioSaveResult(string? Path, string? Warning, bool Partial = false);

    /// <summary>Copies or transcodes an autosave WAV to a listening file next to the transcript.</summary>
    internal sealed class AudioExport : IDisposable
    {
        private readonly IReadOnlyList<string> _wavPaths;
        private readonly IReadOnlyList<string> _micWavPaths;
        private readonly Pcm16Sequence? _loop;
        private readonly Pcm16Sequence? _mic;

        // TryOpen retains only per-part metadata. Delay copying PCM until the
        // dialogs succeed, without re-reading growing file lengths at that point.
        public AudioExport(IReadOnlyList<string> wavPaths, IReadOnlyList<string> micWavPaths,
            IReadOnlyList<long>? playbackLengths = null, IReadOnlyList<long>? micLengths = null)
        {
            _wavPaths = wavPaths;
            _micWavPaths = micWavPaths;
            _loop = OpenSource(wavPaths, playbackLengths);
            _mic = OpenSource(micWavPaths, micLengths);
        }

        public int MaxOutputParts
        {
            get
            {
                int count = Math.Max(_wavPaths.Count, _micWavPaths.Count);
                if (_loop == null || _mic == null) return count;
                long bytes = MixedFrames(_loop, _mic) * _loop.BlockAlign;
                return Math.Max(count, (int)((bytes + AudioAutoSave.SegmentBytes - 1) / AudioAutoSave.SegmentBytes));
            }
        }

        public void Dispose()
        {
            _loop?.Dispose();
            _mic?.Dispose();
        }

        public static bool HasUsefulWav(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;
            try { return new FileInfo(path).Length > PcmWavWriter.HeaderSize; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }

        public static IReadOnlyList<string> UsefulWavs(IReadOnlyList<string> paths, bool recorded = false)
        {
            // A new part can still be header-only. Keep any missing middle
            // parts so OpenSource rejects the track instead of shifting time.
            for (int i = paths.Count - 1; i >= 0; i--)
            {
                if (!HasUsefulWav(paths[i]))
                {
                    // A lost recording must surface as a failed export. Only
                    // an actual header-only tail can safely be ignored.
                    if (recorded && !File.Exists(paths[i])) return paths;
                    continue;
                }
                if (i == paths.Count - 1)
                    return paths;
                var prefix = new string[i + 1];
                for (int j = 0; j <= i; j++)
                    prefix[j] = paths[j];
                return prefix;
            }
            return recorded ? paths : Array.Empty<string>();
        }

        public static AudioSaveResult TrySaveListeningFile(string? wavPath, string destBaseWithoutExtension,
            string? micWavPath = null, string? tempDir = null, Func<string, string, bool>? transcode = null)
        {
            var loopPaths = string.IsNullOrWhiteSpace(wavPath) ? Array.Empty<string>() : new[] { wavPath };
            var micPaths = string.IsNullOrWhiteSpace(micWavPath) ? Array.Empty<string>() : new[] { micWavPath };
            return TrySaveListeningFiles(loopPaths, micPaths, destBaseWithoutExtension, tempDir,
                transcode is null ? null : (paths, destination) => paths.Count == 1 && transcode(paths[0], destination));
        }

        public static AudioSaveResult TrySaveListeningFiles(IReadOnlyList<string> wavPaths,
            IReadOnlyList<string> micWavPaths, string destBaseWithoutExtension, string? tempDir = null,
            Func<IReadOnlyList<string>, string, bool>? transcode = null, AudioDiskBudget? budget = null,
            Action? sealPausedAudio = null)
        {
            using var export = new AudioExport(wavPaths, micWavPaths);
            return export.SaveListeningFiles(destBaseWithoutExtension, tempDir, transcode, budget, sealPausedAudio);
        }

        internal AudioSaveResult SaveListeningFiles(string destBaseWithoutExtension, string? tempDir,
            Func<IReadOnlyList<string>, string, bool>? transcode = null, AudioDiskBudget? budget = null,
            Action? sealPausedAudio = null, IReadOnlySet<string>? replacements = null)
        {
            var loop = _loop;
            var mic = _mic;
            if (loop is null && mic is null)
                return new AudioSaveResult(null, "Audio could not be saved.");

            string? warning = loop is null && _wavPaths.Count > 0
                ? "Meeting audio could not be included in the saved file."
                : mic is null && _micWavPaths.Count > 0
                    ? "Microphone audio could not be included in the saved file." : null;
            string prefix = "export-" + Guid.NewGuid().ToString("N") + "-";
            if (budget != null && !budget.TryBeginExport(prefix, TemporaryBytes(loop, mic)))
            {
                // Seal the paused writer before validating read-only access.
                // A later resume starts a fresh part.
                if (loop == null || mic == null)
                    sealPausedAudio?.Invoke();
                var paths = loop != null ? _wavPaths : _micWavPaths;
                if ((loop is null || mic is null) && TryOpenPcm16Sequence(paths, FileShare.Read, out var closed))
                {
                    using (closed)
                    {
                        if ((loop ?? mic)!.SameLengths(closed))
                            return SaveSources(paths, destBaseWithoutExtension, transcode, warning, replacements);
                    }
                }
                return new AudioSaveResult(null,
                    $"Audio not saved: audio disk budget ({budget.LimitBytes / (double)AudioAutoSave.BytesPerGb:0.##} GB) reached.");
            }

            var loopSnapshots = new List<string>();
            var micSnapshots = new List<string>();
            IReadOnlyList<string> mixed = Array.Empty<string>();
            try
            {
                tempDir = string.IsNullOrWhiteSpace(tempDir) ? Path.GetTempPath() : tempDir;
                Directory.CreateDirectory(tempDir);
                loop?.Snapshot(loopSnapshots, tempDir, prefix);
                mic?.Snapshot(micSnapshots, tempDir, prefix);
                IReadOnlyList<string> sources = loopSnapshots.Count == 0 ? micSnapshots : loopSnapshots;
                if (loopSnapshots.Count > 0 && micSnapshots.Count > 0)
                {
                    if (TryMixWavSegments(loopSnapshots, micSnapshots, tempDir, out var mixedPaths, prefix))
                        sources = mixed = mixedPaths;
                    else
                        warning = "Microphone could not be mixed; saved meeting audio only.";
                }
                return SaveSources(sources, destBaseWithoutExtension, transcode, warning, replacements);
            }
            finally
            {
                DeleteFiles(mixed);
                DeleteFiles(loopSnapshots);
                DeleteFiles(micSnapshots);
                budget?.EndExport();
            }
        }

        private static Pcm16Sequence? OpenSource(IReadOnlyList<string> paths, IReadOnlyList<long>? lengths)
            => Pcm16Sequence.TryOpen(paths, FileShare.ReadWrite, out var source, lengths) ? source : null;

        private static long TemporaryBytes(Pcm16Sequence? loop, Pcm16Sequence? mic)
        {
            long bytes = (loop?.SnapshotBytes ?? 0) + (mic?.SnapshotBytes ?? 0);
            if (loop == null || mic == null)
                return bytes;
            long data = MixedFrames(loop, mic) * loop.BlockAlign;
            long parts = (data + AudioAutoSave.SegmentBytes - 1) / AudioAutoSave.SegmentBytes;
            return bytes + data + parts * PcmWavWriter.HeaderSize;
        }

        private static long MixedFrames(Pcm16Sequence loop, Pcm16Sequence mic)
            => Math.Max(loop.TotalDataBytes / loop.BlockAlign,
                (mic.TotalDataBytes / mic.BlockAlign * loop.SampleRate + mic.SampleRate - 1) / mic.SampleRate);

        private static AudioSaveResult SaveSources(IReadOnlyList<string> sources, string destBaseWithoutExtension,
            Func<IReadOnlyList<string>, string, bool>? transcode, string? warning, IReadOnlySet<string>? replacements)
        {
            foreach (string extension in new[] { ".mp3", ".m4a" })
            {
                string destination = destBaseWithoutExtension + extension;
                string pending = destBaseWithoutExtension + "." + Guid.NewGuid().ToString("N") + extension;
                try
                {
                    bool saved = transcode != null ? transcode(sources, pending)
                        : TryTranscodeSegments(sources, pending, () => extension == ".mp3"
                            ? MediaEncodingProfile.CreateMp3(AudioEncodingQuality.Auto)
                            : MediaEncodingProfile.CreateM4a(AudioEncodingQuality.Auto));
                    if (!saved || !File.Exists(pending) || new FileInfo(pending).Length == 0)
                        continue;
                    File.Move(pending, destination, overwrite: replacements?.Contains(destination) == true);
                    return new AudioSaveResult(destination, warning, warning != null);
                }
                finally
                {
                    try { File.Delete(pending); } catch { /* best effort */ }
                }
            }

            WavPublication.Publish(sources, destBaseWithoutExtension, replacements);
            bool partial = warning != null;
            if (sources.Count > 1)
                warning = (warning + " Audio was saved as numbered WAV parts because no single-file encoder was available.").Trim();
            return new AudioSaveResult(destBaseWithoutExtension + ".wav", warning, partial);
        }

        private static void DeleteFiles(IEnumerable<string> paths)
        {
            foreach (string path in paths)
                try { File.Delete(path); } catch { /* ignore */ }
        }

        private static string CreateTemporaryPartPath(string firstPart, int partNumber)
        {
            const string suffix = ".tmp.wav";
            string fileName = Path.GetFileName(firstPart);
            string stem = fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                ? fileName[..^suffix.Length]
                : Path.GetFileNameWithoutExtension(firstPart);
            return Path.Combine(Path.GetDirectoryName(firstPart) ?? "",
                stem + "-part" + partNumber + suffix);
        }

        private static bool TryTranscodeSegments(IReadOnlyList<string> sources, string destPath,
            Func<MediaEncodingProfile> profile)
        {
            if (sources.Count == 1)
                return TryTranscode(sources[0], destPath, profile);
            try
            {
                string? dir = Path.GetDirectoryName(destPath);
                if (string.IsNullOrEmpty(dir))
                    return false;
                Directory.CreateDirectory(dir);
                var folder = StorageFolder.GetFolderFromPathAsync(dir).AsTask().GetAwaiter().GetResult();
                var destination = folder.CreateFileAsync(Path.GetFileName(destPath), CreationCollisionOption.ReplaceExisting)
                    .AsTask().GetAwaiter().GetResult();
                var composition = new MediaComposition();
                foreach (string source in sources)
                {
                    var file = StorageFile.GetFileFromPathAsync(source).AsTask().GetAwaiter().GetResult();
                    composition.Clips.Add(MediaClip.CreateFromFileAsync(file).AsTask().GetAwaiter().GetResult());
                }
                var result = composition.RenderToFileAsync(destination, MediaTrimmingPreference.Precise, profile())
                    .AsTask().GetAwaiter().GetResult();
                return result == TranscodeFailureReason.None && File.Exists(destPath) && new FileInfo(destPath).Length > 0;
            }
            catch
            {
                try { File.Delete(destPath); } catch { /* ignore */ }
                return false;
            }
        }

        internal static bool TryCreateStableSnapshot(string sourcePath, string snapshotPath)
        {
            if (!Pcm16Sequence.TryOpen(new[] { sourcePath }, FileShare.ReadWrite, out var source))
                return false;
            using (source)
                return source.CopySingle(snapshotPath);
        }

        private static string CreateTemporaryWavPath(string tempDir, string prefix)
            => Path.Combine(tempDir, prefix + Guid.NewGuid().ToString("N") + ".tmp.wav");

        public static bool TryMixWav(string loopPath, string micPath, string destPath)
        {
            string dir = Path.GetDirectoryName(Path.GetFullPath(destPath))!;
            if (!TryMixWavSegments(new[] { loopPath }, new[] { micPath }, dir, out var outputs))
                return false;
            try
            {
                if (outputs.Count != 1)
                    return false;
                File.Move(outputs[0], destPath, overwrite: true);
                return true;
            }
            finally { DeleteFiles(outputs); }
        }

        internal static bool TryMixWavSegments(IReadOnlyList<string> loopPaths, IReadOnlyList<string> micPaths,
            string tempDir, out IReadOnlyList<string> outputPaths, string prefix = "export-")
        {
            outputPaths = Array.Empty<string>();
            if (!TryOpenPcm16Sequence(loopPaths, FileShare.Read, out var loop))
                return false;
            using (loop)
            {
                if (!TryOpenPcm16Sequence(micPaths, FileShare.Read, out var mic))
                    return false;
                using (mic)
                {
                    const int chunkFrames = 4096;
                    int loopStep = loop.BlockAlign;
                    int micStep = mic.BlockAlign;
                    long loopFrames = loop.TotalDataBytes / loopStep;
                    long micFrames = mic.TotalDataBytes / micStep;
                    long totalFrames = MixedFrames(loop, mic);
                    var loopBuffer = new byte[chunkFrames * loopStep];
                    var destBuffer = new byte[chunkFrames * loopStep];
                    var micBuffer = new byte[Math.Max(micStep, chunkFrames * 4 * micStep)];
                    var outputs = new List<string>();
                    string firstPath = CreateTemporaryWavPath(tempDir, prefix);
                    outputs.Add(firstPath);
                    PcmWavWriter? writer = null;
                    long segmentDataBytes = 0;
                    long frame = 0;
                    bool succeeded = false;
                    try
                    {
                        writer = new PcmWavWriter(firstPath, loop.SampleRate, loop.Channels);
                        while (frame < totalFrames)
                        {
                            int n = (int)Math.Min(chunkFrames, totalFrames - frame);
                            int loopBytes = n * loopStep;
                            long loopAvailableFrames = Math.Max(0, Math.Min(n, loopFrames - frame));
                            int loopReadBytes = (int)loopAvailableFrames * loopStep;
                            if (loopReadBytes > 0 && loop.ReadAtBytes(frame * loopStep, loopBuffer, loopReadBytes) != loopReadBytes)
                                return false;
                            loopBuffer.AsSpan(loopReadBytes, loopBytes - loopReadBytes).Clear();

                            long micStart = frame * mic.SampleRate / loop.SampleRate;
                            long micEnd = (frame + n) * mic.SampleRate / loop.SampleRate;
                            int micCount = (int)Math.Max(0, micEnd - micStart + 1);
                            int micBytes = 0;
                            if (micCount > 0 && micStart < micFrames)
                            {
                                long micAvailableFrames = Math.Min(micCount, micFrames - micStart);
                                micBytes = (int)micAvailableFrames * micStep;
                                int wanted = (int)Math.Min((long)micCount * micStep, int.MaxValue);
                                if (wanted > micBuffer.Length)
                                    micBuffer = new byte[wanted];
                                micBytes = Math.Min(micBytes, wanted);
                                if (mic.ReadAtBytes(micStart * micStep, micBuffer, micBytes) != micBytes)
                                    return false;
                            }

                            MixPcm16(loopBuffer.AsSpan(0, loopBytes), loop.Channels, loop.SampleRate,
                                micBuffer.AsSpan(0, micBytes), mic.Channels, mic.SampleRate,
                                destBuffer.AsSpan(0, loopBytes), frame, micStart);
                            if (segmentDataBytes + loopBytes > AudioAutoSave.SegmentBytes)
                            {
                                writer.CloseForRollover();
                                int part = outputs.Count + 1;
                                string next = CreateTemporaryPartPath(firstPath, part);
                                outputs.Add(next);
                                writer = new PcmWavWriter(next, loop.SampleRate, loop.Channels);
                                segmentDataBytes = 0;
                            }
                            if (!writer.Write(destBuffer.AsSpan(0, loopBytes)))
                                return false;
                            segmentDataBytes += loopBytes;
                            frame += n;
                        }
                        writer.Dispose();
                        writer = null;
                        if (frame == 0)
                            return false;
                        outputPaths = outputs;
                        succeeded = true;
                        return true;
                    }
                    finally
                    {
                        writer?.Dispose();
                        if (!succeeded)
                            DeleteFiles(outputs);
                    }
                }
            }
        }

        internal static bool TryOpenPcm16Sequence(IReadOnlyList<string> paths, FileShare share,
            out Pcm16Sequence sequence)
        {
            return Pcm16Sequence.TryOpen(paths, share, out sequence);
        }

        internal static byte[] MixPcm16(byte[] loopPcm, int loopCh, int loopRate, byte[] micPcm, int micCh, int micRate)
        {
            var dest = new byte[loopPcm.Length];
            MixPcm16(loopPcm, loopCh, loopRate, micPcm, micCh, micRate, dest, 0, 0);
            return dest;
        }

        internal static void MixPcm16(ReadOnlySpan<byte> loopPcm, int loopCh, int loopRate,
            ReadOnlySpan<byte> micPcm, int micCh, int micRate, Span<byte> dest,
            long loopFrameOrigin, long micFrameOrigin)
        {
            int loopStep = 2 * Math.Max(1, loopCh);
            int micStep = 2 * Math.Max(1, micCh);
            int loopFrames = loopPcm.Length / loopStep;
            int micFrames = micStep == 0 ? 0 : micPcm.Length / micStep;
            for (int i = 0; i < loopFrames; i++)
            {
                long micI = loopRate <= 0 ? 0 : (loopFrameOrigin + i) * micRate / loopRate - micFrameOrigin;
                short micS = 0;
                if (micI >= 0 && micI < micFrames)
                {
                    int off = (int)micI * micStep;
                    if (micCh <= 1)
                        micS = BinaryPrimitives.ReadInt16LittleEndian(micPcm.Slice(off, 2));
                    else
                    {
                        int l = BinaryPrimitives.ReadInt16LittleEndian(micPcm.Slice(off, 2));
                        int r = BinaryPrimitives.ReadInt16LittleEndian(micPcm.Slice(off + 2, 2));
                        micS = (short)((l + r) / 2);
                    }
                }
                for (int ch = 0; ch < loopCh; ch++)
                {
                    int loopS = BinaryPrimitives.ReadInt16LittleEndian(loopPcm.Slice(i * loopStep + ch * 2, 2));
                    int sum = loopS + micS;
                    if (sum > 32767) sum = 32767;
                    if (sum < -32768) sum = -32768;
                    BinaryPrimitives.WriteInt16LittleEndian(dest.Slice(i * loopStep + ch * 2, 2), (short)sum);
                }
            }
        }

        private static bool TryTranscode(string sourcePath, string destPath, Func<MediaEncodingProfile> profile)
        {
            try
            {
                var encoding = profile();
                string? dir = Path.GetDirectoryName(destPath);
                if (string.IsNullOrEmpty(dir))
                    return false;
                Directory.CreateDirectory(dir);
                var folder = StorageFolder.GetFolderFromPathAsync(dir).AsTask().GetAwaiter().GetResult();
                var destFile = folder.CreateFileAsync(Path.GetFileName(destPath), CreationCollisionOption.ReplaceExisting)
                    .AsTask().GetAwaiter().GetResult();
                var sourceFile = StorageFile.GetFileFromPathAsync(sourcePath).AsTask().GetAwaiter().GetResult();
                var transcoder = new MediaTranscoder();
                var prepared = transcoder.PrepareFileTranscodeAsync(sourceFile, destFile, encoding)
                    .AsTask().GetAwaiter().GetResult();
                if (!prepared.CanTranscode)
                {
                    try { destFile.DeleteAsync().AsTask().GetAwaiter().GetResult(); } catch { /* ignore */ }
                    return false;
                }
                prepared.TranscodeAsync().AsTask().GetAwaiter().GetResult();
                return File.Exists(destPath) && new FileInfo(destPath).Length > 0;
            }
            catch
            {
                try { File.Delete(destPath); } catch { /* ignore */ }
                return false;
            }
        }
    }
}
