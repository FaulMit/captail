# Game detection and routing

`App` starts/stops one `GameDetectionService`, independently of capture. Its
out-of-context foreground hook runs on the WPF message-loop thread and only
signals work. WMI `Win32_ProcessStartTrace` / `Win32_ProcessStopTrace` wake a
coalescing worker. Two-second process snapshots reconcile exits, restarts, and
missed/unavailable WMI events. `ProcessSnapshot` reuses limited-information
process handles and `QueryFullProcessImageNameW`; creation time protects PID reuse.

`GameClassifier` is the common source for UI, audio, capture, and notifications.
Rules use normalized full executable paths, never bare filenames. User rules
come first, followed by known utilities and reliable installation evidence.
Unknown processes never become native Game Capture targets.

Local sources:

- GameConfigStore `Children/MatchedExeFullPath`: candidates, including explicit
  missing/stale status. Not proof of a game.
- Steam: registry install roots, `libraryfolders.vdf`, `appmanifest_*.acf`, local
  binary `appinfo.vdf` versions 39–41. Application type separates games/demos/mods
  from software/tools. Windows gameplay launch options, catalog matches for
  the same installed title, and binaries in Unreal's Binaries/Win64 directory
  identify targets. Exclude tools, editors, dedicated servers, redistributables,
  and recognized launch wrappers when their gameplay binary is present.
- Epic: `.item` manifests, categories, launch executable, bounded shipping EXEs.
- GOG: HKCU/HKLM, both registry views, `Games`, registry EXE and `goggame-*.info`
  gameplay tasks. Helpers remain excluded.
- BAM: current SID, optional read access, device-path conversion and FILETIME.
  Activity never grants Game status or running state. Prefetch is optional and
  is not read; no file modification time is presented as a launch timestamp.

No network, PCA, NVIDIA integration, privilege request, or classification by
process injection. Directory walks stay inside installed game roots, skip
reparse points/assets/redistributables, and have depth/count limits. Walks cache
for the session. Five-minute metadata refreshes reuse those walks; explicit
Refresh invalidates the cache. Slow discovery runs separately from observation.
Unsupported source formats/access failures log and degrade conservatively.

`game-rules.json`, beside `config.json` through `AppDataPaths`, stores exact-path
Game/NonGame rules with atomic replace and a backup. The management window saves
rules immediately. It opens on confirmed games. The Candidates view shows
existing executables with evidence for review, and the Exclusions view shows
user-defined NonGame rules. Remove/exclude sets NonGame without deleting files.
Reset removes the override. Audio defaults use staged settings/presets and retain
Done/Cancel semantics. Individual disabled routes survive process termination.

Native Game Capture holds the selected confirmed window across ordinary focus
changes, validates identity, and updates sources on the existing OBS scheduler.
Per-App Routing lists running and previously routed confirmed games under Game
and expands on new detections. A saved game path restores the category before
discovery is ready. Older name-only routes resolve from an unambiguous
confirmed installation. Selecting games stages an individual route with
the next free track. Existing per-app routes and manual selections retain
priority. A legacy shared Game routing setting preselects detected games for
conversion when the dialog is saved. With no confirmed game seen, leaving the
selection checkbox checked preserves that legacy setting.

The existing overlay supports an interactive candidate mode on a separate
instance: centered on the foreground monitor, no activation, two decision
buttons, 30-second timeout. Only Unknown justified candidates prompt while
recording is off. Expiry/dismissal never classifies. Classified executables are
not prompted again; ignored candidates are suppressed for the current off period.

Validation:

```powershell
dotnet run --project tools/GameDetectionQa -c Release
dotnet run --project tools/GameDetectionQa -c Release -- --live-steam
dotnet run --project tools/DisplayTopologyQa -c Release -- --game-selection-only
dotnet run --project tools/ProcessAudioFoundationQa -c Release
```

`--live-steam` requires the installed Among Us Steam game, launches a windowed
instance, records and saves replay, and closes only that instance. Default QA
uses isolated rules and real silent fixture processes, including forced WMI
fallback; it writes local evidence/screenshots under `.qa/game-detection`.
`--ui` opens an interactive routing window. Live Windows 10, GOG/Epic game hooks,
and physical microphone behavior require their corresponding environments.
