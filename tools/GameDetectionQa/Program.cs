using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Captail;
using Captail.Interop;

internal static class Program
{
    private static int _checks;
    private static readonly string Output = Path.GetFullPath(".qa/game-detection");
    [STAThread]
    private static int Main(string[] args)
    {
        Directory.CreateDirectory(Output);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Captail;component/Languages/Strings.en.xaml") });
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Captail;component/Themes/Theme.xaml") });
        if (args.Contains("--fixture"))
        {
            app.ShutdownMode = ShutdownMode.OnMainWindowClose;
            var window = new Window { Title = "Captail QA Game " + Environment.ProcessId, Width = 500, Height = 260,
                Content = new TextBlock { Text = "Game detection fixture", FontSize = 28 }, Background = Brushes.DarkSlateBlue };
            app.Run(window); return 0;
        }
        if (args.Contains("--ui"))
        {
            GameDetectionService.Shared.Start();
            var window = new ProcessAudioRoutingWindow([], 1, true, AudioRoutingFormatCapabilities.For("aac"));
            window.ShowDialog(); GameDetectionService.Shared.Dispose(); return 0;
        }
        try
        {
            if (args.Contains("--live-steam") || args.Contains("--live-steam-real")) { RunLiveSteam(args.Contains("--live-steam-real")); return 0; }
            if (args.Contains("--dashboard-routing-only")) { RunDashboardRouting(); return 0; }
            RunOfflineGameRouting();
            if (args.Contains("--offline-game-routing-only")) return 0;
            RunManagementListRegression();
            if (args.Contains("--game-list-only")) return 0;
            RunClassifier();
            if (!args.Contains("--unit-only")) RunLocalDiscovery();
            RunLifecycle();
            RunLifecycle(fallback: true);
            RunUi();
            RunDashboardRouting();
            if (args.Contains("--performance"))
            {
                Pump(4000);
                using Process own = Process.GetCurrentProcess(); own.Refresh();
                TimeSpan cpu = own.TotalProcessorTime; var sample = Stopwatch.StartNew();
                Pump(10000); own.Refresh();
                double corePercent = (own.TotalProcessorTime - cpu).TotalMilliseconds / sample.Elapsed.TotalMilliseconds * 100;
                var resources = new { durationMs = sample.ElapsedMilliseconds, oneCoreCpuPercent = corePercent,
                    systemCpuPercent = corePercent / Environment.ProcessorCount, workingSetMiB = own.WorkingSet64 / 1048576.0,
                    managedMiB = GC.GetTotalMemory(false) / 1048576.0, logicalProcessors = Environment.ProcessorCount };
                File.WriteAllText(Path.Combine(Output, "observer-resource-sample.json"), JsonSerializer.Serialize(resources, new JsonSerializerOptions { WriteIndented = true }));
                Console.WriteLine("OBSERVER_SAMPLE " + JsonSerializer.Serialize(resources));
            }
            Console.WriteLine($"GAME_DETECTION_QA PASS checks={_checks}");
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
        finally { GameDetectionService.Shared.Dispose(); app.Shutdown(); }
    }

    private static void RunOfflineGameRouting()
    {
        string path = Path.Combine(Output, "QaOfflineGame.exe");
        const string executable = "qaofflinegame.exe";
        GameClassifier classifier = GameDetectionService.Shared.Classifier;
        classifier.ReplaceEvidence([new(path, "QA offline game", "Steam", GameClassification.Game, "QA installed launch target")]);
        var config = new Config { ProcessAudioRoutes = [new() { Executable = executable, Track = 3 }] };
        var running = new ProcessAudioSessionSnapshot(executable, "QA offline game", path, 0.5f, true, true, 1);
        MethodInfo update = typeof(ProcessAudioRoutingWindow).GetMethod("ApplySessionUpdate", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var window = new ProcessAudioRoutingWindow(config.ProcessAudioRoutes, 1, true, AudioRoutingFormatCapabilities.For("aac"));
        try
        {
            Check(window.GamesView.Cast<ProcessAudioRouteItem>().Single() is
                { IsRunning: false, IsSelected: true, Track: 3 } &&
                ((FrameworkElement)window.FindName("GameExpandedPanel")).Visibility == Visibility.Visible,
                "An old pathless route resolves to its installed game on dialog open");
            update.Invoke(window, [new ProcessAudioSessionUpdate([running], true)]);
            Check(window.GamesView.Cast<ProcessAudioRouteItem>().Single().Track == 3, "Running routed game appears under Game on track 3");
            update.Invoke(window, [new ProcessAudioSessionUpdate([], true)]);
            Check(window.GamesView.Cast<ProcessAudioRouteItem>().SingleOrDefault() is
                { IsGame: true, IsRunning: false, IsSelected: true, Track: 3, Peak: 0 } &&
                window.ApplicationsView.IsEmpty,
                "Exiting the game keeps its selected route in Game and out of Other Processes");
            config.ProcessAudioRoutes[0].GameExecutablePath = window.GamesView.Cast<ProcessAudioRouteItem>().Single().GameExecutablePath;
        }
        finally { window.Close(); }

        Config reopenedConfig = JsonSerializer.Deserialize<Config>(JsonSerializer.Serialize(config.Clone()))!;
        Check(reopenedConfig.ProcessAudioRoutes.Single().GameExecutablePath == path &&
            config.PipelineEquals(reopenedConfig), "Saved game path round-trips without changing pipeline equality");
        var original = config.Clone();
        original.ProcessAudioRoutes[0].GameExecutablePath = null;
        Check(original.PipelineEquals(reopenedConfig), "Adding a display-only game path does not require a capture restart");
        var presetConfig = new Config();
        RecordingSettingsSnapshot.Capture(config).ApplyTo(presetConfig);
        Check(presetConfig.ProcessAudioRoutes.Single().GameExecutablePath == path, "Recording presets preserve saved game path");

        classifier.ReplaceEvidence([]);
        var reopened = new ProcessAudioRoutingWindow(reopenedConfig.ProcessAudioRoutes, 1, true, AudioRoutingFormatCapabilities.For("aac"));
        try
        {
            Check(reopened.GamesView.Cast<ProcessAudioRouteItem>().Single() is { IsRunning: false, IsSelected: true, Track: 3 },
                "Reopening with no discovery data shows the saved offline game");
            update.Invoke(reopened, [new ProcessAudioSessionUpdate([running], true)]);
            Check(reopened.GamesView.Cast<ProcessAudioRouteItem>().Single().IsRunning,
                "The same executable rejoins Game before discovery completes");
            classifier.ReplaceEvidence([new(path, "QA offline game", "Steam", GameClassification.NonGame, "QA excluded executable")]);
            update.Invoke(reopened, [new ProcessAudioSessionUpdate([], true)]);
            Check(reopened.GamesView.IsEmpty && reopened.ApplicationsView.Cast<ProcessAudioRouteItem>().Single().Executable == executable,
                "An executable classified NonGame leaves the Game list");
        }
        finally { reopened.Close(); }
    }

    private static void RunDashboardRouting()
    {
        var config = new Config
        {
            ReplayEnabled = false,
            AudioRoutingMode = "advanced",
            CaptureMicrophone = true,
            ProcessAudioRoutes = [new() { Executable = "spotify.exe", Track = 2 }],
        };
        config.Normalize();
        var changes = new List<(Config Candidate, bool? Autostart)>();
        var window = new SettingsWindow(
            config, false, () => { }, active => Task.FromResult(active),
            (_, _, _, _) => Task.FromResult(true),
            (candidate, autostart) =>
            {
                changes.Add((candidate.Clone(), autostart));
                config.CopyFrom(candidate);
                return Task.FromResult(true);
            },
            EncoderCapabilities.Preview(), AdvancedProcessAudioAvailability.Available,
            (_, _) => Task.FromResult<UpdateRelease?>(null), (_, _, _) => Task.CompletedTask);
        try
        {
            window.Show();
            Pump(220);
            var host = (Grid)window.FindName("DashboardAudioSourceHost");
            var button = (Button)window.FindName("DashboardAudioRoutingButton");
            Check(host.Children.Cast<UIElement>().Where(child => child.IsVisible).SequenceEqual([button]),
                "Advanced dashboard shows only the routing button");
            Render(window, "dashboard-per-app-routing.png");

            void OpenDialog(Action<ProcessAudioRoutingWindow> interact)
            {
                window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
                {
                    var dialog = window.OwnedWindows.OfType<ProcessAudioRoutingWindow>().Single();
                    interact(dialog);
                });
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }

            OpenDialog(dialog =>
            {
                ((ComboBox)dialog.FindName("MicrophoneTrackBox")).SelectedValue = 4;
                dialog.DialogResult = false;
            });
            Check(changes.Count == 0 && config.AdvancedMicrophoneTrack == 1,
                "Cancel from dashboard discards routing edits");

            MethodInfo done = typeof(ProcessAudioRoutingWindow)
                .GetMethod("Done_Click", BindingFlags.Instance | BindingFlags.NonPublic)!;
            OpenDialog(dialog => done.Invoke(dialog, [dialog, new RoutedEventArgs()]));
            Check(changes.Count == 0, "Done with identical settings skips the apply operation");

            OpenDialog(dialog =>
            {
                ((ComboBox)dialog.FindName("MicrophoneTrackBox")).SelectedValue = 4;
                done.Invoke(dialog, [dialog, new RoutedEventArgs()]);
            });
            Check(changes.Count == 1 && changes[0].Autostart is null &&
                changes[0].Candidate.AdvancedMicrophoneTrack == 4 &&
                changes[0].Candidate.ProcessAudioRoutes.Single().Track == 2 &&
                changes[0].Candidate.AudioRoutingMode == "advanced",
                "Done applies the routing edit directly and preserves mode, app tracks and autostart");

            config.AudioRoutingMode = "simple";
            window.UpdateRuntimeState(false);
            Check(!button.IsVisible && ((Grid)window.FindName("SimpleAudioSourcePanel")).IsVisible,
                "Simple dashboard shows its existing audio controls");
        }
        finally { window.Close(); }
    }

    private static void RunManagementListRegression()
    {
        string directory = Path.Combine(Output, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string game = Path.Combine(directory, "Among Us.exe");
        string crashpad = Path.Combine(directory, "crashpad_handler.exe");
        string unityCrash = Path.Combine(directory, "UnityCrashHandler64.exe");
        string unverified = Path.Combine(directory, "Unrelated.exe");
        string crashSender = Path.Combine(directory, "CrashSender.exe");
        string candidate = Path.Combine(directory, "Standalone.exe");
        string missing = Path.Combine(directory, "Missing.exe");
        foreach (string path in new[] { game, crashpad, unityCrash, unverified, crashSender, candidate }) File.WriteAllBytes(path, []);

        var classifier = new GameClassifier(Path.Combine(directory, "rules.json"));
        classifier.ReplaceEvidence([
            new(game, "Among Us", "Steam", GameClassification.Game, "Game launch entry"),
            new(crashpad, "Among Us", "Steam", GameClassification.NonGame, "Crash handler"),
            new(unityCrash, "Among Us", "Steam", GameClassification.NonGame, "Crash handler"),
            new(unverified, "Among Us", "Steam", GameClassification.Unknown, "Unverified executable"),
            new(crashSender, "CrashSender", "GameConfigStore", GameClassification.Unknown, "Windows candidate"),
            new(candidate, "Standalone", "GameConfigStore", GameClassification.Unknown, "Candidate"),
            new(missing, "Missing game", "Steam", GameClassification.Game, "Stale installation"),
        ]);
        using var detection = new GameDetectionService(classifier);
        var window = new GameManagementWindow(detection);
        try
        {
            window.Show();
            Pump(100);
            var list = (ListBox)window.FindName("GamesList");
            string[] Shortlist() => list.Items.Cast<object>()
                .Select(item => (string)item.GetType().GetProperty("Path")!.GetValue(item)!).ToArray();
            string[] paths = Shortlist();
            Check(paths.SequenceEqual([game]), "Manage games displays just Among Us.exe. Actual: " +
                string.Join(", ", paths.Select(Path.GetFileName)));

            var filter = (ComboBox)window.FindName("ListFilter");
            filter.SelectedIndex = 1;
            Check(Shortlist().SequenceEqual([candidate]), "Candidates lists only executables with evidence for review");
            detection.SetRule(candidate, GameClassification.Game);
            filter.SelectedIndex = 0;
            Check(Shortlist().SequenceEqual([game, candidate]), "Confirmed candidate moves into the game list");
            detection.SetRule(game, GameClassification.NonGame);
            filter.SelectedIndex = 2;
            Check(Shortlist().SequenceEqual([game]), "Exclusions lists user rules only");
            list.SelectedIndex = 0;
            ((Button)window.FindName("ResetButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            filter.SelectedIndex = 0;
            Check(Shortlist().SequenceEqual([game, candidate]), "Resetting an exclusion restores a confirmed installation");
        }
        finally { window.Close(); }
    }

    private static void RunClassifier()
    {
        string directory = Path.Combine(Output, Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        string rules = Path.Combine(directory, "rules.json");
        var classifier = new GameClassifier(rules);
        Check(GameInstallationDiscovery.CatalogMatchesInstallation("Among Us.exe", "Among Us") &&
            !GameInstallationDiscovery.CatalogMatchesInstallation("Among Us.exe", "Another game"),
            "Catalog filenames only confirm executables for the matching installed game");
        string wrapper = Path.Combine(directory, "Project.exe");
        string shipping = Path.Combine(directory, "Project", "Binaries", "Win64", "Project-Win64-Shipping.exe");
        string alternate = Path.Combine(directory, "ProjectClassic.exe");
        Check(GameInstallationDiscovery.FindLaunchWrappers(directory, [wrapper, shipping, alternate]).SetEquals([wrapper]),
            "Unreal shipping binary replaces its bootstrap but preserves a distinct executable");
        using var gogTasks = JsonDocument.Parse("""[{"category":"game"},{"category":"tool","isPrimary":true},{"isPrimary":"true"}]""");
        Check(gogTasks.RootElement.EnumerateArray().Select(GameInstallationDiscovery.IsGogGameTask).SequenceEqual([true, false, true]),
            "GOG recognizes gameplay tasks and excludes explicitly categorized tools");
        string game = Path.Combine(directory, "Standalone.exe"), telegram = Path.Combine(directory, "Telegram.exe"), blender = Path.Combine(directory, "blender.exe");
        classifier.ReplaceEvidence([
            new(game, "Standalone", "GameConfigStore", GameClassification.Unknown, "Candidate"),
            new(game, "Standalone", "BAM", GameClassification.Unknown, "History", DateTimeOffset.UtcNow),
            new(telegram, "Telegram", "GameConfigStore", GameClassification.Game, "Bad evidence"),
            new(blender, "Blender", "Steam", GameClassification.NonGame, "Steam type=Application")]);
        Check(classifier.Classify(game) is { Classification: GameClassification.Unknown, IsCandidate: true }, "GameConfigStore plus BAM remains Unknown");
        Check(classifier.Classify(telegram).Classification == GameClassification.NonGame, "Telegram rejected despite bad evidence");
        Check(classifier.Classify(blender).Classification == GameClassification.NonGame, "Steam Blender is not a game");
        Check(classifier.Entries().Count(entry => entry.Path == game) == 1, "Sources merge by exact path");
        classifier.SetRule(game, GameClassification.Game, "Standalone");
        Check(new GameClassifier(rules).Classify(game).Classification == GameClassification.Game, "Manual standalone game survives restart");
        Check(classifier.Classify(Path.Combine(directory, "other", "Standalone.exe")).Classification == GameClassification.Unknown, "Same filename elsewhere does not inherit rule");
        classifier.SetRule(game, GameClassification.NonGame);
        Check(new GameClassifier(rules).Classify(game).Classification == GameClassification.NonGame, "User exclusion survives restart");
        classifier.SetRule(game, GameClassification.Unknown);
        Check(classifier.Classify(game).Classification == GameClassification.Unknown, "Reset restores evidence classification");
        Check(GameInstallationDiscovery.ContainedPath(directory, @"..\outside.exe") == "", "Launcher path cannot escape installation");
        Check(GameInstallationDiscovery.Kv.ParseText("\"root\" { \"path\" \"D:\\\\Games\" }").Child("root").Value("path") == @"D:\Games", "VDF decodes Windows paths");
        var config = new Config { AudioRoutingMode = "advanced", CaptureMicrophone = false, GameAudioRoutingEnabled = true, GameAudioTrack = 5 };
        Check(ObsReplayEngine.AudioTrackCount(config) == 5 && ObsReplayEngine.ShouldMonitorProcessAudio(config, AdvancedProcessAudioAvailability.Available), "Empty game category reserves track and enables reconciliation");
        Check(config.Clone().GameAudioTrack == 5 && config.Clone().GameAudioRoutingEnabled, "Config clone preserves category preferences");
        var restored = new Config(); RecordingSettingsSnapshot.Capture(config).ApplyTo(restored);
        Check(restored.GameAudioTrack == 5 && restored.GameAudioRoutingEnabled, "Recording presets preserve game routing");
        var synthetic = ProcessSnapshot.CreateSynthetic([new(new ProcessIdentity(200001, 1), 0, "standalone.exe") { ExecutablePath = game }]);
        classifier.SetRule(game, GameClassification.Game);
        config.ProcessAudioRoutes = [new() { Executable = "standalone.exe", Enabled = true, Track = 2 }];
        var targets = ObsReplayEngine.AddGameAudioTargets(config, synthetic,
            ObsReplayEngine.BuildProcessAudioTargets(config, "", AdvancedProcessAudioAvailability.Available), classifier);
        Check(targets.Count == 1 && targets[0].Track == 2, "Explicit route wins over Game without duplication");
        config.ProcessAudioRoutes[0].Enabled = false;
        Check(ObsReplayEngine.AddGameAudioTargets(config, synthetic, [], classifier).Count == 0, "Unchecked game overrides category capture");
        config.ProcessAudioRoutes.Clear();
        targets = ObsReplayEngine.AddGameAudioTargets(config, synthetic, [], classifier);
        Check(targets.Count == 1 && targets[0].Identity?.ProcessId == 200001 && targets[0].Track == 5, "Category capture binds process identity");
    }

    private static void RunLiveSteam(bool realForeground = false)
    {
        var entries = new GameInstallationDiscovery().Scan();
        GameEvidence game = entries.First(entry => entry.Source == "Steam" && entry.Classification == GameClassification.Game &&
            Path.GetFileName(entry.Path).Equals("Among Us.exe", StringComparison.OrdinalIgnoreCase));
        var classifier = new GameClassifier(Path.Combine(Output, Guid.NewGuid() + ".json")); classifier.ReplaceEvidence(entries);
        using var detection = new GameDetectionService(classifier);
        if (realForeground) detection.Start();
        using Process process = Process.Start(new ProcessStartInfo(game.Path, "-screen-fullscreen 0 -screen-width 960 -screen-height 540")
            { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(game.Path)! })!;
        try
        {
            Wait(() => { process.Refresh(); return process.HasExited || process.MainWindowHandle != 0; }, 30000);
            Check(!process.HasExited, "Installed Steam game launched");
            CaptureInterop.ForegroundAppInfo foreground = CaptureInterop.WindowApplication(process.MainWindowHandle);
            var config = new Config { CaptureSource = "game", CaptureMode = "recording", RecordingResolution = "720p", FrameRate = 30,
                Codec = "h264", BitrateMbps = 5, AudioRoutingMode = "advanced", GameAudioRoutingEnabled = true, GameAudioTrack = 2,
                CaptureMicrophone = false, OutputDirectory = Path.Combine(Output, "live-steam") };
            Directory.CreateDirectory(config.OutputDirectory); config.Normalize();
            string recording;
            using (var engine = new ObsReplayEngine(config, false, CaptureInterop.EnumerateMonitors, null,
                () => realForeground ? CaptureInterop.ForegroundApplication() : foreground, detection))
            {
                engine.Start();
                Wait(() => { engine.RefreshCaptureState(); return engine.IsGameHooked && engine.IsActive; }, 25000);
                Check(engine.ActiveGameExecutable.Equals("Among Us.exe", StringComparison.OrdinalIgnoreCase), "Real Steam game hooked by explicit confirmed window");
                ProcessAudioReconcileResult audio = engine.ReconcileProcessAudio(ProcessSnapshot.Capture());
                Check(audio.DesiredSources == 1 && audio.ActiveSources == 1, "One per-game native audio source created");
                Pump(3000); int frames = engine.EncodedFrameCount;
                if (realForeground)
                {
                    File.WriteAllText(Path.Combine(Output, "foreground-switch-ready.txt"), process.Id.ToString());
                    Console.WriteLine("REAL_FOREGROUND_SWITCH_READY");
                    Wait(() => CaptureInterop.ForegroundApplication().Executable.Equals("Telegram.exe", StringComparison.OrdinalIgnoreCase), 45000);
                    Console.WriteLine("REAL_FOREGROUND " + CaptureInterop.ForegroundApplication().Executable);
                }
                foreground = new("Telegram.exe", @"C:\Users\laser\AppData\Roaming\Telegram Desktop\Telegram.exe", true)
                    { Window = 42, WindowClass = "Chrome_WidgetWin_1" };
                engine.RefreshCaptureState(); Pump(1200); engine.RefreshCaptureState();
                Check(engine.IsGameHooked && engine.EncodedFrameCount > frames, "Live video/recording continues across non-game foreground transition");
                recording = engine.RecordingPath;
            }
            Check(File.Exists(recording) && new FileInfo(recording).Length > 10000, "Native recording finalized");
            File.WriteAllText(Path.Combine(Output, "live-steam-recording.txt"), recording);
            foreground = CaptureInterop.WindowApplication(process.MainWindowHandle);
            config.CaptureMode = "replay"; config.BufferSeconds = 8;
            using (var replay = new ObsReplayEngine(config, false, CaptureInterop.EnumerateMonitors, null,
                () => realForeground ? CaptureInterop.ForegroundApplication() : foreground, detection))
            {
                replay.Start();
                Wait(() => { replay.RefreshCaptureState(); return replay.IsGameHooked && replay.IsActive; }, 25000);
                replay.ReconcileProcessAudio(ProcessSnapshot.Capture()); Pump(3500);
                int history = replay.AvailableReplaySeconds;
                foreground = new("Telegram.exe", @"C:\Apps\Telegram.exe", true) { Window = 42, WindowClass = "Chrome_WidgetWin_1" };
                replay.RefreshCaptureState(); Pump(1500); replay.RefreshCaptureState();
                Check(replay.IsGameHooked && replay.AvailableReplaySeconds >= history, "Instant replay history survives non-game foreground");
                Task<string> save = replay.SaveReplayAsync(); Wait(() => save.IsCompleted, 15000);
                string clip = save.GetAwaiter().GetResult();
                Check(File.Exists(clip) && new FileInfo(clip).Length > 10000, "Instant replay saves live Steam game");
                File.WriteAllText(Path.Combine(Output, "live-steam-replay.txt"), clip);
            }
            Console.WriteLine("LIVE_STEAM_CAPTURE PASS " + recording);
        }
        finally
        {
            if (!process.HasExited) { process.CloseMainWindow(); if (!process.WaitForExit(7000)) process.Kill(); }
        }
    }

    private static void RunLocalDiscovery()
    {
        var timer = Stopwatch.StartNew();
        var discovery = new GameInstallationDiscovery();
        List<GameEvidence> entries = discovery.Scan();
        File.WriteAllText(Path.Combine(Output, "local-discovery.json"), JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"LOCAL discovery entries={entries.Count} elapsedMs={timer.ElapsedMilliseconds}");
        foreach (var group in entries.GroupBy(entry => (entry.Source, entry.Classification))) Console.WriteLine($"LOCAL {group.Key}: {group.Count()}");
        Check(entries.Any(entry => entry.Source == "Steam" && entry.Classification == GameClassification.Game), "Local Steam game confirmed from installation metadata");
        Check(entries.Where(entry => Path.GetFileName(entry.Path).Equals("blender.exe", StringComparison.OrdinalIgnoreCase)).All(entry => entry.Classification != GameClassification.Game), "Installed Blender never confirmed as game");
        Check(entries.Where(entry => entry.Source == "BAM").All(entry => entry.Classification == GameClassification.Unknown), "Local BAM remains historical evidence");
        var classifier = new GameClassifier(Path.Combine(Output, Guid.NewGuid() + ".json"));
        classifier.ReplaceEvidence(entries);
        var games = classifier.Entries().Where(entry => entry.Classification == GameClassification.Game).ToArray();
        var amongUs = games.Where(entry => entry.Name.Equals("Among Us", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (entries.Any(entry => entry.Source == "Steam" && entry.Name.Equals("Among Us", StringComparison.OrdinalIgnoreCase)))
            Check(amongUs.Select(entry => Path.GetFileName(entry.Path)).SequenceEqual(["Among Us.exe"]), "Local Among Us discovery keeps only the game executable");
        Check(!games.Any(entry => new[] { "dotNetFx40_Full_x86_x64.exe", "IsaacAnimationEditor.exe", "ItemPoolEditor.exe",
            "RoomEditor.exe", "gmad.exe", "srcds.exe", "BeamNG.drive.exe" }.Contains(Path.GetFileName(entry.Path), StringComparer.OrdinalIgnoreCase)),
            "Local discovery rejects bundled installers, editors, servers and known launchers");
        Check(games.All(entry => Path.GetExtension(entry.Path).Equals(".exe", StringComparison.OrdinalIgnoreCase)),
            "Local game catalog only contains Windows EXE targets");
    }

    private static void RunLifecycle(bool fallback = false)
    {
        string directory = AppContext.BaseDirectory;
        string source = Environment.ProcessPath!;
        string firstPath = Path.Combine(directory, "CaptailQaFirstGame.exe"), secondPath = Path.Combine(directory, "CaptailQaSecondGame.exe");
        File.Copy(source, firstPath, true); File.Copy(source, secondPath, true);
        using Process first = Process.Start(new ProcessStartInfo(firstPath, "--fixture") { UseShellExecute = false })!;
        using Process second = Process.Start(new ProcessStartInfo(secondPath, "--fixture") { UseShellExecute = false })!;
        try
        {
            Wait(() => { first.Refresh(); second.Refresh(); return first.MainWindowHandle != 0 && second.MainWindowHandle != 0; }, 10000);
            var classifier = new GameClassifier(Path.Combine(Output, Guid.NewGuid() + ".json"));
            classifier.SetRule(firstPath, GameClassification.Game); classifier.SetRule(secondPath, GameClassification.Game);
            using var service = new GameDetectionService(classifier, enableProcessEvents: !fallback);
            service.Start();
            Wait(() => service.Running.Count >= 2, 20000);
            Check(service.Running.Any(game => game.Identity.ProcessId == first.Id) && service.Running.Any(game => game.Identity.ProcessId == second.Id), "Two silent game processes detected independently of audio");
            var firstWindow = CaptureInterop.WindowApplication(first.MainWindowHandle);
            var secondWindow = CaptureInterop.WindowApplication(second.MainWindowHandle);
            Check(firstWindow.FullPath.Equals(firstPath, StringComparison.OrdinalIgnoreCase), "Win32 resolves HWND/PID/full EXE with limited rights");
            Check(service.SelectCaptureTarget(firstWindow, null).ProcessId == first.Id, "Confirmed foreground game selected");
            var telegram = new CaptureInterop.ForegroundAppInfo("Telegram.exe", @"C:\Apps\Telegram.exe", true) { Window = 42, WindowClass = "Chrome_WidgetWin_1" };
            Check(service.SelectCaptureTarget(telegram, firstWindow).ProcessId == first.Id, "Alt+Tab to Telegram retains live game");
            Check(service.SelectCaptureTarget(secondWindow, firstWindow).ProcessId == second.Id, "Foreground second game replaces first");
            first.CloseMainWindow(); first.WaitForExit(5000);
            Wait(() => service.Running.All(game => game.Identity.ProcessId != first.Id), 7000);
            Check(!GameProcessInterop.StillSameWindow(firstWindow), "Exited process invalidates window identity");
            Check(service.SelectCaptureTarget(telegram, firstWindow).ProcessId == second.Id, "Exit falls back to another confirmed live game");
            using Process restarted = Process.Start(new ProcessStartInfo(firstPath, "--fixture") { UseShellExecute = false })!;
            try
            {
                Wait(() => { restarted.Refresh(); return restarted.MainWindowHandle != 0 && service.Running.Any(game => game.Identity.ProcessId == restarted.Id); }, 10000);
                var restartedWindow = CaptureInterop.WindowApplication(restarted.MainWindowHandle);
                Check(restartedWindow.CreationTime != firstWindow.CreationTime && service.SelectCaptureTarget(restartedWindow, firstWindow).ProcessId == restarted.Id,
                    "Same EXE restart acquires new process identity");
            }
            finally { if (!restarted.HasExited) restarted.Kill(); restarted.WaitForExit(); }
            classifier.SetRule(secondPath, GameClassification.NonGame);
            Check(service.SelectCaptureTarget(telegram, secondWindow).Window == 0, "Excluding active game clears target");
        }
        finally
        {
            if (!first.HasExited) first.Kill(); if (!second.HasExited) second.Kill();
            first.WaitForExit(); second.WaitForExit();
        }
    }

    private static void RunUi()
    {
        string rules = Path.Combine(Output, Guid.NewGuid() + ".json");
        var classifier = new GameClassifier(rules);
        using var games = new GameDetectionService(classifier, false);
        string executable = Path.Combine(AppContext.BaseDirectory, "CaptailQaFirstGame.exe");
        var manual = new GameManagementWindow(games);
        manual.AddExecutable(executable);
        Check(new GameClassifier(rules).Classify(executable).Classification == GameClassification.Game, "Management manual-add path persists Game");
        games.SetRule(executable, GameClassification.NonGame);
        Check(File.Exists(executable) && new GameClassifier(rules).Classify(executable).Classification == GameClassification.NonGame, "Removing/excluding retains executable and persists NonGame");
        games.SetRule(executable, GameClassification.Unknown); manual.Close();
        string secondExecutable = Path.Combine(AppContext.BaseDirectory, "CaptailQaSecondGame.exe");
        string secondName = Path.GetFileName(secondExecutable).ToLowerInvariant();
        string firstName = Path.GetFileName(executable).ToLowerInvariant();
        GameDetectionService.Shared.Classifier.ReplaceEvidence([
            new(executable, "QA first game", "User", GameClassification.Game, "QA confirmed executable"),
            new(secondExecutable, "QA second game", "User", GameClassification.Game, "QA confirmed executable"),
        ]);
        var staged = new ProcessAudioRoutingWindow([], 1, true, AudioRoutingFormatCapabilities.For("aac"), migrateGameAudio: true);
        staged.Loaded += (_, _) => staged.Dispatcher.BeginInvoke(() =>
        {
            var update = typeof(ProcessAudioRoutingWindow).GetMethod("ApplySessionUpdate", BindingFlags.Instance | BindingFlags.NonPublic)!;
            void Sessions(params ProcessAudioSessionSnapshot[] sessions) =>
                update.Invoke(staged, [new ProcessAudioSessionUpdate(sessions, true)]);
            var gameA = new ProcessAudioSessionSnapshot(firstName, "QA first game", executable, 0.4f, true, true, 1);
            var gameB = new ProcessAudioSessionSnapshot(secondName, "QA second game", secondExecutable, 0, false, false, 1);
            var spotify = new ProcessAudioSessionSnapshot("spotify.exe", "Spotify", @"C:\Apps\Spotify.exe", 0.2f, true, true, 1);
            var panel = (FrameworkElement)staged.FindName("GameExpandedPanel");
            var expander = (Button)staged.FindName("GameExpandButton");
            Check(staged.FindName("GameTrackBox") is null, "Game header has no track selector");
            Sessions(gameA, spotify);
            Check(panel.Visibility == Visibility.Visible, "An existing game expands its category on the first update");
            Check(staged.ApplicationsView.Cast<ProcessAudioRouteItem>().Single().Executable == "spotify.exe",
                "An audible game is absent from the ordinary list");
            expander.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Sessions(gameA with { Peak = 0.25f }, spotify);
            Check(panel.Visibility == Visibility.Collapsed, "Meter updates respect manual collapse");
            Sessions(gameA, gameB, spotify);
            Check(panel.Visibility == Visibility.Visible, "A newly detected game reopens the category");
            var pinned = staged.GamesView.Cast<ProcessAudioRouteItem>().ToArray();
            Check(pinned.Length == 2 && pinned.Any(item => item.Executable == secondName),
                "The Game category includes the detected game without audio");
            Check(pinned.All(item => item.IsSelected) && pinned.Select(item => item.Track).Order().SequenceEqual([2, 3]),
                "Selected games receive different free tracks and keep the microphone track");
            pinned.Single(item => item.Executable == secondName).Track = 5;
            staged.BeginAnimation(Window.OpacityProperty, null);
            staged.Opacity = 1;
            Render(staged, "routing-expanded.png");
            typeof(ProcessAudioRoutingWindow).GetMethod("Done_Click", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(staged, [null, new RoutedEventArgs()]);
        });
        Check(staged.ShowDialog() == true && !staged.KeepLegacyGameAudio &&
            staged.ResultRoutes.Count == 2 &&
            staged.ResultRoutes.Single(route => route.Executable == firstName) is { Enabled: true, Track: 2, GameExecutablePath: var firstPath } &&
            firstPath == executable &&
            staged.ResultRoutes.Single(route => route.Executable == secondName) is { Enabled: true, Track: 5, GameExecutablePath: var secondPath } &&
            secondPath == secondExecutable,
            "Done saves each game with its own explicit track, including the manual override");
        var excluded = new ProcessAudioRoutingWindow([new() { Executable = Path.GetFileName(executable), Track = 2, Enabled = false }],
            1, true, AudioRoutingFormatCapabilities.For("aac"), migrateGameAudio: true);
        excluded.Loaded += (_, _) => excluded.Dispatcher.BeginInvoke(() =>
        {
            typeof(ProcessAudioRoutingWindow).GetMethod("ApplySessionUpdate", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(excluded, [new ProcessAudioSessionUpdate([], true)]);
            typeof(ProcessAudioRoutingWindow).GetMethod("Done_Click", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(excluded, [null, new RoutedEventArgs()]);
        });
        Check(excluded.ShowDialog() == true && excluded.ResultRoutes.Single().Enabled == false,
            "Disabled individual game route survives process exit and dialog save");
        var window = new ProcessAudioRoutingWindow([], 1, true, AudioRoutingFormatCapabilities.For("aac"), migrateGameAudio: true);
        window.Show(); Pump(500);
        var list = (ListBox)window.FindName("ApplicationsList");
        var microphone = (ComboBox)window.FindName("MicrophoneTrackBox");
        var game = (Button)window.FindName("GameExpandButton");
        Check(microphone.PointToScreen(new Point()).Y < game.PointToScreen(new Point()).Y && game.PointToScreen(new Point()).Y < list.PointToScreen(new Point()).Y, "Pinned microphone/game precede ordinary process list");
        Render(window, "routing.png"); window.Close();
        var management = new GameManagementWindow(); management.Show(); Pump(200); Render(management, "games.png"); management.Close();
        bool changed = false;
        var notification = new OverlayNotificationWindow(); notification.ShowGameCandidate("QA standalone game", _ => changed = true);
        Pump(250); Render(notification, "candidate.png");
        Check(((Panel)notification.FindName("GameActions")).Visibility == Visibility.Visible, "Game notification exposes decision buttons");
        var timer = (DispatcherTimer)typeof(OverlayNotificationWindow).GetField("_hideTimer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(notification)!;
        Check(timer.Interval == TimeSpan.FromSeconds(30), "Candidate timeout is 30 seconds");
        timer.Interval = TimeSpan.FromMilliseconds(10); Pump(350); Check(!changed && !notification.IsVisible, "Actual timer expiry never classifies candidate");
        notification.ShowGameCandidate("QA standalone", isGame => changed = isGame);
        ((Button)notification.FindName("AddGameButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Pump(250);
        Check(changed && !notification.IsVisible, "Add game button invokes confirmation callback and closes notification");
        notification.ClosePermanently();
    }

    private static void Render(Window window, string name)
    {
        window.UpdateLayout();
        var image = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        image.Render(window); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = File.Create(Path.Combine(Output, name)); encoder.Save(stream);
    }
    private static void Wait(Func<bool> condition, int timeout)
    {
        var timer = Stopwatch.StartNew();
        while (!condition()) { if (timer.ElapsedMilliseconds > timeout) throw new TimeoutException("QA condition timed out."); Pump(50); }
    }
    private static void Pump(int milliseconds)
    {
        var frame = new DispatcherFrame(); var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; }; timer.Start(); Dispatcher.PushFrame(frame);
    }
    private static void Check(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException("FAIL: " + message);
        _checks++; Console.WriteLine("PASS: " + message);
    }
}
