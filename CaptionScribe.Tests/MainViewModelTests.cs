using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CaptionScribe.Models;
using CaptionScribe.Services;
using CaptionScribe.ViewModels;
using Xunit;

namespace CaptionScribe.Tests
{
    public class MainViewModelTests
    {
        private sealed class Ctx
        {
            public FakeCaptureController Controller { get; } = new();
            public FakeDialogService Dialogs { get; } = new();
            public FakeRegionService Regions { get; } = new();
            public FakeNotificationService Notifications { get; } = new();
            public FakeSettingsService SettingsService { get; } = new();
            public FakeTextFileWriter Files { get; } = new();
            public FakeParticipantCollector Participants { get; } = new();
            public AppSettings Settings { get; } = new();

            public MainViewModel Build()
                => new(Controller, Settings, SettingsService, Dialogs, Regions, Notifications, Files, Participants);
        }

        private static CaptureRegion SomeRegion() => new() { X = 0, Y = 0, Width = 20, Height = 10 };

        private static Task AwaitBusy(MainViewModel vm) => vm.BusyWork;

        // ---- command availability ----

        [Fact]
        public void SaveClearCopy_DisabledWithoutContent_EnabledWithContent()
        {
            var ctx = new Ctx();
            var vm = ctx.Build();

            Assert.False(vm.SaveCommand.CanExecute(null));
            Assert.False(vm.ClearCommand.CanExecute(null));
            Assert.False(vm.CopyCommand.CanExecute(null));

            ctx.Controller.TranscriptLineCount = 3;

            Assert.True(vm.SaveCommand.CanExecute(null));
            Assert.True(vm.ClearCommand.CanExecute(null));
            Assert.True(vm.CopyCommand.CanExecute(null));
            Assert.True(vm.HasContent);
        }

        [Fact]
        public void StopCommand_EnabledOnlyWhileCapturing()
        {
            var ctx = new Ctx();
            var vm = ctx.Build();

            Assert.False(vm.StopCommand.CanExecute(null));
            ctx.Controller.IsRunning = true;
            Assert.True(vm.StopCommand.CanExecute(null));
        }

        [Fact]
        public void NewScribeCommand_DisabledWhileCapturing()
        {
            var ctx = new Ctx();
            var vm = ctx.Build();

            Assert.True(vm.NewScribeCommand.CanExecute(null));
            ctx.Controller.IsRunning = true;
            Assert.False(vm.NewScribeCommand.CanExecute(null));
        }

        // ---- capture toggling ----

        [Fact]
        public void ToggleActive_StartsCapture_WhenIdleWithRegion()
        {
            var ctx = new Ctx();
            ctx.Settings.Region = SomeRegion();
            var vm = ctx.Build();

            vm.ToggleActive();

            Assert.Equal(1, ctx.Controller.StartCalls);
            Assert.True(vm.IsCapturing);
        }

        [Fact]
        public void ToggleActive_StopsCapture_WhenRunning()
        {
            var ctx = new Ctx();
            ctx.Controller.IsRunning = true;
            var vm = ctx.Build();

            vm.ToggleActive();

            Assert.Equal(1, ctx.Controller.StopCalls);
            Assert.False(vm.IsCapturing);
        }

        [Fact]
        public void ToggleActive_AfterAutoPauseBeforeUiRefresh_StopsInsteadOfStarting()
        {
            var ctx = new Ctx();
            ctx.Settings.Region = SomeRegion();
            ctx.Controller.IsRunning = true;
            var vm = ctx.Build();
            ctx.Controller.IsRunning = false;

            vm.ToggleActive();

            Assert.Equal(1, ctx.Controller.StopCalls);
            Assert.Equal(0, ctx.Controller.StartCalls);
        }

        [Fact]
        public void PauseCommand_WhenUiStillShowsCapturing_StopsAndDoesNotStart()
        {
            var ctx = new Ctx();
            ctx.Settings.Region = SomeRegion();
            ctx.Controller.IsRunning = true;
            var vm = ctx.Build();
            ctx.Controller.IsRunning = false;

            Assert.True(vm.PauseCommand.CanExecute(null));
            Assert.False(vm.PlayCommand.CanExecute(null));
            vm.PauseCommand.Execute(null);

            Assert.Equal(1, ctx.Controller.StopCalls);
            Assert.Equal(0, ctx.Controller.StartCalls);
        }

        [Fact]
        public void ToggleActive_WithNoRegion_PromptsSelection_AndDoesNotStart_WhenCancelled()
        {
            var ctx = new Ctx();   // no region; region picker returns null
            var vm = ctx.Build();

            vm.ToggleActive();

            Assert.Equal(1, ctx.Regions.SelectCalls);
            Assert.Equal(0, ctx.Controller.StartCalls);
        }

        [Fact]
        public void ToggleActive_WithNoRegion_PicksRegion_ThenStarts()
        {
            var ctx = new Ctx();
            ctx.Regions.RegionToReturn = SomeRegion();
            var vm = ctx.Build();

            vm.ToggleActive();

            Assert.Equal(1, ctx.Regions.SelectCalls);
            Assert.NotNull(ctx.Controller.UpdatedRegion);
            Assert.Equal(1, ctx.Controller.StartCalls);
            Assert.True(ctx.SettingsService.SaveCalls >= 1);   // region persisted
        }

        [Fact]
        public void IsActive_Setter_TogglesCapture()
        {
            var ctx = new Ctx();
            ctx.Settings.Region = SomeRegion();
            var vm = ctx.Build();

            vm.IsActive = true;

            Assert.Equal(1, ctx.Controller.StartCalls);
        }

        // ---- clear / new ----

        [Fact]
        public async Task NewScribe_ClearsTranscript_WhenConfirmed()
        {
            var ctx = new Ctx();
            ctx.Dialogs.ConfirmOkCancelResult = true;
            var vm = ctx.Build();

            vm.NewScribeCommand.Execute(null);
            await AwaitBusy(vm);

            Assert.Equal(1, ctx.Controller.ClearCalls);
        }

        [Fact]
        public void NewScribe_DoesNothing_WhenCancelled()
        {
            var ctx = new Ctx();
            ctx.Dialogs.ConfirmOkCancelResult = false;
            var vm = ctx.Build();

            vm.NewScribeCommand.Execute(null);

            Assert.Equal(0, ctx.Controller.ClearCalls);
        }

        [Fact]
        public async Task Clear_ClearsTranscript_WhenConfirmed()
        {
            var ctx = new Ctx();
            ctx.Controller.TranscriptLineCount = 5;
            ctx.Dialogs.ConfirmYesNoResult = true;
            var vm = ctx.Build();

            vm.ClearCommand.Execute(null);
            await AwaitBusy(vm);

            Assert.Equal(1, ctx.Controller.ClearCalls);
        }

        [Fact]
        public async Task Clear_FailedAutosaveKeepsTranscriptAndRosterForRetry()
        {
            var ctx = new Ctx();
            ctx.Controller.TranscriptLineCount = 2;
            ctx.Controller.CanFinalize = false;
            var vm = ctx.Build();
            vm.ClearCommand.Execute(null);
            await AwaitBusy(vm);
            Assert.Equal("Autosave failed", ctx.Dialogs.LastInfoTitle);
            Assert.True(vm.HasContent);
            Assert.Equal(0, ctx.Participants.ResetCalls);
            ctx.Controller.CanFinalize = true;
            vm.ClearCommand.Execute(null);
            await AwaitBusy(vm);
            Assert.False(vm.HasContent);
            Assert.Equal(1, ctx.Participants.ResetCalls);
        }

        // ---- copy / about / diagnostics / highlight ----

        [Fact]
        public async Task Copy_PutsTranscriptTextOnClipboard()
        {
            var ctx = new Ctx();
            ctx.Controller.TranscriptText = "hello world";
            ctx.Controller.TranscriptLineCount = 1;
            var vm = ctx.Build();

            vm.CopyCommand.Execute(null);
            await AwaitBusy(vm);

            Assert.Equal("hello world", ctx.Dialogs.LastClipboardText);
        }

        [Fact]
        public void Copy_WhenTranscriptEmpty_DoesNotTouchClipboard()
        {
            var ctx = new Ctx();
            ctx.Controller.TranscriptLineCount = 0;
            ctx.Controller.TranscriptText = "";
            var vm = ctx.Build();

            Assert.False(vm.CopyCommand.CanExecute(null));
            Assert.Null(ctx.Dialogs.LastClipboardText);
        }

        [Fact]
        public void About_PassesTheAutoSavePath()
        {
            var ctx = new Ctx();
            ctx.Controller.AutoSavePath = @"C:\meetings\scribe.txt";
            var vm = ctx.Build();

            vm.AboutCommand.Execute(null);

            Assert.Equal(1, ctx.Dialogs.ShowAboutCalls);
            Assert.Equal(@"C:\meetings\scribe.txt", ctx.Dialogs.LastAboutPath);
        }

        [Fact]
        public void CaptureDiagnostics_ShowsTheControllerReport()
        {
            var ctx = new Ctx();
            ctx.Controller.CaptureDiagnostics = "DIAGNOSTICS-REPORT";
            var vm = ctx.Build();

            vm.CaptureDiagnosticsCommand.Execute(null);

            Assert.Equal("DIAGNOSTICS-REPORT", ctx.Dialogs.LastInfoMessage);
        }

        [Fact]
        public void Highlight_WithRegion_HighlightsIt()
        {
            var ctx = new Ctx();
            ctx.Settings.Region = SomeRegion();
            var vm = ctx.Build();

            vm.HighlightCommand.Execute(null);

            Assert.NotNull(ctx.Regions.Highlighted);
        }

        [Fact]
        public void Highlight_WithoutRegion_NotifiesInstead()
        {
            var ctx = new Ctx();
            var vm = ctx.Build();

            vm.HighlightCommand.Execute(null);

            Assert.Single(ctx.Notifications.Infos);
            Assert.Null(ctx.Regions.Highlighted);
        }

        // ---- settings ----

        [Fact]
        public async Task Stop_WhenIdleWithNoContent_DoesNotSave()
        {
            var ctx = new Ctx();
            var vm = ctx.Build();

            vm.StopCommand.Execute(null);
            await AwaitBusy(vm);

            Assert.Equal(0, ctx.Files.Writes);
        }

        [Fact]
        public void ShowAllOutput_Setter_Persists()
        {
            var ctx = new Ctx();
            var vm = ctx.Build();
            vm.ShowAllOutput = true;
            Assert.True(ctx.Settings.ShowAllOutput);
            Assert.True(ctx.SettingsService.SaveCalls >= 1);
        }

        [Fact]
        public void HelpCommand_ShowsHelp()
        {
            var ctx = new Ctx();
            var vm = ctx.Build();
            vm.HelpCommand.Execute(null);
            Assert.Equal(1, ctx.Dialogs.ShowHelpCalls);
        }

        [Fact]
        public async Task MainWindow_TopmostFollowsTheSavedPreferenceAndLiveChanges()
        {
            var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    var ctx = new Ctx();
                    ctx.Settings.AlwaysOnTop = false;
                    var vm = ctx.Build();
                    var window = new Views.MainWindow { DataContext = vm, AllowClose = true };
                    try
                    {
                        // Process deferred XAML bindings without showing a desktop window.
                        window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
                        Assert.False(window.Topmost);
                        vm.ToggleAlwaysOnTop();
                        Assert.True(window.Topmost);
                        ctx.Dialogs.ShowSettingsResult = true;
                        ctx.Dialogs.ApplySettings = settings => settings.AlwaysOnTop = false;
                        vm.SettingsCommand.Execute(null);
                        Assert.False(window.Topmost);
                    }
                    finally { window.Close(); }
                    result.SetResult();
                }
                catch (Exception ex) { result.SetException(ex); }
                finally { System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown(); }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            await result.Task;
        }

        [Fact]
        public void AlwaysOnTop_TrayAndSettingsNotifyTheWindowAndPersistBothDirections()
        {
            var ctx = new Ctx();
            ctx.Controller.IsRunning = true;
            var vm = ctx.Build();
            int changes = 0;
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(vm.AlwaysOnTop)) changes++;
            };

            vm.ToggleAlwaysOnTop();
            Assert.False(ctx.Settings.AlwaysOnTop);
            vm.ToggleAlwaysOnTop();
            Assert.True(ctx.Settings.AlwaysOnTop);
            Assert.Equal(2, ctx.SettingsService.SaveCalls);
            Assert.Equal(0, ctx.Controller.ApplySettingsCalls);
            Assert.Equal(0, ctx.Controller.StopCalls);

            ctx.Dialogs.ApplySettings = settings => settings.AlwaysOnTop = false;
            ctx.Dialogs.ShowSettingsResult = true;
            vm.SettingsCommand.Execute(null);
            Assert.False(vm.AlwaysOnTop);
            Assert.Equal(3, changes);
            Assert.Equal(3, ctx.SettingsService.SaveCalls);
        }

        [Fact]
        public void OpenSettings_AppliesAndSaves_WhenConfirmed()
        {
            var ctx = new Ctx();
            ctx.Dialogs.ShowSettingsResult = true;
            var vm = ctx.Build();

            vm.SettingsCommand.Execute(null);

            Assert.Equal(1, ctx.Controller.ApplySettingsCalls);
            Assert.True(ctx.SettingsService.SaveCalls >= 1);
        }

        [Fact]
        public void OpenSettings_DoesNothing_WhenCancelled()
        {
            var ctx = new Ctx();
            ctx.Dialogs.ShowSettingsResult = false;
            var vm = ctx.Build();

            vm.SettingsCommand.Execute(null);

            Assert.Equal(0, ctx.Controller.ApplySettingsCalls);
            Assert.Equal(0, ctx.SettingsService.SaveCalls);
        }

        // ---- exit / display ----

        [Fact]
        public void ExitCommand_RaisesExitRequested()
        {
            var ctx = new Ctx();
            var vm = ctx.Build();
            bool raised = false;
            vm.ExitRequested += (_, _) => raised = true;

            vm.ExitCommand.Execute(null);

            Assert.True(raised);
        }

        [Fact]
        public void TranscriptText_ShowsPlainTail_ByDefault()
        {
            var ctx = new Ctx();
            ctx.Controller.TranscriptText = "the transcript";
            ctx.Controller.TranscriptLineCount = 1;
            var vm = ctx.Build();

            Assert.Equal("the transcript", vm.TranscriptText);
        }

        [Fact]
        public void TranscriptText_ShowAllOutput_CapsDisplay_WithBanner_WhenHuge()
        {
            var ctx = new Ctx();
            ctx.Settings.ShowAllOutput = true;
            ctx.Controller.TranscriptText = "body";
            ctx.Controller.TranscriptLineCount = 10_001;   // beyond the Show All Output cap
            var vm = ctx.Build();

            Assert.Contains("showing the last 10000 lines", vm.TranscriptText);
            Assert.Contains("body", vm.TranscriptText);
        }

        [Fact]
        public void TranscriptText_WhileCapturing_AlwaysUsesLiveTail_EvenIfShowAllOutput()
        {
            var ctx = new Ctx();
            ctx.Settings.ShowAllOutput = true;
            ctx.Controller.IsRunning = true;
            ctx.Controller.TranscriptText = "body";
            ctx.Controller.TranscriptLineCount = 10_001;
            var vm = ctx.Build();

            Assert.Contains("showing the last 200 lines", vm.TranscriptText);
            Assert.DoesNotContain("10000", vm.TranscriptText);
        }

        [Fact]
        public void RegionText_ReflectsWhetherARegionIsSet()
        {
            var ctx = new Ctx();
            var vm = ctx.Build();
            Assert.Contains("not set", vm.RegionText);

            ctx.Settings.Region = SomeRegion();
            var vm2 = ctx.Build();
            Assert.Contains("20", vm2.RegionText);
        }

        // ---- save ----

        [Fact]
        public async Task Save_AsIs_WritesTranscriptText_ToThePickedPath()
        {
            var ctx = new Ctx();
            ctx.Controller.TranscriptText = "line one\nline two";
            ctx.Controller.TranscriptLineCount = 2;
            ctx.Dialogs.SaveFilePathResult = @"C:\out\meeting.txt";
            var vm = ctx.Build();

            vm.SaveCommand.Execute(null);
            await AwaitBusy(vm);

            Assert.Equal(1, ctx.Files.Writes);
            Assert.Equal(@"C:\out\meeting.txt", ctx.Files.LastPath);
            Assert.Equal("line one\nline two", ctx.Files.LastContent);
        }

        [Fact]
        public async Task Save_UsesTranscriptSnapshotTakenAtGate_NotTextAddedDuringDialogs()
        {
            var ctx = new Ctx();
            ctx.Controller.TranscriptText = "original";
            ctx.Controller.TranscriptLineCount = 1;
            ctx.Dialogs.SaveFilePathResult = @"C:\out\meeting.txt";
            ctx.Dialogs.BeforeAskSaveCleanup = () => ctx.Controller.TranscriptText = "late ocr";
            var vm = ctx.Build();

            vm.SaveCommand.Execute(null);
            await AwaitBusy(vm);

            Assert.Equal("original", ctx.Files.LastContent);
        }

        [Fact]
        public async Task Save_SuggestsAStampedFileName_FromSessionStartAndTitle()
        {
            var ctx = new Ctx();
            ctx.Controller.TranscriptLineCount = 1;
            ctx.Controller.SessionStartedAt = new DateTime(2026, 8, 26, 9, 30, 0);
            ctx.Dialogs.MeetingTitleResult = "Weekly Sync";
            ctx.Dialogs.SaveFilePathResult = null;   // cancel at the picker; we only check the suggestion
            var vm = ctx.Build();

            vm.SaveCommand.Execute(null);
            await AwaitBusy(vm);

            Assert.Equal("2026-08-26-Meeting-09-30-Weekly Sync.txt", ctx.Dialogs.LastSuggestedFileName);
            Assert.Equal(false, ctx.Dialogs.LastOfferFolderGroup);
        }

        [Fact]
        public async Task Stop_FailedAudioSave_KeepsSessionForRetry()
        {
            string dir = Directory.CreateTempSubdirectory("ScribeRetry-").FullName;
            try
            {
                var ctx = new Ctx();
                ctx.Controller.TranscriptText = "keep this";
                ctx.Controller.TranscriptLineCount = 1;
                ctx.Controller.IsRunning = true;
                ctx.Controller.AudioWavPath = Path.Combine(dir, "scribe-a.wav");
                ctx.Controller.MicWavPath = Path.Combine(dir, "scribe-a-mic.wav");
                foreach (string path in new[] { ctx.Controller.AudioWavPath, ctx.Controller.MicWavPath })
                {
                    using var writer = new PcmWavWriter(path, 8000, 1);
                    writer.Write(new byte[160]);
                }
                using var budget = new AudioDiskBudget(() => dir, 500, Core.Logging.NullLog.Instance);
                ctx.Controller.AudioBudget = budget;
                ctx.Dialogs.SaveFilePathResult = Path.Combine(dir, "out.txt");
                var vm = ctx.Build();
                vm.StopCommand.Execute(null);
                await AwaitBusy(vm);
                Assert.Contains("Audio not saved", ctx.Dialogs.LastInfoMessage);
                Assert.Equal(0, ctx.Controller.ClearCalls);
                Assert.Equal("keep this", ctx.Files.LastContent);
                Assert.True(vm.SaveCommand.CanExecute(null));
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public async Task Stop_OnlyAudio_ExportsWithoutEmptyTranscript()
        {
            string dir = Directory.CreateTempSubdirectory("ScribeOnlyAudio-").FullName;
            try
            {
                var ctx = new Ctx();
                ctx.Controller.IsRunning = true;
                ctx.Controller.AudioWavPath = Path.Combine(dir, "scribe-live.wav");
                using (var writer = new PcmWavWriter(ctx.Controller.AudioWavPath, 8000, 1))
                    writer.Write(new byte[160]);
                ctx.Dialogs.SaveFilePathResult = Path.Combine(dir, "meeting.mp3");
                var vm = ctx.Build();
                Assert.True(vm.SaveCommand.CanExecute(null));
                Assert.False(vm.CopyCommand.CanExecute(null));
                vm.StopCommand.Execute(null);
                await AwaitBusy(vm);
                Assert.Equal(0, ctx.Files.Writes);
                Assert.Single(Directory.GetFiles(dir, "meeting.*"));
                Assert.Equal(1, ctx.Controller.ClearCalls);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public async Task Save_WhenBudgetExhausted_WarnsAndKeepsTranscript()
        {
            string dir = Directory.CreateTempSubdirectory("CaptionScribeSave-").FullName;
            try
            {
                var ctx = new Ctx();
                ctx.Controller.TranscriptText = "keep this";
                ctx.Controller.TranscriptLineCount = 1;
                ctx.Controller.AudioWavPath = Path.Combine(dir, "scribe-live.wav");
                using var writer = new PcmWavWriter(ctx.Controller.AudioWavPath, 8000, 1);
                writer.Write(new byte[800]);
                writer.FlushHeader();
                using var budget = new AudioDiskBudget(() => dir, AudioAutoSave.BytesPerGb,
                    Core.Logging.NullLog.Instance, _ => AudioAutoSave.BytesPerGb);
                ctx.Controller.AudioBudget = budget;
                ctx.Dialogs.SaveFilePathResult = Path.Combine(dir, "meeting.txt");
                var vm = ctx.Build();

                Assert.True(await vm.SaveAsync());

                Assert.Equal("keep this", ctx.Files.LastContent);
                Assert.Contains("audio disk budget (1 GB)", ctx.Dialogs.LastInfoMessage);
                Assert.Empty(Directory.GetFiles(dir, "export-*.tmp.wav"));
                Assert.Single(Directory.GetFiles(dir));
            }
            finally { Directory.Delete(dir, recursive: true); }
        }

        [Fact]
        public async Task Save_WithUsefulAudio_OffersFolderGroup_AndWritesAudioBesideTranscript()
        {
            var dir = Path.Combine(Path.GetTempPath(), "CaptionScribeSaveAudio", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string wav = Path.Combine(dir, "scribe-1.wav");
                using (var writer = new PcmWavWriter(wav, 8000, 1))
                    writer.Write(new byte[800]);

                var ctx = new Ctx();
                ctx.Controller.TranscriptText = "hi";
                ctx.Controller.TranscriptLineCount = 1;
                ctx.Controller.AudioWavPath = wav;
                ctx.Settings.AutoSaveDirectory = dir;
                ctx.Dialogs.GroupInFolderResult = false;
                ctx.Dialogs.SaveFilePathResult = Path.Combine(dir, "meeting.txt");
                var vm = ctx.Build();

                vm.SaveCommand.Execute(null);
                await AwaitBusy(vm);

                Assert.Equal(true, ctx.Dialogs.LastOfferFolderGroup);
                Assert.True(
                    File.Exists(Path.Combine(dir, "meeting.mp3")) ||
                    File.Exists(Path.Combine(dir, "meeting.m4a")) ||
                    File.Exists(Path.Combine(dir, "meeting.wav")));
            }
            finally { try { Directory.Delete(dir, recursive: true); } catch { /* best-effort */ } }
        }

        [Fact]
        public async Task Save_WithAudio_WhenFolderGroupChecked_WritesIntoMeetingFolder()
        {
            var dir = Path.Combine(Path.GetTempPath(), "CaptionScribeSaveFolder", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string wav = Path.Combine(dir, "scribe-1.wav");
                using (var writer = new PcmWavWriter(wav, 8000, 1))
                    writer.Write(new byte[800]);

                var ctx = new Ctx();
                ctx.Controller.TranscriptLineCount = 1;
                ctx.Controller.TranscriptText = "Weekly sync";
                ctx.Controller.SessionStartedAt = new DateTime(2026, 8, 26, 9, 30, 0);
                ctx.Controller.AudioWavPath = wav;
                ctx.Settings.AutoSaveDirectory = dir;
                ctx.Dialogs.MeetingTitleResult = "Weekly Sync";
                ctx.Dialogs.GroupInFolderResult = true;
                ctx.Dialogs.SaveFilePathResult = Path.Combine(dir, "meeting.txt");
                var vm = ctx.Build();

                vm.SaveCommand.Execute(null);
                await AwaitBusy(vm);

                string folder = Path.Combine(dir, "2026-08-26-Meeting-09-30-Weekly Sync");
                Assert.Equal(Path.Combine(folder, "meeting.txt"), ctx.Files.LastPath);
                Assert.Equal("Weekly sync", ctx.Files.LastContent);
                Assert.True(
                    File.Exists(Path.Combine(folder, "meeting.mp3")) ||
                    File.Exists(Path.Combine(folder, "meeting.m4a")) ||
                    File.Exists(Path.Combine(folder, "meeting.wav")));
            }
            finally { try { Directory.Delete(dir, recursive: true); } catch { /* best-effort */ } }
        }

        [Fact]
        public async Task Save_CancelledAtFilePicker_WritesNothing()
        {
            var ctx = new Ctx();
            ctx.Controller.TranscriptLineCount = 1;
            ctx.Dialogs.SaveFilePathResult = null;
            var vm = ctx.Build();

            vm.SaveCommand.Execute(null);
            await AwaitBusy(vm);

            Assert.Equal(0, ctx.Files.Writes);
        }

        [Fact]
        public async Task Save_CancelledAtCleanupPrompt_WritesNothing()
        {
            var ctx = new Ctx();
            ctx.Controller.TranscriptLineCount = 1;
            ctx.Dialogs.SaveCleanupResult = null;   // user cancelled the cleanup dialog
            var vm = ctx.Build();

            vm.SaveCommand.Execute(null);
            await AwaitBusy(vm);

            Assert.Equal(0, ctx.Files.Writes);
        }

        [Fact]
        public async Task Stop_AfterSuccessfulSave_ClearsTranscript_AndStaysInactive()
        {
            var ctx = new Ctx();
            ctx.Controller.IsRunning = true;
            ctx.Controller.TranscriptLineCount = 3;
            ctx.Dialogs.SaveFilePathResult = @"C:\out\m.txt";
            var vm = ctx.Build();

            vm.StopCommand.Execute(null);
            await AwaitBusy(vm);

            Assert.Equal(1, ctx.Controller.StopCalls);
            Assert.Equal(1, ctx.Files.Writes);
            Assert.Equal(1, ctx.Controller.ClearCalls);
            Assert.False(vm.IsCapturing);
        }

        [Fact]
        public async Task Stop_WhenSaveCancelled_DoesNotClear()
        {
            var ctx = new Ctx();
            ctx.Controller.IsRunning = true;
            ctx.Controller.TranscriptLineCount = 3;
            ctx.Dialogs.SaveFilePathResult = null;   // cancel at the picker
            var vm = ctx.Build();

            vm.StopCommand.Execute(null);
            await AwaitBusy(vm);

            Assert.Equal(1, ctx.Controller.StopCalls);
            Assert.Equal(0, ctx.Files.Writes);
            Assert.Equal(0, ctx.Controller.ClearCalls);
        }

        [Fact]
        public async Task Save_DuringCapture_WritesButDoesNotStopOrClear()
        {
            var ctx = new Ctx();
            ctx.Controller.IsRunning = true;
            ctx.Controller.TranscriptLineCount = 3;
            ctx.Dialogs.SaveFilePathResult = @"C:\out\m.txt";
            var vm = ctx.Build();

            vm.SaveCommand.Execute(null);
            await AwaitBusy(vm);

            Assert.Equal(1, ctx.Files.Writes);
            Assert.Equal(0, ctx.Controller.StopCalls);
            Assert.Equal(0, ctx.Controller.ClearCalls);
            Assert.True(vm.IsCapturing);
        }

        [Theory]
        [InlineData(true, "meeting.txt")]
        [InlineData(false, "meeting-Participants.png")]
        [InlineData(true, "meeting.m4a")]
        [InlineData(false, "meeting.wav")]
        public async Task Save_DecliningActualReplacementLeavesAllFilesIntact(bool grouped, string existing)
        {
            var dir = Directory.CreateTempSubdirectory();
            try
            {
                var ctx = new Ctx();
                var start = new DateTime(2026, 8, 26, 9, 30, 0);
                ctx.Controller.SessionStartedAt = start;
                ctx.Controller.TranscriptText = "new";
                ctx.Controller.TranscriptLineCount = 1;
                ctx.Controller.AudioWavPath = Path.Combine(dir.FullName, "input.wav");
                using (var writer = new PcmWavWriter(ctx.Controller.AudioWavPath, 8000, 1))
                    writer.Write(new byte[160]);
                ctx.Settings.EnableParticipantCapture = true;
                ctx.Participants.Count = 1;
                ctx.Dialogs.GroupInFolderResult = grouped;
                ctx.Dialogs.ConfirmYesNoResult = false;
                ctx.Dialogs.SaveFilePathResult = Path.Combine(dir.FullName, "meeting.txt");
                string folder = grouped ? dir.CreateSubdirectory("2026-08-26-Meeting-09-30-Test").FullName : dir.FullName;
                string old = Path.Combine(folder, existing);
                File.WriteAllText(old, "old");

                Assert.False(await ctx.Build().SaveAsync());
                Assert.Contains(old, ctx.Dialogs.Confirmation);
                Assert.Equal("old", File.ReadAllText(old));
                Assert.Equal(0, ctx.Files.Writes);
                Assert.Equal(0, ctx.Participants.WriteCalls);
                Assert.Equal(2, dir.GetFiles("*", SearchOption.AllDirectories).Length);
            }
            finally { dir.Delete(true); }
        }

        [Fact]
        public async Task Stop_FailedParticipantImagePreservesRosterAndRetryUsesSnapshot()
        {
            var ctx = new Ctx();
            ctx.Controller.IsRunning = true;
            ctx.Controller.TranscriptLineCount = 1;
            ctx.Controller.TranscriptText = "words";
            ctx.Settings.EnableParticipantCapture = true;
            ctx.Participants.Count = 2;
            ctx.Participants.FailWrite = true;
            ctx.Dialogs.SaveFilePathResult = @"C:\out\meeting.txt";
            var vm = ctx.Build();
            vm.StopCommand.Execute(null);
            await AwaitBusy(vm);
            Assert.Equal("Participants image", ctx.Dialogs.LastInfoTitle);
            Assert.Equal(0, ctx.Controller.ClearCalls);
            Assert.Equal(0, ctx.Participants.ResetCalls);
            ctx.Participants.FailWrite = false;
            ctx.Dialogs.BeforeAskSaveCleanup = () => ctx.Participants.Count = 3;
            Assert.True(await vm.SaveAsync());
            Assert.Equal(2, ctx.Participants.WriteCalls);
            Assert.Contains("2 participants", ctx.Participants.LastTitle);
        }

        // ---- participants capture wiring ----

        [Fact]
        public void ToggleActive_Start_AlsoStartsParticipantCapture()
        {
            var ctx = new Ctx();
            ctx.Settings.Region = SomeRegion();
            ctx.Settings.EnableParticipantCapture = true;
            var vm = ctx.Build();

            vm.ToggleActive();

            Assert.Equal(1, ctx.Participants.StartCalls);
        }

        [Fact]
        public void ToggleActive_Stop_AlsoStopsParticipantCapture()
        {
            var ctx = new Ctx();
            ctx.Controller.IsRunning = true;
            var vm = ctx.Build();

            vm.ToggleActive();

            Assert.Equal(1, ctx.Participants.StopCalls);
        }

        [Fact]
        public async Task Save_WithParticipants_WritesParticipantsImage_NextToTranscript()
        {
            var ctx = new Ctx();
            ctx.Controller.TranscriptLineCount = 2;
            ctx.Controller.SessionStartedAt = new DateTime(2026, 8, 26, 9, 30, 0);
            ctx.Dialogs.MeetingTitleResult = "Weekly Sync";
            ctx.Dialogs.SaveFilePathResult = @"C:\out\meeting.txt";
            ctx.Participants.Count = 3;
            ctx.Settings.EnableParticipantCapture = true;
            var vm = ctx.Build();

            vm.SaveCommand.Execute(null);
            await AwaitBusy(vm);

            Assert.Equal(1, ctx.Participants.WriteCalls);
            Assert.Equal(@"C:\out\meeting-Participants.png", ctx.Participants.LastPath);
            Assert.Contains("3 participants", ctx.Participants.LastTitle);
            Assert.Contains("Weekly Sync", ctx.Participants.LastTitle);
            Assert.Contains("2026-08-26", ctx.Participants.LastTitle);
        }

        [Fact]
        public async Task Save_WithNoParticipants_WritesNoImage()
        {
            var ctx = new Ctx();
            ctx.Controller.TranscriptLineCount = 2;
            ctx.Dialogs.SaveFilePathResult = @"C:\out\meeting.txt";
            ctx.Participants.Count = 0;
            var vm = ctx.Build();

            vm.SaveCommand.Execute(null);
            await AwaitBusy(vm);

            Assert.Equal(1, ctx.Files.Writes);
            Assert.Equal(0, ctx.Participants.WriteCalls);
        }

        [Fact]
        public void ToggleActive_Start_DoesNotStartParticipants_WhenFeatureDisabled()
        {
            var ctx = new Ctx();
            ctx.Settings.Region = SomeRegion();   // participant capture off by default
            var vm = ctx.Build();

            vm.ToggleActive();

            Assert.Equal(0, ctx.Participants.StartCalls);
        }

        [Fact]
        public async Task Save_DoesNotWriteParticipantsImage_WhenFeatureDisabled()
        {
            var ctx = new Ctx();
            ctx.Controller.TranscriptLineCount = 2;
            ctx.Dialogs.SaveFilePathResult = @"C:\out\meeting.txt";
            ctx.Participants.Count = 3;   // roster has entries, but the feature is off
            var vm = ctx.Build();

            vm.SaveCommand.Execute(null);
            await AwaitBusy(vm);

            Assert.Equal(1, ctx.Files.Writes);
            Assert.Equal(0, ctx.Participants.WriteCalls);
        }

        [Fact]
        public async Task Stop_AfterSuccessfulSave_ResetsParticipants()
        {
            var ctx = new Ctx();
            ctx.Controller.IsRunning = true;
            ctx.Controller.TranscriptLineCount = 3;
            ctx.Dialogs.SaveFilePathResult = @"C:\out\m.txt";
            var vm = ctx.Build();

            vm.StopCommand.Execute(null);
            await AwaitBusy(vm);

            Assert.Equal(1, ctx.Participants.StopCalls);
            Assert.Equal(1, ctx.Participants.ResetCalls);
        }

        [Fact]
        public async Task NewScribe_ResetsParticipants_WhenConfirmed()
        {
            var ctx = new Ctx();
            ctx.Dialogs.ConfirmOkCancelResult = true;
            var vm = ctx.Build();

            vm.NewScribeCommand.Execute(null);
            await AwaitBusy(vm);

            Assert.Equal(1, ctx.Participants.ResetCalls);
        }

        [Fact]
        public async Task Clear_ResetsParticipants_WhenConfirmed()
        {
            var ctx = new Ctx();
            ctx.Controller.TranscriptLineCount = 5;
            ctx.Dialogs.ConfirmYesNoResult = true;
            var vm = ctx.Build();

            vm.ClearCommand.Execute(null);
            await AwaitBusy(vm);

            Assert.Equal(1, ctx.Participants.ResetCalls);
        }

        [Fact]
        public void EnableParticipantCapture_Setter_SavesAndSyncsWhileCapturing()
        {
            var ctx = new Ctx();
            ctx.Controller.IsRunning = true;
            var vm = ctx.Build();

            vm.EnableParticipantCapture = true;

            Assert.True(ctx.Settings.EnableParticipantCapture);
            Assert.True(ctx.SettingsService.SaveCalls >= 1);
            Assert.Equal(1, ctx.Participants.StartCalls);

            vm.EnableParticipantCapture = false;
            Assert.Equal(1, ctx.Participants.StopCalls);
        }

        [Fact]
        public void EnableCaptureAudio_Setter_SavesAndAppliesSettings()
        {
            var ctx = new Ctx();
            ctx.Controller.IsRunning = true;
            var vm = ctx.Build();

            vm.EnableCaptureAudio = true;

            Assert.True(ctx.Settings.EnableCaptureAudio);
            Assert.True(ctx.SettingsService.SaveCalls >= 1);
            Assert.Equal(1, ctx.Controller.ApplySettingsCalls);

            vm.EnableCaptureAudio = false;
            Assert.False(ctx.Settings.EnableCaptureAudio);
            Assert.Equal(2, ctx.Controller.ApplySettingsCalls);
        }

        [Fact]
        public void Status_WhileCapturingWithoutAudio_IsCaptionsOnly()
        {
            var ctx = new Ctx();
            ctx.Settings.Region = SomeRegion();
            ctx.Controller.IsRunning = true;
            var vm = ctx.Build();

            Assert.Equal("Capturing… Press Spacebar to Pause.", vm.StatusText);
            Assert.False(vm.IsAudioMeterVisible);
            Assert.False(vm.IsAudioMeterLive);
        }

        [Fact]
        public void Status_WhileCapturingWithAudio_MentionsAudio_AndShowsLiveMeter()
        {
            var ctx = new Ctx();
            ctx.Settings.Region = SomeRegion();
            ctx.Settings.EnableCaptureAudio = true;
            ctx.Controller.IsRunning = true;
            ctx.Controller.IsAudioCapturing = true;
            var vm = ctx.Build();

            Assert.Equal("Capturing captions and audio… Press Spacebar to Pause.", vm.StatusText);
            Assert.True(vm.IsAudioMeterVisible);
            Assert.True(vm.IsAudioMeterLive);
        }

        [Theory]
        [InlineData(PlaybackSource.Teams, true, "Teams + mic")]
        [InlineData(PlaybackSource.DefaultDevice, false, "default playback device")]
        [InlineData(PlaybackSource.None, true, "microphone only")]
        public void Status_IdentifiesActualAudioSource(PlaybackSource playback, bool mic, string source)
        {
            var ctx = new Ctx();
            ctx.Settings.EnableCaptureAudio = true;
            ctx.Controller.IsRunning = ctx.Controller.IsAudioCapturing = true;
            ctx.Controller.Playback = playback;
            ctx.Controller.IsMicCapturing = mic;
            Assert.Contains(source, ctx.Build().StatusText);
        }

        [Fact]
        public async Task TranscriptRefresh_PublishesFinalChangeWithoutAnotherEvent()
        {
            await RunOnDispatcher(() =>
            {
                var ctx = new Ctx();
                ctx.Controller.IsRunning = true;
                var vm = ctx.Build();
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                void Drain() => dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
                ctx.Controller.TranscriptText = "first";
                ctx.Controller.RaiseTranscriptUpdated();
                Drain();
                ctx.Controller.TranscriptText = "last";
                ctx.Controller.RaiseTranscriptUpdated();
                Drain();
                Assert.True(SpinWait.SpinUntil(() =>
                {
                    Drain();
                    return vm.TranscriptText == "last";
                }, TimeSpan.FromSeconds(3)));
                ctx.Controller.IsRunning = false;
                ctx.Controller.RaiseCaptureStateChanged();
                Drain();
                Assert.True(vm.PlayCommand.CanExecute(null));
                ctx.Controller.IsRunning = true;
                ctx.Controller.RaiseCaptureStateChanged();
                Drain();
                Assert.True(vm.PauseCommand.CanExecute(null));
            });
        }

        [Theory]
        [InlineData(768, 1.0)]
        [InlineData(1080, 1.25)]
        public async Task Settings_ScrollsFieldsWhileButtonsRemainVisible(int height, double scale)
        {
            await RunOnDispatcher(() =>
            {
                var window = new Views.SettingsWindow();
                try
                {
                    var panel = Assert.IsType<System.Windows.Controls.DockPanel>(window.Content);
                    var size = new System.Windows.Size(640, height / scale - 100);
                    panel.Measure(size);
                    panel.Arrange(new System.Windows.Rect(size));
                    panel.UpdateLayout();
                    var buttons = Assert.IsType<System.Windows.Controls.StackPanel>(panel.Children[0]);
                    var scroll = Assert.IsType<System.Windows.Controls.ScrollViewer>(panel.Children[1]);
                    Assert.True(scroll.ScrollableHeight > 0);
                    Assert.True(buttons.ActualHeight > 0);
                    Assert.True(buttons.TranslatePoint(new System.Windows.Point(0, buttons.ActualHeight), panel).Y <= size.Height);
                }
                finally { window.Close(); }
            });
        }

        private static Task RunOnDispatcher(Action test)
        {
            var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try { test(); result.SetResult(); }
                catch (Exception ex) { result.SetException(ex); }
                finally { System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown(); }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return result.Task;
        }

        [Fact]
        public void Status_WhenAudioEnabledButFailed_SaysUnavailable_MeterStill()
        {
            var ctx = new Ctx();
            ctx.Settings.Region = SomeRegion();
            ctx.Settings.EnableCaptureAudio = true;
            ctx.Controller.IsRunning = true;
            ctx.Controller.AudioFailed = true;
            var vm = ctx.Build();

            Assert.Equal("Capturing… Audio unavailable.", vm.StatusText);
            Assert.True(vm.IsAudioMeterVisible);
            Assert.False(vm.IsAudioMeterLive);
        }

        [Fact]
        public void Status_WhenAudioHitsWavLimit_ExplainsAudioStopped()
        {
            var ctx = new Ctx();
            ctx.Settings.Region = SomeRegion();
            ctx.Settings.EnableCaptureAudio = true;
            ctx.Controller.IsRunning = true;
            ctx.Controller.AudioStopReason = AudioStopReason.SizeCap;
            var vm = ctx.Build();

            Assert.Equal("Capturing… Audio stopped: file size limit reached.", vm.StatusText);
        }

        [Fact]
        public void Status_WhenAudioBudgetIsReached_ExplainsAudioStopped()
        {
            var ctx = new Ctx();
            ctx.Settings.Region = SomeRegion();
            ctx.Settings.EnableCaptureAudio = true;
            ctx.Controller.IsRunning = true;
            ctx.Controller.AudioStopReason = AudioStopReason.Budget;
            var vm = ctx.Build();

            Assert.Equal("Capturing… Audio stopped: audio disk budget (10 GB) reached.", vm.StatusText);
        }

        [Fact]
        public void Status_WhenAudioBudgetNearLimit_AddsWarningSuffix()
        {
            var ctx = new Ctx();
            ctx.Settings.Region = SomeRegion();
            ctx.Settings.EnableCaptureAudio = true;
            ctx.Controller.IsRunning = true;
            ctx.Controller.IsAudioCapturing = true;
            ctx.Controller.AudioBudgetNearLimit = true;
            var vm = ctx.Build();

            Assert.Equal("Capturing captions and audio… Audio disk budget almost full.", vm.StatusText);
        }

        [Fact]
        public void Status_WhenOneAudioStreamStopsButAnotherStillCaptures_ReportsRecording()
        {
            var ctx = new Ctx();
            ctx.Settings.Region = SomeRegion();
            ctx.Settings.EnableCaptureAudio = true;
            ctx.Controller.IsRunning = true;
            ctx.Controller.IsAudioCapturing = true;
            ctx.Controller.AudioStopReason = AudioStopReason.SizeCap;
            var vm = ctx.Build();

            Assert.Equal("Capturing captions and audio… Press Spacebar to Pause.", vm.StatusText);
        }

        [Fact]
        public async Task Save_WhileBusy_BlocksASecondSave_AndDisablesCommands()
        {
            var ctx = new Ctx();
            ctx.Controller.TranscriptLineCount = 2;
            ctx.Dialogs.SaveFilePathResult = @"C:\out\meeting.txt";
            var entered = new ManualResetEventSlim(false);
            var release = new ManualResetEventSlim(false);
            ctx.Files.Entered = entered;
            ctx.Files.BlockUntil = release;
            var vm = ctx.Build();

            vm.SaveCommand.Execute(null);
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            Assert.True(vm.IsBusy);
            Assert.False(vm.SaveCommand.CanExecute(null));
            Assert.False(vm.CopyCommand.CanExecute(null));
            Assert.False(vm.PlayPauseCommand.CanExecute(null));

            vm.SaveCommand.Execute(null);
            release.Set();
            await AwaitBusy(vm);

            Assert.False(vm.IsBusy);
            Assert.Equal(1, ctx.Files.Writes);
        }
    }
}
