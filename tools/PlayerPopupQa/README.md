# Player popup activation regression

Run on an unlocked Windows desktop with the repository's pinned .NET SDK:

```powershell
dotnet run --project tools/PlayerPopupQa -c Release
```

This harness opens the real `ClipEditorWindow`, opens Video Settings and Help
through their buttons, and activates another WPF window. Each popup must close
when the player loses activation and remain closed when the player regains it.
It also checks that Video Settings survives opening its codec dropdown and that
both popup buttons still toggle correctly after switching back.

The missing clip is intentional: this window-lifecycle regression requires no
media fixture or running capture session. A focus failure fails the test rather
than counting as a popup-closure pass. Exit code is nonzero on failure.
