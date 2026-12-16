using System;
using System.IO;
using System.Linq;
using CaptionScribe.Core.Logging;
using CaptionScribe.Models;
using CaptionScribe.Services;
using CaptionScribe.ViewModels;
using Xunit;

namespace CaptionScribe.Tests
{
    public class SettingsViewModelTests
    {
        [Fact]
        public void AlwaysOnTop_OnlyAppliesOnSave()
        {
            var settings = new AppSettings();
            var vm = New(settings);
            Assert.True(vm.AlwaysOnTop);
            vm.AlwaysOnTop = false;
            Assert.True(vm.SaveCommand.CanExecute(null));
            Assert.True(New(settings).AlwaysOnTop);
            vm.SaveCommand.Execute(null);
            Assert.False(New(settings).AlwaysOnTop);
        }

        [Fact]
        public void ChangingAField_EnablesSave()
        {
            var vm = New();
            vm.CaptureInterval = "2000";
            Assert.True(vm.SaveCommand.CanExecute(null));
        }

        [Fact]
        public void ChangingAutoSaveCacheSettings_EnablesSave_AndApplies()
        {
            var settings = new AppSettings();
            var vm = New(settings);
            vm.AutoSavePromptThreshold = "250";
            vm.AutoDeleteOldAutoSaves = true;
            Assert.True(vm.SaveCommand.CanExecute(null));

            vm.SaveCommand.Execute(null);

            Assert.Equal(250, settings.AutoSavePromptThreshold);
            Assert.True(settings.AutoDeleteOldAutoSaves);
        }

        [Fact]
        public void AudioDiskBudgetGb_ValidatesRange_DefaultTen()
        {
            var settings = new AppSettings();
            var vm = New(settings);
            Assert.Equal("10", vm.AudioDiskBudgetGb);
            Assert.False(vm.HasErrors);

            vm.AudioDiskBudgetGb = "20";
            Assert.True(vm.SaveCommand.CanExecute(null));
            vm.SaveCommand.Execute(null);
            Assert.Equal(20, settings.AudioDiskBudgetGb);

            vm.AudioDiskBudgetGb = "1001";
            Assert.True(vm.HasErrors);
            Assert.False(vm.SaveCommand.CanExecute(null));
        }

        [Fact]
        public void TogglingEnableCaptureAudio_EnablesSave_AndApplies()
        {
            var settings = new AppSettings();
            var vm = New(settings);
            Assert.False(settings.EnableCaptureAudio);

            vm.EnableCaptureAudio = true;
            Assert.True(vm.SaveCommand.CanExecute(null));

            vm.SaveCommand.Execute(null);

            Assert.True(settings.EnableCaptureAudio);
        }

        [Fact]
        public void TogglingEnableMicrophoneCapture_EnablesSave_AndApplies()
        {
            var settings = new AppSettings();
            var vm = New(settings);

            vm.EnableMicrophoneCapture = true;
            Assert.True(vm.SaveCommand.CanExecute(null));

            vm.SaveCommand.Execute(null);

            Assert.True(settings.EnableMicrophoneCapture);
        }

        [Fact]
        public void ClearAutoSave_WhenCancelled_KeepsFiles()
        {
            var dir = Path.Combine(Path.GetTempPath(), "CaptionScribeVmClear", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "scribe-20261020-143004.txt"), "x");
            try
            {
                var dialogs = new FakeDialogService { ConfirmYesNoResult = false };
                var vm = new SettingsViewModel(new AppSettings(), dialogs, () => null, new FakeStartupLaunchService(),
                    NullLog.Instance) { AutoSaveDir = dir };

                vm.ClearAutoSaveCommand.Execute(null);

                Assert.Single(Directory.GetFiles(dir, "scribe-*.txt"));
            }
            finally { Directory.Delete(dir, recursive: true); }
        }

        [Fact]
        public void ClearAutoSave_KeepsCurrentTranscriptAndAllPlaybackAndMicParts()
        {
            string dir = Directory.CreateTempSubdirectory("ScribeProtect-").FullName;
            try
            {
                string transcript = Path.Combine(dir, "scribe-20261020-143006.txt");
                foreach (var suffix in new[] { ".txt", ".wav", "-part2.wav", "-mic.wav", "-mic-part3.wav", "-2.wav" })
                    File.WriteAllText(Path.Combine(dir, "scribe-20261020-143006" + suffix), "recorded");
                var vm = new SettingsViewModel(new AppSettings(), new FakeDialogService(), () => null,
                    new FakeStartupLaunchService(), NullLog.Instance, transcript) { AutoSaveDir = dir };
                vm.ClearAutoSaveCommand.Execute(null);
                Assert.Equal(5, Directory.GetFiles(dir).Length);
                Assert.False(File.Exists(Path.Combine(dir, "scribe-20261020-143006-2.wav")));
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public void ClearAutoSave_WhenConfirmed_DeletesScribeFiles()
        {
            var dir = Path.Combine(Path.GetTempPath(), "CaptionScribeVmClear", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "scribe-20261020-143004.txt"), "x");
            try
            {
                var dialogs = new FakeDialogService { ConfirmYesNoResult = true };
                var vm = new SettingsViewModel(new AppSettings(), dialogs, () => null, new FakeStartupLaunchService(),
                    NullLog.Instance) { AutoSaveDir = dir };

                vm.ClearAutoSaveCommand.Execute(null);

                Assert.Empty(Directory.GetFiles(dir, "scribe-*.txt"));
                Assert.NotNull(dialogs.LastInfoMessage);
            }
            finally { Directory.Delete(dir, recursive: true); }
        }

        [Fact]
        public void BrowseAutoSave_SetsDirectory()
        {
            var dialogs = new FakeDialogService { FolderToReturn = @"C:\autosaves" };
            var vm = new SettingsViewModel(new AppSettings(), dialogs, () => null, new FakeStartupLaunchService(),
                NullLog.Instance);

            vm.BrowseAutoSaveCommand.Execute(null);

            Assert.Equal(@"C:\autosaves", vm.AutoSaveDir);
            Assert.True(vm.SaveCommand.CanExecute(null));
        }

        [Fact]
        public void DetectTeamsTitle_WhenFound_SetsHint_AndEnablesSave()
        {
            var vm = New(detectTeamsTitle: () => "Sprint Demo | Microsoft Teams");

            vm.DetectTeamsTitleCommand.Execute(null);

            Assert.Equal("Sprint Demo | Microsoft Teams", vm.Hint);
            Assert.True(vm.SaveCommand.CanExecute(null));
        }

        [Fact]
        public void DetectTeamsTitle_WhenNoneFound_KeepsHint_AndInforms()
        {
            var settings = new AppSettings { TeamsWindowTitleHint = "keep-me" };
            var dialogs = new FakeDialogService();
            var vm = new SettingsViewModel(settings, dialogs, () => null, new FakeStartupLaunchService(), NullLog.Instance);

            vm.DetectTeamsTitleCommand.Execute(null);

            Assert.Equal("keep-me", vm.Hint);
            Assert.Equal("Detect Teams window", dialogs.LastInfoTitle);
        }

        [Fact]
        public void FreshFromValidSettings_SaveDisabled_NoErrors()
        {
            var vm = New();
            Assert.False(vm.HasErrors);
            Assert.False(vm.SaveCommand.CanExecute(null));
        }

        [Fact]
        public void InvalidAutoSavePromptThreshold_DisablesSave()
        {
            var vm = New();
            vm.AutoSavePromptThreshold = "0";
            Assert.True(vm.HasErrors);
            Assert.False(vm.SaveCommand.CanExecute(null));
        }

        [Fact]
        public void InvalidValue_SetsErrorAndDisablesSave()
        {
            var vm = New();
            vm.CaptureInterval = "0";

            Assert.True(vm.HasErrors);
            Assert.False(vm.SaveCommand.CanExecute(null));
            var message = vm.GetErrors(nameof(SettingsViewModel.CaptureInterval)).Cast<string>().Single();
            Assert.Contains("between 200 and 60000", message);
        }

        private static SettingsViewModel New(AppSettings? settings = null, Func<string?>? detectTeamsTitle = null,
            IStartupLaunchService? startup = null, ILog? log = null)
            => new(settings ?? new AppSettings(), new FakeDialogService(), detectTeamsTitle ?? (() => null),
                startup ?? new FakeStartupLaunchService(), log ?? NullLog.Instance);

        [Fact]
        public void RevertingAField_DisablesSaveAgain()
        {
            var vm = New(new AppSettings { CaptureIntervalMs = 1500 });
            vm.CaptureInterval = "2000";
            vm.CaptureInterval = "1500";
            Assert.False(vm.SaveCommand.CanExecute(null));
        }

        [Fact]
        public void Save_AppliesValues_AndRequestsClose()
        {
            var settings = new AppSettings();
            var vm = New(settings);
            bool? result = null;
            vm.CloseRequested += (_, r) => result = r;

            vm.CaptureInterval = "3000";
            vm.ShowTimestamps = true;
            vm.SaveCommand.Execute(null);

            Assert.Equal(3000, settings.CaptureIntervalMs);
            Assert.True(settings.ShowTimestamps);
            Assert.True(result);
        }

        [Fact]
        public void Save_WhenStartupUpdateFails_DoesNotClose_AndInforms()
        {
            var startup = new FakeStartupLaunchService { ThrowOnSet = true };
            var dialogs = new FakeDialogService();
            var log = new RecordingLog();
            var vm = new SettingsViewModel(new AppSettings(), dialogs, () => null, startup, log);
            bool closed = false;
            vm.CloseRequested += (_, _) => closed = true;

            vm.RunOnStartup = true;
            vm.SaveCommand.Execute(null);

            Assert.False(closed);
            Assert.Equal("Run on startup", dialogs.LastInfoTitle);
            Assert.Contains(log.Errors, w => w.Contains("Windows startup setting"));
            Assert.True(vm.SaveCommand.CanExecute(null));
        }

        [Fact]
        public void TogglingRunOnStartup_EnablesSave_AndApplies()
        {
            var startup = new FakeStartupLaunchService { Enabled = false };
            var vm = New(startup: startup);

            vm.RunOnStartup = true;
            Assert.True(vm.SaveCommand.CanExecute(null));

            vm.SaveCommand.Execute(null);

            Assert.True(startup.Enabled);
            Assert.Equal(true, startup.LastSetValue);
        }
    }
}
