using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace Captail;

public partial class ProcessAudioRoutingWindow : Window
{
    private readonly ObservableCollection<ProcessAudioRouteItem> _applications = [];
    private readonly bool _microphoneEnabled;
    private readonly bool _migrateGameAudio;
    private readonly AudioRoutingFormatCapabilities _capabilities;
    private ProcessAudioSessionMonitor? _monitor;
    private bool _receivedFirstUpdate;
    private bool _closing;
    private bool _sessionsAvailable = true;
    private readonly CancellationTokenSource _iconCancellation = new();
    private bool _updatingCategory;
    private ProcessAudioSessionUpdate? _lastUpdate;
    private Dictionary<ProcessAudioRouteItem, DateTimeOffset?> _previousGames = [];
    private Dictionary<string, GameEvidence> _legacyGamePaths = new(StringComparer.OrdinalIgnoreCase);
    private bool _sawDetectedGame;

    internal ProcessAudioRoutingWindow(
        IEnumerable<ProcessAudioRoute> routes,
        int microphoneTrack,
        bool microphoneEnabled,
        AudioRoutingFormatCapabilities capabilities,
        bool migrateGameAudio = false)
    {
        _microphoneEnabled = microphoneEnabled;
        _migrateGameAudio = migrateGameAudio;
        _capabilities = capabilities;
        AvailableTracks = new ObservableCollection<AudioTrackOption>(
            Enumerable.Range(1, capabilities.MaxTracks)
                .Select(number => new AudioTrackOption(
                    number,
                    Localization.Format("L.AdvancedAudio.TrackFormat", number))));

        foreach (ProcessAudioRoute route in routes)
        {
            AddApplication(new ProcessAudioRouteItem(
                route.Executable,
                Path.GetFileNameWithoutExtension(route.Executable),
                isSelected: route.Enabled,
                Math.Clamp(route.Track, 1, capabilities.MaxTracks),
                route.Enabled)
            {
                HasExplicitRoute = true,
                GameExecutablePath = ProcessAudioRoute.NormalizeGamePath(route.Executable, route.GameExecutablePath),
            });
        }

        ApplicationsView = CollectionViewSource.GetDefaultView(_applications);
        ApplicationsView.Filter = value => value is ProcessAudioRouteItem item && !BelongsInGameList(item) && MatchesSearch(item);
        ApplicationsView.GroupDescriptions.Add(
            new PropertyGroupDescription(nameof(ProcessAudioRouteItem.GroupName)));
        ApplicationsView.SortDescriptions.Add(
            new SortDescription(nameof(ProcessAudioRouteItem.GroupOrder),
                ListSortDirection.Ascending));
        ApplicationsView.SortDescriptions.Add(
            new SortDescription(nameof(ProcessAudioRouteItem.IsActive),
                ListSortDirection.Descending));
        ApplicationsView.SortDescriptions.Add(
            new SortDescription(nameof(ProcessAudioRouteItem.DisplayName),
                ListSortDirection.Ascending));
        GamesView = new ListCollectionView(_applications);
        GamesView.Filter = value => value is ProcessAudioRouteItem item && BelongsInGameList(item) && MatchesSearch(item);
        GamesView.SortDescriptions.Add(new SortDescription(nameof(ProcessAudioRouteItem.IsRunning), ListSortDirection.Descending));
        GamesView.SortDescriptions.Add(new SortDescription(nameof(ProcessAudioRouteItem.StartedAt), ListSortDirection.Descending));
        GamesView.SortDescriptions.Add(new SortDescription(nameof(ProcessAudioRouteItem.DisplayName), ListSortDirection.Ascending));

        InitializeComponent();
        DataContext = this;
        _updatingCategory = true;
        SelectDetectedGamesBox.IsChecked = migrateGameAudio;
        _updatingCategory = false;
        MicrophoneTrackBox.SelectedValue = Math.Clamp(
            microphoneTrack,
            1,
            capabilities.MaxTracks);
        MicrophoneTrackBox.IsEnabled = microphoneEnabled;
        MicrophoneHintText.Text = Localization.Text(
            microphoneEnabled
                ? "L.AdvancedAudio.MicrophoneEnabled"
                : "L.AdvancedAudio.MicrophoneDisabled");
        RefreshLegacyGamePaths();
        UpdateApplications(sessions: []);
        SizeChanged += (_, _) => GamesList.MaxHeight = Math.Clamp(ActualHeight - 440, 48, 160);

        Loaded += (_, _) =>
        {
            AnimateEntrance();
            _monitor = new ProcessAudioSessionMonitor(OnSessionsUpdated);
            GameDetectionService.Shared.Changed += GamesChanged;
            GameDetectionService.Shared.Start();
            if (GameDetectionService.Shared.Running.Count > 0)
                UpdateApplications(sessions: []);
            SearchBox.Focus();
        };
        Closed += async (_, _) =>
        {
            _closing = true;
            GameDetectionService.Shared.Changed -= GamesChanged;
            _iconCancellation.Cancel();
            ProcessAudioSessionMonitor? monitor = _monitor;
            _monitor = null;
            if (monitor is not null)
                await monitor.DisposeAsync();
            _iconCancellation.Dispose();
        };
    }

    public ObservableCollection<AudioTrackOption> AvailableTracks { get; }
    public ICollectionView ApplicationsView { get; }
    public ICollectionView GamesView { get; }
    internal IReadOnlyList<ProcessAudioRoute> ResultRoutes { get; private set; } = [];
    internal int ResultMicrophoneTrack { get; private set; } = 1;
    internal bool KeepLegacyGameAudio { get; private set; }

    private void OnSessionsUpdated(ProcessAudioSessionUpdate update)
    {
        if (_closing)
            return;
        Dispatcher.BeginInvoke(() => ApplySessionUpdate(update));
    }

    private void ApplySessionUpdate(ProcessAudioSessionUpdate update)
    {
        if (_closing)
            return;

        _lastUpdate = update;
        _receivedFirstUpdate = true;
        _sessionsAvailable = update.IsAvailable;
        LoadingState.Visibility = Visibility.Collapsed;
        UpdateApplications(update.Sessions);
    }

    private void UpdateApplications(IReadOnlyList<ProcessAudioSessionSnapshot> sessions)
    {
        bool refreshView = false;
        var visible = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ProcessAudioSessionSnapshot session in sessions)
        {
            visible.Add(session.Executable);
            ProcessAudioRouteItem? item = _applications.FirstOrDefault(candidate =>
                string.Equals(
                    candidate.Executable,
                    session.Executable,
                    StringComparison.OrdinalIgnoreCase));
            if (item is null)
            {
                item = new ProcessAudioRouteItem(
                    session.Executable,
                    session.DisplayName,
                    isSelected: false,
                    NextDefaultTrack(),
                    captureEnabled: true);
                AddApplication(item);
                refreshView = true;
            }
            refreshView |= item.UpdateSession(session);
            refreshView |= item.UpdateClassification(session.ExecutablePath);
            QueueIconLoad(item, session.ExecutablePath);
        }

        foreach (RunningGame game in GameDetectionService.Shared.Running.GroupBy(game => Path.GetFileName(game.Path), StringComparer.OrdinalIgnoreCase).Select(group => group.First()))
        {
            string executable = Config.NormalizeExecutableName(Path.GetFileName(game.Path));
            visible.Add(executable);
            ProcessAudioRouteItem? item = _applications.FirstOrDefault(candidate => candidate.Executable.Equals(executable, StringComparison.OrdinalIgnoreCase));
            if (item is null)
            {
                item = new ProcessAudioRouteItem(executable, game.Name, false, NextDefaultTrack(), true);
                AddApplication(item);
                refreshView = true;
            }
            if (!item.IsRunning) item.UpdateSession(new(executable, game.Name, game.Path, 0, false, false, 1));
            refreshView |= item.UpdateClassification(game.Path, game.Started);
            QueueIconLoad(item, game.Path);
        }

        foreach (ProcessAudioRouteItem item in _applications.ToArray())
        {
            if (visible.Contains(item.Executable))
                continue;
            if (item.IsSelected || item.HasExplicitRoute)
            {
                refreshView |= item.MarkNotRunning();
                _legacyGamePaths.TryGetValue(item.Executable, out GameEvidence? legacyGame);
                refreshView |= item.UpdateOfflineGame(legacyGame);
                QueueIconLoad(item, item.GameExecutablePath);
            }
            else
            {
                _applications.Remove(item);
                refreshView = true;
            }
        }

        var games = _applications.Where(BelongsInGameList)
            .ToDictionary(item => item, item => item.IsRunning ? (DateTimeOffset?)item.StartedAt : null);
        if (games.Any(game => !_previousGames.TryGetValue(game.Key, out DateTimeOffset? previousStart) ||
            (game.Value is { } start && (previousStart is null ||
                (previousStart != default(DateTimeOffset) && start != default && previousStart != start)))))
            SetGameExpanded(true);
        _previousGames = games;
        _sawDetectedGame |= games.Keys.Any(item => item.IsRunning);
        ApplyGameSelection();
        if (refreshView)
        {
            ApplicationsView.Refresh();
            GamesView.Refresh();
        }
        NoRunningGamesText.Visibility = games.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_receivedFirstUpdate)
            UpdateEmptyState(_sessionsAvailable);
        UpdateText();
    }

    private void AddApplication(ProcessAudioRouteItem item)
    {
        item.Changed += Application_Changed;
        _applications.Add(item);
    }

    private void QueueIconLoad(
        ProcessAudioRouteItem item,
        string? executablePath)
    {
        if (!item.BeginIconLoad(executablePath))
            return;
        _ = LoadIconAsync(item, executablePath!, _iconCancellation.Token);
    }

    private static async Task LoadIconAsync(
        ProcessAudioRouteItem item,
        string executablePath,
        CancellationToken cancellationToken)
    {
        ImageSource? icon = await ProcessIconProvider.GetAsync(executablePath);
        if (!cancellationToken.IsCancellationRequested)
            item.ApplyIcon(executablePath, icon);
    }

    private void Application_Changed(ProcessAudioRouteItem item)
    {
        if (_updatingCategory) return;
        item.HasExplicitRoute = true;
        ValidationBanner.Visibility = Visibility.Collapsed;
        UpdateText();
    }

    private static bool IsRunningGame(ProcessAudioRouteItem item) => item.IsRunning && item.IsGame;

    private static bool BelongsInGameList(ProcessAudioRouteItem item) =>
        item.IsGame && (item.IsRunning || item.HasExplicitRoute || item.IsSelected);

    private bool MatchesSearch(ProcessAudioRouteItem item)
    {
        string query = SearchBox?.Text.Trim() ?? "";
        return query.Length == 0 ||
               item.DisplayName.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
               item.Executable.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private int NextDefaultTrack()
    {
        HashSet<int> used = _applications
            .Where(item => item.IsSelected)
            .Select(item => item.Track)
            .ToHashSet();
        return AvailableTracks
                   .Select(option => option.Number)
                   .FirstOrDefault(track => !used.Contains(track)) is int free && free > 0
            ? free
            : 1;
    }

    private void UpdateText()
    {
        int selected = _applications.Count(item => item.IsSelected);
        var tracks = _applications
            .Where(item => item.IsSelected)
            .Select(item => item.Track)
            .ToHashSet();
        if (_microphoneEnabled)
        {
            int micTrack = MicrophoneTrackBox?.SelectedValue is int selectedTrack
                ? selectedTrack
                : 1;
            tracks.Add(micTrack);
        }

        FormatSummaryText?.SetCurrentValue(
            System.Windows.Controls.TextBlock.TextProperty,
            Localization.Format(
                "L.AdvancedAudio.FormatSummary",
                _capabilities.AudioCodec.ToUpperInvariant(),
                _capabilities.Container,
                _capabilities.MaxTracks));
        SelectionSummaryText?.SetCurrentValue(
            System.Windows.Controls.TextBlock.TextProperty,
            Localization.Format(
                "L.AdvancedAudio.SelectionSummary",
                selected,
                tracks.Count));
    }

    private void UpdateEmptyState(bool available)
    {
        bool empty = ApplicationsView.IsEmpty;
        EmptyState.Visibility = empty && GamesView.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        ApplicationsList.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        if (!empty)
            return;

        EmptyTitleText.Text = Localization.Text(
            available
                ? "L.AdvancedAudio.EmptyTitle"
                : "L.AdvancedAudio.UnavailableTitle");
        EmptyDetailText.Text = Localization.Text(
            available
                ? "L.AdvancedAudio.EmptyDetail"
                : "L.AdvancedAudio.UnavailableDetail");
    }

    private void SearchBox_TextChanged(
        object sender,
        System.Windows.Controls.TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        ApplicationsView.Refresh();
        GamesView.Refresh();
        if (_receivedFirstUpdate)
            UpdateEmptyState(_sessionsAvailable);
    }

    private void Done_Click(object sender, RoutedEventArgs e)
    {
        ProcessAudioRouteItem[] selected = _applications
            .Where(item => item.IsSelected)
            .ToArray();
        bool keepLegacy = _migrateGameAudio && !_sawDetectedGame && SelectDetectedGamesBox.IsChecked == true;
        if (selected.Length == 0 && !_microphoneEnabled && !keepLegacy)
        {
            ValidationText.Text = Localization.Text(
                "L.AdvancedAudio.SelectAtLeastOne");
            ValidationBanner.Visibility = Visibility.Visible;
            return;
        }

        ResultRoutes = _applications.Where(item => item.HasExplicitRoute || item.IsSelected)
            .Select(item => new ProcessAudioRoute
            {
                Executable = item.Executable,
                Track = item.Track,
                Enabled = item.IsSelected && item.CaptureEnabled,
                GameExecutablePath = item.GameExecutablePath,
            })
            .OrderBy(route => route.Executable, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        ResultMicrophoneTrack = MicrophoneTrackBox.SelectedValue is int track
            ? track
            : 1;
        KeepLegacyGameAudio = keepLegacy;
        DialogResult = true;
    }

    private void GamesChanged()
    {
        if (_closing) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_closing) return;
            RefreshLegacyGamePaths();
            UpdateApplications(_lastUpdate?.Sessions ?? []);
        });
    }

    private void RefreshLegacyGamePaths()
    {
        var unresolved = _applications.Where(item => item.HasExplicitRoute && item.GameExecutablePath is null)
            .Select(item => item.Executable).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _legacyGamePaths = unresolved.Count == 0
            ? new(StringComparer.OrdinalIgnoreCase)
            : GameDetectionService.Shared.Classifier.Entries()
                .Where(entry => entry.Classification == GameClassification.Game)
                .GroupBy(entry => Config.NormalizeExecutableName(Path.GetFileName(entry.Path)), StringComparer.OrdinalIgnoreCase)
                .Where(group => unresolved.Contains(group.Key) && group.Count() == 1)
                .ToDictionary(group => group.Key, group => group.Single(), StringComparer.OrdinalIgnoreCase);
    }

    private void ApplyGameSelection()
    {
        _updatingCategory = true;
        try
        {
            foreach (ProcessAudioRouteItem item in _applications.Where(item => item.IsRunning && !item.IsGame && !item.HasExplicitRoute))
            {
                if (item.HasGameTrackSuggestion)
                    item.IsSelected = false;
            }

            var used = _applications.Where(item => item.IsSelected).Select(item => item.Track).ToHashSet();
            if (_microphoneEnabled && MicrophoneTrackBox.SelectedValue is int microphoneTrack)
                used.Add(microphoneTrack);
            foreach (ProcessAudioRouteItem item in _applications.Where(item => IsRunningGame(item) && !item.HasExplicitRoute && !item.IsSelected))
            {
                int track = item.HasGameTrackSuggestion && !used.Contains(item.Track)
                    ? item.Track
                    : AvailableTracks.FirstOrDefault(option => !used.Contains(option.Number))?.Number ?? 0;
                item.HasGameTrackSuggestion = true;
                if (track > 0)
                {
                    item.Track = track;
                    used.Add(track);
                    item.IsSelected = SelectDetectedGamesBox.IsChecked == true;
                }
            }
        }
        finally { _updatingCategory = false; }
    }

    private void SelectDetectedGames_Changed(object sender, RoutedEventArgs e)
    {
        if (_updatingCategory) return;
        if (SelectDetectedGamesBox.IsChecked == true)
            ApplyGameSelection();
        else
        {
            _updatingCategory = true;
            try
            {
                foreach (ProcessAudioRouteItem item in _applications.Where(item => !item.HasExplicitRoute))
                    item.IsSelected = false;
            }
            finally { _updatingCategory = false; }
        }
        ValidationBanner.Visibility = Visibility.Collapsed;
        UpdateText();
    }

    private void GameExpand_Click(object sender, RoutedEventArgs e) =>
        SetGameExpanded(GameExpandedPanel.Visibility != Visibility.Visible);

    private void SetGameExpanded(bool expand)
    {
        GameExpandedPanel.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
        GameChevron.RenderTransform = new RotateTransform(expand ? 180 : 0);
    }

    private void GameSettings_Click(object sender, RoutedEventArgs e) => new GameManagementWindow { Owner = this }.ShowDialog();

    private void Cancel_Click(object sender, RoutedEventArgs e) =>
        DialogResult = false;

    private void Close_Click(object sender, RoutedEventArgs e) =>
        DialogResult = false;

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            DialogResult = false;
        }
    }

    private void AnimateEntrance()
    {
        Opacity = 0;
        BeginAnimation(
            OpacityProperty,
            new System.Windows.Media.Animation.DoubleAnimation(
                0,
                1,
                TimeSpan.FromMilliseconds(150)));
    }
}

public sealed record AudioTrackOption(int Number, string Label)
{
    public override string ToString() => Label;
}

internal sealed class ProcessAudioRouteItem : INotifyPropertyChanged
{
    private string _displayName;
    private bool _isSelected;
    private int _track;
    private double _peak;
    private bool _isRunning;
    private bool _isActive;
    private bool _hasAudioSession;
    private bool _captureEnabled;
    private int _processCount;
    private ImageSource? _icon;
    private string? _iconPath;

    internal ProcessAudioRouteItem(
        string executable,
        string displayName,
        bool isSelected,
        int track,
        bool captureEnabled)
    {
        Executable = executable;
        _displayName = string.IsNullOrWhiteSpace(displayName)
            ? Path.GetFileNameWithoutExtension(executable)
            : displayName;
        _isSelected = isSelected;
        _track = track;
        _captureEnabled = captureEnabled;
    }

    internal event Action<ProcessAudioRouteItem>? Changed;
    public event PropertyChangedEventHandler? PropertyChanged;

    public string Executable { get; }
    internal bool HasExplicitRoute { get; set; }
    internal bool HasGameTrackSuggestion { get; set; }
    internal string? GameExecutablePath { get; set; }
    private GameClassification _category;
    public bool IsGame => _category == GameClassification.Game;
    public DateTimeOffset StartedAt { get; private set; }
    public string CategoryLabel => _category switch { GameClassification.Game => "Game", GameClassification.NonGame => "Non-game", _ => "Unknown" };
    private static Brush ChipBrush(byte r, byte g, byte b) { var brush = new SolidColorBrush(Color.FromRgb(r, g, b)); brush.Freeze(); return brush; }
    private static readonly Brush[] Backgrounds = [ChipBrush(40, 43, 44), ChipBrush(0, 42, 24), ChipBrush(49, 15, 15)];
    private static readonly Brush[] Foregrounds = [ChipBrush(205, 209, 210), ChipBrush(0, 217, 105), ChipBrush(255, 111, 103)];
    public Brush CategoryBackground => Backgrounds[(int)_category];
    public Brush CategoryForeground => Foregrounds[(int)_category];

    internal bool UpdateClassification(string? path, DateTimeOffset started = default)
    {
        if (string.IsNullOrWhiteSpace(path) && GameExecutablePath is not null)
            return UpdateOfflineGame(null);

        var classifier = GameDetectionService.Shared.Classifier;
        GameClassification category = classifier.Classify(path, Executable).Classification;
        if (category == GameClassification.Unknown && GameExecutablePath is not null &&
            GameExecutablePath.Equals(GameClassifier.NormalizePath(path), StringComparison.OrdinalIgnoreCase))
            category = GameClassification.Game;
        if (category == GameClassification.Game)
            GameExecutablePath = ProcessAudioRoute.NormalizeGamePath(Executable, path) ?? GameExecutablePath;
        return ApplyClassification(category, started);
    }

    internal bool UpdateOfflineGame(GameEvidence? legacyGame)
    {
        GameExecutablePath ??= legacyGame?.Path;
        if (GameExecutablePath is not string path)
            return false;

        var classifier = GameDetectionService.Shared.Classifier;
        GameClassification current = classifier.Classify(path, Executable, log: false).Classification;
        if (current == GameClassification.Game)
            DisplayName = legacyGame?.Name ?? classifier.NameForPath(path);
        // A saved game path can outlive the discovery cache. An explicit
        // exclusion still overrides the remembered classification.
        return ApplyClassification(current == GameClassification.NonGame ? current : GameClassification.Game);
    }

    private bool ApplyClassification(GameClassification category, DateTimeOffset started = default)
    {
        if (_category == category && (started == default || started == StartedAt)) return false;
        _category = category;
        if (started != default) StartedAt = started;
        foreach (string name in new[] { nameof(IsGame), nameof(StartedAt), nameof(CategoryLabel), nameof(CategoryBackground), nameof(CategoryForeground) }) OnPropertyChanged(name);
        return true;
    }
    public string DisplayName
    {
        get => _displayName;
        private set => SetField(ref _displayName, value);
    }
    public string Initials => BuildInitials(DisplayName);
    public ImageSource? Icon
    {
        get => _icon;
        private set => SetField(ref _icon, value);
    }
    public string GroupName => Localization.Text(
        IsActive
                ? "L.AdvancedAudio.Available"
                : "L.AdvancedAudio.OtherProcesses");
    public int GroupOrder => IsActive ? 0 : 1;
    public string ProcessCountText => ProcessCount > 1
        ? Localization.Format("L.AdvancedAudio.ProcessCount", ProcessCount)
        : "";
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (!SetField(ref _isSelected, value))
                return;
            if (value)
                CaptureEnabled = true;
            OnPropertyChanged(nameof(GroupName));
            OnPropertyChanged(nameof(GroupOrder));
            Changed?.Invoke(this);
        }
    }
    public bool CaptureEnabled
    {
        get => _captureEnabled;
        private set => SetField(ref _captureEnabled, value);
    }
    public int Track
    {
        get => _track;
        set
        {
            if (SetField(ref _track, value))
                Changed?.Invoke(this);
        }
    }
    public double Peak
    {
        get => _peak;
        private set => SetField(ref _peak, value);
    }
    public bool IsRunning
    {
        get => _isRunning;
        private set => SetField(ref _isRunning, value);
    }
    public bool IsActive
    {
        get => _isActive;
        private set
        {
            if (!SetField(ref _isActive, value))
                return;
            OnPropertyChanged(nameof(GroupName));
            OnPropertyChanged(nameof(GroupOrder));
        }
    }
    public bool HasAudioSession
    {
        get => _hasAudioSession;
        private set => SetField(ref _hasAudioSession, value);
    }
    public int ProcessCount
    {
        get => _processCount;
        private set
        {
            if (SetField(ref _processCount, value))
                OnPropertyChanged(nameof(ProcessCountText));
        }
    }

    internal bool UpdateSession(ProcessAudioSessionSnapshot session)
    {
        bool wasRunning = IsRunning;
        int previousGroupOrder = GroupOrder;
        string previousDisplayName = DisplayName;
        DisplayName = session.DisplayName;
        OnPropertyChanged(nameof(Initials));
        Peak = session.Peak;
        IsRunning = true;
        IsActive = session.IsActive;
        HasAudioSession = session.HasAudioSession;
        ProcessCount = session.ProcessCount;
        return !wasRunning || previousGroupOrder != GroupOrder ||
               !string.Equals(
                   previousDisplayName,
                   DisplayName,
                   StringComparison.CurrentCulture);
    }

    internal bool MarkNotRunning()
    {
        bool wasRunning = IsRunning;
        int previousGroupOrder = GroupOrder;
        Peak = 0;
        IsRunning = false;
        IsActive = false;
        HasAudioSession = false;
        ProcessCount = 0;
        return wasRunning || previousGroupOrder != GroupOrder;
    }

    internal bool BeginIconLoad(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath) ||
            string.Equals(
                _iconPath,
                executablePath,
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        _iconPath = executablePath;
        return true;
    }

    internal void ApplyIcon(string executablePath, ImageSource? icon)
    {
        if (string.Equals(
                _iconPath,
                executablePath,
                StringComparison.OrdinalIgnoreCase))
        {
            Icon = icon;
        }
    }

    private static string BuildInitials(string displayName)
    {
        string[] words = displayName.Split(
            [' ', '-', '_'],
            StringSplitOptions.RemoveEmptyEntries);
        if (words.Length >= 2)
            return string.Concat(words.Take(2).Select(word => char.ToUpper(
                word[0],
                CultureInfo.CurrentCulture)));
        return displayName.Length == 0
            ? "?"
            : char.ToUpper(displayName[0], CultureInfo.CurrentCulture).ToString();
    }

    private bool SetField<T>(
        ref T field,
        T value,
        [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
