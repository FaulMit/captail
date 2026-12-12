using System.IO;
using System.Text.Json;

namespace Captail;

internal enum GameClassification { Unknown, Game, NonGame }

internal sealed record GameEvidence(string Path, string Name, string Source,
    GameClassification Classification, string Reason, DateTimeOffset? LastActivity = null, bool NotificationCandidate = false)
{
    internal bool HasUserRule { get; init; }
}
internal sealed record GameDecision(GameClassification Classification, string Reason, bool IsCandidate);
internal sealed record GameRule(string Path, GameClassification Classification, string Name);

/// <summary>Exact-path classification. Historical activity never grants Game status.</summary>
internal sealed class GameClassifier
{
    private readonly object _gate = new();
    private readonly string _rulesPath;
    private Dictionary<string, GameRule> _rules = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, GameEvidence> _evidence = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, GameDecision> _logged = new(StringComparer.OrdinalIgnoreCase);

    internal GameClassifier(string rulesPath)
    {
        _rulesPath = rulesPath;
        if (!TryLoad(rulesPath)) TryLoad(rulesPath + ".bak");
    }

    internal static string NormalizePath(string? path)
    {
        try
        {
            string value = Environment.ExpandEnvironmentVariables(path?.Trim().Trim('"') ?? "");
            return Path.IsPathFullyQualified(value) &&
                Path.GetExtension(value).Equals(".exe", StringComparison.OrdinalIgnoreCase)
                ? Path.GetFullPath(value) : "";
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        { return ""; }
    }

    internal void ReplaceEvidence(IEnumerable<GameEvidence> entries)
    {
        var merged = new Dictionary<string, GameEvidence>(StringComparer.OrdinalIgnoreCase);
        foreach (GameEvidence entry in entries)
        {
            string path = NormalizePath(entry.Path);
            if (path.Length == 0) continue;
            if (!merged.TryGetValue(path, out GameEvidence? previous)) merged[path] = entry with { Path = path };
            else
            {
                GameEvidence strongest = Rank(entry.Classification) > Rank(previous.Classification) ? entry : previous;
                merged[path] = strongest with
                {
                    Path = path,
                    Source = string.Join(", ", (previous.Source + ", " + entry.Source).Split(", ").Distinct()),
                    LastActivity = previous.LastActivity > entry.LastActivity ? previous.LastActivity : entry.LastActivity ?? previous.LastActivity,
                    NotificationCandidate = previous.NotificationCandidate || entry.NotificationCandidate,
                };
            }
        }
        lock (_gate) _evidence = merged;
    }

    private static int Rank(GameClassification value) => value switch
    { GameClassification.NonGame => 3, GameClassification.Game => 2, _ => 1 };

    internal GameDecision Classify(string? path, string? executable = null, bool log = true)
    {
        string normalized = NormalizePath(path);
        string name = Config.NormalizeExecutableName(executable ?? Path.GetFileName(normalized));
        lock (_gate)
        {
            GameDecision decision;
            if (_rules.TryGetValue(normalized, out GameRule? rule))
                decision = new(rule.Classification, "User rule (exact executable path)", false);
            else if (IsUtility(name, normalized))
                decision = new(GameClassification.NonGame, "Known utility, launcher, helper or Windows process", false);
            else if (_evidence.TryGetValue(normalized, out GameEvidence? evidence))
                decision = new(evidence.Classification, evidence.Reason,
                    evidence.Classification == GameClassification.Unknown &&
                    (evidence.NotificationCandidate || evidence.Source.Split(", ").Contains("GameConfigStore")));
            else
                decision = new(GameClassification.Unknown, "No reliable installation or user evidence", false);

            // Log transitions, not every 500 ms observation. Bound long-running sessions.
            string key = normalized.Length > 0 ? normalized : name;
            if (log && (!_logged.TryGetValue(key, out GameDecision? previous) || previous != decision))
            {
                if (_logged.Count > 4096) _logged.Clear();
                _logged[key] = decision;
                Log.Event(DiagnosticLevel.Info, "Games", "game.classified",
                    new { path = normalized, executable = name, classification = decision.Classification.ToString(), decision.Reason });
            }
            return decision;
        }
    }

    internal IReadOnlyList<GameEvidence> Entries()
    {
        lock (_gate)
        {
            var result = new Dictionary<string, GameEvidence>(_evidence, StringComparer.OrdinalIgnoreCase);
            foreach (GameRule rule in _rules.Values)
            {
                result.TryGetValue(rule.Path, out GameEvidence? original);
                result[rule.Path] = new(rule.Path, rule.Name,
                    original is null ? "User" : original.Source + ", User", rule.Classification,
                    "User rule (exact executable path)", original?.LastActivity) { HasUserRule = true };
            }
            return result.Values.Select(entry =>
            {
                GameDecision decision = Classify(entry.Path, log: false);
                return entry with
                {
                    Classification = decision.Classification,
                    Reason = decision.Reason,
                    NotificationCandidate = decision.IsCandidate,
                };
            }).OrderBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }
    }

    internal string NameForPath(string path)
    {
        lock (_gate) return _rules.GetValueOrDefault(path)?.Name ?? _evidence.GetValueOrDefault(path)?.Name ?? Path.GetFileNameWithoutExtension(path);
    }

    internal void SetRule(string path, GameClassification classification, string? name = null)
    {
        string normalized = NormalizePath(path);
        if (normalized.Length == 0) throw new ArgumentException("Select an absolute executable path.", nameof(path));
        lock (_gate)
        {
            var next = new Dictionary<string, GameRule>(_rules, StringComparer.OrdinalIgnoreCase);
            if (classification == GameClassification.Unknown) next.Remove(normalized);
            else next[normalized] = new(normalized, classification, name ?? Path.GetFileNameWithoutExtension(normalized));
            Directory.CreateDirectory(Path.GetDirectoryName(_rulesPath)!);
            string temporary = _rulesPath + $".{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(next.Values, new JsonSerializerOptions { WriteIndented = true }));
                if (File.Exists(_rulesPath)) File.Replace(temporary, _rulesPath, _rulesPath + ".bak", true);
                else File.Move(temporary, _rulesPath);
                _rules = next;
            }
            finally { File.Delete(temporary); }
        }
    }

    private bool TryLoad(string path)
    {
        if (!File.Exists(path)) return false;
        try
        {
            GameRule[] rules = JsonSerializer.Deserialize<GameRule[]>(File.ReadAllText(path)) ?? [];
            _rules = rules.Where(rule => NormalizePath(rule.Path).Length > 0 &&
                rule.Classification is GameClassification.Game or GameClassification.NonGame)
                .GroupBy(rule => NormalizePath(rule.Path), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Last() with { Path = group.Key }, StringComparer.OrdinalIgnoreCase);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        { Log.Write($"Game rules unavailable: {e.GetType().Name}."); return false; }
    }

    private static readonly HashSet<string> KnownUtilities = new(StringComparer.OrdinalIgnoreCase)
        { "telegram", "discord", "chrome", "msedge", "firefox", "opera", "brave", "obs", "obs64", "captail",
            "steam", "steamwebhelper", "epicgameslauncher", "galaxyclient", "blender", "explorer", "dwm", "svchost",
            "audiodg", "system", "registry", "idle", "searchhost", "applicationframehost", "shellexperiencehost",
            "startmenuexperiencehost", "runtimebroker", "conhost", "cmd", "powershell", "pwsh", "windowsterminal",
            "taskmgr", "devenv", "code", "msbuild", "dotnet", "chatgpt", "codex", "werfault", "crashpad_handler",
            "resourcecompiler", "resourcecopy", "resourceinfo", "vconsole2", "vrad3", "hammer", "unrealeditor", "dota2cfg",
            "gmad", "gmad_win64", "gmpublish", "gmpublish_win64", "srcds", "srcds_win64",
            "aseprite", "discordcanary", "discordptb", "eadesktop", "lockapp", "livelywpf", "mediaplayer", "mpv",
            "ms-teams", "nvcontainer", "obs32", "opera_gx", "screenclippinghost", "searchapp", "signal", "slack",
            "snippingtool", "sharex", "greenshot", "flameshot", "paintdotnet", "photoshop", "premiere", "obsidian",
            "spotify", "systemsettings", "textinputhost", "ubisoftconnect", "vivaldi", "vlc", "wallpaper32", "wallpaper64",
            "wallpaper_engine", "webviewhost", "whatsapp", "wmplayer", "zoom" };
    private static readonly string[] Helpers = ["crashreport", "crashpad", "unins", "uninstall", "setup", "installer", "updater",
            "unitycrashhandler", "crashsender", "crash_sender", "crashuploader", "crash_uploader",
            "easyanticheat", "battleye", "ue4prereq", "vcredist", "dxsetup", "launcher", "sdk"];
    internal static bool IsUtility(string executable, string path = "")
    {
        string name = Path.GetFileNameWithoutExtension(executable);
        if (KnownUtilities.Contains(name)) return true;
        if (Helpers.Any(marker => name.Contains(marker, StringComparison.OrdinalIgnoreCase))) return true;
        if (name.StartsWith("dotnetfx", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("dedicatedserver", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith("editor", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("editor-win64-", StringComparison.OrdinalIgnoreCase))
            return true;
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";
        return path.StartsWith(windows, StringComparison.OrdinalIgnoreCase);
    }
}
