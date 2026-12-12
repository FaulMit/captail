using System.IO;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;

namespace Captail;

public partial class GameManagementWindow : Window
{
    private bool _closed;
    private readonly GameDetectionService _games;
    public GameManagementWindow() : this(GameDetectionService.Shared) { }
    internal GameManagementWindow(GameDetectionService games)
    {
        _games = games;
        InitializeComponent();
        Loaded += (_, _) => { _games.Changed += OnGamesChanged; Reload(); };
        Closed += (_, _) => { _closed = true; _games.Changed -= OnGamesChanged; };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }

    private void OnGamesChanged() { if (!_closed) Dispatcher.BeginInvoke(Reload); }
    private void Reload()
    {
        if (_closed || GamesList is null || SearchBox is null) return;
        string query = SearchBox.Text.Trim();
        string? selected = (GamesList.SelectedItem as ManagedGame)?.Path;
        HashSet<string> running = _games.Running.Select(game => game.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        GamesList.ItemsSource = _games.Classifier.Entries()
            .Where(VisibleInCurrentList)
            .Where(entry => query.Length == 0 || entry.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                entry.Path.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Select(entry => new ManagedGame(entry.Name, entry.Path, Path.GetFileName(entry.Path),
                Localization.Text("L.Games." + entry.Classification),
                entry.Source + " · " + Localization.Text(!File.Exists(entry.Path) ? "L.Games.Missing" : running.Contains(entry.Path) ? "L.Games.Running" : "L.Games.Installed") +
                    (entry.LastActivity is { } last ? " · BAM: " + last.ToLocalTime().ToString("g") : ""), entry.Reason, entry.HasUserRule)).ToArray();
        GamesList.SelectedItem = GamesList.Items.Cast<ManagedGame>().FirstOrDefault(game => game.Path == selected);
        UpdateActions();
    }

    private bool VisibleInCurrentList(GameEvidence entry) => ListFilter.SelectedIndex switch
    {
        1 => entry.NotificationCandidate && File.Exists(entry.Path),
        2 => entry.HasUserRule && entry.Classification == GameClassification.NonGame,
        _ => entry.Classification == GameClassification.Game && (entry.HasUserRule || File.Exists(entry.Path)),
    };

    private void UpdateActions()
    {
        if (ConfirmButton is null || ExcludeButton is null || ResetButton is null) return;
        ManagedGame? selected = GamesList.SelectedItem as ManagedGame;
        ConfirmButton.Visibility = ListFilter.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        ConfirmButton.IsEnabled = selected is not null;
        ExcludeButton.Visibility = ListFilter.SelectedIndex == 2 ? Visibility.Collapsed : Visibility.Visible;
        ExcludeButton.IsEnabled = selected is not null;
        ResetButton.Visibility = ListFilter.SelectedIndex == 1 ? Visibility.Collapsed : Visibility.Visible;
        ResetButton.IsEnabled = selected?.HasUserRule == true;
    }

    private void ListFilter_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) => Reload();
    private void GamesList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) => UpdateActions();
    private void Search_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => Reload();
    private void Refresh_Click(object sender, RoutedEventArgs e) => _games.RefreshInstallations();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); }
    private void AddExe_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Filter = "Windows applications (*.exe)|*.exe", CheckFileExists = true, Multiselect = false };
        if (picker.ShowDialog(this) == true) AddExecutable(picker.FileName);
    }
    internal void AddExecutable(string path) => Save(path, GameClassification.Game);
    private void Confirm_Click(object sender, RoutedEventArgs e) => SaveSelected(GameClassification.Game);
    private void Exclude_Click(object sender, RoutedEventArgs e) => SaveSelected(GameClassification.NonGame);
    private void Reset_Click(object sender, RoutedEventArgs e) => SaveSelected(GameClassification.Unknown);
    private void SaveSelected(GameClassification classification)
    {
        if (GamesList.SelectedItem is ManagedGame game) Save(game.Path, classification, game.Name);
    }
    private void Save(string path, GameClassification classification, string? name = null)
    {
        try
        {
            _games.SetRule(path, classification, name);
            ErrorText.Text = ""; Reload();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log.Write($"Game rule save failed: {e.Message}");
            ErrorText.Text = Localization.Text("L.Games.SaveFailed");
        }
    }
    private sealed record ManagedGame(string Name, string Path, string Executable, string Status, string Details, string Reason, bool HasUserRule);
}
