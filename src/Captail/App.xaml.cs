using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Captail.Interop;
using H.NotifyIcon;

namespace Captail;

public partial class App : Application
{
    private const string CaptureRecoveryParentArgument =
        "--capture-recovery-parent=";
    private static readonly TimeSpan PipelineRecoveryShutdownTimeout =
        TimeSpan.FromSeconds(8);
    private static readonly TimeSpan RecoveryRestartLoopWindow =
        TimeSpan.FromMinutes(1);
    private readonly DateTime _applicationStartedUtc = DateTime.UtcNow;
    private Config? _config;
    private ObsReplayEngine? _obs;
    private HotkeyManager? _hotkeys;
    private string _boundHotkey = "";
    private string _boundToggleHotkey = "";
    private QuickPanelWindow? _quickPanel;
    private TaskbarIcon? _tray;
    private bool? _trayActiveState;
    private MenuItem? _saveMenuItem;
    private MenuItem? _toggleMenuItem;
    private MenuItem? _openFolderMenuItem;
    private MenuItem? _settingsMenuItem;
    private MenuItem? _exitMenuItem;
    private SettingsWindow? _settingsWindow;
    private bool _uiOnly;
    private Mutex? _singleInstanceMutex;
    private CancellationTokenSource? _activationServerCts;
    private string _activationPipeName = "";
    private string? _pendingUiError;
    private CaptureMonitor? _captureMonitor;
    private int _availableReplaySeconds;
    private int _uiStateUpdatePending;
    private int _captureRecoveryRestartRequested;
    private DisplayHdrMonitor? _displayHdrMonitor;
    private readonly CancellationTokenSource _displayHdrMonitorStop = new();
    private int _displayHdrApplyInProgress;
    private DateTime _pipelineStartedUtc;
    private DateTime _nextRecoveryUtc;
    private int _recoveryFailures;
    private int _recoveryInProgress;
    private int _captureStateRefreshInProgress;
    private string _pendingReplayOffGame = "";
    private int _pendingReplayOffGameSamples;
    private readonly HashSet<string> _warnedReplayOffGames =
        new(StringComparer.OrdinalIgnoreCase);
    private OverlayNotificationWindow? _overlayNotification;
    private OverlayNotificationWindow? _gameCandidateNotification;
    private ReplayStatusIndicatorWindow? _recordingIndicator;
    private readonly UpdateService _updateService = new();
    private DispatcherTimer? _updateShutdownTimer;
    private int _saving;
    private int _takingScreenshot;
    private EncoderCapabilities? _capabilities;
    private readonly SemaphoreSlim _pipelineGate = new(1, 1);
    private readonly SingleThreadTaskScheduler _obsTaskScheduler =
        new("Captail OBS");
    private ProcessAudioMonitor? _processAudioMonitor;
    private AdvancedProcessAudioAvailability _processAudioAvailability =
        AdvancedProcessAudioAvailability.SourceUnavailable;
    private volatile bool _replayRunning;
    private string? _captureDescription;
    private int _exiting;
    private bool _shutdownExistingSucceeded = true;
    private bool _startedAfterCaptureRecovery;
    private StorePackageLifecycle? _storePackageLifecycle;
    private bool _borderlessCaptureAccessPrepared;
    private bool _windowsGraphicsCaptureReady = true;
#if DEBUG
    private bool _qaUpdateAvailable;
    private Task? _qaRecoveryShutdownOverride;
    private string? _qaGpuRecoveryToken;
    private bool _qaFailReplaySaveCompletion;
    private const string QaReplaySaveFailure = "Injected replay save completion failure.";
#endif

    private bool IsReplayRunning => _replayRunning;
    internal AdvancedProcessAudioAvailability ProcessAudioAvailability =>
        _processAudioAvailability;

    protected override async void OnStartup(StartupEventArgs e)
    {
        AppDiagnostics.Install(this);
        base.OnStartup(e);
        ConfigureShellIdentity();

        try
        {
            _uiOnly = e.Args.Contains("--ui-only", StringComparer.OrdinalIgnoreCase);
            int? captureRecoveryParent = ParseCaptureRecoveryParent(e.Args);
            if (captureRecoveryParent.HasValue)
            {
                _startedAfterCaptureRecovery = true;
                await WaitForCaptureRecoveryParentAsync(
                    captureRecoveryParent.Value);
                Log.Write(
                    "Capture recovery process continuing after parent exit: " +
                    captureRecoveryParent.Value);
            }
            _processAudioAvailability =
                ObsReplayEngine.DetectProcessAudioAvailability(
                    Environment.OSVersion.Version,
                    File.Exists(Path.Combine(
                        AppContext.BaseDirectory,
                        "obs-plugins",
                        "64bit",
                        "captail-process-audio.dll")));
#if DEBUG
            bool faultTest = e.Args.Contains(
                "--qa-fault-recovery",
                StringComparer.OrdinalIgnoreCase);
            string? gpuRecoveryParentToken = e.Args
                .FirstOrDefault(argument => argument.StartsWith(
                    "--qa-gpu-recovery-parent=",
                    StringComparison.OrdinalIgnoreCase))
                ?["--qa-gpu-recovery-parent=".Length..];
            string? gpuRecoveryChildToken = e.Args
                .FirstOrDefault(argument => argument.StartsWith(
                    "--qa-gpu-recovery-child=",
                    StringComparison.OrdinalIgnoreCase))
                ?["--qa-gpu-recovery-child=".Length..];
            bool gpuRecoveryTest =
                !string.IsNullOrWhiteSpace(gpuRecoveryParentToken) ||
                !string.IsNullOrWhiteSpace(gpuRecoveryChildToken);
            bool codecTest = e.Args.Contains(
                "--qa-codecs",
                StringComparer.OrdinalIgnoreCase);
            bool capabilityModelTest = e.Args.Contains(
                "--qa-capability-model",
                StringComparer.OrdinalIgnoreCase);
            bool gameCaptureTest = e.Args.Any(
                argument => argument.StartsWith(
                    "--qa-game-capture=",
                    StringComparison.OrdinalIgnoreCase));
            bool gameCaptureIdleTest = e.Args.Contains(
                "--qa-game-capture-idle",
                StringComparer.OrdinalIgnoreCase);
            bool replaySegmentsTest = e.Args.Contains(
                "--qa-replay-segments",
                StringComparer.OrdinalIgnoreCase) || e.Args.Contains(
                "--qa-disk-replay-segments", StringComparer.OrdinalIgnoreCase);
            bool fileRetryTest = e.Args.Contains(
                "--qa-file-retry",
                StringComparer.OrdinalIgnoreCase);
            bool automaticCapturePolicyTest = e.Args.Contains(
                "--qa-auto-capture-policy",
                StringComparer.OrdinalIgnoreCase);
            bool replayRoutingTest = e.Args.Contains(
                "--qa-replay-routing",
                StringComparer.OrdinalIgnoreCase);
            bool localizationTest = e.Args.Contains(
                "--qa-localization",
                StringComparer.OrdinalIgnoreCase);
            bool updateCheckTest = e.Args.Contains(
                "--qa-update-check",
                StringComparer.OrdinalIgnoreCase);
            bool recordingIndicatorTest = e.Args.Contains(
                "--qa-recording-indicator",
                StringComparer.OrdinalIgnoreCase);
            string? recordingIndicatorTestPosition = e.Args
                .FirstOrDefault(argument => argument.StartsWith(
                    "--qa-recording-indicator-position=",
                    StringComparison.OrdinalIgnoreCase))
                ?["--qa-recording-indicator-position=".Length..];
            bool recordingIndicatorProtectedTest = e.Args.Contains(
                "--qa-recording-indicator-protected",
                StringComparer.OrdinalIgnoreCase);
            bool recordingIndicatorGameTest = e.Args.Contains(
                "--qa-recording-indicator-game",
                StringComparer.OrdinalIgnoreCase);
            bool audioRoutingUiTest = e.Args.Contains(
                "--qa-audio-routing-ui",
                StringComparer.OrdinalIgnoreCase);
            bool replayToggleTest = e.Args.Contains(
                "--qa-replay-toggle",
                StringComparer.OrdinalIgnoreCase);
            bool recordingOutputTest = e.Args.Contains(
                "--qa-recording-output",
                StringComparer.OrdinalIgnoreCase);
            bool fullscreenInputOverlayTest = e.Args.Contains(
                "--qa-fullscreen-input-overlay",
                StringComparer.OrdinalIgnoreCase);
            string? clipEditorTestPath = e.Args
                .FirstOrDefault(argument => argument.StartsWith(
                    "--qa-clip-editor=",
                    StringComparison.OrdinalIgnoreCase))
                ?["--qa-clip-editor=".Length..];
            bool clipEditorTest = !string.IsNullOrWhiteSpace(clipEditorTestPath);
            string? replayPlayerTestPath = e.Args
                .FirstOrDefault(argument => argument.StartsWith(
                    "--qa-replay-player=",
                    StringComparison.OrdinalIgnoreCase))
                ?["--qa-replay-player=".Length..];
            bool replayPlayerTest =
                !string.IsNullOrWhiteSpace(replayPlayerTestPath);
            string? replayNavigationTestPath = e.Args
                .FirstOrDefault(argument => argument.StartsWith(
                    "--qa-replay-navigation=",
                    StringComparison.OrdinalIgnoreCase))
                ?["--qa-replay-navigation=".Length..];
            bool replayNavigationTest =
                !string.IsNullOrWhiteSpace(replayNavigationTestPath);
            string? responsivePlayerTestPath = e.Args
                .FirstOrDefault(argument => argument.StartsWith(
                    "--qa-responsive-player=",
                    StringComparison.OrdinalIgnoreCase))
                ?["--qa-responsive-player=".Length..];
            bool responsivePlayerTest =
                !string.IsNullOrWhiteSpace(responsivePlayerTestPath);
            string? audioMixTestPath = e.Args
                .FirstOrDefault(argument => argument.StartsWith(
                    "--qa-audio-mix=",
                    StringComparison.OrdinalIgnoreCase))
                ?["--qa-audio-mix=".Length..];
            bool audioMixTest = !string.IsNullOrWhiteSpace(audioMixTestPath);
            string? previewGeometryTestPath = e.Args
                .FirstOrDefault(argument => argument.StartsWith(
                    "--qa-preview-geometry=",
                    StringComparison.OrdinalIgnoreCase))
                ?["--qa-preview-geometry=".Length..];
            bool previewGeometryTest =
                !string.IsNullOrWhiteSpace(previewGeometryTestPath);
            string? trimOverwriteTestPath = e.Args
                .FirstOrDefault(argument => argument.StartsWith(
                    "--qa-trim-overwrite=",
                    StringComparison.OrdinalIgnoreCase))
                ?["--qa-trim-overwrite=".Length..];
            bool trimOverwriteTest =
                !string.IsNullOrWhiteSpace(trimOverwriteTestPath);
            _qaUpdateAvailable = e.Args.Contains(
                "--qa-update-available",
                StringComparer.OrdinalIgnoreCase);
#else
            const bool faultTest = false;
            const bool gpuRecoveryTest = false;
            const bool codecTest = false;
            const bool capabilityModelTest = false;
            const bool gameCaptureTest = false;
            const bool gameCaptureIdleTest = false;
            const bool replaySegmentsTest = false;
            const bool fileRetryTest = false;
            const bool automaticCapturePolicyTest = false;
            const bool replayRoutingTest = false;
            const bool localizationTest = false;
            const bool updateCheckTest = false;
            const bool clipEditorTest = false;
            const bool replayPlayerTest = false;
            const bool replayNavigationTest = false;
            const bool responsivePlayerTest = false;
            const bool audioMixTest = false;
            const bool previewGeometryTest = false;
            const bool trimOverwriteTest = false;
            const bool audioRoutingUiTest = false;
            const bool replayToggleTest = false;
            const bool recordingOutputTest = false;
            const bool fullscreenInputOverlayTest = false;
#endif
            bool backgroundLaunch = e.Args.Contains(
                    "--background",
                    StringComparer.OrdinalIgnoreCase) ||
                AppDistribution.IsStartupTaskActivation();
            bool shutdownExisting = e.Args.Contains(
                "--shutdown-existing",
                StringComparer.OrdinalIgnoreCase);
            if (!AcquireSingleInstance(
                    backgroundLaunch,
                    shutdownExisting,
                    _uiOnly || faultTest || gpuRecoveryTest || codecTest ||
                    capabilityModelTest ||
                    gameCaptureTest || gameCaptureIdleTest ||
                    replaySegmentsTest || updateCheckTest ||
                    clipEditorTest || replayPlayerTest || replayNavigationTest ||
                    responsivePlayerTest ||
                    audioMixTest || previewGeometryTest ||
                    fileRetryTest || trimOverwriteTest ||
                     automaticCapturePolicyTest || replayRoutingTest ||
                     localizationTest || audioRoutingUiTest || replayToggleTest ||
                     recordingOutputTest || fullscreenInputOverlayTest))
            {
                Shutdown();
                return;
            }
            if (shutdownExisting)
            {
                Shutdown(_shutdownExistingSucceeded ? 0 : 12);
                return;
            }

            AppDataPaths.PrepareStoreData();
            AppDiagnostics.Start(e.Args);
            _storePackageLifecycle = StorePackageLifecycle.Start(
                OnStorePackageStopping);
            _config = Config.Load();
            AppDiagnostics.SetOutputDirectory(_config.OutputDirectory);
            Log.Event(DiagnosticLevel.Info, "Settings", "configuration.loaded", AppDiagnostics.Configuration(_config));
            Localization.SetLanguage(_config.Language);
            ApplyAccent(_config.AccentColor);
            Localization.Changed += OnLanguageChanged;
#if !DEBUG
            if (!_uiOnly && Autostart.HasEntry())
            {
                try
                {
                    await Autostart.SetEnabledAsync(true);
                }
                catch (Exception exception)
                {
                    Log.Write(
                        $"Autostart migration failed: {exception.Message}");
                }
            }
#endif
#if DEBUG
            if (!string.IsNullOrWhiteSpace(gpuRecoveryParentToken))
            {
                RunGpuRecoveryParentTest(gpuRecoveryParentToken);
                return;
            }
            if (!string.IsNullOrWhiteSpace(gpuRecoveryChildToken))
            {
                RunGpuRecoveryChildTest(gpuRecoveryChildToken);
                return;
            }
            if (faultTest)
            {
                RunFaultRecoveryTest();
                return;
            }
            if (codecTest)
            {
                RunCodecTest(e.Args);
                return;
            }
            if (capabilityModelTest)
            {
                RunCapabilityModelTest();
                return;
            }
            if (gameCaptureTest)
            {
                RunGameCaptureTest(e.Args);
                return;
            }
            if (gameCaptureIdleTest)
            {
                RunGameCaptureIdleTest();
                return;
            }
            if (replaySegmentsTest)
            {
                RunReplaySegmentsTest(
                    e.Args.Contains("--qa-disk-replay-segments", StringComparer.OrdinalIgnoreCase),
                    e.Args.Contains("--qa-failed-save", StringComparer.OrdinalIgnoreCase));
                return;
            }
            if (fileRetryTest)
            {
                await RunFileRetryTestAsync();
                return;
            }
            if (automaticCapturePolicyTest)
            {
                RunAutomaticCapturePolicyTest();
                return;
            }
            if (replayRoutingTest)
            {
                RunReplayRoutingTest();
                return;
            }
            if (localizationTest)
            {
                RunLocalizationTest();
                return;
            }
            if (updateCheckTest)
            {
                await _updateService.CheckAsync(
                    force: true,
                    CancellationToken.None);
                Shutdown(0);
                return;
            }
            if (clipEditorTest)
            {
                await RunClipEditorTestAsync(clipEditorTestPath!);
                return;
            }
            if (replayPlayerTest)
            {
                await RunClipEditorTestAsync(
                    replayPlayerTestPath!,
                    ClipWindowMode.Preview);
                return;
            }
            if (audioMixTest)
            {
                await RunAudioMixTestAsync(audioMixTestPath!);
                return;
            }
            if (previewGeometryTest)
            {
                await RunPreviewGeometryTestAsync(previewGeometryTestPath!);
                return;
            }
            if (trimOverwriteTest)
            {
                await RunTrimOverwriteTestAsync(trimOverwriteTestPath!);
                return;
            }
            if (replayNavigationTest)
            {
                await RunReplayNavigationTestAsync(replayNavigationTestPath!);
                return;
            }
            if (responsivePlayerTest)
            {
                await RunResponsivePlayerTestAsync(responsivePlayerTestPath!);
                return;
            }
            if (replayToggleTest)
            {
                await RunReplayToggleTestAsync();
                return;
            }
            if (recordingOutputTest)
            {
                await RunRecordingOutputTestAsync();
                return;
            }
            if (fullscreenInputOverlayTest)
            {
                RunFullscreenInputOverlayTest();
                return;
            }
#endif
            if (_uiOnly)
            {
                StartActivationServer();
                OpenSettings();
#if DEBUG
                if (e.Args.Contains("--qa-recovery", StringComparer.OrdinalIgnoreCase))
                {
                    _config.ReplayEnabled = true;
                    _settingsWindow?.UpdateRecoveryState(
                        Localization.Format("L.Notify.RetryIn", 5));
                    _settingsWindow?.ShowError(
                        Localization.Text("L.Notify.RecoveryFailedTitle"),
                        Localization.Format("L.Notify.DriverUnavailable", 5));
                }
                if (e.Args.Contains("--qa-overlay", StringComparer.OrdinalIgnoreCase))
                {
                    _ = Dispatcher.BeginInvoke(
                        DispatcherPriority.ApplicationIdle,
                        () => ShowOverlayNotification(
                            "✓",
                            Localization.Text("L.Notify.RecoveredTitle"),
                            Localization.Text("L.Notify.RecoveredDetail"),
                            OverlayTone.Success,
                            60_000));
                }
                if (e.Args.Contains("--qa-quick-panel", StringComparer.OrdinalIgnoreCase) ||
                    e.Args.Contains("--qa-quick-panel-left", StringComparer.OrdinalIgnoreCase))
                    _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,
                        () =>
                        {
                            try
                            {
                                if (e.Args.Contains("--qa-quick-panel-left",
                                    StringComparer.OrdinalIgnoreCase))
                                    _config!.QuickPanelSide = "left";
                                ToggleQuickPanel();
                                Log.Write($"QUICK_PANEL_QA shown={_quickPanel?.IsVisible}");
                            }
                            catch (Exception exception)
                            {
                                Log.Write($"QUICK_PANEL_QA FAIL: {exception}");
                            }
                            Log.Flush();
                        });
                if (recordingIndicatorTest)
                {
                    _recordingIndicator = new ReplayStatusIndicatorWindow
                    {
                        AllowCaptureForQa = !recordingIndicatorProtectedTest,
                    };
                    _recordingIndicator.SetPlacement(
                        recordingIndicatorTestPosition ?? "top-right",
                        _config.RecordingIndicatorOnSecondMonitor);
                    _recordingIndicator.SetGameDetected(recordingIndicatorGameTest);
                    _recordingIndicator.SetState(ReplayIndicatorState.Active);
                }
                if (audioRoutingUiTest)
                {
                    _ = Dispatcher.BeginInvoke(
                        DispatcherPriority.ApplicationIdle,
                        () => _settingsWindow?.OpenAudioRoutingForQa());
                }
#endif
                return;
            }

            GameDetectionService.Shared.Start();
            _displayHdrMonitor = new DisplayHdrMonitor();
            _displayHdrMonitor.Changed += OnDisplayHdrChanged;
            try { await _displayHdrMonitor.StartAsync().WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (TimeoutException)
            {
                Log.Event(DiagnosticLevel.Warning, "Capture", "display.hdr.initial-query-pending");
            }
            CreateTrayIcon();
            BindHotkeyAtStartup();
            StartCaptureMonitor();
            StartActivationServer();
            if (!backgroundLaunch)
                OpenSettings();

            await PrepareCapturePermissionsAtStartupAsync(backgroundLaunch);

            if (_config.ReplayEnabled &&
                await TryStartPipelineAsync(showError: true))
            {
                ShowOverlayNotification(
                    _startedAfterCaptureRecovery ? "✓" : "●",
                    Localization.Text(
                        _startedAfterCaptureRecovery
                            ? "L.Notify.RecoveredTitle"
                            : "L.Notify.ReadyTitle"),
                    _startedAfterCaptureRecovery
                        ? Localization.Text("L.Notify.RecoveredDetail")
                        : Localization.Format(
                            "L.Status.BufferLast",
                            FormatDuration(_config.BufferSeconds)),
                    OverlayTone.Success);
                if (_startedAfterCaptureRecovery)
                    Log.Write("Capture recovery restart completed successfully.");
            }
        }
        catch (Exception exception)
        {
            Log.Event(DiagnosticLevel.Fatal, "Runtime", "session.start-failed", exception: exception);
            MessageBox.Show(
                Localization.Format("L.App.StartError", exception.Message),
                Localization.Text("L.Brand"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

#if DEBUG
    private void RunFullscreenInputOverlayTest()
    {
        Window? fullscreen = null;
        try
        {
            bool hotkeysPassed =
                HotkeyManager.RunExtendedFunctionKeyQa(out string hotkeyDetails);
            _recordingIndicator = new ReplayStatusIndicatorWindow
            {
                AllowCaptureForQa = true,
            };
            _recordingIndicator.SetGameDetected(true);
            _recordingIndicator.SetState(ReplayIndicatorState.Active);
            fullscreen = new Window
            {
                Left = SystemParameters.VirtualScreenLeft,
                Top = SystemParameters.VirtualScreenTop,
                Width = SystemParameters.PrimaryScreenWidth,
                Height = SystemParameters.PrimaryScreenHeight,
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                ShowActivated = false,
                ShowInTaskbar = false,
                Topmost = true,
                Background = System.Windows.Media.Brushes.Black,
            };
            fullscreen.Show();
            nint fullscreenHwnd = new WindowInteropHelper(fullscreen).Handle;

            bool indicatorPassed = _recordingIndicator.RunFullscreenIndicatorQa(
                fullscreenHwnd,
                out string indicatorDetails);

            _overlayNotification = new OverlayNotificationWindow();
            bool overlayPassed = _overlayNotification.RunFullscreenOverlayQa(
                fullscreenHwnd,
                out string overlayDetails);
            bool passed = hotkeysPassed && indicatorPassed && overlayPassed;
            Log.Write(
                $"FULLSCREEN_INPUT_OVERLAY_TEST {(passed ? "PASS" : "FAIL")}: " +
                $"hotkeys=[{hotkeyDetails}], indicator=[{indicatorDetails}], " +
                $"overlay=[{overlayDetails}]");
            _overlayNotification.ClosePermanently();
            _overlayNotification = null;
            _recordingIndicator.ClosePermanently();
            _recordingIndicator = null;
            fullscreen.Close();
            Shutdown(passed ? 0 : 28);
        }
        catch (Exception exception)
        {
            Log.Write($"FULLSCREEN_INPUT_OVERLAY_TEST FAIL: {exception}");
            _overlayNotification?.ClosePermanently();
            _overlayNotification = null;
            _recordingIndicator?.ClosePermanently();
            _recordingIndicator = null;
            fullscreen?.Close();
            Shutdown(28);
        }
    }

    private static void RunLocalizationTest()
    {
        var cases = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["uk-UA"] = "uk",
            ["es-MX"] = "es",
            ["pt-PT"] = "pt",
            ["zh-CN"] = "zh",
            ["ja-JP"] = "ja",
            ["ko-KR"] = "ko",
            ["pl-PL"] = "pl",
            ["bg-BG"] = "bg",
            ["bg_BG"] = "bg",
            ["tr-TR"] = "en",
            [""] = "en",
        };
        string[] failures = cases
            .Where(item => !string.Equals(
                Localization.DetectSystemLanguage(item.Key),
                item.Value,
                StringComparison.Ordinal))
            .Select(item =>
                $"{item.Key}->{Localization.DetectSystemLanguage(item.Key)} " +
                $"(expected {item.Value})")
            .ToArray();
        bool cultureNormalizationPassed =
            Localization.NormalizeLanguage("fr-CA") == "fr" &&
            Localization.NormalizeLanguage("de-DE") == "de" &&
            Localization.NormalizeLanguage("bg-BG") == "bg" &&
            Localization.NormalizeLanguage("unsupported") == "en";
        bool firstRunDetectionPassed =
            Localization.ResolveInitialLanguage(null, "uk-UA") == "uk" &&
            Localization.ResolveInitialLanguage("", "es-MX") == "es" &&
            Localization.ResolveInitialLanguage(null, "bg-BG") == "bg" &&
            Localization.ResolveInitialLanguage("ru", "uk-UA") == "ru" &&
            Localization.ResolveInitialLanguage(null, "tr-TR") == "en";
        string originalLanguage = Localization.Language;
        var dictionaryFailures = new List<string>();
        foreach (LanguageDefinition language in Localization.SupportedLanguages)
        {
            Localization.SetLanguage(language.Code);
            if (!string.Equals(
                    Localization.Text("L.LanguageCode"),
                    language.ShortCode,
                    StringComparison.Ordinal) ||
                Localization.Text("L.Brand") != "Captail")
            {
                dictionaryFailures.Add(language.Code);
            }
        }
        Localization.SetLanguage(originalLanguage);
        bool passed = failures.Length == 0 && cultureNormalizationPassed &&
                      firstRunDetectionPassed && dictionaryFailures.Count == 0;
        Log.Write(
            $"LOCALIZATION_TEST {(passed ? "PASS" : "FAIL")}: " +
            $"failures={string.Join(',', failures)}, " +
            $"cultureNormalizationPassed={cultureNormalizationPassed}, " +
            $"firstRunDetectionPassed={firstRunDetectionPassed}, " +
            $"dictionaryFailures={string.Join(',', dictionaryFailures)}");
        Current.Shutdown(passed ? 0 : 25);
    }

    private void RunAutomaticCapturePolicyTest()
    {
        string[] rejected =
        [
            "Telegram.exe", @"C:\Apps\Telegram.exe", "Discord.exe", "chrome.exe", "msedge.exe",
            "firefox.exe", "explorer.exe", "dwm.exe", "Spotify.exe",
            "vlc.exe", "mpv.exe", "obs64.exe", "Captail.exe",
            "ApplicationFrameHost.exe", "ShellExperienceHost.exe", "SearchHost.exe",
            "ScreenClippingHost.exe", "SnippingTool.exe",
        ];
        string[] accepted =
        [
            "cs2.exe", @"D:\SteamLibrary\steamapps\common\Counter-Strike Global Offensive\game\bin\win64\cs2.exe",
            "GTA5.exe", "hl2.exe",
            "ExampleGame-Win64-Shipping.exe", "Minecraft.Windows.exe",
        ];
        string[] falsePositives = rejected
            .Where(ObsReplayEngine.IsAutomaticCaptureCandidate)
            .ToArray();
        string[] falseNegatives = accepted
            .Where(executable =>
                !ObsReplayEngine.IsAutomaticCaptureCandidate(executable))
            .ToArray();
        bool altTabRejected = !ObsReplayEngine.ShouldUseAutomaticGameCapture(
            "cs2.exe",
            "explorer.exe",
            hasVideo: true);
        bool focusedGameAccepted = ObsReplayEngine.ShouldUseAutomaticGameCapture(
            "cs2.exe",
            "CS2.exe",
            hasVideo: true);
        bool missingVideoRejected = !ObsReplayEngine.ShouldUseAutomaticGameCapture(
            "cs2.exe",
            "cs2.exe",
            hasVideo: false);
        bool blockedSteamGameAccepted =
            ObsReplayEngine.ShouldUseAutomaticDesktopFallback(
                "cs2.exe",
                @"D:\SteamLibrary\steamapps\common\Counter-Strike Global Offensive\game\bin\win64\cs2.exe",
                isFullscreen: true);
        bool windowedSteamGameRejected =
            !ObsReplayEngine.ShouldUseAutomaticDesktopFallback(
                "cs2.exe",
                @"D:\SteamLibrary\steamapps\common\Counter-Strike Global Offensive\game\bin\win64\cs2.exe",
                isFullscreen: false);
        bool fullscreenTelegramRejected =
            !ObsReplayEngine.ShouldUseAutomaticDesktopFallback(
                "Telegram.exe",
                @"D:\SteamLibrary\steamapps\common\Telegram\Telegram.exe",
                isFullscreen: true);
        bool unknownFullscreenAppRejected =
            !ObsReplayEngine.ShouldUseAutomaticDesktopFallback(
                "RenderTool.exe",
                @"C:\Tools\RenderTool.exe",
                isFullscreen: true);
        var policyClassifier = new GameClassifier(Path.Combine(Path.GetTempPath(), "CaptailPolicyQa-" + Guid.NewGuid() + ".json"));
        policyClassifier.ReplaceEvidence([new(
            @"D:\SteamLibrary\steamapps\common\Counter-Strike Global Offensive\game\bin\win64\cs2.exe",
            "Counter-Strike 2", "Steam", GameClassification.Game, "QA installation evidence")]);
        bool unknownFullscreenDoesNotWakeDetector = !ObsReplayEngine.ShouldWakeGameCapture(
            new Interop.CaptureInterop.ForegroundAppInfo(
                "ExampleGame.exe",
                @"C:\Games\ExampleGame.exe",
                true), policyClassifier);
        bool windowedSteamGameWakesDetector = ObsReplayEngine.ShouldWakeGameCapture(
            new Interop.CaptureInterop.ForegroundAppInfo(
                "cs2.exe",
                @"D:\SteamLibrary\steamapps\common\Counter-Strike Global Offensive\game\bin\win64\cs2.exe",
                false), policyClassifier);
        bool fullscreenTelegramDoesNotWakeDetector =
            !ObsReplayEngine.ShouldWakeGameCapture(
                new Interop.CaptureInterop.ForegroundAppInfo(
                    "Telegram.exe",
                    @"C:\Apps\Telegram.exe",
                    true), policyClassifier);
        bool passed = falsePositives.Length == 0 &&
                      falseNegatives.Length == 0 &&
                      !ObsReplayEngine.IsAutomaticCaptureCandidate("") &&
                      altTabRejected && focusedGameAccepted &&
                      missingVideoRejected && blockedSteamGameAccepted &&
                      windowedSteamGameRejected &&
                      fullscreenTelegramRejected &&
                      unknownFullscreenAppRejected &&
                      unknownFullscreenDoesNotWakeDetector &&
                      windowedSteamGameWakesDetector &&
                      fullscreenTelegramDoesNotWakeDetector;
        Log.Write(
            $"AUTO_CAPTURE_POLICY_TEST {(passed ? "PASS" : "FAIL")}: " +
            $"falsePositives={string.Join(',', falsePositives)}, " +
            $"falseNegatives={string.Join(',', falseNegatives)}, " +
            $"altTabRejected={altTabRejected}, " +
            $"focusedGameAccepted={focusedGameAccepted}, " +
            $"missingVideoRejected={missingVideoRejected}, " +
            $"blockedSteamGameAccepted={blockedSteamGameAccepted}, " +
            $"windowedSteamGameRejected={windowedSteamGameRejected}, " +
            $"fullscreenTelegramRejected={fullscreenTelegramRejected}, " +
            $"unknownFullscreenAppRejected={unknownFullscreenAppRejected}, " +
            $"unknownFullscreenDoesNotWakeDetector={unknownFullscreenDoesNotWakeDetector}, " +
            $"windowedSteamGameWakesDetector={windowedSteamGameWakesDetector}, " +
            $"fullscreenTelegramDoesNotWakeDetector={fullscreenTelegramDoesNotWakeDetector}");
        Shutdown(passed ? 0 : 22);
    }

    private async Task RunTrimOverwriteTestAsync(string path)
    {
        string fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException("QA replay does not exist.", fullPath);

        string directory = Path.Combine(
            Path.GetTempPath(),
            $"captail_trim_overwrite_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string workingPath = Path.Combine(
            directory,
            "overwrite-source" + Path.GetExtension(fullPath));
        string transcodedPath = Path.Combine(
            directory,
            "transcoded-source" + Path.GetExtension(fullPath));
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        try
        {
            File.Copy(fullPath, workingPath);
            File.Copy(fullPath, transcodedPath);
            var ffmpeg = new FfmpegAdapter();
            TimeSpan originalDuration = await ffmpeg.ReadDurationAsync(workingPath);
            IReadOnlyList<AudioTrackInfo> audioTracks =
                await ffmpeg.ReadAudioTracksAsync(workingPath);
            var file = new FileInfo(workingPath);
            var clip = new ReplayClip(
                workingPath,
                file.Name,
                null,
                file.LastWriteTime,
                file.Length,
                originalDuration,
                null);
            TimeSpan start = TimeSpan.FromMilliseconds(250);
            TimeSpan end = originalDuration - TimeSpan.FromMilliseconds(500);
            if (end <= start)
                throw new InvalidOperationException("QA replay must be longer than one second.");

            var library = new ReplayLibrary(ffmpeg);
            await library.TrimOverwriteAsync(
                directory,
                clip,
                start,
                end,
                audioTracks.Select(track => track.StreamIndex).ToArray());
            TimeSpan trimmedDuration = await ffmpeg.ReadDurationAsync(workingPath);

            var transcodedFile = new FileInfo(transcodedPath);
            var transcodedClip = new ReplayClip(
                transcodedPath,
                transcodedFile.Name,
                null,
                transcodedFile.LastWriteTime,
                transcodedFile.Length,
                originalDuration,
                null);
            var outputSettings = new VideoOutputSettings(
                VideoCodec: "h264",
                AudioCodec: "aac",
                Width: 320,
                Height: 180,
                VideoBitRateKbps: 1_000,
                MergeAudioTracks: true);
            string savedPath = await library.TrimAsync(
                directory,
                transcodedClip,
                start,
                end,
                audioTracks.Select(track => track.StreamIndex).ToArray(),
                outputSettings);
            VideoStreamInfo? savedVideo = await ffmpeg.ReadVideoInfoAsync(savedPath);
            IReadOnlyList<AudioTrackInfo> savedAudio =
                await ffmpeg.ReadAudioTracksAsync(savedPath);

            string exportedPath = Path.Combine(directory, "exported.webm");
            var exportSettings = new VideoOutputSettings(
                VideoCodec: "vp9",
                AudioCodec: "opus",
                Width: 320,
                Height: 180,
                VideoBitRateKbps: 750,
                MergeAudioTracks: false);
            await library.ExportTranscodedAsync(
                directory,
                transcodedClip,
                exportedPath,
                start,
                end,
                audioTracks.Select(track => track.StreamIndex).ToArray(),
                exportSettings);
            VideoStreamInfo? exportedVideo =
                await ffmpeg.ReadVideoInfoAsync(exportedPath);
            IReadOnlyList<AudioTrackInfo> exportedAudio =
                await ffmpeg.ReadAudioTracksAsync(exportedPath);

            await library.TrimOverwriteAsync(
                directory,
                transcodedClip,
                start,
                end,
                audioTracks.Select(track => track.StreamIndex).ToArray(),
                outputSettings);
            VideoStreamInfo? transcodedVideo =
                await ffmpeg.ReadVideoInfoAsync(transcodedPath);
            IReadOnlyList<AudioTrackInfo> transcodedAudio =
                await ffmpeg.ReadAudioTracksAsync(transcodedPath);
            string[] internalFiles = Directory.EnumerateFiles(directory)
                .Where(ReplayLibrary.IsInternalWorkingFile)
                .ToArray();
            bool passed = File.Exists(workingPath) &&
                          new FileInfo(workingPath).Length > 0 &&
                          trimmedDuration < originalDuration &&
                          savedVideo is
                          {
                              Codec: "h264",
                              Width: 320,
                              Height: 180,
                          } &&
                          savedAudio.Count == 1 &&
                          savedAudio[0].Codec == "aac" &&
                          transcodedVideo is
                          {
                              Codec: "h264",
                              Width: 320,
                              Height: 180,
                          } &&
                          transcodedAudio.Count == 1 &&
                          transcodedAudio[0].Codec == "aac" &&
                          exportedVideo is
                          {
                              Codec: "vp9",
                              Width: 320,
                              Height: 180,
                          } &&
                          exportedAudio.Count == audioTracks.Count &&
                          exportedAudio.All(track => track.Codec == "opus") &&
                          internalFiles.Length == 0;
            Log.Write(
                $"TRIM_OVERWRITE_TEST {(passed ? "PASS" : "FAIL")}: " +
                $"duration={originalDuration.TotalSeconds:0.000}->" +
                $"{trimmedDuration.TotalSeconds:0.000}, " +
                $"save={savedVideo?.Codec}/{savedVideo?.Width}x{savedVideo?.Height}/" +
                $"{savedAudio.Count}audio, " +
                $"overwrite={transcodedVideo?.Codec}/" +
                $"{transcodedVideo?.Width}x{transcodedVideo?.Height}/" +
                $"{transcodedAudio.Count}audio, " +
                $"export={exportedVideo?.Codec}/" +
                $"{exportedVideo?.Width}x{exportedVideo?.Height}/" +
                $"{exportedAudio.Count}audio, " +
                $"leftovers={internalFiles.Length}");
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            foreach (bool overwrite in new[] { false, true })
            foreach (bool mergeAudio in new[] { false, true })
            {
                string editorPath = Path.Combine(directory,
                    $"editor-{overwrite}-{mergeAudio}" + Path.GetExtension(fullPath));
                File.Copy(fullPath, editorPath);
                var editorFile = new FileInfo(editorPath);
                var editorClip = new ReplayClip(editorPath, editorFile.Name, null,
                    editorFile.LastWriteTime, editorFile.Length, originalDuration, null);
                int saves = 0;
                var editor = new ClipEditorWindow(library, directory, editorClip,
                    _ => saves++, ClipWindowMode.Preview);
                (bool Passed, string Details) result = (false, "Editor QA did not finish.");
                var completion = new TaskCompletionSource();
                editor.Loaded += async (_, _) =>
                {
                    try
                    {
                        result = await editor.RunSavePersistenceQaAsync(overwrite, mergeAudio);
                    }
                    catch (Exception exception)
                    {
                        result = (false, exception.ToString());
                    }
                    finally
                    {
                        editor.Close();
                        completion.SetResult();
                    }
                };
                editor.ShowDialog();
                await completion.Task;
                bool editorPassed = result.Passed && saves == 2;
                passed &= editorPassed;
                Log.Write($"EDITOR_SAVE_PERSISTENCE_TEST {(editorPassed ? "PASS" : "FAIL")}: " +
                    $"{result.Details}, saves={saves}");
            }
            Shutdown(passed ? 0 : 21);
        }
        catch (Exception exception)
        {
            Log.Write($"TRIM_OVERWRITE_TEST FAIL: {exception}");
            Shutdown(21);
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (Exception exception)
            {
                Log.Write($"Trim overwrite QA cleanup failed: {exception.Message}");
            }
        }
    }

    private async Task RunFileRetryTestAsync()
    {
        string directory = Path.Combine(
            Path.GetTempPath(),
            $"captail_file_retry_{Guid.NewGuid():N}");
        string source = Path.Combine(directory, "clip.tmp");
        string destination = Path.Combine(directory, "clip.mkv");
        Directory.CreateDirectory(directory);
        try
        {
            await File.WriteAllTextAsync(source, "captail");
            using var locked = new ManualResetEventSlim();
            Task locker = Task.Run(() =>
            {
                using FileStream stream = File.Open(
                    source,
                    FileMode.Open,
                    FileAccess.ReadWrite,
                    FileShare.None);
                locked.Set();
                Thread.Sleep(650);
            });
            locked.Wait();

            var watch = Stopwatch.StartNew();
            await FfmpegAdapter.MoveFileWithRetryAsync(source, destination);
            watch.Stop();
            await locker;

            const string legacyWorkingName =
                ".Replay.test.replacement.mkv.deadbeef.tmp.mkv";
            bool filtered = ReplayLibrary.IsInternalWorkingFile(legacyWorkingName);
            bool passed = File.Exists(destination) &&
                          watch.ElapsedMilliseconds >= 500 &&
                          filtered;
            Log.Write(
                $"FILE_RETRY_TEST {(passed ? "PASS" : "FAIL")}: " +
                $"moved={File.Exists(destination)}, " +
                $"elapsed={watch.ElapsedMilliseconds}ms, filtered={filtered}");
            Shutdown(passed ? 0 : 20);
        }
        catch (Exception exception)
        {
            Log.Write($"FILE_RETRY_TEST FAIL: {exception}");
            Shutdown(20);
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (Exception exception)
            {
                Log.Write($"File retry QA cleanup failed: {exception.Message}");
            }
        }
    }

    private async Task RunAudioMixTestAsync(string path)
    {
        string fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException("QA replay does not exist.", fullPath);

        string destination = Path.Combine(
            Path.GetTempPath(),
            $"captail_audio_mix_{Guid.NewGuid():N}{Path.GetExtension(fullPath)}");
        string selectedDestination = Path.Combine(
            Path.GetTempPath(),
            $"captail_audio_selected_{Guid.NewGuid():N}{Path.GetExtension(fullPath)}");
        try
        {
            var ffmpeg = new FfmpegAdapter();
            TimeSpan duration = await ffmpeg.ReadDurationAsync(fullPath);
            IReadOnlyList<AudioTrackInfo> sourceTracks =
                await ffmpeg.ReadAudioTracksAsync(fullPath);
            VideoStreamInfo? sourceVideo = await ffmpeg.ReadVideoInfoAsync(fullPath);
            if (sourceTracks.Count < 2 || sourceVideo is null)
                throw new InvalidOperationException(
                    "QA replay requires video and at least two audio tracks.");

            await ffmpeg.TrimCopyAsync(
                fullPath,
                destination,
                TimeSpan.Zero,
                duration,
                sourceTracks.Select(track => track.StreamIndex).ToArray(),
                mergeAudioTracks: true);

            IReadOnlyList<AudioTrackInfo> mixedTracks =
                await ffmpeg.ReadAudioTracksAsync(destination);
            VideoStreamInfo? mixedVideo = await ffmpeg.ReadVideoInfoAsync(destination);
            AudioTrackInfo selectedSource = sourceTracks[^1];
            await ffmpeg.TrimCopyAsync(
                fullPath,
                selectedDestination,
                TimeSpan.Zero,
                duration,
                [selectedSource.StreamIndex],
                mergeAudioTracks: false);
            IReadOnlyList<AudioTrackInfo> selectedTracks =
                await ffmpeg.ReadAudioTracksAsync(selectedDestination);
            bool passed = mixedTracks.Count == 1 &&
                selectedTracks.Count == 1 &&
                mixedVideo is not null &&
                mixedVideo.Codec.Equals(
                    sourceVideo.Codec,
                    StringComparison.OrdinalIgnoreCase) &&
                mixedVideo.Width == sourceVideo.Width &&
                mixedVideo.Height == sourceVideo.Height;
            Log.Write(
                $"AUDIO_MIX_TEST {(passed ? "PASS" : "FAIL")}: " +
                $"sourceTracks={sourceTracks.Count}, mixedTracks={mixedTracks.Count}, " +
                $"selectedTracks={selectedTracks.Count}, " +
                $"video={sourceVideo.Codec}/{mixedVideo?.Codec} " +
                $"{sourceVideo.Width}x{sourceVideo.Height}/" +
                $"{mixedVideo?.Width}x{mixedVideo?.Height}");
            Shutdown(passed ? 0 : 16);
        }
        catch (Exception exception)
        {
            Log.Write($"AUDIO_MIX_TEST FAIL: {exception}");
            Shutdown(16);
        }
        finally
        {
            try
            {
                if (File.Exists(destination))
                    File.Delete(destination);
                if (File.Exists(selectedDestination))
                    File.Delete(selectedDestination);
            }
            catch (Exception exception)
            {
                Log.Write($"Audio mix QA cleanup failed: {exception.Message}");
            }
        }
    }

    private async Task RunClipEditorTestAsync(
        string path,
        ClipWindowMode mode = ClipWindowMode.Trim)
    {
        string fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException("QA replay does not exist.", fullPath);

        var ffmpeg = new FfmpegAdapter();
        TimeSpan duration = await ffmpeg.ReadDurationAsync(fullPath);
        var file = new FileInfo(fullPath);
        var clip = new ReplayClip(
            fullPath,
            file.Name,
            null,
            file.LastWriteTime,
            file.Length,
            duration,
            null);
        var window = new ClipEditorWindow(
            new ReplayLibrary(ffmpeg),
            file.DirectoryName!,
            clip,
            saved => Log.Write($"CLIP_EDITOR_QA saved={saved}"),
            mode);
        MainWindow = window;
        window.ShowDialog();
        Shutdown(0);
    }

    private async Task RunPreviewGeometryTestAsync(string path)
    {
        string fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException("QA replay does not exist.", fullPath);

        var ffmpeg = new FfmpegAdapter();
        TimeSpan duration = await ffmpeg.ReadDurationAsync(fullPath);
        var file = new FileInfo(fullPath);
        var clip = new ReplayClip(
            fullPath,
            file.Name,
            null,
            file.LastWriteTime,
            file.Length,
            duration,
            null);
        var window = new ClipEditorWindow(
            new ReplayLibrary(ffmpeg),
            file.DirectoryName!,
            clip,
            _ => { });
        MainWindow = window;
        window.Show();
        try
        {
            (bool passed, string details) =
                await window.RunPreviewGeometryQaAsync();
            Log.Write(
                $"PREVIEW_GEOMETRY_TEST {(passed ? "PASS" : "FAIL")}: {details}");
            window.Close();
            Shutdown(passed ? 0 : 15);
        }
        catch (Exception exception)
        {
            Log.Write($"PREVIEW_GEOMETRY_TEST FAIL: {exception}");
            window.Close();
            Shutdown(15);
        }
    }

    private void RunCapabilityModelTest()
    {
        try
        {
            var oldNvidiaIds = new HashSet<string>(
                ["obs_nvenc_h264_tex", "obs_nvenc_hevc_tex"],
                StringComparer.OrdinalIgnoreCase);
            var oldNvidia = new EncoderCapabilities(
                "NVIDIA GeForce GTX 970",
                EncoderCatalog.Available(oldNvidiaIds, "NVIDIA GeForce GTX 970"));

            var amdIds = new HashSet<string>(
                ["h264_texture_amf", "h265_texture_amf", "av1_texture_amf",
                 "obs_qsv11_v2"],
                StringComparer.OrdinalIgnoreCase);
            var amd = new EncoderCapabilities(
                "AMD Radeon RX 7900 XTX",
                EncoderCatalog.Available(amdIds, "AMD Radeon RX 7900 XTX"));

            var intelIds = new HashSet<string>(
                ["obs_qsv11_v2", "obs_qsv11_hevc", "obs_qsv11_av1",
                 "h264_texture_amf"],
                StringComparer.OrdinalIgnoreCase);
            var intel = new EncoderCapabilities(
                "Intel Arc A770",
                EncoderCatalog.Available(intelIds, "Intel Arc A770"));
            var invalidConfig = new Config
            {
                BufferSeconds = -1,
                FrameRate = 999,
                Codec = "unknown",
                SystemAudioVolume = 500,
                Hotkey = "Ctrl+A+B",
            };
            invalidConfig.Normalize();
            Config hotkeyOnlyChange = invalidConfig.Clone();
            hotkeyOnlyChange.Hotkey = "Ctrl+Alt+F8";
            Config pipelineChange = invalidConfig.Clone();
            pipelineChange.FrameRate = 30;
            Config outputFolderChange = invalidConfig.Clone();
            outputFolderChange.OutputDirectory = Path.Combine(
                Path.GetTempPath(),
                "Captail",
                "new-output");
            Config replayOrganizationChange = invalidConfig.Clone();
            replayOrganizationChange.OrganizeReplaysByGame =
                !replayOrganizationChange.OrganizeReplaysByGame;
            long legacyWindowsCaptureMethod =
                ObsReplayEngine.RecommendedMonitorCaptureMethod(
                    new Version(10, 0, 17763));
            long windows10CaptureMethod =
                ObsReplayEngine.RecommendedMonitorCaptureMethod(
                    new Version(10, 0, 19045));
            long windows11CaptureMethod =
                ObsReplayEngine.RecommendedMonitorCaptureMethod(
                    new Version(10, 0, 22621));
            long windows11FallbackCaptureMethod =
                ObsReplayEngine.RecommendedMonitorCaptureMethod(
                    new Version(10, 0, 22621),
                    windowsGraphicsCaptureReady: false);

            bool passed =
                oldNvidia.Supports("h264") &&
                oldNvidia.Supports("hevc") &&
                !oldNvidia.Supports("av1") &&
                oldNvidia.FallbackCodec() == "h264" &&
                amd.Preferred("av1")?.Family == "amf" &&
                amd.Preferred("h264")?.Family == "amf" &&
                intel.Preferred("av1")?.Family == "qsv" &&
                intel.Preferred("h264")?.Family == "qsv" &&
                invalidConfig.BufferSeconds == Config.MinimumBufferSeconds &&
                invalidConfig.FrameRate == 60 &&
                invalidConfig.Codec == "h264" &&
                invalidConfig.SystemAudioVolume == 100 &&
                invalidConfig.Hotkey == "Ctrl+Shift+F10" &&
                ObsReplayEngine.RecommendedNvencBFrames("hevc", true) == 0 &&
                ObsReplayEngine.RecommendedNvencBFrames("h264", true) == 2 &&
                ObsReplayEngine.RecommendedNvencBFrames("h264", false) == 0 &&
                legacyWindowsCaptureMethod == 1 &&
                windows10CaptureMethod == 1 &&
                windows11CaptureMethod == 2 &&
                windows11FallbackCaptureMethod == 1 &&
                invalidConfig.PipelineEquals(hotkeyOnlyChange) &&
                invalidConfig.PipelineEquals(outputFolderChange) &&
                invalidConfig.PipelineEquals(replayOrganizationChange) &&
                !invalidConfig.PipelineEquals(pipelineChange);
            Log.Write(
                $"GPU_CAPABILITY_MODEL_TEST {(passed ? "PASS" : "FAIL")}: " +
                $"oldNvidiaAv1={oldNvidia.Supports("av1")}, " +
                $"amd={amd.Preferred("av1")?.Family}, " +
                $"intel={intel.Preferred("av1")?.Family}, " +
                $"legacyCapture={legacyWindowsCaptureMethod}, " +
                $"win10Capture={windows10CaptureMethod}, " +
                $"win11Capture={windows11CaptureMethod}, " +
                $"win11Fallback={windows11FallbackCaptureMethod}");
            Shutdown(passed ? 0 : 11);
        }
        catch (Exception exception)
        {
            Log.Write($"GPU_CAPABILITY_MODEL_TEST FAIL: {exception}");
            Shutdown(11);
        }
    }

    private async void RunCodecTest(string[] args)
    {
        try
        {
            int frameRate = ParseQaFrameRate(args, "--qa-fps=", 30);
            string resolution = ParseQaResolution(args, "--qa-resolution=");
            int maxSizeMb = ParseQaInt(
                args,
                "--qa-max-size-mb=",
                0,
                0,
                10_000);
            int recordingSeconds = ParseQaInt(
                args,
                "--qa-record-seconds=",
                4,
                1,
                30);
            bool audioTracks = args.Contains(
                "--qa-audio-tracks",
                StringComparer.OrdinalIgnoreCase);
            IReadOnlyList<ProcessAudioRoute> advancedRoutes =
                ParseQaProcessAudioRoutes(args);
            bool advancedAudio = advancedRoutes.Count > 0;
            int advancedMicrophoneTrack = ParseQaInt(
                args,
                "--qa-advanced-mic-track=",
                0,
                0,
                6);
            string audioCodec = args
                .FirstOrDefault(argument => argument.StartsWith(
                    "--qa-audio-codec=",
                    StringComparison.OrdinalIgnoreCase))
                ?["--qa-audio-codec=".Length..]
                .ToLowerInvariant() == "opus"
                ? "opus"
                : "aac";
            string? requested = args
                .FirstOrDefault(argument => argument.StartsWith(
                    "--qa-codec=",
                    StringComparison.OrdinalIgnoreCase))
                ?["--qa-codec=".Length..]
                .ToLowerInvariant();
            string[] codecs = requested is "av1" or "hevc" or "h264"
                ? [requested]
                : ["av1", "hevc", "h264"];
            bool allPassed = true;

            foreach (string codec in codecs)
            {
                string root = Path.Combine(
                    Path.GetTempPath(),
                    "Captail",
                    $"obs_{codec}_{Environment.ProcessId}");
                _config = new Config
                {
                    ReplayEnabled = true,
                    BufferSeconds = 5,
                    MaxReplaySizeMb = maxSizeMb,
                    FrameRate = frameRate,
                    RecordingResolution = resolution,
                    BitrateMbps = 0,
                    Codec = codec,
                    AudioCodec = audioCodec,
                    CaptureSource = "desktop",
                    CaptureSystemAudio = !advancedAudio && audioTracks,
                    SystemAudioVolume = audioTracks ? 37 : 100,
                    CaptureMicrophone = advancedAudio
                        ? advancedMicrophoneTrack > 0
                        : audioTracks,
                    MicrophoneVolume = audioTracks ? 63 : 100,
                    MicrophoneBoostDb = audioTracks ? 12 : 0,
                    SeparateAudioTracks = audioTracks,
                    AudioRoutingMode = advancedAudio ? "advanced" : "simple",
                    ProcessAudioRoutes = advancedRoutes.ToList(),
                    AdvancedMicrophoneTrack = Math.Max(1, advancedMicrophoneTrack),
                    OutputDirectory = root,
                };
                _config.Normalize();
                bool routedAudio = advancedAudio || audioTracks;
                bool started = routedAudio
                    ? await TryStartPipelineAsync(showError: false)
                    : TryStartPipeline(showError: false);
                if (!started ||
                    !string.Equals(_obs?.ActiveCodec, codec, StringComparison.OrdinalIgnoreCase))
                {
                    allPassed = false;
                    Log.Write($"OBS_CODEC_TEST {codec}: start failed");
                    if (routedAudio)
                        await StopPipelineCoreAsync();
                    else
                        StopPipeline();
                    continue;
                }

                await Task.Delay(TimeSpan.FromSeconds(2));
                if (audioTracks && args.Contains(
                    "--qa-microphone-gain", StringComparer.OrdinalIgnoreCase))
                {
                    int framesBefore = await RunOnObsThreadAsync(
                        () => _obs!.EncodedFrameCount);
                    _config.MicrophoneBoostDb = 0;
                    float minimumGain = await RunOnObsThreadAsync(
                        () => _obs!.UpdateMicrophoneGain());
                    _config.MicrophoneBoostDb = 20;
                    float maximumGain = await RunOnObsThreadAsync(
                        () => _obs!.UpdateMicrophoneGain());
                    await Task.Delay(TimeSpan.FromSeconds(1));
                    int framesAfter = await RunOnObsThreadAsync(
                        () => _obs!.EncodedFrameCount);
                    bool outputActive = await RunOnObsThreadAsync(
                        () => _obs!.IsActive);
                    bool gainPassed = Math.Abs(minimumGain - 0.63f) < 0.001f &&
                                      Math.Abs(maximumGain - 6.3f) < 0.001f &&
                                      framesAfter > framesBefore && outputActive;
                    allPassed &= gainPassed;
                    Log.Write($"MICROPHONE_GAIN_TEST {(gainPassed ? "PASS" : "FAIL")}: " +
                        $"gain={minimumGain:0.000}->{maximumGain:0.000}, " +
                        $"frames={framesBefore}->{framesAfter}, active={outputActive}");
                    _config.MicrophoneBoostDb = 12;
                    await RunOnObsThreadAsync(() => _obs!.UpdateMicrophoneGain());
                }
                bool sourceChanged = routedAudio
                    ? await RunOnObsThreadAsync(() => _obs!.RefreshCaptureState())
                    : _obs!.RefreshCaptureState();
                Log.Write(
                    $"OBS_CODEC_TEST {codec}: source={_obs!.Description}, " +
                    $"changed={sourceChanged}, game={_obs.ActiveGameExecutable}");
                await Task.Delay(TimeSpan.FromSeconds(recordingSeconds));
                Task<string> saveOperation = routedAudio
                    ? await RunOnObsThreadAsync(() => _obs!.SaveReplayAsync())
                    : _obs!.SaveReplayAsync();
                string path = await saveOperation;
                bool saved = File.Exists(path) && new FileInfo(path).Length > 0;
                allPassed &= saved;
                Log.Write(
                    $"OBS_CODEC_TEST {codec}: saved={saved}, " +
                    $"frames={_obs.EncodedFrameCount}, path={path}");
                if (routedAudio)
                    await StopPipelineCoreAsync();
                else
                    StopPipeline();
            }

            Log.Write($"OBS_CODEC_TEST {(allPassed ? "PASS" : "FAIL")}");
            Shutdown(allPassed ? 0 : 6);
        }
        catch (Exception exception)
        {
            Log.Write($"OBS_CODEC_TEST FAIL: {exception}");
            Shutdown(6);
        }
    }

    private async void RunGameCaptureTest(string[] args)
    {
        try
        {
            string codec = args
                .FirstOrDefault(argument => argument.StartsWith(
                    "--qa-game-codec=",
                    StringComparison.OrdinalIgnoreCase))
                ?["--qa-game-codec=".Length..]
                .ToLowerInvariant() ?? "av1";
            int frameRate = ParseQaFrameRate(args, "--qa-game-fps=", 240);
            string resolution = ParseQaResolution(args, "--qa-game-resolution=");
            string root = Path.Combine(
                Path.GetTempPath(),
                "Captail",
                $"obs_game_{Environment.ProcessId}");
            _config = new Config
            {
                ReplayEnabled = true,
                BufferSeconds = 6,
                FrameRate = frameRate,
                RecordingResolution = resolution,
                BitrateMbps = 50,
                Codec = codec,
                CaptureSource = "game",
                CaptureSystemAudio = false,
                CaptureMicrophone = false,
                OutputDirectory = root,
            };
            Interop.CaptureInterop.ForegroundAppInfo qaForeground = Interop.CaptureInterop.ForegroundApplication();
            if (args.Contains("--qa-game-capture=fixture", StringComparer.OrdinalIgnoreCase) &&
                qaForeground.Executable.Equals("ObsCaptureFixture.exe", StringComparison.OrdinalIgnoreCase))
            {
                GameDetectionService.Shared.Classifier.ReplaceEvidence([new(qaForeground.FullPath,
                    "D3D11 QA fixture", "QA", GameClassification.Game, "Explicit capture test fixture")]);
            }
            else GameDetectionService.Shared.Classifier.ReplaceEvidence(new GameInstallationDiscovery().Scan());
            if (!TryStartPipeline(showError: false))
                throw new InvalidOperationException("OBS Game Capture did not start.");
            ObsReplayEngine engine = _obs ?? throw new InvalidOperationException(
                "OBS Game Capture engine is missing.");

            DateTime hookDeadline = DateTime.UtcNow.AddSeconds(8);
            while (DateTime.UtcNow < hookDeadline)
            {
                engine.RefreshCaptureState();
                if (engine.IsGameHooked && engine.IsActive)
                    break;
                await Task.Delay(100);
            }
            if (engine.IsGameHooked)
                await Task.Delay(TimeSpan.FromSeconds(2));
            uint totalBefore = engine.TotalRenderedFrames;
            uint laggedBefore = engine.LaggedRenderedFrames;
            await Task.Delay(TimeSpan.FromSeconds(6));
            uint totalAfter = engine.TotalRenderedFrames;
            uint laggedAfter = engine.LaggedRenderedFrames;
            uint totalDelta = totalAfter - totalBefore;
            uint laggedDelta = laggedAfter - laggedBefore;
            double steadyLagPercent = totalDelta == 0
                ? 100
                : laggedDelta * 100d / totalDelta;
            string path = await engine.SaveReplayAsync();
            bool passed = File.Exists(path) &&
                          new FileInfo(path).Length > 0 &&
                          engine.IsGameHooked &&
                          engine.EncodedFrameCount > 0 &&
                          steadyLagPercent < 10;
            Log.Write(
                $"OBS_GAME_TEST {(passed ? "PASS" : "FAIL")}: " +
                $"hooked={engine.IsGameHooked}, frames={engine.EncodedFrameCount}, " +
                $"steadyLag={laggedDelta}/{totalDelta} ({steadyLagPercent:0.0}%), " +
                $"path={path}");
            Shutdown(passed ? 0 : 8);
        }
        catch (Exception exception)
        {
            Log.Write($"OBS_GAME_TEST FAIL: {exception}");
            Shutdown(9);
        }
    }

    private async void RunGameCaptureIdleTest()
    {
        try
        {
            string root = Path.Combine(
                Path.GetTempPath(),
                "Captail",
                $"obs_game_idle_{Environment.ProcessId}");
            _config = new Config
            {
                ReplayEnabled = true,
                BufferSeconds = 300,
                FrameRate = 240,
                RecordingResolution = "1080p",
                BitrateMbps = 50,
                Codec = "av1",
                CaptureSource = "game",
                CaptureSystemAudio = true,
                CaptureMicrophone = false,
                OutputDirectory = root,
            };
            if (!TryStartPipeline(showError: false))
                throw new InvalidOperationException("OBS Game Capture did not start.");

            await Task.Delay(TimeSpan.FromSeconds(3));
            bool passed = !_obs!.IsGameHooked &&
                          !_obs.IsActive &&
                          !_obs.IsGameCaptureDetectorActive &&
                          _obs.BufferedBytes == 0 &&
                          _obs.EncodedFrameCount == 0;
            Log.Write(
                $"OBS_GAME_IDLE_TEST {(passed ? "PASS" : "FAIL")}: " +
                $"hooked={_obs.IsGameHooked}, active={_obs.IsActive}, " +
                $"detector={_obs.IsGameCaptureDetectorActive}, " +
                $"frames={_obs.EncodedFrameCount}, bytes={_obs.BufferedBytes}");
            Shutdown(passed ? 0 : 18);
        }
        catch (Exception exception)
        {
            Log.Write($"OBS_GAME_IDLE_TEST FAIL: {exception}");
            Shutdown(19);
        }
    }

    private async void RunFaultRecoveryTest()
    {
        try
        {
            string root = Path.Combine(
                Path.GetTempPath(),
                "Captail",
                $"obs_fault_{Environment.ProcessId}");
            _config = new Config
            {
                ReplayEnabled = true,
                BufferSeconds = 5,
                FrameRate = 30,
                BitrateMbps = 8,
                Codec = "h264",
                CaptureSource = "desktop",
                CaptureSystemAudio = false,
                CaptureMicrophone = false,
                OutputDirectory = root,
            };
            StartCaptureMonitor();
            if (!await TryStartPipelineAsync(showError: false))
                throw new InvalidOperationException("The initial OBS pipeline did not start.");

            bool restarted = true;
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                DateTime originalStart = _pipelineStartedUtc;
                await Task.Delay(TimeSpan.FromSeconds(attempt == 1 ? 3 : 1));
                await RecoverPipelineAsync($"QA: simulated OBS restart {attempt}.");
                restarted &= IsReplayRunning && _pipelineStartedUtc > originalStart;
            }
            await Task.Delay(TimeSpan.FromSeconds(4));
            string path = "";
            if (restarted)
            {
                Task<string> saveOperation = await RunOnObsThreadAsync(
                    () => _obs!.SaveReplayAsync());
                path = await saveOperation;
            }
            bool passed = restarted && File.Exists(path);
            Log.Write(
                $"OBS_FAULT_TEST {(passed ? "PASS" : "FAIL")}: " +
                $"restarted={restarted}, path={path}");
            Shutdown(passed ? 0 : 4);
        }
        catch (Exception exception)
        {
            Log.Write($"OBS_FAULT_TEST FAIL: {exception}");
            Shutdown(4);
        }
    }

    private static int ParseQaFrameRate(
        IEnumerable<string> args,
        string prefix,
        int fallback)
    {
        string? value = args.FirstOrDefault(argument => argument.StartsWith(
            prefix,
            StringComparison.OrdinalIgnoreCase));
        return value is not null &&
               int.TryParse(value[prefix.Length..], out int parsed) &&
               parsed is 30 or 60 or 120 or 144 or 240
            ? parsed
            : fallback;
    }

    private static string ParseQaResolution(
        IEnumerable<string> args,
        string prefix)
    {
        string? value = args.FirstOrDefault(argument => argument.StartsWith(
            prefix,
            StringComparison.OrdinalIgnoreCase));
        string parsed = value?[prefix.Length..].ToLowerInvariant() ?? "source";
        return parsed is "720p" or "1080p" or "1440p" or "2160p"
            ? parsed
            : "source";
    }

    private static int ParseQaInt(
        IEnumerable<string> args,
        string prefix,
        int fallback,
        int minimum,
        int maximum)
    {
        string? value = args.FirstOrDefault(argument => argument.StartsWith(
            prefix,
            StringComparison.OrdinalIgnoreCase));
        return value is not null &&
               int.TryParse(value[prefix.Length..], out int parsed)
            ? Math.Clamp(parsed, minimum, maximum)
            : fallback;
    }

    private static IReadOnlyList<ProcessAudioRoute> ParseQaProcessAudioRoutes(
        IEnumerable<string> args)
    {
        const string prefix = "--qa-advanced-audio=";
        string? value = args.FirstOrDefault(argument => argument.StartsWith(
            prefix,
            StringComparison.OrdinalIgnoreCase));
        if (value is null)
            return [];

        var routes = new List<ProcessAudioRoute>();
        foreach (string entry in value[prefix.Length..].Split(
                     ',',
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int separator = entry.LastIndexOf(':');
            if (separator <= 0 ||
                !int.TryParse(entry[(separator + 1)..], out int track))
            {
                throw new ArgumentException(
                    "--qa-advanced-audio must use executable.exe:track entries.");
            }
            routes.Add(new ProcessAudioRoute
            {
                Executable = entry[..separator],
                Track = track,
            });
        }
        return routes;
    }
#endif

    private bool AcquireSingleInstance(
        bool backgroundLaunch,
        bool shutdownExisting,
        bool isolatedUiTest)
    {
        string userId = WindowsIdentity.GetCurrent().User?.Value ??
                        Environment.UserName;
        string suffix = userId.Replace('\\', '.') +
                        (isolatedUiTest ? ".UiOnly" : "");
        string mutexName = $@"Local\Captail.SingleInstance.{suffix}";
        _activationPipeName = $"Captail.Activate.{suffix}";
        _singleInstanceMutex = new Mutex(
            initiallyOwned: true,
            mutexName,
            out bool createdNew);
        if (createdNew)
            return true;

        SendActivationCommand(
            shutdownExisting
                ? "EXIT"
                : backgroundLaunch ? "PING" : "SHOW");
        if (shutdownExisting)
        {
            bool acquired = false;
            try
            {
                acquired = _singleInstanceMutex.WaitOne(TimeSpan.FromSeconds(50));
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }
            if (acquired)
                _singleInstanceMutex.ReleaseMutex();
            _shutdownExistingSucceeded = acquired;
        }
        _singleInstanceMutex.Dispose();
        _singleInstanceMutex = null;
        return false;
    }

    private void SendActivationCommand(string command)
    {
        for (int attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                using var client = new NamedPipeClientStream(
                    ".",
                    _activationPipeName,
                    PipeDirection.Out);
                client.Connect(250);
                using var writer = new StreamWriter(client) { AutoFlush = true };
                writer.WriteLine(command);
                return;
            }
            catch (TimeoutException)
            {
                // The first instance may still be starting.
            }
            catch (IOException)
            {
                // The pipe is recreated between attempts.
            }
        }
    }

    private void StartActivationServer()
    {
        _activationServerCts = new CancellationTokenSource();
        _ = Task.Run(() => ActivationServerLoopAsync(_activationServerCts.Token));
    }

    private async Task ActivationServerLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    _activationPipeName,
                    PipeDirection.In,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(cancellationToken);
                using var reader = new StreamReader(server);
                string command = await ReadActivationCommandAsync(
                    reader,
                    cancellationToken);
                if (string.Equals(
                        command,
                        "SHOW",
                        StringComparison.OrdinalIgnoreCase))
                {
                    await Dispatcher.InvokeAsync(OpenSettings);
                }
                else if (string.Equals(
                             command,
                             "EXIT",
                             StringComparison.OrdinalIgnoreCase))
                {
                    await Dispatcher.InvokeAsync(
                        () => _ = RequestShutdownAsync());
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception exception)
            {
                Log.Write($"Single-instance pipe: {exception.Message}");
            }
        }
    }

    private static async Task<string> ReadActivationCommandAsync(
        StreamReader reader,
        CancellationToken cancellationToken)
    {
        var buffer = new char[5];
        int count = 0;
        while (count < buffer.Length)
        {
            int read = await reader.ReadAsync(
                buffer.AsMemory(count, 1),
                cancellationToken).ConfigureAwait(false);
            if (read == 0 || buffer[count] is '\r' or '\n')
                break;
            count += read;
        }

        return new string(buffer, 0, count);
    }

    private void BindHotkeyAtStartup()
    {
        _boundHotkey = _config!.Hotkey;
        _boundToggleHotkey = _config.ToggleReplayHotkey;
        try
        {
            _hotkeys = new HotkeyManager(
                _config.Hotkey,
                _config.ToggleReplayHotkey,
                _config.QuickPanelHotkey,
                _config.InstantScreenshotsEnabled ? _config.ScreenshotHotkey : null);
            SubscribeHotkeys();
        }
        catch (Exception exception)
        {
            Log.Write($"Global hotkey unavailable: {exception.Message}");
            _pendingUiError = exception.Message;
            ShowOverlayNotification(
                "!",
                Localization.Text("L.Notify.HotkeyUnavailableTitle"),
                exception.Message,
                OverlayTone.Warning);
        }
    }

    private void SubscribeHotkeys()
    {
        _hotkeys!.SaveRequested += () => SaveReplay("hotkey");
        _hotkeys.ToggleRequested += ToggleReplayFromHotkey;
        _hotkeys.QuickPanelRequested += ToggleQuickPanel;
        _hotkeys.ScreenshotRequested += RequestInstantScreenshot;
    }

    private void RequestInstantScreenshot()
    {
        if (_settingsWindow?.IsCapturingHotkey == true)
            return;
        // Return to the keyboard hook immediately; capture and PNG encoding run off-thread.
        Dispatcher.BeginInvoke(TakeInstantScreenshotAsync);
    }

    private async void TakeInstantScreenshotAsync()
    {
        if (_config?.InstantScreenshotsEnabled != true ||
            Volatile.Read(ref _exiting) != 0 ||
            Interlocked.CompareExchange(ref _takingScreenshot, 1, 0) != 0)
            return;
        try
        {
            var timer = Stopwatch.StartNew();
            string path = await InstantScreenshot.SaveAsync(_config);
            Log.Write($"Instant screenshot saved ({timer.ElapsedMilliseconds} ms): {path}");
            if (Volatile.Read(ref _exiting) == 0)
                ShowOverlayNotification("✓", Localization.Text("L.Screenshot.Saved"),
                    Path.GetFileName(path), OverlayTone.Success, 1800);
        }
        catch (Exception exception)
        {
            Log.Write($"Instant screenshot failed: {exception}");
            if (Volatile.Read(ref _exiting) == 0)
                ShowOverlayNotification("!", Localization.Text("L.Screenshot.Failed"),
                    exception.Message, OverlayTone.Warning);
        }
        finally
        {
            Interlocked.Exchange(ref _takingScreenshot, 0);
        }
    }

    private void ToggleQuickPanel()
    {
        if (_config is null || Volatile.Read(ref _exiting) != 0)
            return;
        Log.Event(DiagnosticLevel.Info, "UI", "quick-panel.toggle-request",
            new { visible = _quickPanel?.IsVisible ?? false });
        _quickPanel ??= new QuickPanelWindow(
            _config,
            () => IsReplayRunning,
            codec => _capabilities?.Supports(codec) ?? true,
            ApplyQuickPanelConfigAsync,
            SetQuickPanelMicBoostAsync,
            SetReplayEnabledAsync,
            SetAudioSourcesAsync,
            SaveReplay,
            OpenSettings,
            OpenOutputFolderAsync);
        _quickPanel.TogglePanel();
        Log.Event(DiagnosticLevel.Info, "UI", "quick-panel.toggle-completed",
            new { visible = _quickPanel.IsVisible, active = _quickPanel.IsActive });
    }

    private async Task<bool> ApplyQuickPanelConfigAsync(Config candidate)
    {
        bool autostart = await Autostart.IsEnabledAsync();
        bool applied = await ApplySettingsAsync(candidate, autostart);
        if (applied)
            _settingsWindow?.RefreshFromConfigIfSafe();
        return applied;
    }

    private async Task<bool> SetQuickPanelMicBoostAsync(int boostDb)
    {
        if (_config is null || Volatile.Read(ref _exiting) != 0)
            return false;
        await _pipelineGate.WaitAsync();
        try
        {
            int normalized = Math.Clamp(boostDb, 0, 20);
            int previous = _config.MicrophoneBoostDb;
            if (normalized == previous)
                return true;

            _config.MicrophoneBoostDb = normalized;
            ObsReplayEngine? engine = _obs;
            try
            {
                if (engine is not null)
                    await RunOnObsThreadAsync(() => engine.UpdateMicrophoneGain());
                _config.Save();
                _settingsWindow?.RefreshFromConfigIfSafe();
                return true;
            }
            catch (Exception exception)
            {
                _config.MicrophoneBoostDb = previous;
                try
                {
                    if (engine is not null)
                        await RunOnObsThreadAsync(() => engine.UpdateMicrophoneGain());
                }
                catch (Exception rollbackException)
                {
                    Log.Write($"Microphone gain rollback failed: {rollbackException}");
                }
                Log.Write($"Quick panel microphone gain failed: {exception}");
                return false;
            }
        }
        finally
        {
            _pipelineGate.Release();
        }
    }

    private void ToggleReplayFromHotkey() => _ = ToggleReplayAsync();

    private async Task ToggleReplayAsync()
    {
        try
        {
            await SetReplayEnabledGuardedAsync(null);
        }
        catch (Exception exception)
        {
            Log.Write($"Replay hotkey toggle failed: {exception}");
            ShowOverlayNotification(
                "!",
                Localization.Text("L.Error.Attention"),
                exception.Message,
                OverlayTone.Error);
        }
    }

    private bool TryStartPipeline(bool showError)
    {
        if (IsReplayRunning)
            return true;

        ObsReplayEngine? engine = null;
        try
        {
            string requestedCodec = _config!.Codec;
            engine = new ObsReplayEngine(_config, _windowsGraphicsCaptureReady,
                CaptureInterop.EnumerateMonitors,
                _displayHdrMonitor is { } hdrMonitor ? hdrMonitor.Read : null);
            engine.Faulted += reason => OnPipelineFault(engine, reason);
            engine.Start();
            _obs = engine;
            _replayRunning = true;
            Volatile.Write(ref _availableReplaySeconds, 0);
            _capabilities = engine.Capabilities;
            if (!string.Equals(
                    requestedCodec,
                    _config.Codec,
                    StringComparison.OrdinalIgnoreCase))
            {
                _config.Save();
            }
            _pipelineStartedUtc = DateTime.UtcNow;
            _nextRecoveryUtc = DateTime.MinValue;
            _recoveryFailures = 0;
            UpdateUiState();
            return true;
        }
        catch (Exception exception)
        {
            if (engine is not null)
                _capabilities = engine.Capabilities;
            StopPipeline();
            Log.Write($"OBS pipeline startup failed: {exception}");
            if (showError)
            {
                ShowOverlayNotification(
                    "!",
                    Localization.Text("L.Notify.CaptureFailed"),
                    exception.Message,
                    OverlayTone.Error);
                _pendingUiError = exception.Message;
                _settingsWindow?.ShowError(
                    Localization.Text("L.Notify.CaptureFailed"),
                    exception.Message);
            }
            UpdateUiState();
            return false;
        }
    }

    private void StopPipeline()
    {
        ObsReplayEngine? engine = _obs;
        _obs = null;
        _replayRunning = false;
        _captureDescription = null;
        Volatile.Write(ref _availableReplaySeconds, 0);
        try
        {
            engine?.Dispose();
        }
        catch (Exception exception)
        {
            Log.Write($"OBS pipeline shutdown failed: {exception}");
        }
    }

    private async Task<bool> TryStartPipelineAsync(bool showError)
    {
        await _pipelineGate.WaitAsync();
        try
        {
            return await TryStartPipelineCoreAsync(showError);
        }
        finally
        {
            _pipelineGate.Release();
        }
    }

    private async Task<bool> TryStartPipelineCoreAsync(bool showError)
    {
        if (IsReplayRunning)
            return true;

        ObsReplayEngine? engine = null;
        var stopwatch = Stopwatch.StartNew();
        using var diagnostic = Log.BeginOperation("pipeline.start", AppDiagnostics.Configuration(_config!));
        AppDiagnostics.SetOutputDirectory(_config!.OutputDirectory);
        try
        {
            diagnostic.Stage("capture-access");
            string requestedCodec = _config!.Codec;
            _windowsGraphicsCaptureReady =
                await PrepareWindowsGraphicsCaptureAsync();
            engine = new ObsReplayEngine(
                _config,
                _windowsGraphicsCaptureReady,
                CaptureInterop.EnumerateMonitors,
                _displayHdrMonitor is { } hdrMonitor ? hdrMonitor.Read : null);
            engine.Faulted += reason => OnPipelineFault(engine, reason);
            string description = await RunOnObsThreadAsync(() =>
            {
                diagnostic.Stage("native-start");
                engine.Start();
                engine.WriteDiagnosticState("started");
                return engine.Description;
            });
            _obs = engine;
            _replayRunning = true;
            _captureDescription = description;
            Volatile.Write(ref _availableReplaySeconds, 0);
            OnDisplayHdrChanged();
            _capabilities = engine.Capabilities;
            _processAudioAvailability = engine.ProcessAudioAvailability;
            if (engine.RequiresProcessAudioMonitoring)
            {
                _processAudioMonitor = new ProcessAudioMonitor(
                    ProcessSnapshot.Capture,
                    snapshot => RunOnObsThreadAsync(
                        () => engine.ReconcileProcessAudio(snapshot)),
                    Log.Write,
                    OnProcessAudioMonitorEvent);
            }
            if (!string.Equals(
                    requestedCodec,
                    _config.Codec,
                    StringComparison.OrdinalIgnoreCase))
            {
                _config.Save();
            }
            _pipelineStartedUtc = DateTime.UtcNow;
            _nextRecoveryUtc = DateTime.MinValue;
            _recoveryFailures = 0;
            Log.Write($"OBS pipeline started in {stopwatch.ElapsedMilliseconds} ms.");
            diagnostic.Complete(new { description });
            UpdateUiState();
            return true;
        }
        catch (Exception exception)
        {
            diagnostic.Fail(exception);
            if (engine is not null)
            {
                _capabilities = engine.Capabilities;
                _processAudioAvailability = engine.ProcessAudioAvailability;
            }
            await StopProcessAudioMonitorAsync();
            _obs = null;
            _replayRunning = false;
            _captureDescription = null;
            if (engine is not null)
            {
                try
                {
                    await RunOnObsThreadAsync(engine.Dispose);
                }
                catch (Exception disposeException)
                {
                    Log.Write($"OBS pipeline cleanup failed: {disposeException}");
                }
            }
            Log.Write(
                $"OBS pipeline startup failed after {stopwatch.ElapsedMilliseconds} ms: " +
                exception);
            if (showError)
            {
                ShowOverlayNotification(
                    "!",
                    Localization.Text("L.Notify.CaptureFailed"),
                    exception.Message,
                    OverlayTone.Error);
                _pendingUiError = exception.Message;
                _settingsWindow?.ShowError(
                    Localization.Text("L.Notify.CaptureFailed"),
                    exception.Message);
            }
            UpdateUiState();
            return false;
        }
    }

    private async Task PrepareCapturePermissionsAtStartupAsync(bool backgroundLaunch)
    {
        if (backgroundLaunch || _uiOnly)
            return;

        // Serialize with user-triggered starts so a click during consent cannot
        // start capture before permission preflight completes.
        await _pipelineGate.WaitAsync();
        try
        {
            if (Volatile.Read(ref _exiting) == 0)
                _windowsGraphicsCaptureReady = await PrepareWindowsGraphicsCaptureAsync();
        }
        finally
        {
            _pipelineGate.Release();
        }
    }

    private Task<bool> PrepareWindowsGraphicsCaptureAsync()
    {
        // Recovery reuses the established permission/backend choice. Do not
        // wait for the UI dispatcher to repeat a completed startup preflight.
        if (_config is null || _config.CaptureSource == "game")
            return Task.FromResult(true);
        if (_borderlessCaptureAccessPrepared)
            return Task.FromResult(_windowsGraphicsCaptureReady);
        if (Dispatcher.CheckAccess())
            return PrepareWindowsGraphicsCaptureCoreAsync();

        return Dispatcher
            .InvokeAsync(PrepareWindowsGraphicsCaptureCoreAsync)
            .Task
            .Unwrap();
    }

    private async Task<bool> PrepareWindowsGraphicsCaptureCoreAsync()
    {
        if (_config is null ||
            string.Equals(
                _config.CaptureSource,
                "game",
                StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (_borderlessCaptureAccessPrepared)
            return _windowsGraphicsCaptureReady;

        _borderlessCaptureAccessPrepared = true;
        try
        {
            BorderlessCaptureAccess.Result result = await BorderlessCaptureAccess.ProbeAsync();
            _windowsGraphicsCaptureReady = result.Ready;
            Log.Event(
                result.Error is null ? DiagnosticLevel.Info : DiagnosticLevel.Warning,
                "Capture",
                $"WGC borderless preflight: supported={result.Supported}; " +
                $"status={result.Status?.ToString() ?? "not-requested"}; " +
                $"ready={_windowsGraphicsCaptureReady}; " +
                $"error={result.Error ?? "none"}.");
        }
        catch (Exception exception)
        {
            _windowsGraphicsCaptureReady = false;
            Log.Write(
                "WGC borderless preflight failed; using DXGI: " +
                exception.Message);
        }

        return _windowsGraphicsCaptureReady;
    }

    private async Task StopPipelineCoreAsync()
    {
        await StopProcessAudioMonitorAsync();
        ObsReplayEngine? engine = _obs;
        string recordingPath = engine?.RecordingPath ?? "";
        string recordingGame = engine?.RecordingGameExecutable ?? "";
        _obs = null;
        _replayRunning = false;
        _captureDescription = null;
        if (engine is null)
            return;

        Volatile.Write(ref _availableReplaySeconds, 0);

        var stopwatch = Stopwatch.StartNew();
        using var diagnostic = Log.BeginOperation("pipeline.stop", new { recordingPath, state = engine.CachedDiagnosticState });
        try
        {
            diagnostic.Stage("native-dispose");
            await RunOnObsThreadAsync(engine.Dispose);
            Log.Write($"OBS pipeline stopped in {stopwatch.ElapsedMilliseconds} ms.");
            if (!string.IsNullOrWhiteSpace(recordingPath) &&
                File.Exists(recordingPath))
            {
                string routed = ReplayPaths.RouteSavedReplay(
                    _config!,
                    recordingPath,
                    recordingGame);
                Log.Write($"Continuous recording saved: {routed}");
                PostCaptureUi(() => _settingsWindow?.NotifyReplaySaved(routed));
            }
            diagnostic.Complete();
        }
        catch (Exception exception)
        {
            diagnostic.Fail(exception);
            Log.Write($"OBS pipeline shutdown failed: {exception}");
        }
    }

    private async Task StopProcessAudioMonitorAsync()
    {
        ProcessAudioMonitor? monitor = _processAudioMonitor;
        _processAudioMonitor = null;
        if (monitor is not null)
            await monitor.DisposeAsync();
    }

    private static int? ParseCaptureRecoveryParent(IEnumerable<string> args)
    {
        string? argument = args.FirstOrDefault(value => value.StartsWith(
            CaptureRecoveryParentArgument,
            StringComparison.OrdinalIgnoreCase));
        return argument is not null &&
               int.TryParse(
                   argument[CaptureRecoveryParentArgument.Length..],
                   out int processId) &&
               processId > 0 &&
               processId != Environment.ProcessId
            ? processId
            : null;
    }

    private static async Task WaitForCaptureRecoveryParentAsync(int processId)
    {
        Process? parent;
        try
        {
            parent = Process.GetProcessById(processId);
        }
        catch (ArgumentException)
        {
            return;
        }

        using (parent)
        {
            await parent.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

#if DEBUG
    private async Task RunResponsivePlayerTestAsync(string path)
    {
        string fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException("QA replay does not exist.", fullPath);

        var ffmpeg = new FfmpegAdapter();
        TimeSpan duration = await ffmpeg.ReadDurationAsync(fullPath);
        var file = new FileInfo(fullPath);
        var clip = new ReplayClip(
            fullPath,
            file.Name,
            null,
            file.LastWriteTime,
            file.Length,
            duration,
            null);
        var window = new ClipEditorWindow(
            new ReplayLibrary(ffmpeg),
            file.DirectoryName!,
            clip,
            _ => { },
            ClipWindowMode.Preview);
        MainWindow = window;
        window.Show();
        try
        {
            (bool passed, string details) =
                await window.RunResponsivePlayerQaAsync();
            Log.Write(
                $"RESPONSIVE_PLAYER_TEST {(passed ? "PASS" : "FAIL")}: {details}");
            window.Close();
            Shutdown(passed ? 0 : 28);
        }
        catch (Exception exception)
        {
            Log.Write($"RESPONSIVE_PLAYER_TEST FAIL: {exception}");
            window.Close();
            Shutdown(28);
        }
    }

    private async Task RunReplayNavigationTestAsync(string path)
    {
        string fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException("QA replay does not exist.", fullPath);

        var ffmpeg = new FfmpegAdapter();
        TimeSpan duration = await ffmpeg.ReadDurationAsync(fullPath);
        var file = new FileInfo(fullPath);
        var clip = new ReplayClip(
            fullPath,
            file.Name,
            null,
            file.LastWriteTime,
            file.Length,
            duration,
            null);
        int persistedVolume = -1;
        var window = new ClipEditorWindow(
            new ReplayLibrary(ffmpeg),
            file.DirectoryName!,
            clip,
            _ => { },
            ClipWindowMode.Preview,
            64,
            volume => persistedVolume = volume);
        MainWindow = window;
        window.Show();
        try
        {
            (bool passed, string details) =
                await window.RunReplayNavigationQaAsync();
            passed &= persistedVolume == 68;
            details += $", persistedVolume={persistedVolume}";
            Log.Write(
                $"REPLAY_NAVIGATION_TEST {(passed ? "PASS" : "FAIL")}: {details}");
            window.Close();
            Shutdown(passed ? 0 : 27);
        }
        catch (Exception exception)
        {
            Log.Write($"REPLAY_NAVIGATION_TEST FAIL: {exception}");
            window.Close();
            Shutdown(27);
        }
    }

    private async void RunGpuRecoveryParentTest(string token)
    {
        try
        {
            string root = Path.Combine(
                Path.GetTempPath(),
                "Captail",
                $"obs_gpu_recovery_parent_{Environment.ProcessId}");
            _config = new Config
            {
                ReplayEnabled = true,
                BufferSeconds = 5,
                FrameRate = 30,
                BitrateMbps = 8,
                Codec = "h264",
                CaptureSource = "desktop",
                CaptureSystemAudio = false,
                CaptureMicrophone = false,
                OutputDirectory = root,
            };
            if (!await TryStartPipelineAsync(showError: false))
                throw new InvalidOperationException(
                    "The initial GPU recovery pipeline did not start.");

            _qaGpuRecoveryToken = token;
            _qaRecoveryShutdownOverride = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously).Task;
            Log.Write($"OBS_GPU_RECOVERY_TEST parent ready: token={token}");
            await RecoverPipelineAsync("QA: simulated GPU device loss.");
            throw new InvalidOperationException(
                "Hung GPU recovery unexpectedly returned in the parent process.");
        }
        catch (Exception exception)
        {
            Log.Write($"OBS_GPU_RECOVERY_TEST FAIL: token={token}, {exception}");
            Shutdown(20);
        }
    }

    private async void RunGpuRecoveryChildTest(string token)
    {
        try
        {
            string root = Path.Combine(
                Path.GetTempPath(),
                "Captail",
                $"obs_gpu_recovery_child_{Environment.ProcessId}");
            _config = new Config
            {
                ReplayEnabled = true,
                BufferSeconds = 5,
                FrameRate = 30,
                BitrateMbps = 8,
                Codec = "h264",
                CaptureSource = "desktop",
                CaptureSystemAudio = false,
                CaptureMicrophone = false,
                OutputDirectory = root,
            };
            if (!await TryStartPipelineAsync(showError: false))
                throw new InvalidOperationException(
                    "The recovered GPU pipeline did not start.");

            await Task.Delay(TimeSpan.FromSeconds(2));
            Task<string> saveOperation = await RunOnObsThreadAsync(
                () => _obs!.SaveReplayAsync());
            string path = await saveOperation;
            bool passed = IsReplayRunning && File.Exists(path);
            Log.Write(
                $"OBS_GPU_RECOVERY_TEST {(passed ? "PASS" : "FAIL")}: " +
                $"token={token}, path={path}");
            Shutdown(passed ? 0 : 21);
        }
        catch (Exception exception)
        {
            Log.Write($"OBS_GPU_RECOVERY_TEST FAIL: token={token}, {exception}");
            Shutdown(21);
        }
    }
#endif

    private async Task RunReplayToggleTestAsync()
    {
        Config original = _config!.Clone();
        try
        {
            CreateTrayIcon();
            for (int cycle = 1; cycle <= 2; cycle++)
            {
                bool started = await SetReplayEnabledGuardedAsync(true);
                if (!started)
                    throw new InvalidOperationException($"Cycle {cycle} did not start replay.");
                await Task.Delay(350);
                bool stopped = await SetReplayEnabledGuardedAsync(false);
                if (stopped || IsReplayRunning)
                    throw new InvalidOperationException($"Cycle {cycle} did not stop replay.");
            }
            Log.Write("REPLAY_TOGGLE_TEST PASS: cycles=2");
            Shutdown(0);
        }
        catch (Exception exception)
        {
            Log.Write($"REPLAY_TOGGLE_TEST FAIL: {exception}");
            Shutdown(24);
        }
        finally
        {
            _config.CopyFrom(original);
            _config.Save();
        }
    }

    private async Task RunRecordingOutputTestAsync()
    {
        Config original = _config!.Clone();
        string root = Path.Combine(
            Path.GetTempPath(),
            $"captail-recording-qa-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(root);
            _config.CaptureMode = "recording";
            _config.ReplayEnabled = true;
            _config.CaptureSource = "desktop";
            _config.Codec = "h264";
            _config.FrameRate = 30;
            _config.RecordingResolution = "720p";
            _config.CaptureSystemAudio = false;
            _config.CaptureMicrophone = false;
            _config.AudioRoutingMode = "simple";
            _config.OutputDirectory = root;
            _config.OrganizeReplaysByGame = false;
            _config.Normalize();

            if (!TryStartPipeline(showError: false) || _obs is null)
                throw new InvalidOperationException("Recording output did not start.");

            string path = _obs.RecordingPath;
            await Task.Delay(TimeSpan.FromSeconds(3));
            await StopPipelineCoreAsync();
            bool saved = File.Exists(path) && new FileInfo(path).Length > 0;
            if (!saved)
                throw new InvalidOperationException($"Recording output was not saved: {path}");

            Log.Write(
                $"RECORDING_OUTPUT_TEST PASS: bytes={new FileInfo(path).Length}, " +
                $"path={path}");
            Shutdown(0);
        }
        catch (Exception exception)
        {
            Log.Write($"RECORDING_OUTPUT_TEST FAIL: {exception}");
            if (_obs is not null)
                await StopPipelineCoreAsync();
            Shutdown(25);
        }
        finally
        {
            _config.CopyFrom(original);
            _config.Save();
        }
    }

    private void OnProcessAudioMonitorEvent(ProcessAudioMonitorEvent status)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnProcessAudioMonitorEvent(status));
            return;
        }

        switch (status.Kind)
        {
            case ProcessAudioMonitorEventKind.PersistentFailure:
                string failure = Localization.Text(
                    "L.Notify.ProcessAudioRecovering");
                Log.Write(
                    $"Process audio recovery remains active " +
                    $"(sources={status.Count}, HRESULT=" +
                    $"0x{unchecked((uint)status.ErrorCode):X8}).");
                ShowOverlayNotification(
                    "↻",
                    Localization.Text("L.Notify.RecoveryTitle"),
                    failure,
                    OverlayTone.Warning);
                _pendingUiError = failure;
                _settingsWindow?.ShowError(
                    Localization.Text("L.Notify.RecoveryTitle"),
                    failure);
                break;

            case ProcessAudioMonitorEventKind.Recovered:
                string previousFailure = Localization.Text(
                    "L.Notify.ProcessAudioRecovering");
                if (string.Equals(
                        _pendingUiError,
                        previousFailure,
                        StringComparison.Ordinal))
                {
                    _pendingUiError = null;
                }
                _settingsWindow?.ClearError(previousFailure);
                ShowOverlayNotification(
                    "✓",
                    Localization.Text("L.Notify.RecoveredTitle"),
                    Localization.Text("L.Notify.ProcessAudioRecovered"),
                    OverlayTone.Success);
                break;

            case ProcessAudioMonitorEventKind.RoutingConflict:
                ShowOverlayNotification(
                    "!",
                    Localization.Text("L.Notify.ProcessAudioConflictTitle"),
                    Localization.Text("L.Notify.ProcessAudioConflict"),
                    OverlayTone.Warning);
                break;
        }
    }

    private void StartCaptureMonitor()
    {
        _captureMonitor ??= new CaptureMonitor(async (health, stopping) =>
        {
            await RefreshAutomaticCaptureStateSafeAsync(stopping).ConfigureAwait(false);
            if (health && !stopping.IsCancellationRequested)
                await MonitorPipelineSafeAsync(stopping).ConfigureAwait(false);
        }, () => _uiOnly || Volatile.Read(ref _exiting) != 0 || _config?.ReplayEnabled != true
            ? TimeSpan.Zero : _obsTaskScheduler.BusyDuration, OnCaptureMonitorTimeout);
    }

    private void OnCaptureMonitorTimeout(string detail)
    {
        if (_uiOnly || Volatile.Read(ref _exiting) != 0 || _config?.ReplayEnabled != true)
            return;
        Log.Event(DiagnosticLevel.Error, "Capture", "capture.monitor.timeout",
            new { detail, state = _obs?.CachedDiagnosticState, saving = Volatile.Read(ref _saving) != 0 });
        // The OBS worker may be inside a native call while holding the pipeline
        // gate. Reuse process recovery without waiting for that gate or WPF.
        if (TryRestartAfterHungCaptureRecovery(detail)) return;
        _pendingUiError = Localization.Text("L.Notify.RecoveryUnavailableTitle");
        PostCaptureUi(() => _settingsWindow?.ShowError(
            Localization.Text("L.Notify.RecoveryFailedTitle"), _pendingUiError));
    }

    private void OnDisplayHdrChanged()
    {
        if (Volatile.Read(ref _exiting) != 0 ||
            Interlocked.CompareExchange(ref _displayHdrApplyInProgress, 1, 0) != 0)
            return;
        _ = ApplyDisplayHdrChangesSafeAsync();
    }

    private async Task ApplyDisplayHdrChangesSafeAsync()
    {
        DisplayHdrMonitor? monitor = _displayHdrMonitor;
        CancellationToken stopping = _displayHdrMonitorStop.Token;
        long appliedVersion = -1;
        try
        {
            if (monitor is null) return;
            do
            {
                appliedVersion = monitor.Version;
                // Observation continues while a save/restart holds this gate.
                await _pipelineGate.WaitAsync(stopping).ConfigureAwait(false);
                try
                {
                    if (Volatile.Read(ref _exiting) != 0) return;
                    ObsReplayEngine? engine = _obs;
                    if (engine is not null)
                        await RunOnObsThreadAsync(() =>
                        {
                            if (Volatile.Read(ref _exiting) == 0 && ReferenceEquals(engine, _obs))
                                engine.RefreshDisplayColorState();
                        }).ConfigureAwait(false);
                }
                finally { _pipelineGate.Release(); }
            } while (!stopping.IsCancellationRequested && monitor.Version != appliedVersion);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        catch (Exception exception)
        {
            appliedVersion = monitor?.Version ?? -1;
            Log.Event(DiagnosticLevel.Warning, "Capture", "display.hdr.apply-failed",
                new { exception.Message });
        }
        finally
        {
            Interlocked.Exchange(ref _displayHdrApplyInProgress, 0);
            if (!stopping.IsCancellationRequested && monitor is not null &&
                ReferenceEquals(monitor, _displayHdrMonitor) && monitor.Version != appliedVersion)
                OnDisplayHdrChanged();
        }
    }

    private void StopDisplayHdrMonitor()
    {
        DisplayHdrMonitor? monitor = Interlocked.Exchange(ref _displayHdrMonitor, null);
        _displayHdrMonitorStop.Cancel();
        if (monitor is null) return;
        monitor.Changed -= OnDisplayHdrChanged;
        monitor.Dispose();
    }

    private async Task RefreshAutomaticCaptureStateSafeAsync(CancellationToken stopping = default)
    {
        if (_uiOnly ||
            Volatile.Read(ref _exiting) != 0 ||
            Interlocked.Exchange(ref _captureStateRefreshInProgress, 1) != 0)
        {
            return;
        }

        try
        {
            RefreshReplayOffGameWarning();
            if (!IsReplayRunning)
                return;
            if (!await _pipelineGate.WaitAsync(0, stopping).ConfigureAwait(false))
                return;
            try
            {
                ObsReplayEngine? engine = _obs;
                if (engine is null)
                    return;
                (bool changed, string description, int monitorIndex, int available) =
                    await RunOnObsThreadAsync(() =>
                    {
                        stopping.ThrowIfCancellationRequested();
                        bool sourceChanged = engine.RefreshCaptureState();
                        engine.WriteDiagnosticState("health", periodic: true);
                        return (sourceChanged, engine.Description, engine.CaptureMonitorIndex, engine.AvailableReplaySeconds);
                    }).ConfigureAwait(false);
                stopping.ThrowIfCancellationRequested();
                Volatile.Write(ref _availableReplaySeconds, available);
                SynchronizeCaptureMonitor(engine, changed, monitorIndex);
                if (changed && ReferenceEquals(engine, _obs))
                {
                    _captureDescription = description;
                    UpdateUiState();
                }
            }
            finally
            {
                _pipelineGate.Release();
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            Log.Write($"Capture source monitor failed: {exception.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _captureStateRefreshInProgress, 0);
        }
    }

    private void RefreshReplayOffGameWarning()
    {
        Config? config = _config;
        if (config is null ||
            !config.WarnWhenGameStartsWithReplayOff ||
            config.ReplayEnabled ||
            IsReplayRunning)
        {
            _pendingReplayOffGame = "";
            _pendingReplayOffGameSamples = 0;
            if (IsReplayRunning)
                _warnedReplayOffGames.Clear();
            return;
        }

        Interop.CaptureInterop.ForegroundAppInfo foreground =
            Interop.CaptureInterop.ForegroundApplication();
        if (!GameDetectionService.Shared.IsNotificationCandidate(foreground))
        {
            _pendingReplayOffGame = "";
            _pendingReplayOffGameSamples = 0;
            return;
        }

        string gameKey = string.IsNullOrWhiteSpace(foreground.FullPath)
            ? foreground.Executable
            : foreground.FullPath;
        if (_warnedReplayOffGames.Contains(gameKey))
            return;

        if (!string.Equals(
                _pendingReplayOffGame,
                gameKey,
                StringComparison.OrdinalIgnoreCase))
        {
            _pendingReplayOffGame = gameKey;
            _pendingReplayOffGameSamples = 1;
            return;
        }

        _pendingReplayOffGameSamples++;
        if (_pendingReplayOffGameSamples < 4)
            return;

        _warnedReplayOffGames.Add(gameKey);
        _pendingReplayOffGame = "";
        _pendingReplayOffGameSamples = 0;
        string gameName = GameCatalog.ExactNameForExecutable(foreground.Executable) ?? Path.GetFileNameWithoutExtension(foreground.Executable);
        Dispatcher.BeginInvoke(() =>
        {
            if (GameDetectionService.Shared.Classifier.Classify(foreground.FullPath).Classification != GameClassification.Unknown) return;
            _gameCandidateNotification ??= new OverlayNotificationWindow();
            _gameCandidateNotification.ShowGameCandidate(gameName, isGame =>
            {
                if (GameDetectionService.Shared.Classifier.Classify(foreground.FullPath).Classification == GameClassification.Unknown)
                    GameDetectionService.Shared.SetRule(foreground.FullPath, isGame ? GameClassification.Game : GameClassification.NonGame, gameName);
            });
        });
    }

    private void SynchronizeCaptureMonitor(ObsReplayEngine engine, bool changed, int monitorIndex)
    {
        if (!ReferenceEquals(engine, _obs) || engine.IsGameCapture || _config is null)
            return;
        bool indexChanged = _config.MonitorIndex != monitorIndex;
        _config.MonitorIndex = monitorIndex;
        if (changed || indexChanged)
            PostCaptureUi(() =>
            {
                if (ReferenceEquals(engine, _obs)) _settingsWindow?.RefreshMonitorChoices();
            });
    }

    private async Task MonitorPipelineSafeAsync(CancellationToken stopping = default)
    {
        try
        {
            await MonitorPipelineAsync(stopping).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            Log.Write($"Health monitor failed: {exception}");
        }
    }

    private async Task MonitorPipelineAsync(CancellationToken stopping = default)
    {
        if (_uiOnly ||
            _config?.ReplayEnabled != true ||
            Interlocked.CompareExchange(ref _recoveryInProgress, 0, 0) != 0 ||
            DateTime.UtcNow < _nextRecoveryUtc)
        {
            return;
        }

        if (!await _pipelineGate.WaitAsync(0, stopping).ConfigureAwait(false))
            return;

        string? recoveryReason = null;
        try
        {
            ObsReplayEngine? engine = _obs;
            if (engine is null)
            {
                recoveryReason = Localization.Text(
                    "L.Recovery.ModuleStopped");
            }
            else
            {
                bool checkHealth = DateTime.UtcNow - _pipelineStartedUtc >=
                                   TimeSpan.FromSeconds(8);
                (bool healthy, string? description, bool changed, int monitorIndex) =
                    await RunOnObsThreadAsync(() =>
                    {
                        stopping.ThrowIfCancellationRequested();
                        bool sourceChanged = engine.RefreshCaptureState();
                        return (
                            checkHealth ? engine.IsHealthy : true,
                            engine.Description,
                            sourceChanged,
                            engine.CaptureMonitorIndex);
                    }).ConfigureAwait(false);
                stopping.ThrowIfCancellationRequested();
                SynchronizeCaptureMonitor(engine, changed, monitorIndex);
                if (healthy)
                    _captureDescription = description;
                else
                    recoveryReason = Localization.Text(
                        "L.Recovery.NoFrames");
            }
        }
        finally
        {
            _pipelineGate.Release();
        }

        if (recoveryReason is not null)
            _ = RecoverPipelineSafeAsync(recoveryReason);
        else
            UpdateUiState();
    }

    private void OnPipelineFault(ObsReplayEngine source, string reason)
    {
        _ = Task.Run(async () =>
        {
            if (Volatile.Read(ref _exiting) == 0 && ReferenceEquals(source, _obs))
                await RecoverPipelineSafeAsync(reason).ConfigureAwait(false);
        });
    }

    private async Task RecoverPipelineSafeAsync(string reason)
    {
        try
        {
            await RecoverPipelineAsync(reason);
        }
        catch (Exception exception)
        {
            Log.Write($"Pipeline recovery failed unexpectedly: {exception}");
            _pendingUiError = exception.Message;
            PostCaptureUi(() => _settingsWindow?.ShowError(
                Localization.Text("L.Notify.RecoveryFailedTitle"),
                exception.Message));
        }
    }

    private async Task RecoverPipelineAsync(string reason)
    {
        if (Volatile.Read(ref _exiting) != 0 || _config?.ReplayEnabled != true ||
            DateTime.UtcNow < _nextRecoveryUtc ||
            Interlocked.Exchange(ref _recoveryInProgress, 1) != 0)
        {
            return;
        }

        bool gateHeld = false;
        try
        {
            UpdateReplayIndicator();
            await _pipelineGate.WaitAsync();
            gateHeld = true;
            if (Volatile.Read(ref _exiting) != 0 || _config?.ReplayEnabled != true)
                return;

            Log.Write($"Watchdog: {reason}");
            Log.Event(DiagnosticLevel.Warning, "Capture", "capture.recovery-request", new
            {
                reason, failures = _recoveryFailures, state = _obs?.CachedDiagnosticState,
                saving = Volatile.Read(ref _saving) != 0,
            });
            ShowOverlayNotification(
                "↻",
                Localization.Text("L.Notify.RecoveryTitle"),
                reason,
                OverlayTone.Warning);
            Task shutdownTask;
#if DEBUG
            shutdownTask = _qaRecoveryShutdownOverride ?? StopPipelineCoreAsync();
            TimeSpan shutdownTimeout = _qaRecoveryShutdownOverride is null
                ? PipelineRecoveryShutdownTimeout
                : TimeSpan.FromMilliseconds(500);
#else
            shutdownTask = StopPipelineCoreAsync();
            TimeSpan shutdownTimeout = PipelineRecoveryShutdownTimeout;
#endif
            await WaitForRecoveryShutdownAsync(
                shutdownTask,
                shutdownTimeout,
                reason);

            if (await TryStartPipelineCoreAsync(showError: false))
            {
                _recoveryFailures = 0;
                _nextRecoveryUtc = DateTime.MinValue;
                ShowOverlayNotification(
                    "✓",
                    Localization.Text("L.Notify.RecoveredTitle"),
                    Localization.Text("L.Notify.RecoveredDetail"),
                    OverlayTone.Success);
                return;
            }

            _recoveryFailures++;
            int delaySeconds = _recoveryFailures switch
            {
                1 => 3,
                2 => 5,
                3 => 10,
                _ => 30,
            };
            _nextRecoveryUtc = DateTime.UtcNow.AddSeconds(delaySeconds);
            string message = Localization.Format(
                "L.Notify.ReasonRetry",
                reason,
                delaySeconds);
            _pendingUiError = message;
            PostCaptureUi(() =>
            {
                _settingsWindow?.UpdateRecoveryState(Localization.Format("L.Notify.RetryIn", delaySeconds));
                _settingsWindow?.ShowError(Localization.Text("L.Notify.RecoveryFailedTitle"), message);
            });
            ShowOverlayNotification(
                "!",
                Localization.Text("L.Notify.RecoveryUnavailableTitle"),
                Localization.Format("L.Notify.RetryIn", delaySeconds),
                OverlayTone.Error);
        }
        finally
        {
            if (gateHeld)
                _pipelineGate.Release();
            Interlocked.Exchange(ref _recoveryInProgress, 0);
            UpdateReplayIndicator();
        }
    }

    private void CreateTrayIcon()
    {
        var menu = new ContextMenu
        {
            Style = (Style)FindResource("TrayMenu"),
        };

        _saveMenuItem = CreateMenuItem(
            Localization.Text(
                string.Equals(
                    _config!.CaptureMode,
                    "recording",
                    StringComparison.Ordinal)
                    ? "L.Tray.ToggleRecording"
                    : "L.Tray.Save"),
            _config!.Hotkey);
        _saveMenuItem.Click += (_, _) => SaveReplay("tray");
        menu.Items.Add(_saveMenuItem);

        _toggleMenuItem = CreateMenuItem(
            Localization.Text("L.Tray.Toggle"),
            _config.ToggleReplayHotkey);
        _toggleMenuItem.Click += (_, _) => ToggleReplayFromHotkey();
        menu.Items.Add(_toggleMenuItem);

        _openFolderMenuItem = CreateMenuItem(
            Localization.Text("L.Tray.OpenFolder"));
        _openFolderMenuItem.Click += async (_, _) => await OpenOutputFolderAsync();
        menu.Items.Add(_openFolderMenuItem);

        _settingsMenuItem = CreateMenuItem(
            Localization.Text("L.Tray.OpenApp"));
        _settingsMenuItem.Click += (_, _) => OpenSettings();
        menu.Items.Add(_settingsMenuItem);
        menu.Items.Add(new Separator
        {
            Style = (Style)FindResource("TrayMenuSeparator"),
        });

        _exitMenuItem = CreateMenuItem(Localization.Text("L.Tray.Exit"));
        _exitMenuItem.Click += (_, _) => _ = RequestShutdownAsync();
        menu.Items.Add(_exitMenuItem);

        _tray = new TaskbarIcon
        {
            Icon = CreateIcon("CaptailInactive.ico"),
            ToolTipText = Localization.Text("L.Brand"),
            ContextMenu = menu,
            DoubleClickCommand = new ActionCommand(OpenSettings),
        };
        _trayActiveState = false;
        // Captail performs continuous real-time capture. H.NotifyIcon enables
        // Windows Efficiency Mode by default, which can throttle WPF rendering
        // after background sign-in and leave shell surfaces stale.
        _tray.ForceCreate(enablesEfficiencyMode: false);
        UpdateUiState();
    }

    private MenuItem CreateMenuItem(string header, string gesture = "") =>
        new()
        {
            Header = header,
            InputGestureText = gesture,
            Style = (Style)FindResource("TrayMenuItem"),
        };

    private void ShowOverlayNotification(
        string glyph,
        string title,
        string detail,
        OverlayTone tone,
        int durationMilliseconds = 3200)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => ShowOverlayNotification(
                glyph,
                title,
                detail,
                tone,
                durationMilliseconds));
            return;
        }

        _overlayNotification ??= new OverlayNotificationWindow();
        _overlayNotification.ShowNotification(
            glyph,
            title,
            detail,
            tone,
            durationMilliseconds);
    }

    private void OpenSettings()
    {
        if (_settingsWindow is not null)
        {
            if (_settingsWindow.WindowState == WindowState.Minimized)
                _settingsWindow.WindowState = WindowState.Normal;
            _settingsWindow.Activate();
            return;
        }

        EncoderCapabilities capabilities = _capabilities ?? EncoderCapabilities.Preview();
        _settingsWindow = new SettingsWindow(
            _config!,
            IsReplayRunning,
            SaveReplay,
            SetReplayEnabledAsync,
            SetAudioSourcesAsync,
            ApplySettingsAsync,
            capabilities,
            _processAudioAvailability,
            CheckForUpdatesAsync,
            PrepareAndLaunchUpdateAsync);
        _settingsWindow.Closed += (_, _) =>
        {
            _settingsWindow = null;
            if (_uiOnly)
                Shutdown();
        };
        _settingsWindow.Show();
        _settingsWindow.Activate();
        if (_config!.ReplayEnabled != true &&
            (_capabilities is null ||
             !string.IsNullOrWhiteSpace(_capabilities.ProbeError)))
        {
            _ = EnsureCapabilitiesSafeAsync();
        }
        if (!string.IsNullOrWhiteSpace(_pendingUiError))
        {
            _settingsWindow.ShowError(
                Localization.Text("L.Error.Attention"),
                _pendingUiError);
            _pendingUiError = null;
        }
    }

    private Task<UpdateRelease?> CheckForUpdatesAsync(
        bool force,
        CancellationToken cancellationToken)
    {
        if (AppDistribution.IsMicrosoftStore)
            return Task.FromResult<UpdateRelease?>(null);

#if DEBUG
        if (_qaUpdateAvailable)
        {
            var asset = new UpdateAsset(
                "qa",
                new Uri("https://github.com/FaulMit/captail"),
                1,
                $"sha256:{new string('0', 64)}");
            return Task.FromResult<UpdateRelease?>(
                new UpdateRelease(
                    new Version(0, 2, 2),
                    "v0.2.3",
                    new Uri(
                        "https://github.com/FaulMit/captail/releases/tag/v0.2.3"),
                    true,
                    asset,
                    asset,
                    null));
        }
#endif
        return _updateService.CheckAsync(force, cancellationToken);
    }

    private async Task PrepareAndLaunchUpdateAsync(
        UpdateRelease release,
        IProgress<int> progress,
        CancellationToken cancellationToken)
    {
        PreparedUpdate update = await _updateService.PrepareAsync(
            release,
            progress,
            cancellationToken);
        UpdateService.Launch(update);

        _updateShutdownTimer?.Stop();
        _updateShutdownTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(450),
        };
        _updateShutdownTimer.Tick += (_, _) =>
        {
            _updateShutdownTimer?.Stop();
            _updateShutdownTimer = null;
            _ = RequestShutdownAsync();
        };
        _updateShutdownTimer.Start();
    }

    private async Task EnsureCapabilitiesAsync()
    {
        if (_capabilities is not null &&
            string.IsNullOrWhiteSpace(_capabilities.ProbeError))
        {
            return;
        }

        if (!await _pipelineGate.WaitAsync(0))
            return;

        try
        {
            _capabilities = await RunOnObsThreadAsync(
                () => ObsReplayEngine.ProbeCapabilities(_config!));
        }
        finally
        {
            _pipelineGate.Release();
        }
        if (_uiOnly && !string.IsNullOrWhiteSpace(_capabilities.ProbeError))
            _capabilities = EncoderCapabilities.Preview();

        if (!_capabilities.Supports(_config!.Codec) &&
            _capabilities.FallbackCodec() is string fallback)
        {
            _config.Codec = fallback;
            _config.Save();
        }
        UpdateUiState();
    }

    private async Task EnsureCapabilitiesSafeAsync()
    {
        try
        {
            await EnsureCapabilitiesAsync();
        }
        catch (Exception exception)
        {
            Log.Write($"GPU capability refresh failed: {exception}");
            _settingsWindow?.ShowError(
                Localization.Text("L.Error.Attention"),
                exception.Message);
        }
    }

    private async Task OpenOutputFolderAsync()
    {
        try
        {
            string outputDirectory = _config!.OutputDirectory;
            await Task.Run(() => Directory.CreateDirectory(outputDirectory));
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                ArgumentList = { outputDirectory },
                UseShellExecute = true,
            });
        }
        catch (Exception exception)
        {
            Log.Write($"Open output folder failed: {exception}");
            ShowOverlayNotification(
                "!",
                Localization.Text("L.Error.FolderTitle"),
                exception.Message,
                OverlayTone.Error);
        }
    }

    private Task<bool> SetReplayEnabledAsync(bool enabled) =>
        SetReplayEnabledGuardedAsync(enabled);

    private async Task<bool> SetReplayEnabledGuardedAsync(bool? requestedState)
    {
        Log.Event(DiagnosticLevel.Info, "Capture", "capture.toggle-request",
            new { requestedState, running = IsReplayRunning, configuration = _config is null ? null : AppDiagnostics.Configuration(_config) });
        await _pipelineGate.WaitAsync();
        bool enabled = requestedState ?? !_config!.ReplayEnabled;
        bool previousEnabled = _config!.ReplayEnabled;
        bool wasRunning = IsReplayRunning;
        try
        {
            return await SetReplayEnabledCoreAsync(enabled);
        }
        catch (Exception exception)
        {
            Log.Write($"Replay toggle failed; rolling back: {exception}");
            _config.ReplayEnabled = previousEnabled;
            SaveRollbackConfig("replay toggle");
            if (wasRunning && !IsReplayRunning)
                await TryStartPipelineCoreAsync(showError: false);
            else if (!wasRunning && IsReplayRunning)
                await StopPipelineCoreAsync();
            UpdateUiState();
            _settingsWindow?.ShowError(
                Localization.Text("L.Error.Attention"),
                exception.Message);
            return IsReplayRunning;
        }
        finally
        {
            _pipelineGate.Release();
        }
    }

    private async Task<bool> SetReplayEnabledCoreAsync(bool enabled)
    {
        if (enabled)
        {
            bool started = await TryStartPipelineCoreAsync(showError: true);
            if (started)
            {
                _config!.ReplayEnabled = true;
                _config.Save();
                bool recordingMode = string.Equals(
                    _config.CaptureMode,
                    "recording",
                    StringComparison.Ordinal);
                ShowOverlayNotification(
                    "●",
                    Localization.Text(
                        recordingMode
                            ? "L.Notify.RecordingStartedTitle"
                            : "L.Notify.EnabledTitle"),
                    recordingMode
                        ? Localization.Text("L.Notify.RecordingStartedDetail")
                        : Localization.Format(
                            "L.Status.BufferLast",
                            FormatDuration(_config.BufferSeconds)),
                    OverlayTone.Success);
            }
            return started;
        }

        await StopPipelineCoreAsync();
        _config!.ReplayEnabled = false;
        _config.Save();
        _nextRecoveryUtc = DateTime.MinValue;
        _recoveryFailures = 0;
        UpdateUiState();
        bool stoppedRecording = string.Equals(
            _config.CaptureMode,
            "recording",
            StringComparison.Ordinal);
        ShowOverlayNotification(
            "■",
            Localization.Text(
                stoppedRecording
                    ? "L.Notify.RecordingSavedTitle"
                    : "L.Notify.DisabledTitle"),
            Localization.Text(
                stoppedRecording
                    ? "L.Notify.RecordingSavedDetail"
                    : "L.Notify.DisabledDetail"),
            OverlayTone.Neutral);
        return false;
    }

    private async Task<bool> SetAudioSourcesAsync(
        bool captureSystemAudio,
        bool captureMicrophone,
        string systemAudioDeviceId,
        string microphoneDeviceId)
    {
        await _pipelineGate.WaitAsync();
        Config previous = _config!.Clone();
        bool wasRunning = IsReplayRunning;
        try
        {
            if (previous.CaptureSystemAudio == captureSystemAudio &&
                previous.CaptureMicrophone == captureMicrophone &&
                previous.SystemAudioDeviceId == systemAudioDeviceId &&
                previous.MicrophoneDeviceId == microphoneDeviceId)
            {
                return true;
            }

            _config.CaptureSystemAudio = captureSystemAudio;
            _config.CaptureMicrophone = captureMicrophone;
            _config.SystemAudioDeviceId = systemAudioDeviceId;
            _config.MicrophoneDeviceId = microphoneDeviceId;
            _config.Normalize();

            if (!IsReplayRunning)
            {
                _config.Save();
                UpdateUiState();
                return true;
            }

            await StopPipelineCoreAsync();
            if (await TryStartPipelineCoreAsync(showError: true))
            {
                _config.Save();
                return true;
            }
            throw new InvalidOperationException(
                Localization.Text("L.Error.AudioSourceMessage"));
        }
        catch (Exception exception)
        {
            Log.Write($"Audio source change failed; rolling back: {exception}");
            if (IsReplayRunning)
                await StopPipelineCoreAsync();
            _config.CopyFrom(previous);
            SaveRollbackConfig("audio source change");
            if (wasRunning)
                await TryStartPipelineCoreAsync(showError: false);
            UpdateUiState();
            return false;
        }
        finally
        {
            _pipelineGate.Release();
        }
    }

    private async Task WaitForRecoveryShutdownAsync(
        Task shutdownTask,
        TimeSpan timeout,
        string reason)
    {
        Task completed = await Task.WhenAny(shutdownTask, Task.Delay(timeout));
        if (ReferenceEquals(completed, shutdownTask))
        {
            await shutdownTask;
            return;
        }

        Log.Write(
            $"OBS pipeline shutdown timed out after {timeout.TotalSeconds:0.#}s " +
            $"during recovery: {reason}");
        if (TryRestartAfterHungCaptureRecovery(reason))
            return;

        throw new TimeoutException(
            Localization.Text("L.Notify.RecoveryUnavailableTitle"));
    }

    private bool TryRestartAfterHungCaptureRecovery(string reason)
    {
        if (_startedAfterCaptureRecovery &&
            DateTime.UtcNow - _applicationStartedUtc < RecoveryRestartLoopWindow)
        {
            Log.Write(
                "Capture recovery restart suppressed to prevent a restart loop.");
            return false;
        }

        string? executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable) ||
            !File.Exists(executable))
        {
            Log.Write("Capture recovery restart executable is unavailable.");
            return false;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add(
            CaptureRecoveryParentArgument + Environment.ProcessId);
        startInfo.ArgumentList.Add("--background");
#if DEBUG
        if (!string.IsNullOrWhiteSpace(_qaGpuRecoveryToken))
        {
            startInfo.ArgumentList.Add(
                "--qa-gpu-recovery-child=" + _qaGpuRecoveryToken);
        }
#endif

        if (Interlocked.CompareExchange(ref _captureRecoveryRestartRequested, 1, 0) != 0)
            return true;
        try
        {
            if (Process.Start(startInfo) is null)
            {
                Interlocked.Exchange(ref _captureRecoveryRestartRequested, 0);
                Log.Write("Capture recovery restart process did not start.");
                return false;
            }
        }
        catch (Exception exception)
        {
            Interlocked.Exchange(ref _captureRecoveryRestartRequested, 0);
            Log.Write(
                "Capture recovery restart process failed: " +
                exception.Message);
            return false;
        }

        Log.Write(
            "Capture recovery restart requested after hung OBS shutdown: " +
            reason);
        // Native libobs teardown is already hung. Graceful WPF shutdown would call
        // the same worker again and prevent the replacement process from acquiring the mutex.
        Environment.Exit(22);
        return true;
    }

    private async Task<bool> ApplySettingsAsync(
        Config candidate,
        bool? autostartEnabled)
    {
        candidate.Normalize();
        Log.Event(DiagnosticLevel.Info, "Settings", "configuration.apply-request", AppDiagnostics.Configuration(candidate));
        if (_uiOnly)
        {
            _config!.CopyFrom(candidate);
            ApplyAccent(_config.AccentColor);
            _recordingIndicator?.RefreshAccent();
            _config.Save();
            UpdateUiState();
#if DEBUG
            if (_recordingIndicator is not null)
            {
                _recordingIndicator.SetPlacement(
                    _config.RecordingIndicatorPosition,
                    _config.RecordingIndicatorOnSecondMonitor);
                _recordingIndicator.SetGameDetected(false);
                if (_config.ShowRecordingIndicator)
                {
                    _recordingIndicator.SetState(
                        ReplayIndicatorState.Active);
                }
                else
                {
                    _recordingIndicator.HideIndicator();
                }
            }
#endif
            return true;
        }

        await _pipelineGate.WaitAsync();
        Config previous = _config!.Clone();
        bool? previousAutostart = null;
        bool wasRunning = IsReplayRunning;
        bool pipelineChanged = !previous.PipelineEquals(candidate);
        bool pipelineTouched = false;
        try
        {
            if (autostartEnabled.HasValue)
                previousAutostart = await Autostart.IsEnabledAsync();
            ApplyHotkeys(candidate);

            bool mustStop = wasRunning &&
                (!candidate.ReplayEnabled || pipelineChanged);
            if (mustStop)
            {
                pipelineTouched = true;
                await StopPipelineCoreAsync();
            }

            _config.CopyFrom(candidate);
            ApplyAccent(_config.AccentColor);
            _recordingIndicator?.RefreshAccent();
            bool mustStart = candidate.ReplayEnabled &&
                (!wasRunning || pipelineChanged);
            if (mustStart)
            {
                pipelineTouched = true;
                if (!await TryStartPipelineCoreAsync(showError: true))
                    throw new InvalidOperationException(
                        Localization.Text("L.Engine.BufferStartFailed"));
            }

            if (autostartEnabled is bool enableAutostart)
                await Autostart.SetEnabledAsync(enableAutostart);
            _config.Save();
            AppDiagnostics.SetOutputDirectory(_config.OutputDirectory);
            UpdateUiState();

            bool recordingMode = string.Equals(
                _config.CaptureMode,
                "recording",
                StringComparison.Ordinal);
            ShowOverlayNotification(
                "✓",
                Localization.Text("L.Notify.SettingsApplied"),
                _config.ReplayEnabled
                    ? $"{_obs!.ActiveCodec.ToUpperInvariant()} · " +
                      $"{_config.FrameRate} FPS" +
                      (recordingMode
                          ? " · REC"
                          : $" · {FormatDuration(_config.BufferSeconds)}")
                    : Localization.Text("L.Status.Disabled"),
                OverlayTone.Success);
            return true;
        }
        catch (Exception exception)
        {
            Log.Write($"Apply settings failed; rolling back: {exception}");
            if (pipelineTouched && IsReplayRunning)
                await StopPipelineCoreAsync();

            _config.CopyFrom(previous);
            ApplyAccent(_config.AccentColor);
            _recordingIndicator?.RefreshAccent();
            SaveRollbackConfig("settings apply");
            try
            {
                ApplyHotkeys(previous);
            }
            catch (Exception rollbackException)
            {
                Log.Write($"Hotkey rollback failed: {rollbackException}");
            }
            try
            {
                if (previousAutostart is bool restoreAutostart)
                    await Autostart.SetEnabledAsync(restoreAutostart);
            }
            catch (Exception rollbackException)
            {
                Log.Write($"Autostart rollback failed: {rollbackException}");
            }
            if (wasRunning && !IsReplayRunning)
                await TryStartPipelineCoreAsync(showError: false);

            UpdateUiState();
            _settingsWindow?.ShowError(
                Localization.Text("L.Error.Attention"),
                exception.Message);
            return false;
        }
        finally
        {
            _pipelineGate.Release();
        }
    }

    private void ApplyHotkeys(Config config)
    {
        if (_hotkeys is null)
        {
            _hotkeys = new HotkeyManager(
                config.Hotkey, config.ToggleReplayHotkey, config.QuickPanelHotkey,
                config.InstantScreenshotsEnabled ? config.ScreenshotHotkey : null);
            SubscribeHotkeys();
        }
        else
        {
            _hotkeys.Rebind(
                config.Hotkey, config.ToggleReplayHotkey, config.QuickPanelHotkey,
                config.InstantScreenshotsEnabled ? config.ScreenshotHotkey : null);
        }
        _boundHotkey = config.Hotkey;
        _boundToggleHotkey = config.ToggleReplayHotkey;
    }

    private void SaveRollbackConfig(string operation)
    {
        try
        {
            _config!.Save();
        }
        catch (Exception exception)
        {
            Log.Write($"Could not persist {operation} rollback: {exception}");
        }
    }

    private void PostCaptureUi(Action action)
    {
        if (Volatile.Read(ref _exiting) != 0 ||
            Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        if (Dispatcher.CheckAccess()) action();
        else Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (Volatile.Read(ref _exiting) == 0) action();
        });
    }

    private void UpdateUiState()
    {
        if (!Dispatcher.CheckAccess())
        {
            if (Interlocked.Exchange(ref _uiStateUpdatePending, 1) == 0)
                PostCaptureUi(() =>
                {
                    Interlocked.Exchange(ref _uiStateUpdatePending, 0);
                    UpdateUiState();
                });
            return;
        }
        bool active = IsReplayRunning;
        bool recordingMode = string.Equals(
            _config?.CaptureMode,
            "recording",
            StringComparison.Ordinal);
        string codec = _obs?.ActiveCodec ?? _config?.Codec ?? "h264";
        int availableReplaySeconds = active
            ? _captureMonitor is null
                ? _obs?.AvailableReplaySeconds ?? _config!.BufferSeconds
                : Volatile.Read(ref _availableReplaySeconds)
            : 0;
        if (_capabilities is not null)
            _settingsWindow?.UpdateCapabilities(_capabilities);
        _settingsWindow?.UpdateRuntimeState(
            active,
            codec,
            _captureDescription,
            availableReplaySeconds);
        _quickPanel?.Refresh();
        if (_tray is not null)
        {
            if (_trayActiveState != active)
            {
                _tray.Icon = CreateIcon(
                    active
                        ? ThemeManager.IconAssetName(_config?.AccentColor)
                        : "CaptailInactive.ico");
                _trayActiveState = active;
            }
            _tray.ToolTipText = active
                ? recordingMode
                    ? Localization.Text("L.Tray.Recording")
                    : Localization.Format(
                        "L.Tray.Active",
                        FormatDuration(_config!.BufferSeconds))
                : Localization.Text("L.Tray.Disabled");
        }
        if (_saveMenuItem is not null)
        {
            _saveMenuItem.Header = Localization.Text(
                recordingMode ? "L.Tray.ToggleRecording" : "L.Tray.Save");
            _saveMenuItem.InputGestureText = _config?.Hotkey ?? "";
            _saveMenuItem.IsEnabled = recordingMode ||
                                      (active && availableReplaySeconds > 0);
        }
        if (_toggleMenuItem is not null)
            _toggleMenuItem.InputGestureText =
                _config?.ToggleReplayHotkey ?? "";
        UpdateReplayIndicator();
    }

    private void UpdateReplayIndicator()
    {
        if (!Dispatcher.CheckAccess())
        {
            PostCaptureUi(UpdateReplayIndicator);
            return;
        }
        if (_uiOnly || Volatile.Read(ref _exiting) != 0 ||
            _config?.ShowRecordingIndicator != true ||
            _config.ReplayEnabled != true)
        {
            _recordingIndicator?.HideIndicator();
            return;
        }

        _recordingIndicator ??= new ReplayStatusIndicatorWindow();
        _recordingIndicator.SetPlacement(
            _config.RecordingIndicatorPosition,
            _config.RecordingIndicatorOnSecondMonitor);
        _recordingIndicator.SetGameDetected(
            IsReplayRunning &&
            !string.IsNullOrWhiteSpace(_obs?.ActiveGameExecutable));
        ReplayIndicatorState state =
            Interlocked.CompareExchange(ref _recoveryInProgress, 0, 0) != 0
                ? ReplayIndicatorState.Recovering
                : IsReplayRunning
                    ? ReplayIndicatorState.Active
                    : ReplayIndicatorState.Error;
        _recordingIndicator.SetState(state);
    }

    private void ShowReplaySavedIndicator()
    {
        if (_uiOnly || _config?.ShowRecordingIndicator != true ||
            !IsReplayRunning || Volatile.Read(ref _exiting) != 0)
        {
            return;
        }

        _recordingIndicator ??= new ReplayStatusIndicatorWindow();
        _recordingIndicator.SetPlacement(
            _config.RecordingIndicatorPosition,
            _config.RecordingIndicatorOnSecondMonitor);
        _recordingIndicator.SetGameDetected(
            !string.IsNullOrWhiteSpace(_obs?.ActiveGameExecutable));
        _recordingIndicator.ShowTransient(
            ReplayIndicatorState.Saved,
            ReplayIndicatorState.Active,
            1500);
    }

    private void SaveReplay()
        => SaveReplay("ui");

    private void SaveReplay(string source)
    {
        Log.Event(DiagnosticLevel.Info, "Replay", "replay.request", new
        {
            source, running = IsReplayRunning, busy = Volatile.Read(ref _saving) != 0,
            exiting = Volatile.Read(ref _exiting) != 0, mode = _config?.CaptureMode,
            diskPreference = _config?.DiskReplayBufferEnabled,
        });
        if (string.Equals(
                _config?.CaptureMode,
                "recording",
                StringComparison.Ordinal))
        {
            _ = SetReplayEnabledGuardedAsync(IsReplayRunning ? false : true);
            return;
        }
        ObsReplayEngine? engine = _obs;
        if (engine is null || !IsReplayRunning ||
            Volatile.Read(ref _exiting) != 0)
        {
            ShowOverlayNotification(
                "!",
                Localization.Text("L.Notify.ReplayOff"),
                Localization.Text("L.Notify.EnableBeforeSave"),
                OverlayTone.Warning);
            return;
        }
        if (Interlocked.Exchange(ref _saving, 1) == 1)
        {
            Log.Event(DiagnosticLevel.Warning, "Replay", "replay.request-ignored", new { reason = "save-in-progress", source });
            return;
        }
        _ = SaveReplayCoreAsync(engine);
    }

    private async Task SaveReplayCoreAsync(ObsReplayEngine engine)
    {
        using var diagnostic = Log.BeginOperation("replay.save", new
        {
            configuration = AppDiagnostics.Configuration(_config!),
            engine = engine.CachedDiagnosticState,
        });
        try
        {
            int availableReplaySeconds = Math.Max(
                1,
                Math.Min(
                    _config!.BufferSeconds,
                    engine.AvailableReplaySeconds));
            // Shown immediately so the user sees progress; replaced by the result
            // notification once the file is on disk. The long duration is a safety
            // net — the "saved"/"failed" notification supersedes it well before then.
            ShowOverlayNotification(
                "⟳",
                Localization.Text("L.Notify.Saving"),
                Localization.Format(
                    "L.Notify.SavingDetail",
                    FormatDuration(availableReplaySeconds)),
                OverlayTone.Neutral,
                30_000);
            string path = await SaveReplayGuardedAsync(engine, diagnostic);
            diagnostic.Complete(new { path, bytes = Log.FileSize(path) });
            _settingsWindow?.NotifyReplaySaved(path);
            ShowReplaySavedIndicator();
            ShowOverlayNotification(
                "✓",
                Localization.Text("L.Notify.Saved"),
                Path.GetFileName(path),
                OverlayTone.Success);
        }
        catch (Exception exception)
        {
            diagnostic.Fail(exception);
            Log.Write($"Replay save failed: {exception}");
            ShowOverlayNotification(
                "!",
                Localization.Text("L.Notify.SaveError"),
                exception.Message,
                OverlayTone.Error);
        }
        finally
        {
            Interlocked.Exchange(ref _saving, 0);
        }
    }

    private async Task<string> SaveReplayGuardedAsync(ObsReplayEngine engine, DiagnosticOperation? diagnostic = null)
    {
        diagnostic?.Stage("wait-pipeline-gate");
        await _pipelineGate.WaitAsync().ConfigureAwait(false);
        try
        {
            diagnostic?.Stage("pipeline-gate-acquired");
            if (!ReferenceEquals(engine, _obs) || !IsReplayRunning ||
                Volatile.Read(ref _exiting) != 0)
            {
                throw new InvalidOperationException(
                    Localization.Text("L.Notify.EnableBeforeSave"));
            }
            ReplaySaveOperation operation = await RunOnObsThreadAsync(
                    () =>
                    {
                        engine.WriteDiagnosticState("before-save");
                        return engine.BeginSaveReplay();
                    })
                .ConfigureAwait(false);
#if DEBUG
            if (_qaFailReplaySaveCompletion)
                operation = operation with { Completion = FailReplaySaveCompletionForQaAsync(operation.Completion) };
#endif
            diagnostic?.Stage("wait-file-completion");
            string path = await operation.Completion.ConfigureAwait(false);
            if (!_config!.DiskReplayBufferEnabled)
            {
                // OBS may signal "saved" even if its muxer fails while closing the file.
                diagnostic?.Stage("validate-file");
                TimeSpan duration = await new FfmpegAdapter().ReadDurationAsync(path)
                    .ConfigureAwait(false);
                if (duration <= TimeSpan.Zero)
                    throw new IOException("The saved replay has no duration.");
            }
            try
            {
                diagnostic?.Stage("advance-window");
                await RunOnObsThreadAsync(() => engine.ResetReplayWindow(operation))
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                Log.Write($"Could not reset the replay window after saving: {exception}");
            }
            try
            {
                diagnostic?.Stage("route-file", new { path, operation.GameExecutable });
                return ReplayPaths.RouteSavedReplay(
                    _config,
                    path,
                    operation.GameExecutable);
            }
            catch (Exception exception)
            {
                Log.Write($"Could not route replay into game folder: {exception}");
                return path;
            }
        }
        finally
        {
            _pipelineGate.Release();
        }
    }

#if DEBUG
    private void RunReplayRoutingTest()
    {
        try
        {
            string? automaticGame =
                ObsReplayEngine.ResolveReplayGameExecutable(
                    isAutomaticCapture: true,
                    automaticGameIdentified: true,
                    activeGameExecutable: @"C:\Games\Counter-Strike 2\cs2.exe",
                    isGameHooked: true,
                    hookedExecutable: @"C:\Users\User\Telegram.exe");
            string? automaticDesktop =
                ObsReplayEngine.ResolveReplayGameExecutable(
                    isAutomaticCapture: true,
                    automaticGameIdentified: false,
                    activeGameExecutable: "",
                    isGameHooked: true,
                    hookedExecutable: @"C:\Users\User\Telegram.exe");
            string? manualGame =
                ObsReplayEngine.ResolveReplayGameExecutable(
                    isAutomaticCapture: false,
                    automaticGameIdentified: false,
                    activeGameExecutable: @"C:\Games\Counter-Strike 2\cs2.exe",
                    isGameHooked: true,
                    hookedExecutable: @"C:\Games\Counter-Strike 2\cs2.exe");
            string? noHook =
                ObsReplayEngine.ResolveReplayGameExecutable(
                    isAutomaticCapture: false,
                    automaticGameIdentified: false,
                    activeGameExecutable: "",
                    isGameHooked: false,
                    hookedExecutable: "");

            string root = Path.Combine(
                Path.GetTempPath(),
                "Captail",
                $"routing_{Environment.ProcessId}");
            Directory.CreateDirectory(root);
            var config = new Config
            {
                OrganizeReplaysByGame = true,
                OutputDirectory = root,
            };
            string automaticSource = Path.Combine(root, "automatic.mkv");
            string desktopSource = Path.Combine(root, "desktop.mkv");
            string manualSource = Path.Combine(root, "manual.mkv");
            File.WriteAllBytes(automaticSource, [1]);
            File.WriteAllBytes(desktopSource, [2]);
            File.WriteAllBytes(manualSource, [3]);
            string automaticDestination = ReplayPaths.RouteSavedReplay(
                config,
                automaticSource,
                automaticGame);
            string desktopDestination = ReplayPaths.RouteSavedReplay(
                config,
                desktopSource,
                automaticDesktop);
            string manualDestination = ReplayPaths.RouteSavedReplay(
                config,
                manualSource,
                manualGame);

            bool passed =
                string.Equals(
                    Path.GetFileName(automaticGame),
                    "cs2.exe",
                    StringComparison.OrdinalIgnoreCase) &&
                automaticDesktop is null &&
                string.Equals(
                    Path.GetFileName(manualGame),
                    "cs2.exe",
                    StringComparison.OrdinalIgnoreCase) &&
                noHook is null &&
                string.Equals(
                    Path.GetFileName(Path.GetDirectoryName(
                        automaticDestination)),
                    "Counter-Strike 2",
                    StringComparison.OrdinalIgnoreCase) &&
                string.Equals(
                    Path.GetDirectoryName(desktopDestination),
                    root,
                    StringComparison.OrdinalIgnoreCase) &&
                string.Equals(
                    Path.GetFileName(Path.GetDirectoryName(manualDestination)),
                    "Counter-Strike 2",
                    StringComparison.OrdinalIgnoreCase);
            Log.Write(
                $"REPLAY_ROUTING_TEST {(passed ? "PASS" : "FAIL")}: " +
                $"autoGame={automaticGame}, autoDesktop={automaticDesktop}, " +
                $"manual={manualGame}, noHook={noHook}, " +
                $"autoFolder={Path.GetDirectoryName(automaticDestination)}, " +
                $"desktopFolder={Path.GetDirectoryName(desktopDestination)}");
            Directory.Delete(root, recursive: true);
            Shutdown(passed ? 0 : 24);
        }
        catch (Exception exception)
        {
            Log.Write($"REPLAY_ROUTING_TEST FAIL: {exception}");
            Shutdown(24);
        }
    }

    private static async Task<string> FailReplaySaveCompletionForQaAsync(Task<string> completion)
    {
        await completion.ConfigureAwait(false);
        throw new IOException(QaReplaySaveFailure);
    }

    private async void RunReplaySegmentsTest(bool diskReplay, bool failSave)
    {
        try
        {
            string root = Path.Combine(
                Path.GetTempPath(),
                "Captail",
                $"obs_segments_{Environment.ProcessId}");
            _config = new Config
            {
                ReplayEnabled = true,
                BufferSeconds = 15,
                DiskReplayBufferEnabled = diskReplay,
                FrameRate = 30,
                BitrateMbps = 8,
                Codec = "h264",
                CaptureSource = "desktop",
                CaptureSystemAudio = false,
                CaptureMicrophone = false,
                OutputDirectory = root,
            };
            if (!await TryStartPipelineAsync(showError: false))
            {
                throw new InvalidOperationException(
                    "The replay segment pipeline did not start.");
            }

            await Task.Delay(TimeSpan.FromSeconds(6));
            int beforeFailure = 0;
            if (failSave)
            {
                beforeFailure = await RunOnObsThreadAsync(() => _obs!.AvailableReplaySeconds);
                if (beforeFailure < 4)
                    throw new InvalidOperationException($"Insufficient replay history for QA: {beforeFailure}s.");

                _qaFailReplaySaveCompletion = true;
                try
                {
                    await SaveReplayGuardedAsync(_obs!);
                    throw new InvalidOperationException("The injected save failure was not observed.");
                }
                catch (IOException exception) when (exception.Message == QaReplaySaveFailure)
                {
                    int afterFailure = await RunOnObsThreadAsync(() => _obs!.AvailableReplaySeconds);
                    Log.Write($"OBS_FAILED_SAVE_TEST disk={diskReplay}, before={beforeFailure}s, after={afterFailure}s");
                    if (afterFailure < beforeFailure)
                        throw new InvalidOperationException("The failed save discarded replay history.");
                }
                finally
                {
                    _qaFailReplaySaveCompletion = false;
                }
            }

            string first = await SaveReplayGuardedAsync(_obs!);
            if (failSave)
            {
                TimeSpan retryDuration = await new FfmpegAdapter().ReadDurationAsync(first);
                Log.Write($"OBS_FAILED_SAVE_TEST disk={diskReplay}, retry={retryDuration.TotalSeconds:F2}s");
                if (retryDuration.TotalSeconds < beforeFailure - 1)
                    throw new InvalidOperationException("The retry did not contain the buffered footage.");
            }
            int availableAfterFirst = _obs!.AvailableReplaySeconds;
            await Task.Delay(TimeSpan.FromSeconds(3));
            string second = await SaveReplayGuardedAsync(_obs);
            int availableAfterSecond = _obs.AvailableReplaySeconds;

            bool passed =
                File.Exists(first) &&
                File.Exists(second) &&
                new FileInfo(first).Length > 0 &&
                new FileInfo(second).Length > 0 &&
                availableAfterFirst <= 1 &&
                availableAfterSecond <= 1;
            Log.Write(
                $"OBS_SEGMENT_TEST {(passed ? "PASS" : "FAIL")}: " +
                $"disk={diskReplay}, first={first}, second={second}, " +
                $"availableAfterFirst={availableAfterFirst}s, " +
                $"availableAfterSecond={availableAfterSecond}s");
            await StopPipelineCoreAsync();
            Shutdown(passed ? 0 : 13);
        }
        catch (Exception exception)
        {
            Log.Write($"OBS_SEGMENT_TEST FAIL: {exception}");
            Shutdown(13);
        }
    }
#endif

    private void OnLanguageChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(OnLanguageChanged);
            return;
        }

        if (_saveMenuItem is not null)
            _saveMenuItem.Header = Localization.Text("L.Tray.Save");
        if (_toggleMenuItem is not null)
            _toggleMenuItem.Header = Localization.Text("L.Tray.Toggle");
        if (_openFolderMenuItem is not null)
            _openFolderMenuItem.Header = Localization.Text("L.Tray.OpenFolder");
        if (_settingsMenuItem is not null)
            _settingsMenuItem.Header = Localization.Text("L.Tray.OpenApp");
        if (_exitMenuItem is not null)
            _exitMenuItem.Header = Localization.Text("L.Tray.Exit");
        UpdateUiState();
    }

    private static string FormatDuration(int seconds) =>
        Localization.Format(
            seconds < 60 ? "L.Unit.Seconds" : "L.Unit.Minutes",
            seconds < 60 ? seconds : seconds / 60);

    private static Icon CreateIcon(string assetName)
    {
        using Stream stream = GetResourceStream(
            new Uri($"Assets/{assetName}", UriKind.Relative)).Stream;
        using var icon = new Icon(stream);
        return (Icon)icon.Clone();
    }

    private void ApplyAccent(string? accentName)
    {
        ThemeManager.ApplyAccent(accentName);
        ShortcutIconManager.Apply(accentName);
        _trayActiveState = null;
    }

    private static void ConfigureShellIdentity()
    {
        if (AppDistribution.IsMicrosoftStore)
            return;

        int result = SetCurrentProcessExplicitAppUserModelID(
            "FaulMit.Captail.Portable");
        if (result != 0)
        {
            Log.Write(
                $"Could not set portable shell identity: HRESULT 0x{result:X8}.");
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(
        string appId);

    private Task RunOnObsThreadAsync(Action action) =>
        Task.Factory.StartNew(
            action,
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach,
            _obsTaskScheduler);

    private Task<T> RunOnObsThreadAsync<T>(Func<T> action) =>
        Task.Factory.StartNew(
            action,
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach,
            _obsTaskScheduler);

    private async Task RequestShutdownAsync()
    {
        if (Interlocked.Exchange(ref _exiting, 1) != 0)
            return;

        if (Interlocked.Exchange(ref _captureMonitor, null) is { } captureMonitor)
            await captureMonitor.DisposeAsync();
        StopDisplayHdrMonitor();
        await _pipelineGate.WaitAsync();
        try
        {
            await StopPipelineCoreAsync();
        }
        catch (Exception exception)
        {
            Log.Write($"Graceful shutdown failed: {exception}");
        }
        finally
        {
            _pipelineGate.Release();
        }
        Shutdown();
    }

    private void OnStorePackageStopping(string reason)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;

        Log.Write($"Stopping Captail for Store package {reason}.");
        if (Dispatcher.CheckAccess())
        {
            _ = RequestShutdownAsync();
            return;
        }

        try
        {
            Task shutdown = Dispatcher.Invoke(
                RequestShutdownAsync,
                DispatcherPriority.Send);
            if (!shutdown.Wait(TimeSpan.FromSeconds(15)))
            {
                Log.Write(
                    "Store package shutdown did not finish within 15 seconds.");
            }
        }
        catch (Exception exception)
        {
            Log.Write($"Store package shutdown failed: {exception.Message}");
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        bool gracefulShutdownCompleted =
            Interlocked.Exchange(ref _exiting, 1) != 0 && _obs is null;
        Localization.Changed -= OnLanguageChanged;
        GameDetectionService.Shared.Dispose();
        StopDisplayHdrMonitor();
        Interlocked.Exchange(ref _captureMonitor, null)?.Dispose();
        _updateShutdownTimer?.Stop();
        _activationServerCts?.Cancel();
        _activationServerCts?.Dispose();
        _storePackageLifecycle?.Dispose();
        _storePackageLifecycle = null;
        _settingsWindow?.Close();
        _quickPanel?.ClosePermanently();
        _gameCandidateNotification?.ClosePermanently();
        _hotkeys?.Dispose();
        _tray?.Dispose();
        _tray = null;
        _trayActiveState = null;
        bool gateHeld = false;
        try
        {
            if (!gracefulShutdownCompleted)
            {
                StopProcessAudioMonitorAsync().GetAwaiter().GetResult();
                gateHeld = _pipelineGate.Wait(TimeSpan.FromSeconds(50));
                if (!gateHeld)
                    Log.Write("Timed out waiting for replay save during shutdown.");
                RunOnObsThreadAsync(StopPipeline).GetAwaiter().GetResult();
            }
        }
        catch (Exception exception)
        {
            Log.Write($"OBS shutdown worker failed: {exception}");
        }
        finally
        {
            if (gateHeld)
                _pipelineGate.Release();
        }
        _obsTaskScheduler.Dispose();
        _displayHdrMonitorStop.Dispose();
        _overlayNotification?.ClosePermanently();
        _recordingIndicator?.ClosePermanently();
        if (_singleInstanceMutex is not null)
        {
            try
            {
                _singleInstanceMutex.ReleaseMutex();
            }
            catch
            {
                // Already released during emergency shutdown.
            }
            _singleInstanceMutex.Dispose();
        }
        Log.Event(DiagnosticLevel.Info, "Runtime", "session.exit", new { e.ApplicationExitCode, gracefulShutdownCompleted });
        AppDiagnostics.Stop();
        Log.Close();
        base.OnExit(e);
    }

    private sealed class ActionCommand(Action action) : ICommand
    {
        public event EventHandler? CanExecuteChanged
        {
            add { }
            remove { }
        }

        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => action();
    }
}
