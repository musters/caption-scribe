using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CaptionScribe.Models;
using CaptionScribe.Services;

namespace CaptionScribe.ViewModels
{
    /// <summary>
    /// Save/copy busy pipeline: one gate, snapshot at entry, dialogs, then write off the UI thread.
    /// </summary>
    internal sealed class TranscriptExportWorkflow
    {
        private readonly ICaptureController _controller;
        private readonly IDialogService _dialogs;
        private readonly ITextFileWriter _fileWriter;
        private readonly IParticipantCollector _participants;
        private readonly AppSettings _settings;
        private readonly Action<bool, string> _setBusy;
        private readonly Action _refresh;
        private int _saveGate;

        public TranscriptExportWorkflow(
            ICaptureController controller,
            IDialogService dialogs,
            ITextFileWriter fileWriter,
            IParticipantCollector participants,
            AppSettings settings,
            Action<bool, string> setBusy,
            Action refresh)
        {
            _controller = controller;
            _dialogs = dialogs;
            _fileWriter = fileWriter;
            _participants = participants;
            _settings = settings;
            _setBusy = setBusy;
            _refresh = refresh;
        }

        public async Task CopyAsync()
        {
            if (Interlocked.CompareExchange(ref _saveGate, 1, 0) != 0)
                return;
            _setBusy(true, "Copying transcript…");
            try
            {
                string text = await Task.Run(() => _controller.GetTranscriptText()).ConfigureAwait(true);
                if (string.IsNullOrEmpty(text))
                    return;
                if (!_dialogs.CopyToClipboard(text))
                    _dialogs.Info("Copy", "Could not copy the transcript to the clipboard.");
            }
            finally
            {
                _setBusy(false, "");
                _refresh();
                Interlocked.Exchange(ref _saveGate, 0);
            }
        }

        internal readonly record struct SaveOutcome(bool Saved, bool AudioIncomplete)
        {
            public bool Complete => Saved && !AudioIncomplete;
        }

        public async Task<SaveOutcome> SaveAsync()
        {
            if (Interlocked.CompareExchange(ref _saveGate, 1, 0) != 0)
                return default;

            _setBusy(true, "Saving transcript…");
            try
            {
                var snapshot = await Task.Run(() => _controller.GetExportSnapshot()).ConfigureAwait(true);
                bool hasAudio = snapshot.AudioWavPaths.Count > 0 || snapshot.MicWavPaths.Count > 0;
                bool hasParticipants = _settings.EnableParticipantCapture && _participants.Count > 0;
                bool offerFolder = hasAudio || hasParticipants;

                bool audioOnly = hasAudio && snapshot.Timed.Count == 0 && string.IsNullOrEmpty(snapshot.Plain);
                var cleanup = audioOnly ? SaveCleanup.AsIs : _dialogs.AskSaveCleanup();
                if (cleanup is null)
                    return default;

                var titleChoice = _dialogs.PromptMeetingTitle(offerFolder);
                if (titleChoice is null)
                    return default;

                var suggested = TranscriptExport.SuggestedFileName(snapshot.StartedAt, titleChoice.Value.Title);
                if (audioOnly)
                    suggested = Path.ChangeExtension(suggested, ".mp3");
                var path = _dialogs.PickSaveFile(suggested, _settings.DefaultSaveDirectory, audioOnly);
                if (path is null)
                    return default;

                bool timestamps = _settings.ShowTimestamps;
                bool perTurn = _settings.TimestampsPerTurn;
                var cleanupMode = cleanup.Value;
                try
                {
                    await Task.Run(() =>
                    {
                        if (titleChoice.Value.GroupInFolder && offerFolder)
                            path = MoveIntoMeetingFolder(path, suggested);
                        if (audioOnly) return;
                        string text = TranscriptExport.Build(cleanupMode, timestamps, perTurn, snapshot.Timed, snapshot.Plain);
                        _fileWriter.Write(path, text);
                    }).ConfigureAwait(true);
                }
                catch (Exception ex)
                {
                    _dialogs.Info("Save failed", ex.Message);
                    return default;
                }

                await WriteParticipantsImageAsync(path, titleChoice.Value.Title.Trim(), snapshot.StartedAt).ConfigureAwait(true);
                bool audioComplete = !hasAudio || await WriteAudioAsync(snapshot, path).ConfigureAwait(true);
                return new SaveOutcome(!audioOnly || audioComplete, !audioComplete);
            }
            finally
            {
                _setBusy(false, "");
                _refresh();
                Interlocked.Exchange(ref _saveGate, 0);
            }
        }

        private static string MoveIntoMeetingFolder(string pickedPath, string suggestedFileName)
        {
            string? parent = Path.GetDirectoryName(pickedPath);
            if (string.IsNullOrEmpty(parent))
                return pickedPath;
            string folder = Path.Combine(parent, Path.GetFileNameWithoutExtension(suggestedFileName));
            Directory.CreateDirectory(folder);
            return Path.Combine(folder, Path.GetFileName(pickedPath));
        }

        private async Task<bool> WriteAudioAsync(TranscriptSnapshot snapshot,
            string transcriptPath)
        {
            string destBase = Path.Combine(
                Path.GetDirectoryName(transcriptPath) ?? "",
                Path.GetFileNameWithoutExtension(transcriptPath));
            try
            {
                var result = await Task.Run(() =>
                {
                    _controller.FlushAudioForExport();
                    var loop = snapshot.AudioWavPaths;
                    var mic = snapshot.MicWavPaths;
                    string? directory = Path.GetDirectoryName(loop.Count > 0 ? loop[0] : mic[0]);
                    return AudioExport.TrySaveListeningFiles(loop, mic, destBase, directory,
                        budget: snapshot.AudioBudget, sealPausedAudio: snapshot.SealPausedAudio);
                }).ConfigureAwait(true);
                if (!string.IsNullOrWhiteSpace(result.Warning))
                    _dialogs.Info("Meeting audio", result.Warning);
                return result.Path != null && !result.Partial;
            }
            catch (Exception ex)
            {
                _dialogs.Info("Meeting audio", "Could not save the audio file: " + ex.Message);
                return false;
            }
        }

        private async Task WriteParticipantsImageAsync(string transcriptPath, string meetingTitle, DateTime started)
        {
            if (!_settings.EnableParticipantCapture || _participants.Count == 0)
                return;
            int count = _participants.Count;
            var pngPath = Path.ChangeExtension(transcriptPath, null) + "-Participants.png";
            var header = $"{meetingTitle} — {started:yyyy-MM-dd} — {started:HH:mm}\n" +
                         $"{count} participant{(count == 1 ? "" : "s")}";
            try
            {
                await Task.Run(() => _participants.WriteImage(pngPath, header)).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                _dialogs.Info("Participants image", "Could not write the participants image: " + ex.Message);
            }
        }
    }
}
