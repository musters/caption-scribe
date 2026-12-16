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

        internal readonly record struct SaveOutcome(bool Saved, bool Incomplete)
        {
            public bool Complete => Saved && !Incomplete;
        }

        public async Task<SaveOutcome> SaveAsync()
        {
            if (Interlocked.CompareExchange(ref _saveGate, 1, 0) != 0)
                return default;

            _setBusy(true, "Saving transcript…");
            try
            {
                bool includePeople = _settings.EnableParticipantCapture;
                var (snapshot, tracks) = await Task.Run(() =>
                {
                    var captured = _controller.GetExportSnapshot(includePeople ? _participants : null);
                    return (captured, new AudioExport(captured.AudioWavPaths, captured.MicWavPaths,
                        captured.PlaybackLengths, captured.MicLengths));
                }).ConfigureAwait(true);
                using var audio = tracks;
                var people = snapshot.Participants;
                bool hasAudio = snapshot.AudioWavPaths.Count > 0 || snapshot.MicWavPaths.Count > 0;
                bool hasParticipants = people.Count > 0;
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
                string? group = titleChoice.Value.GroupInFolder && offerFolder ? suggested : null;
                var destination = await Task.Run(() => new ExportDestination(path, group, audioOnly,
                    hasParticipants, audio.MaxOutputParts, _controller.AutoSavePath)).ConfigureAwait(true);
                if (destination.Existing.Count > 0 && !_dialogs.ConfirmYesNo("Replace existing files?",
                    "Saving may replace the following files, including possible audio fallbacks. Continue?\n\n" +
                    string.Join(Environment.NewLine, destination.Existing)))
                    return default;

                await Task.Run(() =>
                {
                    if (group != null)
                        Directory.CreateDirectory(Path.GetDirectoryName(destination.PathForSave)!);
                    if (audioOnly) return;
                    string text = TranscriptExport.Build(cleanup.Value, timestamps, perTurn, snapshot.Timed, snapshot.Plain);
                    _fileWriter.Write(destination.PathForSave, text, destination.Existing.Contains(destination.PathForSave));
                }).ConfigureAwait(true);

                bool imageComplete = !hasParticipants || await WriteParticipantsImageAsync(destination,
                    titleChoice.Value.Title.Trim(), snapshot.StartedAt, people).ConfigureAwait(true);
                bool audioComplete = !hasAudio || await WriteAudioAsync(snapshot, audio, destination).ConfigureAwait(true);
                return new SaveOutcome(!audioOnly || audioComplete, !audioComplete || !imageComplete);
            }
            catch (Exception ex)
            {
                _dialogs.Info("Save failed", ex.Message);
                return default;
            }
            finally
            {
                _setBusy(false, "");
                _refresh();
                Interlocked.Exchange(ref _saveGate, 0);
            }
        }

        private async Task<bool> WriteAudioAsync(TranscriptSnapshot snapshot, AudioExport audio,
            ExportDestination destination)
        {
            try
            {
                string? directory = Path.GetDirectoryName(snapshot.AudioWavPath ?? snapshot.MicWavPath);
                var result = await Task.Run(() => audio.SaveListeningFiles(destination.BasePath, directory,
                    budget: snapshot.AudioBudget, sealPausedAudio: snapshot.SealPausedAudio,
                    replacements: destination.Existing)).ConfigureAwait(true);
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

        private async Task<bool> WriteParticipantsImageAsync(ExportDestination destination,
            string meetingTitle, DateTime started, IReadOnlyList<Participant> people)
        {
            int count = people.Count;
            var pngPath = destination.ParticipantPath;
            var header = $"{meetingTitle} — {started:yyyy-MM-dd} — {started:HH:mm}\n" +
                         $"{count} participant{(count == 1 ? "" : "s")}";
            try
            {
                await Task.Run(() => _participants.WriteImage(pngPath, header, people,
                    destination.Existing.Contains(pngPath))).ConfigureAwait(true);
                return true;
            }
            catch (Exception ex)
            {
                _dialogs.Info("Participants image", "Could not write the participants image: " + ex.Message);
                return false;
            }
        }
    }
}
