using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Management;
using Captail.Interop;

namespace Captail;

internal sealed record RunningGame(ProcessIdentity Identity, string Path, string Name, DateTimeOffset Started);

/// <summary>One application-owned observer, independent of recording and audio sessions.</summary>
[SuppressMessage("Usage", "CA2216:Disposable types should declare finalizer",
    Justification = "UnhookWinEvent must run on the installing WPF thread, where Dispose is called.")]
internal sealed class GameDetectionService : IDisposable
{
    internal static GameDetectionService Shared { get; } = new(new GameClassifier(
        Path.Combine(Path.GetDirectoryName(Config.ConfigPath)!, "game-rules.json")));
    internal GameClassifier Classifier { get; }
    private readonly GameInstallationDiscovery _discovery = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly GameProcessInterop.WinEventProc _foregroundCallback;
    private ManagementEventWatcher? _startWatcher, _stopWatcher;
    private nint _foregroundHook;
    private Task? _worker;
    private Task? _metadataWorker;
    private Task? _processEventsWorker;
    private int _refresh = 1;
    private RunningGame[] _running = [];
    private CaptureInterop.ForegroundAppInfo[] _windows = [];
    private readonly bool _enableProcessEvents;
    internal event Action? Changed;
    internal IReadOnlyList<RunningGame> Running => Volatile.Read(ref _running);

    internal GameDetectionService(GameClassifier classifier, bool enableProcessEvents = true)
    {
        Classifier = classifier;
        _enableProcessEvents = enableProcessEvents;
        _foregroundCallback = (_, _, _, _, _, _, _) => Wake();
    }

    // Called on WPF's message-loop thread. Out-of-context events do no I/O.
    internal void Start()
    {
        if (_worker is not null) return;
        _foregroundHook = GameProcessInterop.SetWinEventHook(3, 3, 0, _foregroundCallback, 0, 0, 0);
        if (_foregroundHook == 0) Log.Write("Game foreground hook unavailable; using foreground polling.");
        _processEventsWorker = ObserveProcessEventsAsync();
        _worker = Task.Run(ObserveAsync);
    }

    internal void RefreshInstallations() { Interlocked.Exchange(ref _refresh, 2); Wake(); }
    internal void SetRule(string path, GameClassification classification, string? name = null)
    {
        Classifier.SetRule(path, classification, name);
        Wake();
        Changed?.Invoke();
    }

    private void Wake()
    {
        try { if (_wake.CurrentCount == 0) _wake.Release(); }
        catch (SemaphoreFullException) { }
    }

    private void StartProcessEvents()
    {
        if (!_enableProcessEvents) { Log.Write("Game process observation: fallback snapshots selected."); return; }
        try
        {
            _startWatcher = new ManagementEventWatcher(new WqlEventQuery("SELECT * FROM Win32_ProcessStartTrace"));
            _stopWatcher = new ManagementEventWatcher(new WqlEventQuery("SELECT * FROM Win32_ProcessStopTrace"));
            _startWatcher.EventArrived += (_, _) => Wake();
            _stopWatcher.EventArrived += (_, _) => Wake();
            _startWatcher.Start(); _stopWatcher.Start();
            Log.Write("Game process observation: WMI start/stop traces with 2-second reconciliation.");
        }
        catch (Exception e) when (e is ManagementException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            StopProcessEvents();
            Log.Write($"Game process traces unavailable ({e.GetType().Name}); using 2-second process snapshots.");
        }
    }

    private async Task ObserveAsync()
    {
        long nextMetadata = 0;
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    int refresh = Volatile.Read(ref _refresh);
                    if ((_metadataWorker is null || _metadataWorker.IsCompleted) && (refresh != 0 || Environment.TickCount64 >= nextMetadata))
                    {
                        refresh = Interlocked.Exchange(ref _refresh, 0);
                        _metadataWorker = Task.Run(() =>
                        {
                            try
                            {
                                long started = Environment.TickCount64;
                                if (refresh == 2) _discovery.Invalidate();
                                // Slow installation disks never block process/foreground observation.
                                Classifier.ReplaceEvidence(_discovery.Scan(_stop.Token));
                                Log.Event(DiagnosticLevel.Info, "Games", "game.discovery.completed", new { elapsedMs = Environment.TickCount64 - started });
                                Wake(); Changed?.Invoke();
                            }
                            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
                            catch (Exception e) { Log.Write($"Game installation discovery failed: {e.Message}"); }
                        });
                        nextMetadata = Environment.TickCount64 + 300000;
                    }
                    ProcessSnapshot snapshot = ProcessSnapshot.Capture();
                    RunningGame[] running = snapshot.Nodes.Where(node =>
                        Classifier.Classify(node.ExecutablePath, node.Executable).Classification == GameClassification.Game)
                        .Select(node => new RunningGame(node.Identity, node.ExecutablePath,
                            Classifier.NameForPath(node.ExecutablePath),
                            DateTimeOffset.FromFileTime(node.Identity.CreationTime)))
                        .OrderByDescending(game => game.Started).ToArray();
                    Volatile.Write(ref _windows, GameProcessInterop.GameWindows(running.Select(game => game.Identity.ProcessId).ToHashSet()).ToArray());
                    if (!running.SequenceEqual(_running))
                    {
                        Volatile.Write(ref _running, running);
                        Changed?.Invoke();
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException)
                { Log.Event(DiagnosticLevel.Warning, "Games", "game.observer.failed", new { e.Message }); }
                await _wake.WaitAsync(TimeSpan.FromSeconds(2), _stop.Token).ConfigureAwait(false);
                // Coalesce process storms and foreground events without accumulating work.
                await Task.Delay(150, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private async Task ObserveProcessEventsAsync()
    {
        // An unavailable WMI provider may be slow, so polling starts independently.
        try
        {
            await Task.Run(StartProcessEvents).ConfigureAwait(false);
            await Task.Delay(Timeout.Infinite, _stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception e) { Log.Write($"Game process event initialization failed: {e.Message}; snapshots remain active."); }
        finally { StopProcessEvents(); }
    }

    internal CaptureInterop.ForegroundAppInfo SelectCaptureTarget(CaptureInterop.ForegroundAppInfo foreground,
        CaptureInterop.ForegroundAppInfo? current)
    {
        bool Confirmed(CaptureInterop.ForegroundAppInfo info) => info.Window != 0 && info.WindowClass.Length > 0 &&
            Classifier.Classify(info.FullPath, info.Executable).Classification == GameClassification.Game;
        if (Confirmed(foreground)) return foreground;
        if (current is not null && Confirmed(current) && GameProcessInterop.StillSameWindow(current)) return current;
        foreach (CaptureInterop.ForegroundAppInfo window in Volatile.Read(ref _windows))
            if (Confirmed(window) && GameProcessInterop.StillSameWindow(window)) return window;
        return new("", "", false);
    }

    internal bool IsNotificationCandidate(CaptureInterop.ForegroundAppInfo foreground)
    {
        GameDecision decision = Classifier.Classify(foreground.FullPath, foreground.Executable);
        return decision.Classification == GameClassification.Unknown && File.Exists(foreground.FullPath) &&
            (decision.IsCandidate || GameCatalog.ExactNameForExecutable(foreground.Executable) is not null ||
            (foreground.Executable.EndsWith("-Win64-Shipping.exe", StringComparison.OrdinalIgnoreCase) && foreground.WindowClass == "UnrealWindow"));
    }

    private void StopProcessEvents()
    {
        foreach (ManagementEventWatcher? watcher in new[] { _startWatcher, _stopWatcher })
        {
            if (watcher is null) continue;
            try { watcher.Stop(); } catch (Exception e) { Log.Write($"Game process watcher stop: {e.GetType().Name}."); }
            watcher.Dispose();
        }
        _startWatcher = _stopWatcher = null;
    }

    public void Dispose()
    {
        if (_foregroundHook != 0) GameProcessInterop.UnhookWinEvent(_foregroundHook);
        _foregroundHook = 0;
        _stop.Cancel();
        // Do not block WPF shutdown on WMI or an unavailable installation disk.
    }
}
