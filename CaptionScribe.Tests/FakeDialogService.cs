using System;
using CaptionScribe.Models;
using CaptionScribe.Services;

namespace CaptionScribe.Tests
{
    /// <summary>Configurable, recording <see cref="IDialogService"/> for view-model tests.</summary>
    internal sealed class FakeDialogService : IDialogService
    {
        public string? FolderToReturn { get; set; }

        public bool ConfirmOkCancelResult { get; set; } = true;
        public bool ConfirmYesNoResult { get; set; } = true;
        public SaveCleanup? SaveCleanupResult { get; set; } = SaveCleanup.AsIs;
        public string? MeetingTitleResult { get; set; } = "Test";
        public bool GroupInFolderResult { get; set; }
        public bool? LastOfferFolderGroup { get; private set; }
        public string? SaveFilePathResult { get; set; }
        public bool ShowSettingsResult { get; set; }
        public Action<AppSettings>? ApplySettings { get; set; }

        public int ShowSettingsCalls { get; private set; }
        public int ShowHelpCalls { get; private set; }
        public int ShowAboutCalls { get; private set; }
        public string? LastAboutPath { get; private set; }
        public string? LastClipboardText { get; private set; }
        public string? LastInfoTitle { get; private set; }
        public string? LastInfoMessage { get; private set; }
        public string? LastSuggestedFileName { get; private set; }

        public bool ConfirmOkCancel(string title, string message) => ConfirmOkCancelResult;
        public string? Confirmation { get; private set; }
        public bool ConfirmYesNo(string title, string message)
        {
            Confirmation = message;
            return ConfirmYesNoResult;
        }
        public Action? BeforeAskSaveCleanup { get; set; }

        public SaveCleanup? AskSaveCleanup()
        {
            BeforeAskSaveCleanup?.Invoke();
            return SaveCleanupResult;
        }
        public MeetingTitleChoice? PromptMeetingTitle(bool offerFolderGroup)
        {
            LastOfferFolderGroup = offerFolderGroup;
            return MeetingTitleResult is null ? null : new MeetingTitleChoice(MeetingTitleResult, GroupInFolderResult);
        }
        public string? PickSaveFile(string suggestedFileName, string? initialDirectory, bool audioOnly = false)
        {
            LastSuggestedFileName = suggestedFileName;
            return SaveFilePathResult;
        }
        public string? PickFolder(string? initialDirectory) => FolderToReturn;
        public void Info(string title, string message) { LastInfoTitle = title; LastInfoMessage = message; }
        public bool CopyToClipboard(string text) { LastClipboardText = text; return true; }
        public bool ShowSettings(AppSettings settings, string? currentTranscript = null)
        {
            ShowSettingsCalls++;
            if (ShowSettingsResult) ApplySettings?.Invoke(settings);
            return ShowSettingsResult;
        }
        public void ShowHelp() { ShowHelpCalls++; }
        public void ShowAbout(string autoSavePath) { ShowAboutCalls++; LastAboutPath = autoSavePath; }
    }
}
