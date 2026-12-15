using CaptionScribe.Models;

namespace CaptionScribe.Services
{
    /// <summary>Whether the transcript should be cleaned before saving.</summary>
    public enum SaveCleanup { Clean, AsIs }

    public readonly struct MeetingTitleChoice
    {
        public MeetingTitleChoice(string title, bool groupInFolder)
        {
            Title = title;
            GroupInFolder = groupInFolder;
        }

        public string Title { get; }
        public bool GroupInFolder { get; }
    }

    /// <summary>Dialogs the main screen needs, kept behind an interface so view-models stay window-free.</summary>
    public interface IDialogService
    {
        bool ConfirmOkCancel(string title, string message);
        bool ConfirmYesNo(string title, string message);

        /// <summary>Cleanup prompt shown before saving; null means the user cancelled.</summary>
        SaveCleanup? AskSaveCleanup();

        /// <summary>Prompts for the meeting title; null means the user cancelled.</summary>
        MeetingTitleChoice? PromptMeetingTitle(bool offerFolderGroup);

        /// <summary>Save-file picker; returns the chosen path, or null if cancelled.</summary>
        string? PickSaveFile(string suggestedFileName, string? initialDirectory, bool audioOnly = false);

        /// <summary>Folder picker; returns the chosen folder, or null if cancelled.</summary>
        string? PickFolder(string? initialDirectory);

        void Info(string title, string message);
        bool CopyToClipboard(string text);

        bool ShowSettings(AppSettings settings, string? currentTranscript = null);
        void ShowHelp();
        void ShowAbout(string autoSavePath);
    }
}
