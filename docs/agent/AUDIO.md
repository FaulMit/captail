# Audio area

## Modes

Simple mixed mode captures device loopback and optional microphone.
Separate mode records track 1 ("System / Game") from the selected output
device and track 2 ("Microphone") from the selected input device. Game audio
stays in the system track, including in Game Capture. With only one source
enabled, only track 1 is encoded. With neither source, the existing silent
track is retained. Separate mode does not require process-loopback support or
game detection. Output routed to another device is not included; use per-app
routing for application separation across output devices.

The local test build automatically detects a Voicemeeter input session together
with a live Voicemeeter output process. Separate mode then records original
application renderers on System and keeps the detected game on Game, excluding
the mixer re-renderer. Ordinary outputs retain global game exclusion. The
protection stays selected until pipeline shutdown, including mixer restarts and
temporary endpoint discovery failures. Quiet sessions remain attached while
their process identity lives. Session discovery runs on the background monitor
and scans every active render endpoint, including per-app Windows overrides.

This compatibility path is experimental and is not universal virtual-device
support. Ownerless Windows System Sounds sessions cannot identify their original
renderer; their capture is not guaranteed. Mixer-only hardware/network inputs
and mixer DSP are not reconstructed. A newly discovered renderer can lose its
onset before the monitor attaches. NGENUITY requires separate hardware validation.

In explicit Game Capture, mixed mode routes the executable detected by the
video hook through process loopback. This follows games that use a non-default
Windows output device. If process loopback is unavailable, Captail keeps the
device-loopback fallback.

Advanced mode maps executable roots to recording tracks. Microphone and Game
categories remain pinned below search; audible and other processes scroll below.
Running and previously routed confirmed games appear only in Game. A newly
detected game expands the category, while ordinary session updates respect
manual collapse. Saved game paths identify offline routes. Each game
has its own track picker and saves through the ordinary application routes.
The selection checkbox stages detected games; the category has no shared
track picker. The existing reconciler still owns and deduplicates native
sources. See `GAME_DETECTION.md`.

AAC uses fragmented MP4; Opus uses MKV. Current format capability model allows
up to six tracks for both.

## Flow and seams

- `Config`: persistent mode, devices, levels, routes, and microphone track.
- `AudioDevices`: endpoint enumeration.
- `ProcessAudioSessionMonitor`: current sessions and live levels.
- `ProcessTopology`: executable roots and child-process grouping.
- `ProcessAudioReconciler`: desired routes versus active OBS sources.
- `ProcessAudioMonitor`: health/recovery cadence.
- `SeparateAudioRouting`: automatic original-stream routing for Voicemeeter.
- `ProcessAudioRoutingWindow`: selection and track UI.
- `native/ProcessAudio`: Captail OBS process-loopback source.
- `ObsReplayEngine`: mixers, track names, and source ownership.

## Invariants

- Normalize routes by executable; duplicate valid routes use one deterministic
  assignment.
- Unchecked applications are not recorded in advanced mode.
- Process restarts should reconnect without rebuilding unrelated capture state.
- Track names describe actual sources and remain short enough for containers.
- Track count follows highest assigned application/microphone track, up to six.
- Unsupported Windows/source states disable advanced routing explicitly;
  simple mixed and separate device capture remain available.

## Validation

```powershell
.\tools\TestIssue41Fixes.ps1
.\tools\TestIssue41Followup.ps1
dotnet build .\Captail.sln -c Release --no-restore
```

Run the foundation suite with `dotnet run --project tools/ProcessAudioFoundationQa -c Release`.
For two-track native recording QA, append `-- --two-track-capture=<output-directory>`.
This records AAC and Opus in Desktop and Game Capture, checks track metadata,
plays a low-level test tone, and checks that system audio is present while the
muted microphone track remains silent. Physical microphone input and real-game
video hook recognition still need manual validation.

For native routing changes, also run `tools/ProcessAudioFoundationQa` and the
appropriate `--qa-advanced-audio` recording case described in its README.
