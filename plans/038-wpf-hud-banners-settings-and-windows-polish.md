# Plan 038: Fix WPF HUD, banner, Settings, shutdown, and Windows-parity bugs and expand `Cue.App` tests

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat 116186a..HEAD -- windows/src/Cue.App/Hud/StealthHostWindow.cs windows/src/Cue.App/Banners/BannerController.cs windows/src/Cue.App/Hud/HudView.cs windows/src/Cue.App/Hud/HudTranscriptDrawerView.cs windows/src/Cue.App/Hud/HudTipCardView.cs windows/src/Cue.App/Hud/VisualCardView.cs windows/src/Cue.App/Theme/HudTheme.cs windows/src/Cue.App/Hud/HudCoordinator.cs windows/src/Cue.App/Hud/HudWindow.cs windows/src/Cue.App/Settings/SettingsWindow.xaml windows/src/Cue.App/Settings/SettingsWindow.xaml.cs windows/src/Cue.App/Settings/SettingsViewModel.cs windows/src/Cue.App/Settings/AccountViewModel.cs windows/src/Cue.App/App.xaml.cs windows/src/Cue.App/Shell/TrayIcon.cs windows/src/Cue.App/Updates/VelopackUpdateInstaller.cs windows/src/Cue.Core/Audio/CallEndModels.cs windows/src/Cue.Core/Models/VisualModels.cs`
> If any in-scope file changed since this plan was written, compare the
> "Current state" excerpts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P2
- **Effort**: M
- **Risk**: LOW
- **Depends on**: plans/034-cli-readiness-probes-and-git-bash.md
- **Category**: bug
- **Planned at**: commit `116186a`, 2026-12-10

## Why this matters

The WPF shell is the layer users interact with directly and currently has the thinnest automated test coverage (~1,700 LOC of `CallController`, `SettingsViewModel`, `UpdateViewModel`, `VelopackUpdateInstaller`, `HudCoordinator`, and `CompositionRoot` are largely untested). Multiple verified UI/runtime bugs affect first-run and live-call usability:
- **Sticky Stealth warning & dropped Auto-End clicks:** Closing a banner leaves its failed `StealthResult` in `StealthStatus` forever (even after Stealth is turned OFF); `BannerController.ShowAutoEnd` replaces its `Button` instances every 1 s during countdown, dropping clicks that span a tick, and `ClosePrompt()` never resets `_notice.Offset`.
- **Steady HUD UI churn:** `HudTranscriptDrawerView.Update` rebuilds ~42 visual rows on every streaming partial update; `HudView.RenderCards` includes `TimeLabel` in `HudCardState`, rebuilding every card (including LiveCharts2 `CartesianChart` SkiaSharp controls) every minute and while hidden; `VisualCardView.OnPointMeasured` allocates `SolidColorPaint` on every measure pass; `HudTheme.Tint` allocates a new frozen brush on every call.
- **Settings lag, probe storms, & download confusion:** 8 `TextBox` bindings use `UpdateSourceTrigger=PropertyChanged` and 4 `Slider` controls write synchronously to disk (`FlushFileBuffers` + `File.Move`), read the Run registry key, and raise `OnPropertyChanged(string.Empty)` on every keystroke; non-CLI edits and `Activated`/shutdown events stack uncancelled 5-process CLI probes; High-Accuracy download shows a bogus failure message when Zipformer isn't installed yet or says `"Speech model ready."` even when a restart is required; tray/banner "Updates" actions leave Settings on whichever tab was open last.
- **Lifecycle & Windows-parity rough edges:** `App.Dispose()` leaves unguarded dispatcher callbacks that can touch a disposed `ServiceProvider`/`TaskbarIcon`; `VelopackUpdateInstaller` copies `.nupkg` on the UI thread and leaves staged files if a call interrupts; `HudCoordinator.RefreshMeetingTitleAsync` and `AccountViewModel.LoadCalendarsAsync` lack generation guards; Alt+F4 and Clear HUD diverge from header buttons; `CallEndModels` still displays `"Mac slept"` / `"Mac went to sleep"`; `CardLink.ExtractFromSources` only matches macOS `/Users/` paths.

## Current state

- `windows/src/Cue.App/Hud/StealthHostWindow.cs:14-43` — `StealthStatus` has `Report(surface, result)` but no `Clear(surface)`; closed banners stay in `_results`.
- `windows/src/Cue.App/Banners/BannerController.cs:117-195` — `ShowAutoEnd` calls `ShowPrompt(PromptKind.AutoEnd, Layout(...))` every second; `ClosePrompt()` does not reset `_notice.Offset = 0`.
- `windows/src/Cue.App/Hud/HudTranscriptDrawerView.cs:31-51` — calls `_lines.Children.Clear()` and rebuilds up to 40 finalized rows + 2 volatile rows on every `HudView.Render()`.
- `windows/src/Cue.App/Hud/HudView.cs:275-279, 379-400` — renders transcript & cards even when HUD is hidden; `HudCardState` includes `TimeLabel`, invalidating `_cardCache` every minute; `_expanded`/`_allRows` are not pruned when cards vanish.
- `windows/src/Cue.App/Hud/VisualCardView.cs:200-206, 219-225` & `windows/src/Cue.App/Theme/HudTheme.cs:78-90` — per-measure `SolidColorPaint` and per-call `SolidColorBrush` allocations.
- `windows/src/Cue.App/Settings/SettingsWindow.xaml:115,117,147,190,192,194,196-202,227,232` & `SettingsViewModel.cs:527-591` — immediate disk `fsync` + `OnPropertyChanged(string.Empty)` on every keystroke; `DownloadAsync` unconditionally calls `_engine.LoadAsync` and sets `"Speech model ready."`; `RefreshReadinessAsync` never cancels prior in-flight CLI probes.
- `windows/src/Cue.App/App.xaml.cs:93-120, 180-204, 306-325`, `TrayIcon.cs:96-106`, `Updates/VelopackUpdateInstaller.cs:35-53` — shutdown/disposal and UI-thread file-copy hazards.
- `windows/src/Cue.Core/Audio/CallEndModels.cs:51,64` — `SystemSleep => "AUTO-SAVED · Mac slept"` and `"Mac went to sleep"`.
- `windows/src/Cue.Core/Models/VisualModels.cs:472` — `PathRegex()` matches `(?:/Users/|~/)[A-Za-z0-9._/\-~]+` only (no Windows drive-letter paths).

## Commands you will need

Run from `windows/`:

| Purpose | Command | Expected on success |
|---|---|---|
| Build | `dotnet build Cue.sln -c Release` | exit 0, 0 warnings, 0 errors |
| App tests | `dotnet test tests/Cue.App.Tests -c Release --no-build --filter "Category!=Device"` | all pass, `Failed: 0` |
| Full CI test suite | `dotnet test Cue.sln -c Release --no-build --filter "Category!=Device"` | all pass, `Failed: 0` |
| Format check | `dotnet format Cue.sln --verify-no-changes` | exit 0 |

## Scope

**In scope**:
- `windows/src/Cue.App/Hud/StealthHostWindow.cs`
- `windows/src/Cue.App/Banners/BannerController.cs`
- `windows/src/Cue.App/Hud/HudView.cs`
- `windows/src/Cue.App/Hud/HudTranscriptDrawerView.cs`
- `windows/src/Cue.App/Hud/HudTipCardView.cs`
- `windows/src/Cue.App/Hud/VisualCardView.cs`
- `windows/src/Cue.App/Theme/HudTheme.cs`
- `windows/src/Cue.App/Hud/HudCoordinator.cs`
- `windows/src/Cue.App/Hud/HudWindow.cs`
- `windows/src/Cue.App/Settings/SettingsWindow.xaml`
- `windows/src/Cue.App/Settings/SettingsWindow.xaml.cs`
- `windows/src/Cue.App/Settings/SettingsViewModel.cs`
- `windows/src/Cue.App/Settings/AccountViewModel.cs`
- `windows/src/Cue.App/App.xaml.cs`
- `windows/src/Cue.App/Shell/TrayIcon.cs`
- `windows/src/Cue.App/Updates/VelopackUpdateInstaller.cs`
- `windows/src/Cue.App/CallController.cs`
- `windows/src/Cue.Core/Audio/CallEndModels.cs`
- `windows/src/Cue.Core/Models/VisualModels.cs`
- `windows/tests/Cue.App.Tests/` (expand existing tests and add new tests for `CallController`, `SettingsViewModel`, `UpdateViewModel`, `VelopackUpdateInstaller`, `HudCoordinator`, `CompositionRoot`)
- `windows/tests/Cue.Core.Tests/CallEndDetectionTests.cs` (update `"Mac slept"` assertions if present)
- `windows/tests/Cue.Core.Tests/PersistenceAndSecurityTests.cs` (or `VocabularyAndSettingsTests.cs` — Windows path extraction test)
- `plans/README.md` (status row update only)

**Out of scope**:
- Accepted v1.0 parity gaps in `PARITY_REPORT.md:258` (HUD resizability, selectable transcript lines, tooltips, animations).
- `macos/` and `windows/spikes/`.

## Git workflow

- Branch: `win/038-wpf-hud-banners-settings-and-windows-polish` from `main`
- Commit style: `fix(win-app): fix HUD/banner/settings churn and bugs, Windows sleep copy, and app tests (plan 038)`
- Do NOT push or open a PR unless instructed.

## Steps

### Step 1: Fix `StealthStatus` cleanup, `BannerController` in-place Auto-End updates, and Windows parity strings/paths

1. In `windows/src/Cue.App/Hud/StealthHostWindow.cs`:
   - Add `public void Clear(string surface)` on `StealthStatus` (removes `surface` from `_results` and invokes `Changed` if removed).
   - In `StealthHostWindow.OnClosed`, call `_stealth.Status.Clear(_surface)` and reset `Handle = 0`.
2. In `windows/src/Cue.App/Banners/BannerController.cs`:
   - In `ShowAutoEnd`, keep references to the Auto-End title and subtitle `TextBlock`s (and current `keepListening`/`endNow` delegates); when `_promptKind == PromptKind.AutoEnd && _prompt is not null`, update only `titleBlock.Text` and `subtitleBlock.Text` in place instead of replacing `window.Content`.
   - In `ClosePrompt()`, reset `_autoEndTitle = null`, `_autoEndSubtitle = null`, and if `_notice is not null`, set `_notice.Offset = 0`.
3. In `windows/src/Cue.Core/Audio/CallEndModels.cs` (lines 51, 64):
   - Change `"AUTO-SAVED \u00B7 Mac slept"` → `"AUTO-SAVED \u00B7 PC slept"` and `"Mac went to sleep"` → `"PC went to sleep"` (mark with `// Windows:` comment and update matching assertions in `windows/tests/Cue.Core.Tests/`).
4. In `windows/src/Cue.Core/Models/VisualModels.cs` (`PathRegex`, line 472):
   - Extend `PathRegex()` to also match Windows drive-letter paths (e.g., `(?:^|[\s(])((?:(?:/Users/|~/)|[A-Za-z]:[\\/])[A-Za-z0-9._/\\\-~]+)`), keeping every match validated by `ResolveSafeURL`.

**Verify** (from `windows/`):
```powershell
dotnet build Cue.sln -c Release
dotnet test Cue.sln -c Release --no-build --filter "FullyQualifiedName~CallEndDetectionTests|FullyQualifiedName~HudTests|FullyQualifiedName~PersistenceAndSecurityTests"
```
→ Exit 0, `Failed: 0`.

### Step 2: Eliminate HUD visual-tree rebuild churn, unify Hide/Clear, and cache brushes/paints

1. In `windows/src/Cue.App/Theme/HudTheme.cs`:
   - Cache frozen `SolidColorBrush` instances in `Tint(Color, double)` using a dictionary keyed by `(Color, byte alpha)` (frozen brushes are immutable and cross-thread safe), and make `Hairline`, `SubtleSurface`, `SubtleBorder` `static readonly` fields.
2. In `windows/src/Cue.App/Hud/VisualCardView.cs` (lines 200–225):
   - Pre-allocate the `SolidColorPaint[]` array once per chart instead of creating a new `SolidColorPaint` inside `OnPointMeasured`.
3. In `windows/src/Cue.App/Hud/HudTranscriptDrawerView.cs`:
   - Split `_lines` into a `_finalLines` `StackPanel` (rebuilt/appended only when `segments.Count`, last segment `Id`, or `userDisplayName` changes) plus two persistent volatile row controls (`_volatileRemote`, `_volatileLocal`) whose `Text` and `Visibility` are updated in place on streaming deltas.
4. In `windows/src/Cue.App/Hud/HudTipCardView.cs` & `HudView.cs`:
   - Exclude `TimeLabel` from `HudCardState` equality (or store a `(HudCardState State, FrameworkElement View, TextBlock? TimeBlock)` tuple in `_cardCache`) and update `TimeBlock.Text` in place on minute ticks without recreating the card or its LiveCharts2 chart.
   - Prune `_expanded` and `_allRows` alongside `_cardCache` when cards disappear (and expose a `ResetViewState()` method called when Clear HUD runs from tray/hotkey as well as header button).
   - Add `SetVisible(bool visible)` on `HudView` (stopping `_clock` and skipping `Render()` while hidden, then rendering immediately when shown).
5. In `windows/src/Cue.App/Hud/HudCoordinator.cs` & `HudWindow.cs`:
   - Hook `_window.IsVisibleChanged` in `HudCoordinator.Create()` to toggle `_view.SetVisible(...)` and raise `VisibilityChanged` consistently whether hidden via `HudCoordinator.Hide()` or Alt+F4.
   - Add a `_meetingTitleVersion` counter + `try/catch` to `RefreshMeetingTitleAsync` so stale title scans cannot overwrite a newer state.

**Verify** (from `windows/`):
```powershell
dotnet build Cue.sln -c Release
dotnet test tests/Cue.App.Tests -c Release --no-build --filter "Category!=Device"
```
→ Exit 0, `Failed: 0`.

### Step 3: Fix Settings per-keystroke disk writes, probe storms, High-Accuracy download UX, and tab selection

1. In `windows/src/Cue.App/Settings/SettingsWindow.xaml` & `SettingsViewModel.cs`:
   - For the 8 `TextBox` controls (`UserDisplayName`, `UserContext`, `CustomVocabulary`, model names, prompt editors) and 4 `Slider` controls: either drop `UpdateSourceTrigger=PropertyChanged` (persisting on `LostFocus` + explicit `FlushPendingEdits()` called from `SettingsWindow.OnClosing`) OR debounce writes (e.g., 350 ms `DispatcherTimer` flushed on `OnClosing`) while keeping `VocabularyCount` updating live in memory.
   - Cache `StartWithWindows` in a backing field (refreshed on window open / explicit toggle) instead of querying the Windows registry from the property getter on every `OnPropertyChanged(string.Empty)`.
   - Replace blanket `OnPropertyChanged(string.Empty)` on local setter writes where feasible, or keep it cheap once `StartWithWindows` is cached and disk writes are debounced.
2. In `windows/src/Cue.App/Settings/SettingsViewModel.cs`, `AccountViewModel.cs`, `HudCoordinator.cs`, `SettingsWindow.xaml.cs`:
   - Cancel any prior in-flight `RefreshReadinessAsync` run with a linked per-run `CancellationTokenSource` (disposed on `Dispose()`), and avoid re-running the 5-process CLI probe on unrelated edits (`UseCalendar`, `HighAccuracy`, `AgentAllowShell`, `AgentMcpServers`, `AddAgentFolder`, `Account.Changed`, model download) by caching the last `CliReadinessReport` unless CLI paths changed or the user clicked **Re-check**.
   - Guard `_settingsWindow.Closed` against `_disposed` / app shutdown so exiting never triggers fresh CLI probes.
   - Add a generation counter to `AccountViewModel.LoadCalendarsAsync` so an in-flight load completing after Sign Out returns silently without overwriting `Message`.
   - In `SettingsViewModel.DownloadAsync` (lines 527–568):
     - Separate download error handling from engine-load error handling.
     - Only invoke `_engine.LoadAsync` when the default Zipformer model is installed on disk; if `RestartNeeded` is `true` after downloading (e.g., High-Accuracy toggled on or `ModelsRoot` changed), display `"Downloaded. Restart Cue to use the new transcription settings."` instead of `"Speech model ready."`.
3. In `windows/src/Cue.App/Settings/SettingsWindow.xaml.cs` & `App.xaml.cs`:
   - Add `ShowGeneral()` on `SettingsWindow` selecting the `General` tab, and use it when opening Settings from tray `"Check for Updates…"` / `"Update Available"` or the update notification banner.

**Verify** (from `windows/`):
```powershell
dotnet build Cue.sln -c Release
dotnet test tests/Cue.App.Tests -c Release --no-build --filter "Category!=Device"
```
→ Exit 0, `Failed: 0`.

### Step 4: Harden shutdown callbacks and `VelopackUpdateInstaller` staging; add `Cue.App.Tests` coverage

1. In `windows/src/Cue.App/App.xaml.cs` & `Shell/TrayIcon.cs`:
   - Store and unsubscribe all event handlers (`orchestrator.PropertyChanged`, `auth.Changed`, `windows.Changed`, `_hud.VisibilityChanged`, `AppDomain.CurrentDomain.UnhandledException`) in `App.Dispose()`.
   - Capture `INotifier` up front instead of calling `services.GetRequiredService<INotifier>()` inside async callbacks, and check `if (_disposed) return;` inside every `Dispatcher.BeginInvoke` and background update callback.
   - Add `if (_disposed) return;` at the top of `TrayIcon.SetStatus`.
2. In `windows/src/Cue.App/Updates/VelopackUpdateInstaller.cs`:
   - Move `Directory.CreateDirectory`, `File.Copy`, and `VelopackAsset.FromNupkgNoChecksum` off the UI thread (`Task.Run(..., cancellationToken)`), keeping `RequireIdle()` on the UI thread immediately before `WaitExitThenApplyUpdates` + `exit()`.
   - Wrap staging in `try/catch` (or track `staged` and delete it whenever `WaitExitThenApplyUpdates` is not reached, including when the second `RequireIdle()` throws).
   - Add an internal test constructor seam (injecting `isInstalled`, `verify`, `packagesDir`, `apply`) so `VelopackUpdateInstaller` gates can be unit-tested without a real Velopack install.
3. Expand `windows/tests/Cue.App.Tests/` (see Test plan below) and run full verification from `windows/`:
```powershell
dotnet build Cue.sln -c Release --no-incremental
dotnet test Cue.sln -c Release --no-build --filter "Category!=Device"
dotnet format Cue.sln --verify-no-changes
```
→ 0 warnings, 0 errors, `Failed: 0`, `dotnet format` exits 0.

## Test plan

- In `windows/tests/Cue.App.Tests/`:
  - `StealthStatus`: closing a banner clears its failure warning so `Current` returns `StealthResult.Off` / HUD state.
  - `CallControllerTests.cs`: expand to cover `StartLive()`, `EndCall()`, detector mode switches, `AnnounceReport` deduplication, `SyncAutoEndBanner()`, `ClearHud()`, and `OnSettingsChanged()`.
  - `SettingsViewModelTests.cs` (new): High-Accuracy download without Zipformer does not report `"Download failed"`, High-Accuracy download with `RestartNeeded` reports restart message, debounced save flushes cleanly, readiness probe cancellation supersedes earlier runs.
  - `UpdateViewModelTests.cs` (new): `VelopackUpdateInstaller` `UnavailableReason` (uninstalled / null pin), `RequireIdle` before and after verification (cleaning up staged package on failure), `PackageId` mismatch deletes staged package, `UpdateViewModel.CheckInBackgroundAsync` concurrency guard.
  - `CompositionRootTests.cs` (new): DI container builds and resolves core singletons cleanly with an isolated temp data root (no real devices/network).
  - `HudTests.cs`: `HudTranscriptDrawerView` updates volatile text without recreating finalized rows; `HudView` updates `TimeLabel` without rebuilding the card visual; `HudCoordinator.RefreshMeetingTitleAsync` ignores stale out-of-order title results.
- In `windows/tests/Cue.Core.Tests/`:
  - `CallEndDetectionTests.cs`: verify `CallEndReason.SystemSleep` labels use `"PC slept"` / `"PC went to sleep"`.
  - `PersistenceAndSecurityTests.cs`: `CardLink.ExtractFromSources` extracts an existing Windows `C:\...` path and rejects invalid/missing paths.

## Done criteria

- [ ] `dotnet build Cue.sln -c Release --no-incremental` (from `windows/`) exits 0 with 0 warnings
- [ ] `dotnet test Cue.sln -c Release --no-build --filter "Category!=Device"` exits 0 with `Failed: 0`, including all new `Cue.App.Tests` and `Cue.Core.Tests` cases
- [ ] `git grep -n "Mac slept\|Mac went to sleep" windows/src/` returns no matches
- [ ] `dotnet format Cue.sln --verify-no-changes` exits 0
- [ ] No files outside the in-scope list are modified (`git status`)
- [ ] `plans/README.md` status row updated

## STOP conditions

Stop and report back (do not improvise) if:
- `CompositionRoot` constructs a real Win32 window or hardware audio object during DI registration that fails in headless CI — keep the smoke test strictly to services safe in headless CI (or STA test thread if WPF requires it) and report if a service needs a seam.
- Changing `CallEndModels.cs` `"Mac slept"` breaks any snapshot test referencing `macos/Sources/` directly (none should; report if one does).
- Any cited code block in "Current state" does not match the live file.

## Maintenance notes

- Keep `HudTheme.Tint` cached and avoid creating `SolidColorPaint` inside LiveCharts2 measure callbacks in future visual card types.
- Whenever a new `StealthHostWindow` surface is added, always pass a distinct surface key so `OnClosed` cleanly clears only that surface from `StealthStatus`.
