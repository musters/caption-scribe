using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using CaptionScribe.Core.Interop;
using CaptionScribe.Core.Logging;
using CaptionScribe.Models;
using CaptionScribe.Services;
using CaptionScribe.Core.Shell;
using CaptionScribe.ViewModels;
using CaptionScribe.Views;
using WinForms = System.Windows.Forms;

namespace CaptionScribe
{
    public partial class App : Application, INotificationService
    {
        private CaptureController _controller = null!;
        private SettingsService _settingsService = null!;
        private AppSettings _settings = null!;
        private MainWindow _mainWindow = null!;
        private MainViewModel _viewModel = null!;
        private RegionService _regionService = null!;
        private WpfDialogService _dialogs = null!;
        private ParticipantCollector _participants = null!;
        private TrayIcon _tray = null!;
        private ILog _log = null!;
        private SingleInstanceHost? _singleInstance;
        private int _handlesReleased;

        private Task? _shutdownTask;
        private static readonly TimeSpan SessionEndGrace = TimeSpan.FromSeconds(1);

        private Task BeginControllerShutdown() => _shutdownTask ??= Task.Run(() =>
        {
            try { _controller.Dispose(); }
            catch (Exception ex) { _log?.Warning("Capture dispose failed: " + ex.Message); }
        });

        // Windows logoff has a short, bounded grace period.
        private bool _systemShutdown;

        private bool DebugLoggingEnabled() => _settings is { EnableDebugLogging: true };

        private async void ExitApp()
        {
            if (_shutdownTask != null && !_systemShutdown) return;
            // Warn before discarding an in-progress capture — but never block an OS-driven shutdown.
            if (!_systemShutdown && _controller.IsRunning &&
                !_dialogs.ConfirmYesNo("Exit Caption Scribe",
                    "Capture is still active. Exiting won't save the transcript to a file — it will remain " +
                    "only in the autosave folder:\n\n" +
                    TranscriptAutoSaver.DirectoryFor(_settings.AutoSaveDirectory) +
                    "\n\nExit anyway?"))
                return;

            _mainWindow.AllowClose = true;
            _viewModel.SetLifecycleBusy(true, "Finishing autosave…");
            if (_systemShutdown)
                BeginControllerShutdown().Wait(SessionEndGrace);
            else
                await BeginControllerShutdown();
            if (!Dispatcher.HasShutdownStarted) Shutdown();
        }

        private static bool HasStartupArgument(string[] args)
            => Array.Exists(args, a =>
                string.Equals(a, StartupLaunchService.StartupArgument, StringComparison.OrdinalIgnoreCase));

        // ---- INotificationService (log + tray balloon) ----
        public void Info(string message)
        {
            _log.Info(message);
            if (Dispatcher.HasShutdownStarted) return;
            Dispatcher.InvokeAsync(() => _tray.ShowBalloon(message, WinForms.ToolTipIcon.Info));
        }

        // While capturing, the main window must not sit over the capture region (it would be OCR'd in
        // place of the captions). If it overlaps, move it to the nearest clear working-area corner.
        private void KeepMainWindowClearOfRegion()
        {
            if (!_controller.IsRunning || _settings.Region is not CaptureRegion region)
                return;

            IntPtr hwnd = new WindowInteropHelper(_mainWindow).Handle;
            if (hwnd == IntPtr.Zero || !Win32.TryGetWindowRect(hwnd, out var win))
                return;

            var regionRect = new Win32.RECT
            {
                Left = region.X,
                Top = region.Y,
                Right = region.X + region.Width,
                Bottom = region.Y + region.Height,
            };
            if (!Overlaps(win, regionRect))
                return;

            if (TryFindClearCorner(win, regionRect, out int x, out int y))
                Win32.MoveWindowTo(hwnd, x, y, win.Width, win.Height);
        }

        private async Task ManageAutoSaveCacheOnStartup(WpfDialogService dialogs, bool prompt)
        {
            try
            {
                var summary = await Task.Run(() => AutosaveMaintenance.Run(
                    _settings.AutoSaveDirectory, _settings.AutoDeleteOldAutoSaves));
                if (summary.Repaired > 0 || summary.Removed > 0)
                    _log.Info($"Autosave maintenance repaired {summary.Repaired} and removed {summary.Removed} files.");
                if (!prompt || Dispatcher.HasShutdownStarted) return;
                int count = summary.Count;
                long totalBytes = summary.TotalBytes;
                long audioBytes = summary.AudioBytes;
                double audioBudgetGb = _settings.AudioDiskBudgetGb;
                string audioBudgetNote = audioBytes >= audioBudgetGb * AudioAutoSave.BytesPerGb * AudioDiskBudget.WarnFraction
                    ? $"Audio uses {audioBytes / (double)AudioAutoSave.BytesPerGb:F1} GB of the {audioBudgetGb:0.##} GB audio budget.\n\n"
                    : "";
                if ((count > _settings.AutoSavePromptThreshold || totalBytes >= AudioAutoSave.CachePromptByteThreshold) &&
                    dialogs.ConfirmYesNo("Autosave cache",
                        $"The autosave folder holds {count} files ({FormatBytes(totalBytes)}).\n\n" +
                        audioBudgetNote +
                        $"{TranscriptAutoSaver.DirectoryFor(_settings.AutoSaveDirectory)}\n\n" +
                        "Clear them now?"))
                {
                    int cleared = await Task.Run(() => TranscriptAutoSaver.ClearDirectory(_settings.AutoSaveDirectory)
                        + AudioAutoSave.ClearDirectory(_settings.AutoSaveDirectory));
                    _log.Info($"Cleared {cleared} autosave file(s) at startup.");
                }
            }
            catch (Exception ex)
            {
                _log.Warning("Autosave cache check failed: " + ex.Message);
            }
        }

        private static string FormatBytes(long bytes)
        {
            const long gib = 1L << 30;
            const long mib = 1L << 20;
            return bytes >= gib
                ? $"{bytes / (double)gib:F1} GiB"
                : $"{bytes / (double)mib:F1} MiB";
        }

        private void OnCaptureError(object? sender, string message)
        {
            // Non-blocking and shutdown-safe.
            if (Dispatcher.HasShutdownStarted)
                return;
            Dispatcher.InvokeAsync(() =>
                _tray.ShowBalloon(message, WinForms.ToolTipIcon.Warning, "Caption Scribe - capture error"));
        }

        private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            _log?.Error("Unhandled UI exception.", e.Exception);
            e.Handled = true;
            try { _controller?.Stop(); } catch { /* shutdown path */ }
            if (!Dispatcher.HasShutdownStarted)
                _tray?.ShowBalloon("An unexpected error occurred; capture was paused and it was written to the log.",
                    WinForms.ToolTipIcon.Warning);
        }

        private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            // Last chance to record a fatal error (the process is usually terminating here).
            _log?.Error($"Unhandled exception (terminating={e.IsTerminating}).", e.ExceptionObject as Exception);
        }

        private void OnExit(object sender, ExitEventArgs e)
        {
            _log?.Info("CaptionScribe exiting.");
            ReleaseStartupHandles();
        }

        private void OnMainWindowStateChanged(object? sender, EventArgs e)
        {
            // Restoring from the taskbar (not only via the tray) must also clear the capture region.
            if (_mainWindow.WindowState == WindowState.Normal)
                KeepMainWindowClearOfRegion();
        }

        // OS shutdown/logoff must never be blocked; exit gracefully so autosave is flushed.
        private void OnSessionEnding(object sender, SessionEndingCancelEventArgs e)
        {
            _log?.Info($"Session ending ({e.ReasonSessionEnding}); exiting without prompt.");
            _systemShutdown = true;
            ExitApp();
        }

        private async void OnStartup(object sender, StartupEventArgs e)
        {
            bool launchedAtStartup = HasStartupArgument(e.Args);

            _singleInstance = new SingleInstanceHost();
            if (!_singleInstance.TryClaim(notifyExisting: !launchedAtStartup))
            {
                Shutdown();
                return;
            }

            bool ready = false;
            try
            {
                _log = new FileLog(DebugLoggingEnabled);
                _log.Info(launchedAtStartup ? "CaptionScribe starting (startup)." : "CaptionScribe starting.");

                WireGlobalExceptionHandlers();

                _settingsService = new SettingsService(_log);
                _settings = _settingsService.Load();
                if (_settings.EnableDebugLogging)
                    _log.Debug("Debug logging is enabled.");

                _participants = new ParticipantCollector();
                _controller = new CaptureController(_settings, _log, _participants);
                _controller.CaptureError += OnCaptureError;

                _dialogs = new WpfDialogService(new StartupLaunchService(_log), _log);
                _regionService = new RegionService();
                _viewModel = new MainViewModel(_controller, _settings, _settingsService, _dialogs, _regionService, this, new TextFileWriter(), _participants);
                _viewModel.ExitRequested += (_, _) => ExitApp();
                _viewModel.PropertyChanged += OnViewModelPropertyChanged;

                _mainWindow = new MainWindow { DataContext = _viewModel };
                _mainWindow.StateChanged += OnMainWindowStateChanged;
                _dialogs.Owner = _mainWindow;

                _tray = new TrayIcon(
                    onOpen: ShowMainWindow,
                    onNewScribe: () => RunTray(_viewModel.NewScribeCommand),
                    onPlay: () => RunTray(_viewModel.PlayCommand),
                    onPause: () => RunTray(_viewModel.PauseCommand),
                    onStop: () => RunTray(_viewModel.StopCommand),
                    onShowRegion: () => RunTray(_viewModel.HighlightCommand),
                    onSetRegion: () => RunTray(_viewModel.SelectRegionCommand),
                    onToggleAlwaysOnTop: _viewModel.ToggleAlwaysOnTop,
                    onSettings: () => RunTray(_viewModel.SettingsCommand),
                    onExit: () => RunTray(_viewModel.ExitCommand));
                _tray.SetActive(_viewModel.IsCapturing);
                _tray.SetAlwaysOnTop(_viewModel.AlwaysOnTop);

                _singleInstance.Listen(ShowMainWindow, Dispatcher);

                if (!launchedAtStartup)
                    _mainWindow.Show();

                WarnIfOcrUnavailable(showBalloon: !launchedAtStartup);

                _viewModel.SetLifecycleBusy(true, "Checking autosaves…");
                await ManageAutoSaveCacheOnStartup(_dialogs, prompt: !launchedAtStartup);
                if (!Dispatcher.HasShutdownStarted && _shutdownTask == null)
                    _viewModel.SetLifecycleBusy(false);
                ready = true;
            }
            finally
            {
                if (!ready)
                    ReleaseStartupHandles();
            }
        }

        private void ReleaseStartupHandles()
        {
            if (Interlocked.Exchange(ref _handlesReleased, 1) != 0)
                return;
            _singleInstance?.Dispose();
            _singleInstance = null;
            _regionService?.Dispose();
            if (_controller != null && _shutdownTask == null)
                _ = BeginControllerShutdown();
            _tray?.Dispose();
        }

        private static void RunTray(ICommand command)
        {
            if (command.CanExecute(null))
                command.Execute(null);
        }

        private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            _log?.Error("Unobserved task exception.", e.Exception);
            e.SetObserved();
        }

        private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(MainViewModel.IsCapturing) or nameof(MainViewModel.IsActive))
                _tray.SetActive(_viewModel.IsCapturing);
            else if (e.PropertyName is nameof(MainViewModel.IsBusy))
                _tray.SetBusy(_viewModel.IsBusy);
            else if (e.PropertyName is nameof(MainViewModel.AlwaysOnTop))
            {
                _tray.SetAlwaysOnTop(_viewModel.AlwaysOnTop);
                if (_viewModel.AlwaysOnTop && _mainWindow.IsVisible)
                    KeepMainWindowClearOfRegion();
            }
        }

        private static bool Overlaps(Win32.RECT a, Win32.RECT b)
            => a.Left < b.Right && a.Right > b.Left && a.Top < b.Bottom && a.Bottom > b.Top;

        private void ShowMainWindow()
        {
            if (Dispatcher.HasShutdownStarted)
                return;
            _mainWindow.Show();
            if (_mainWindow.WindowState == WindowState.Minimized)
                _mainWindow.WindowState = WindowState.Normal;
            _mainWindow.Activate();
            KeepMainWindowClearOfRegion();
        }

        // Nearest working-area corner (on the region's monitor) at which the window clears the region.
        private static bool TryFindClearCorner(Win32.RECT win, Win32.RECT region, out int x, out int y)
        {
            var work = WinForms.Screen.FromRectangle(
                System.Drawing.Rectangle.FromLTRB(region.Left, region.Top, region.Right, region.Bottom)).WorkingArea;
            int w = win.Width, h = win.Height;
            (int X, int Y)[] corners =
            {
                (work.Left, work.Top),
                (work.Right - w, work.Top),
                (work.Left, work.Bottom - h),
                (work.Right - w, work.Bottom - h),
            };

            x = win.Left;
            y = win.Top;
            long best = long.MaxValue;
            bool found = false;
            foreach (var (cx, cy) in corners)
            {
                var candidate = new Win32.RECT { Left = cx, Top = cy, Right = cx + w, Bottom = cy + h };
                if (Overlaps(candidate, region))
                    continue;
                long dist = (long)(cx - win.Left) * (cx - win.Left) + (long)(cy - win.Top) * (cy - win.Top);
                if (dist < best) { best = dist; x = cx; y = cy; found = true; }
            }
            return found;
        }

        private void WarnIfOcrUnavailable(bool showBalloon)
        {
            if (_controller.OcrAvailable)
                return;
            _log.Warning("No Windows OCR language pack found.");
            if (!showBalloon)
                return;
            _tray.ShowBalloon(
                "No Windows OCR language pack was found. Add one under Settings > Time & language > Language & region.",
                WinForms.ToolTipIcon.Warning);
        }

        // Log everything and keep the app alive where we safely can (handlers are defined below).
        private void WireGlobalExceptionHandlers()
        {
            DispatcherUnhandledException += OnDispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
            TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        }
    }
}
