using System.IO;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Captail;

/// <summary>Bounded local metadata discovery. No network, drive crawl or elevation.</summary>
internal sealed class GameInstallationDiscovery
{
    private readonly Dictionary<string, string[]> _executables = new(StringComparer.OrdinalIgnoreCase);
    internal List<GameEvidence> Scan(CancellationToken stopping = default)
    {
        var entries = new List<GameEvidence>();
        Safe("GameConfigStore", () => ReadGameConfig(entries));
        Safe("Steam", () => ReadSteam(entries, stopping));
        Safe("Epic", () => ReadEpic(entries, stopping));
        Safe("GOG", () => ReadGog(entries, stopping));
        Safe("BAM", () => ReadBam(entries));
        return entries;
    }

    private static void Safe(string source, Action action)
    {
        try { action(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or
            ArgumentException or JsonException or InvalidDataException or OverflowException or FormatException or IndexOutOfRangeException or InvalidOperationException)
        { Log.Event(DiagnosticLevel.Info, "Games", "game.source-unavailable", new { source, error = e.GetType().Name }); }
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > 8 * 1024 * 1024) throw new InvalidDataException("Manifest exceeds size limit.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static void ReadGameConfig(List<GameEvidence> entries)
    {
        using RegistryKey? parent = Registry.CurrentUser.OpenSubKey(@"System\GameConfigStore\Children");
        if (parent is null) return;
        foreach (string child in parent.GetSubKeyNames().Take(8192)) Safe("GameConfigStore entry", () =>
        {
            using RegistryKey? key = parent.OpenSubKey(child);
            string path = GameClassifier.NormalizePath(key?.GetValue("MatchedExeFullPath") as string);
            if (path.Length == 0) return;
            bool exists = File.Exists(path);
            entries.Add(new(path, Path.GetFileNameWithoutExtension(path), "GameConfigStore", GameClassification.Unknown,
                exists ? "GameConfigStore candidate; confirmation required" : "Stale GameConfigStore entry; executable missing"));
        });
    }

    private void ReadSteam(List<GameEvidence> entries, CancellationToken stopping)
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (RegistryKey? key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
            if (key?.GetValue("SteamPath") is string root) roots.Add(root.Replace('/', '\\'));
        using (RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam"))
            if (key?.GetValue("InstallPath") is string root) roots.Add(root);
        foreach (string root in roots.ToArray()) Safe("Steam libraries", () =>
        {
            Kv libraries = Kv.ParseText(ReadShared(Path.Combine(root, "steamapps", "libraryfolders.vdf")));
            foreach (Kv library in libraries.Child("libraryfolders").Children.Values)
            {
                string path = library.Text.Length > 0 ? library.Text : library.Value("path");
                if (Path.IsPathFullyQualified(path)) roots.Add(path);
            }
        });
        var manifests = new List<(string Path, string Root, string Id, string Name)>();
        foreach (string root in roots) Safe("Steam manifests", () =>
        {
            string apps = Path.Combine(root, "steamapps");
            foreach (string manifest in Directory.EnumerateFiles(apps, "appmanifest_*.acf").Take(4096))
            {
                stopping.ThrowIfCancellationRequested();
                Safe("Steam manifest", () =>
                {
                    Kv state = Kv.ParseText(ReadShared(manifest)).Child("AppState");
                    string install = state.Value("installdir");
                    string gameRoot = ContainedPath(Path.Combine(apps, "common"), install);
                    if (gameRoot.Length > 0 && Directory.Exists(gameRoot))
                        manifests.Add((manifest, gameRoot, state.Value("appid"), state.Value("name")));
                });
            }
        });
        var appInfo = new Dictionary<uint, Kv>();
        var ids = manifests.Select(item => uint.TryParse(item.Id, out uint id) ? id : 0).ToHashSet();
        foreach (string root in roots) Safe("Steam appinfo", () =>
        {
            foreach (var pair in ReadSteamAppInfo(Path.Combine(root, "appcache", "appinfo.vdf"), ids)) appInfo[pair.Key] = pair.Value;
        });
        foreach (var manifest in manifests)
        {
            stopping.ThrowIfCancellationRequested();
            appInfo.TryGetValue(uint.TryParse(manifest.Id, out uint id) ? id : 0, out Kv? info);
            string type = info?.Child("common").Value("type") ?? "";
            string displayName = info?.Child("common").Value("name") is { Length: > 0 } title ? title : manifest.Name;
            bool game = new[] { "Game", "Demo", "Mod" }.Contains(type, StringComparer.OrdinalIgnoreCase);
            bool nonGame = type.Length > 0 && !game;
            Kv[] options = info?.Child("config").Child("launch").Children.Values.ToArray() ?? [];
            bool IsTool(Kv option) => option.Value("type").ToLowerInvariant() is
                "4" or "6" or "7" or "8" or "9" or "14" or "1000" or "config" or "server" or "editor"
                or "manual" or "benchmark" or "openvroverlay" or "dialog" || new[] { "tool", "editor", "sdk" }.Any(marker =>
                option.Value("description").Contains(marker, StringComparison.OrdinalIgnoreCase)) ||
                new[] { "-tools", "-editor", "-sdk" }.Any(marker => option.Value("arguments").Contains(marker, StringComparison.OrdinalIgnoreCase));
            HashSet<string> launch = SteamLaunchExecutables(manifest.Root, options.Where(option => !IsTool(option)));
            HashSet<string> tools = SteamLaunchExecutables(manifest.Root, options.Where(IsTool));
            tools.ExceptWith(launch);
            string[] executables = InstallationExecutables(manifest.Root, launch.Concat(tools), stopping);
            HashSet<string> wrappers = FindLaunchWrappers(manifest.Root, executables);
            foreach (string exe in executables)
            {
                bool helper = IsInstallationHelper(manifest.Root, exe) || tools.Contains(exe) || wrappers.Contains(exe);
                bool known = CatalogMatchesInstallation(exe, displayName) || CatalogMatchesInstallation(exe, manifest.Name);
                bool shipping = IsUnrealShippingExecutable(exe);
                bool launchTarget = launch.Contains(exe);
                GameClassification classification = nonGame || helper ? GameClassification.NonGame :
                    (game && (launchTarget || shipping || known)) || (type.Length == 0 && known)
                        ? GameClassification.Game : GameClassification.Unknown;
                entries.Add(new(exe, displayName, "Steam", classification,
                    nonGame ? $"Steam common/type={type}; not a game" : helper ? "Installation helper or launcher" :
                    classification == GameClassification.Game ? $"Steam installation {manifest.Id}; type={type}; launch/catalog/game executable" :
                    "Steam installation; executable role or application type needs confirmation", NotificationCandidate: launchTarget || shipping));
            }
        }
    }

    private static HashSet<string> SteamLaunchExecutables(string root, IEnumerable<Kv> options) =>
        options.Where(option =>
        {
            string osList = option.Child("config").Value("oslist");
            return osList.Length == 0 || osList.Split(',', StringSplitOptions.TrimEntries).Contains("windows", StringComparer.OrdinalIgnoreCase);
        }).Select(option => ContainedExecutable(root, option.Value("executable")))
            .Where(path => path.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private void ReadEpic(List<GameEvidence> entries, CancellationToken stopping)
    {
        string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Epic", "EpicGamesLauncher", "Data", "Manifests");
        foreach (string file in Directory.EnumerateFiles(directory, "*.item").Take(4096)) Safe("Epic manifest", () =>
        {
            stopping.ThrowIfCancellationRequested();
            using JsonDocument document = JsonDocument.Parse(ReadShared(file));
            JsonElement root = document.RootElement;
            string Value(string name) => root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
            string install = Value("InstallLocation");
            if (!Path.IsPathFullyQualified(install) || !Directory.Exists(install)) return;
            string launch = ContainedExecutable(install, Value("LaunchExecutable"));
            string name = Value("DisplayName");
            string[] categories = root.TryGetProperty("AppCategories", out JsonElement list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString() ?? "").ToArray() : [];
            bool game = categories.Contains("games", StringComparer.OrdinalIgnoreCase);
            bool application = categories.Contains("applications", StringComparer.OrdinalIgnoreCase);
            string[] executables = InstallationExecutables(install, [launch], stopping);
            HashSet<string> wrappers = FindLaunchWrappers(install, executables);
            foreach (string exe in executables)
            {
                bool helper = IsInstallationHelper(install, exe) || wrappers.Contains(exe);
                bool known = CatalogMatchesInstallation(exe, name);
                bool target = exe.Equals(launch, StringComparison.OrdinalIgnoreCase) || IsUnrealShippingExecutable(exe);
                GameClassification classification = application || helper ? GameClassification.NonGame :
                    (game && target) || known ? GameClassification.Game : GameClassification.Unknown;
                entries.Add(new(exe, name, "Epic", classification, classification == GameClassification.Game
                    ? "Epic installed game launch/shipping executable or catalog match" : "Epic installation metadata; application/helper or confirmation required", NotificationCandidate: target));
            }
        });
    }

    private void ReadGog(List<GameEvidence> entries, CancellationToken stopping)
    {
        foreach (RegistryView view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
        foreach (RegistryHive hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser }) Safe("GOG registry", () =>
        {
            using RegistryKey registry = RegistryKey.OpenBaseKey(hive, view);
            using RegistryKey? games = registry.OpenSubKey(@"SOFTWARE\GOG.com\Games");
            if (games is null) return;
            foreach (string id in games.GetSubKeyNames().Take(4096)) Safe("GOG game", () =>
            {
                stopping.ThrowIfCancellationRequested();
                using RegistryKey? key = games.OpenSubKey(id);
                string install = key?.GetValue("path") as string ?? "";
                if (!Path.IsPathFullyQualified(install) || !Directory.Exists(install)) return;
                string name = key?.GetValue("gameName") as string ?? id;
                string launch = ContainedExecutable(install, key?.GetValue("exe") as string ?? "");
                var launches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var tools = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string manifest = Path.Combine(install, $"goggame-{id}.info");
                if (File.Exists(manifest)) Safe("GOG info", () =>
                {
                    using JsonDocument doc = JsonDocument.Parse(ReadShared(manifest));
                    if (!doc.RootElement.TryGetProperty("playTasks", out JsonElement tasks) || tasks.ValueKind != JsonValueKind.Array) return;
                    foreach (JsonElement task in tasks.EnumerateArray())
                    {
                        if (task.ValueKind != JsonValueKind.Object ||
                            !task.TryGetProperty("path", out JsonElement path) || path.ValueKind != JsonValueKind.String)
                            continue;
                        string exe = ContainedExecutable(install, path.GetString() ?? "");
                        if (exe.Length == 0) continue;
                        if (IsGogGameTask(task)) launches.Add(exe);
                        else tools.Add(exe);
                    }
                });
                if (launch.Length > 0 && !tools.Contains(launch)) launches.Add(launch);
                string[] executables = InstallationExecutables(install, launches.Concat(tools), stopping);
                HashSet<string> wrappers = FindLaunchWrappers(install, executables);
                foreach (string exe in executables)
                {
                    bool helper = IsInstallationHelper(install, exe) || wrappers.Contains(exe) ||
                        (tools.Contains(exe) && !launches.Contains(exe));
                    bool known = CatalogMatchesInstallation(exe, name);
                    bool target = launches.Contains(exe) || IsUnrealShippingExecutable(exe);
                    entries.Add(new(exe, name, "GOG", helper ? GameClassification.NonGame : target || known
                        ? GameClassification.Game : GameClassification.Unknown, helper ? "GOG helper or launcher" :
                        target || known ? "GOG installed game launch/shipping executable or catalog match" : "GOG installation; executable role needs confirmation"));
                }
            });
        });
    }

    internal static bool IsGogGameTask(JsonElement task)
    {
        if (task.TryGetProperty("category", out JsonElement category) && category.ValueKind == JsonValueKind.String &&
            category.GetString() is { Length: > 0 } value)
            return value.Equals("game", StringComparison.OrdinalIgnoreCase);
        return task.TryGetProperty("isPrimary", out JsonElement primary) && (primary.ValueKind == JsonValueKind.True ||
            (primary.ValueKind == JsonValueKind.String && bool.TryParse(primary.GetString(), out bool result) && result));
    }

    internal static bool CatalogMatchesInstallation(string exe, string installationName)
    {
        string? catalogName = GameCatalog.ExactNameForExecutable(Path.GetFileName(exe));
        if (catalogName is null || string.IsNullOrWhiteSpace(installationName)) return false;
        static string TitleKey(string name) => string.Concat(name.Where(char.IsLetterOrDigit));
        return TitleKey(catalogName).Equals(TitleKey(installationName), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsUnrealShippingExecutable(string path) =>
        path.EndsWith("-Win64-Shipping.exe", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Path.GetFileName(Path.GetDirectoryName(path)), "Win64", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(path))), "Binaries", StringComparison.OrdinalIgnoreCase);

    internal static HashSet<string> FindLaunchWrappers(string root, IReadOnlyCollection<string> executables)
    {
        const string shippingSuffix = "-Win64-Shipping.exe";
        var paths = executables.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var wrappers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string exe in executables.Where(IsUnrealShippingExecutable))
        {
            if (IsInstallationHelper(root, exe)) continue;
            string wrapper = Path.Combine(root, Path.GetFileName(exe)[..^shippingSuffix.Length] + ".exe");
            if (paths.Contains(wrapper)) wrappers.Add(wrapper);
        }

        // BeamNG's root executable opens its launcher. The renderer runs under Bin64.
        string beamNgLauncher = Path.Combine(root, "BeamNG.drive.exe");
        if (paths.Contains(beamNgLauncher) && paths.Contains(Path.Combine(root, "Bin64", "BeamNG.drive.x64.exe")))
            wrappers.Add(beamNgLauncher);
        return wrappers;
    }

    private static bool IsInstallationHelper(string root, string exe) =>
        GameClassifier.IsUtility(Path.GetFileName(exe), exe) ||
        Path.GetRelativePath(root, Path.GetDirectoryName(exe)!).Split(Path.DirectorySeparatorChar)
            .Any(part => part.ToLowerInvariant() is "_commonredist" or "redist" or "redistributables" or "prerequisites" or "tools" or "sdk");

    private string[] InstallationExecutables(string root, IEnumerable<string> launch, CancellationToken stopping) =>
        Executables(root, stopping).Concat(launch.Where(path => path.Length > 0))
            .Distinct(StringComparer.OrdinalIgnoreCase).Where(File.Exists).ToArray();

    private static string ContainedExecutable(string root, string path) =>
        GameClassifier.NormalizePath(ContainedPath(root, path));

    private static void ReadBam(List<GameEvidence> entries)
    {
        string? sid = WindowsIdentity.GetCurrent().User?.Value;
        if (sid is null) return;
        using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\bam\State\UserSettings\" + sid);
        if (key is null) return;
        foreach (string name in key.GetValueNames().Take(16384)) Safe("BAM entry", () =>
        {
            if (key.GetValue(name) is not byte[] bytes || bytes.Length < 8) return;
            string path = GameProcessInterop.DevicePathToDosPath(name);
            if (path.Length == 0) return;
            DateTimeOffset timestamp = DateTimeOffset.FromFileTime(BitConverter.ToInt64(bytes, 0));
            entries.Add(new(path, Path.GetFileNameWithoutExtension(path), "BAM", GameClassification.Unknown,
                "Historical activity only; neither game nor running-process evidence", timestamp));
        });
    }

    private string[] Executables(string root, CancellationToken stopping)
    {
        // Cache installation walks for this session. Refresh explicitly invalidates this cache.
        if (_executables.TryGetValue(root, out string[]? cached)) return cached;
        var result = new List<string>();
        var queue = new Queue<(string Path, int Depth)>();
        queue.Enqueue((root, 0));
        int visited = 0;
        while (queue.Count > 0 && visited++ < 2500 && result.Count < 512)
        {
            stopping.ThrowIfCancellationRequested();
            var current = queue.Dequeue();
            Safe("Game executable directory", () =>
            {
                if ((File.GetAttributes(current.Path) & FileAttributes.ReparsePoint) != 0) return;
                result.AddRange(Directory.EnumerateFiles(current.Path, "*.exe").Take(512 - result.Count));
                if (current.Depth >= 7) return;
                foreach (string child in Directory.EnumerateDirectories(current.Path).Take(512))
                {
                    string leaf = Path.GetFileName(child).ToLowerInvariant();
                    if (leaf is "node_modules" or "engine" or "content" or "_commonredist" or "redist" or "directx" or "dotnet" or "sdk") continue;
                    if (queue.Count < 2500) queue.Enqueue((child, current.Depth + 1));
                }
            });
        }
        return _executables[root] = result.ToArray();
    }

    internal void Invalidate() => _executables.Clear();

    internal static string ContainedPath(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative)) return "";
        try
        {
            string normalizedRoot = Path.GetFullPath(root).TrimEnd('\\') + "\\";
            string path = Path.GetFullPath(Path.Combine(normalizedRoot, relative.Trim('"').Replace('/', '\\')));
            return path.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase) ? path : "";
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return ""; }
    }

    internal static Dictionary<uint, Kv> ReadSteamAppInfo(string path, HashSet<uint> wanted)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > 256 * 1024 * 1024) throw new InvalidDataException("Steam appinfo exceeds limit.");
        using var reader = new BinaryReader(stream, Encoding.UTF8);
        uint magic = reader.ReadUInt32();
        int version = (int)(magic & 255);
        if ((magic >> 8) != 0x075644 || version is < 39 or > 41) throw new InvalidDataException("Unsupported Steam appinfo version.");
        reader.ReadUInt32();
        string[]? table = null;
        if (version == 41)
        {
            long offset = reader.ReadInt64();
            if (offset < 16 || offset >= stream.Length) throw new InvalidDataException("Invalid Steam string table.");
            stream.Position = offset;
            uint count = reader.ReadUInt32();
            if (count > 1000000) throw new InvalidDataException("Steam string table exceeds limit.");
            table = new string[count];
            for (int index = 0; index < count; index++) table[index] = Kv.ReadString(reader);
            stream.Position = 16;
        }
        var result = new Dictionary<uint, Kv>();
        while (stream.Position + 4 <= stream.Length)
        {
            uint id = reader.ReadUInt32();
            if (id == 0) break;
            uint length = reader.ReadUInt32();
            long end = stream.Position + length;
            if (end > stream.Length || length < (version >= 40 ? 60 : 40)) throw new InvalidDataException("Invalid Steam app record.");
            if (wanted.Contains(id))
            {
                stream.Position += version >= 40 ? 60 : 40;
                Kv data = Kv.ParseBinary(reader, table, end);
                result[id] = data.Children.TryGetValue("appinfo", out Kv? app) ? app : data;
            }
            stream.Position = end;
        }
        return result;
    }

    internal sealed class Kv
    {
        internal string Text { get; set; } = "";
        internal Dictionary<string, Kv> Children { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal Kv Child(string key) => Children.GetValueOrDefault(key) ?? new Kv();
        internal string Value(string key) => Child(key).Text;

        internal static Kv ParseText(string value)
        {
            string[] tokens = Regex.Matches(value, "\"(?:\\\\.|[^\"\\\\])*\"|[{}]|//[^\\r\\n]*")
                .Select(match => match.Value).Where(token => !token.StartsWith("//")).ToArray();
            int index = 0;
            string Decode(string token) => token.Trim('"').Replace("\\\"", "\"").Replace("\\\\", "\\");
            Kv Read(int depth)
            {
                if (depth > 32) throw new InvalidDataException("VDF nesting exceeds limit.");
                var node = new Kv();
                while (index < tokens.Length && tokens[index] != "}")
                {
                    string name = Decode(tokens[index++]);
                    if (index >= tokens.Length) throw new InvalidDataException("Truncated VDF.");
                    string next = tokens[index++];
                    node.Children[name] = next == "{" ? Read(depth + 1) : new Kv { Text = Decode(next) };
                }
                if (index < tokens.Length) index++;
                return node;
            }
            return Read(0);
        }

        internal static string ReadString(BinaryReader reader)
        {
            var bytes = new List<byte>();
            for (int index = 0; index < 65536; index++)
            {
                byte value = reader.ReadByte();
                if (value == 0) return Encoding.UTF8.GetString(bytes.ToArray());
                bytes.Add(value);
            }
            throw new InvalidDataException("VDF string exceeds limit.");
        }

        internal static Kv ParseBinary(BinaryReader reader, string[]? table, long end, int depth = 0)
        {
            if (depth > 32) throw new InvalidDataException("Binary VDF nesting exceeds limit.");
            var node = new Kv();
            while (reader.BaseStream.Position < end)
            {
                byte type = reader.ReadByte();
                if (type == 8) return node;
                string key;
                if (table is null) key = ReadString(reader);
                else
                {
                    uint index = reader.ReadUInt32();
                    if (index >= table.Length) throw new InvalidDataException("Invalid VDF string-table index.");
                    key = table[index];
                }
                var child = new Kv();
                switch (type)
                {
                    case 0: child = ParseBinary(reader, table, end, depth + 1); break;
                    case 1: child.Text = ReadString(reader); break;
                    case 2: child.Text = reader.ReadInt32().ToString(); break;
                    case 3: reader.ReadSingle(); break;
                    case 4: case 6: reader.ReadUInt32(); break;
                    case 7: case 10: reader.ReadUInt64(); break;
                    default: throw new InvalidDataException($"Unsupported binary VDF type {type}.");
                }
                if (reader.BaseStream.Position > end) throw new InvalidDataException("VDF record overrun.");
                node.Children[key] = child;
            }
            throw new InvalidDataException("Truncated binary VDF.");
        }
    }
}
