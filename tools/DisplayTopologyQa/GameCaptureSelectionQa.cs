using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Captail;
using Captail.Interop;

internal static class GameCaptureSelectionQa
{
    [DllImport("obs.dll")] private static extern nint obs_source_get_settings(nint source);
    [DllImport("obs.dll")] private static extern nint obs_data_get_string(nint data,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport("obs.dll")] private static extern long obs_data_get_int(nint data,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    internal static void Run()
    {
        _ = System.Windows.Application.Current ?? new System.Windows.Application
            { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
        string rules = Path.Combine(Path.GetTempPath(), "CaptailGameSelection-" + Guid.NewGuid() + ".json");
        var classifier = new GameClassifier(rules);
        using var detection = new GameDetectionService(classifier);
        foreach (string source in new[] { "game", "desktop" })
        {
            var unknown = new CaptureInterop.ForegroundAppInfo("UnknownTool.exe", @"C:\Apps\UnknownTool.exe", true)
                { Window = 123, Title = "Tool", WindowClass = "UnityWndClass" };
            CaptureInterop.ForegroundAppInfo foreground = unknown;
            var config = new Config
            {
                CaptureSource = source, FrameRate = 30, RecordingResolution = "720p",
                CaptureSystemAudio = false, CaptureMicrophone = false,
                OutputDirectory = Path.Combine(Path.GetTempPath(), "CaptailGameSelectionQa"),
            };
            if (source == "game")
                config.AutoGameCaptureEnabled = false;
            Directory.CreateDirectory(config.OutputDirectory);
            using var engine = new ObsReplayEngine(config, true, CaptureInterop.EnumerateMonitors,
                _ => new DisplayColorState.HdrState(false, false), () => foreground, detection);
            engine.Start();
            nint game = Field<nint>(engine, "_gameVideoSource");
            nint output = Field<nint>(engine, "_output");
            engine.RefreshCaptureState();
            Check(Read(game, "capture_mode") == "window", $"{source}: native OBS uses explicit window selection");
            Check(Read(game, "window") == "", $"{source}: fullscreen Unity-class unknown never becomes target");
            Check(engine.ActiveGameExecutable == "" && !engine.IsGameHooked, "Unknown does not become detected game");

            var first = new System.Windows.Window { Title = "New: Game #1", Width = 300, Height = 150 };
            var second = new System.Windows.Window { Title = "Second Game", Width = 300, Height = 150 };
            first.Show(); second.Show();
            try
            {
                foreground = CaptureInterop.WindowApplication(new System.Windows.Interop.WindowInteropHelper(first).Handle);
                classifier.SetRule(foreground.FullPath, GameClassification.Game);
                engine.RefreshCaptureState();
                string expected = ObsReplayEngine.GameCaptureWindowSetting(foreground, classifier);
                Check(Read(game, "window") == expected && expected.StartsWith("New#3A Game #221:"), "Confirmed game reaches native selector with OBS escaping");
                nint settings = obs_source_get_settings(game);
                try { Check(obs_data_get_int(settings, "priority") == 2, "Native matching requires same executable"); }
                finally { ObsNative.obs_data_release(settings); }
                foreground = foreground with { Title = "Game FPS 144" };
                engine.RefreshCaptureState();
                Check(Read(game, "window") == expected, "Title-only changes preserve hook target");
                foreground = unknown with { Executable = "Telegram.exe", WindowClass = "Chrome_WidgetWin_1" };
                engine.RefreshCaptureState();
                Check(Read(game, "window") == expected, "Alt+Tab to Telegram retains native game target");
                foreground = CaptureInterop.WindowApplication(new System.Windows.Interop.WindowInteropHelper(second).Handle);
                engine.RefreshCaptureState();
                Check(Read(game, "window").StartsWith("Second Game:"), "Foreground confirmed window replaces target");
                classifier.SetRule(foreground.FullPath, GameClassification.NonGame);
                engine.RefreshCaptureState();
                Check(Read(game, "window") == "", "User exclusion clears native target");
                Check(Field<nint>(engine, "_gameVideoSource") == game && Field<nint>(engine, "_output") == output,
                    "Target changes preserve OBS source and replay output");
            }
            finally { first.Close(); second.Close(); }
        }
        RunDesktopOnly(detection);
        Console.WriteLine("GAME_SELECTION_NATIVE_QA PASS");
    }

    private static void RunDesktopOnly(GameDetectionService detection)
    {
        string directory = Directory.CreateTempSubdirectory("CaptailDesktopOnlyQa-").FullName;
        try
        {
            foreach (string mode in new[] { "replay", "recording" })
            {
                var config = new Config
                {
                    CaptureMode = mode, AutoGameCaptureEnabled = false,
                    FrameRate = 30, RecordingResolution = "720p",
                    CaptureSystemAudio = false, CaptureMicrophone = false,
                    OutputDirectory = directory,
                };
                var engine = new ObsReplayEngine(config, false, CaptureInterop.EnumerateMonitors,
                    readForeground: () => throw new InvalidOperationException("Desktop only queried a game target."),
                    gameDetection: detection);
                try
                {
                    using (engine)
                    {
                        engine.Start();
                        engine.RefreshCaptureState();
                        nint desktop = Field<nint>(engine, "_desktopVideoOutputSource");
                        Check(desktop != 0 && Field<nint>(engine, "_videoSource") == desktop &&
                            Field<nint>(engine, "_gameVideoSource") == 0,
                            $"{mode}: disabling automatic game capture uses only the monitor source");
                        Check(SpinWait.SpinUntil(() => engine.IsActive && engine.EncodedFrameCount > 0, 5000),
                            $"{mode}: Desktop continues encoding with automatic game capture disabled");
                    }
                }
                finally
                {
                    if (engine.RecordingPath.Length != 0)
                        File.Delete(engine.RecordingPath);
                }
            }
        }
        finally
        {
            Directory.Delete(directory);
        }
    }

    private static T Field<T>(object target, string name) =>
        (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    private static string Read(nint source, string key)
    {
        nint settings = obs_source_get_settings(source);
        try { return Marshal.PtrToStringUTF8(obs_data_get_string(settings, key)) ?? ""; }
        finally { ObsNative.obs_data_release(settings); }
    }

    private static void Check(bool passed, string message)
    {
        Console.WriteLine($"{(passed ? "PASS" : "FAIL")}: {message}");
        if (!passed) throw new InvalidOperationException(message);
    }
}
