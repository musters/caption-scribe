using System;
using System.Collections.Generic;
using CaptionScribe.Models;

namespace CaptionScribe.Services
{
    public enum PlaybackSource { None, Teams, DefaultDevice }

    /// <summary>
    /// The capture controller as its view-model consumes it. Abstracting it lets the view-model be
    /// unit-tested without the real screen/OCR capture pipeline.
    /// </summary>
    public interface ICaptureController
    {
        event EventHandler? TranscriptUpdated;
        event EventHandler? CaptureStateChanged;

        bool IsRunning { get; }
        bool HasRecordedAudio { get; }
        bool IsAudioCapturing { get; }
        PlaybackSource Playback { get; }
        bool IsMicCapturing { get; }
        bool AudioFailed { get; }
        AudioStopReason AudioStopReason { get; }
        bool AudioBudgetNearLimit { get; }
        float AudioLevel { get; }
        int TranscriptLineCount { get; }
        string AutoSavePath { get; }
        DateTime? SessionStartedAt { get; }

        void Start();
        void Stop();
        bool ClearTranscript(Action? resetParticipants = null);
        void UpdateRegion(CaptureRegion region);
        void ApplySettings();

        string GetTranscriptText();
        string GetTranscriptTailText(int maxLines);
        IReadOnlyList<TimedLine> GetTimedTranscript();
        IReadOnlyList<TimedLine> GetTimedTail(int maxLines);
        TranscriptSnapshot GetExportSnapshot(IParticipantCollector? participants = null);
        string GetCaptureDiagnostics();
    }
}
