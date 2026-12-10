# Plan 023: Add Sign in with Google and a Google Calendar provider

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat ed90b84..HEAD -- Sources/CueCore/Calendar/CalendarEventProvider.swift docs/WINDOWS_PORT_PLAN.md`
> If any listed file changed since this plan was written, compare the
> "Current state" facts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P1
- **Effort**: M
- **Risk**: MED
- **Depends on**: plans/011-port-prompt-templates.md, plans/019-port-call-orchestrator.md, plans/021-app-shell-tray-hotkeys-settings.md
- **Category**: direction
- **Planned at**: commit `ed90b84`, 2026-12-06

## Carry-over from plan 011 (binding)

- Plan 011 ported the pure calendar logic: `windows/src/Cue.Core/Calendar/CalendarModels.cs` and `CalendarMeetingSelector.cs`.
  - Feed Google Calendar events in as `CalendarMeetingContext` values, then call `CalendarMeetingSelector.SelectBestMeeting(candidates, now)`.
  - Return the outcome as a `CalendarFetchResult`.
  - Build `CalendarMeetingContext.Url` with `new Uri(raw)`. `OriginalString` is what the prompt block prints.
- Wording follow-up: `PromptTemplates` still says "Apple Calendar" and "NATIVE APPLE CALENDAR FAST PATH", kept verbatim for parity.
  - If this plan changes that wording for Windows, make it a separate, deliberate commit.
  - Update `PromptTemplatesSnapshotTests` and the prompt tests that assert it, because they compare against the Swift source.

## Why this matters

On macOS, Cue reads the system calendar (EventKit) to name the call, seed attendee names into speech
vocabulary, enrich the pre-call brief, and time auto-end. Windows has no system calendar an unpackaged app can
read, so Cue gets the user's calendar through Sign in with Google. This also gives Cue the user's identity
(name/email), which labels the "You" channel and keeps the user out of attendee lookups. There is no Cue
backend: tokens stay on the machine.

## Current state

### Repository facts (apply to every Windows-port plan)

- This repo is `gduplessy/cue-windows`, an unofficial Windows port of the MIT-licensed macOS app `maccman/cue`. The only git remote is `origin` = `https://github.com/gduplessy/cue-windows.git`. Never add `maccman/cue` as a remote you push to.
- The macOS app is Swift 6.2 (SwiftPM): `Sources/CueCore` (logic), `Sources/CueApp` (UI), `Tests/CueCoreTests` (177 Swift Testing `@Test`s). These upstream files are the **behavioral spec** for the port. They must stay byte-for-byte untouched so upstream merges never conflict.
- All Windows code lives under `windows/` (C# / .NET 10, WPF). Layout:
  - `windows/Cue.sln`
  - `windows/src/Cue.Core/` — `net10.0`, pure logic ported 1:1 from `Sources/CueCore`, no Windows APIs
  - `windows/src/Cue.Platform.Windows/` — `net10.0-windows`, Win32/WASAPI/process/OS integration
  - `windows/src/Cue.Speech/` — speech-to-text engine adapters
  - `windows/src/Cue.App/` — WPF app (tray, HUD, settings)
  - `windows/tests/Cue.Core.Tests/` — xUnit port of the Swift tests
  - `windows/tests/Cue.Platform.Tests/` — tests needing real devices; tagged `[Trait("Category","Device")]` and excluded from CI
  - `windows/spikes/` — throwaway Phase-0 console experiments (not in the main solution build)
- Background design doc: `docs/WINDOWS_PORT_PLAN.md` (sections cited as §N). This plan is authoritative for this task if they disagree.

### Porting conventions (Swift → C#)

- **Names stay 1:1** so future upstream diffs port mechanically: Swift type `CallEndStateMachine` → C# `CallEndStateMachine`; members become PascalCase (`selectBestMeeting` → `SelectBestMeeting`, `isFinal` → `IsFinal`). Enum cases → PascalCase enum members. Keep one C# file per Swift file, same base name, in a folder mirroring `Sources/CueCore/<Folder>/`. Namespace `Cue.Core.<Folder>` (e.g. `Cue.Core.Audio`).
- Swift `struct` with value semantics → C# `record struct` or `sealed record` (use `record struct` for small hot-path values, `sealed record` otherwise). Swift `mutating func` on a value type → keep the type a `struct` and mutate in place, or return a new instance — match how the Swift caller uses it.
- Swift `actor` → `sealed class` that serializes access with a private `SemaphoreSlim(1,1)` (async methods) or `lock` (sync methods). Swift `async throws` → `Task<T>` + exceptions. `Sendable` closures → `Action<T>` / `Func<T>`.
- Swift `Codable` → `System.Text.Json` with `JsonSerializerDefaults.Web` (camelCase) so the JSON field names match the Swift ones exactly. Missing keys must decode to the same defaults the Swift `init(from:)` uses — read the Swift decoder for each type, not just the property defaults.
- `Date` → `DateTimeOffset`; `TimeInterval` → `double` seconds (keep units identical to Swift; do not switch to `TimeSpan` in ported logic). Inject time as a parameter wherever Swift does (`at now: Date`) — never call `DateTimeOffset.Now` inside logic Swift receives as a parameter.
- Regex: Swift `NSRegularExpression`/`Regex` → `System.Text.RegularExpressions.Regex` with `RegexOptions.CultureInvariant`; string comparisons use `StringComparison.Ordinal`/`OrdinalIgnoreCase` unless Swift uses locale-aware APIs.
- Every C# file ported from Swift starts with: `// Ported from Sources/CueCore/<path>.swift @ upstream 3c93cab` — the sync process (§7 of the design doc) relies on this header.
- **Tests**: each Swift `@Suite` becomes one xUnit test class in `windows/tests/Cue.Core.Tests/<SameFileName>.cs`. Each `@Test("description") func name()` becomes `[Fact(DisplayName = "description")] public void Name()` (or `async Task`). Port assertions one-for-one (`#expect(a == b)` → `Assert.Equal(b, a)`); do not weaken, merge, or drop assertions. If a Swift test is impossible on Windows (macOS-only API), port it as `[Fact(Skip = "macOS-only: <reason>")]` and add a Windows-equivalent test next to it when the plan says so.

- Design source: `docs/WINDOWS_PORT_PLAN.md` §3.1 "Sign in with Google". Key decisions (inlined here):
  - OAuth 2.0 for installed apps: authorization code + PKCE (S256), system browser (never an embedded WebView), loopback redirect `http://127.0.0.1:<random free port>/`, `state` check, 5-minute timeout, single-use listener bound to `127.0.0.1` only.
  - Scopes: `openid email profile` at sign-in; `https://www.googleapis.com/auth/calendar.events.readonly` requested incrementally when the user enables calendar context. No Gmail/Drive scopes.
  - Libraries: `Google.Apis.Auth` + `Google.Apis.Calendar.v3` (Apache-2.0). **Replace** the default `FileDataStore` (plaintext JSON) with a DPAPI-backed `IDataStore` (`System.Security.Cryptography.ProtectedData`, `DataProtectionScope.CurrentUser`) storing under `%LOCALAPPDATA%\Cue\auth\`.
  - On `invalid_grant`, set account state `NeedsReconnect` (shown in Settings and System Readiness) — never fail a live call because of calendar errors.
  - Sign out: POST `https://oauth2.googleapis.com/revoke` with the refresh token, then delete the local store.
  - Redact tokens and attendee emails in logs and LLM traces.
- Ported pure logic to reuse (plan 011): `CalendarMeetingContext`, `CalendarAttendee`, `CalendarFetchResult`, `CalendarAccessStatus`, `CalendarMeetingSelector.SelectBestMeeting(…)`. Interface from plan 019: `ICalendarProvider.FetchCurrentMeetingAsync(DateTimeOffset now, CancellationToken)`.
- Mapping Google → `CalendarMeetingContext` (read `CalendarEventProvider.swift` `mapEvent` at line 717 for the macOS field semantics and mirror them):
  - title ← `summary`; start/end ← `start.dateTime`/`end.dateTime` (all-day events have `date` only → mark all-day, excluded by the selector as on macOS); location ← `location`; notes ← `description` (sanitized by existing code); url ← `hangoutLink` or `conferenceData.entryPoints[type=video].uri`.
  - attendees ← `attendees[]`: name ← `displayName` (fallback: email local part), email, RSVP ← `responseStatus` mapped to the same strings `mapParticipantStatus` produces (line 835); skip `self == true` (the user) and `resource == true` (rooms).
  - Declined-by-user events (`self` attendee `responseStatus == "declined"`) are excluded.
- OAuth client config: `windows/src/Cue.App/appsettings.oauth.json` with `ClientId` and `ClientSecret` of a Google "Desktop app" client. The desktop client secret is not confidential by Google's design, but do not paste real values into the plan or commit them until the owner provides them; commit a placeholder file and read real values from `%APPDATA%\Cue\oauth.json` if present (dev) or from the build pipeline (release, plan 024).
- Owner-side prerequisites (not executor tasks; list them in the PR): Google Cloud project, OAuth consent screen in **Production** (Testing mode expires refresh tokens after 7 days), verification for the sensitive calendar scope (privacy policy URL, homepage, scope justification, demo video).

## Commands you will need

| Purpose | Command (run from repo root) | Expected on success |
|---|---|---|
| SDK present | `dotnet --list-sdks` | a line starting `10.` |
| Build | `dotnet build windows/Cue.sln -c Debug` | `Build succeeded.` with `0 Warning(s)` and `0 Error(s)` |
| Tests | `dotnet test windows/Cue.sln --filter "Category!=Device"` | `Passed!` with `Failed: 0` |
| One test class | `dotnet test windows/tests/Cue.Core.Tests --filter "FullyQualifiedName~<ClassName>"` | `Failed: 0` |
| Format check | `dotnet format windows/Cue.sln --verify-no-changes` | exit code 0 |
| Upstream untouched | `git diff --stat main -- Sources Tests Package.swift scripts Resources .github/workflows/ci.yml .github/workflows/release.yml LICENSE` | empty output |


## Scope

**In scope**: `windows/src/Cue.Core/Accounts/IAccountProvider.cs`, `windows/src/Cue.Platform.Windows/Google/**` (auth flow, DPAPI data store, `GoogleCalendarProvider : ICalendarProvider`, `GoogleAccountProvider : IAccountProvider`), `windows/src/Cue.App/` Settings "Account & Calendar" section + readiness row + composition-root registration, an `IcsCalendarProvider` (read-only ICS URL, no sign-in) as fallback, tests, `windows/Directory.Packages.props`, `windows/THIRD_PARTY_NOTICES.md`.
**Out of scope**: Microsoft Graph/Outlook (possible later plan), Gmail/Drive access, any server component, upstream files.

## Git workflow

- Branch from `windows-port-plan` (it holds `plans/` and `windows/`; `main` does not until PR #1 merges, after which branch from `main`): `git fetch origin && git switch -c win/023-sign-in-with-google-and-calendar origin/windows-port-plan`.
- Conventional commits, matching repo history (e.g. `fix(calendar): add Hardened Runtime calendars entitlement…`). Use scope `win-<area>`, e.g. `feat(win-core): port CallEndStateMachine`.
- Commit per step or logical unit. Do NOT push or open a PR unless the operator told you to; if told to push, push only to `origin` (the fork).


## Steps

### Step 1: `IAccountProvider` (`SignInAsync`, `SignOutAsync`, `CurrentAccount` {Name, Email, State: SignedOut|SignedIn|NeedsReconnect}, `StateChanged` event)
### Step 2: DPAPI `IDataStore` + tests (round-trip; file on disk is not plaintext: does not contain the token string)
**Verify**: tests pass.
### Step 3: Loopback PKCE flow via `GoogleWebAuthorizationBroker`/`AuthorizationCodeInstalledApp` with a `LocalServerCodeReceiver` bound to `127.0.0.1`; incremental scope request method `EnsureCalendarScopeAsync()`
**Verify**: integration test (no Google): drive the receiver with a fake browser hitting the redirect URL — success, `error=access_denied`, wrong `state`, timeout, port in use → each mapped to a typed result.
### Step 4: `GoogleCalendarProvider` (events in `now−2h … now+12h` across the user-selected calendars, `singleEvents=true`, `orderBy=startTime`; cache 5 min; map → `CalendarMeetingContext`; then `CalendarMeetingSelector`)
**Verify**: mapping tests from recorded JSON fixtures (commit fictional fixtures under `windows/tests/…/Google/fixtures/`): all-day, recurring instance, declined by self, no attendees, Meet link via `hangoutLink`, Zoom link in `location`, Teams link in `description`, room resource attendee.
### Step 5: Settings UI: "Sign in with Google" button, account display, calendar list checkboxes, "Use calendar context" toggle (bound to `useAppleCalendar` per plan 007), Sign out; System Readiness row
**Verify**: manual with a real Google account: sign in, see current meeting name in the HUD header during a scheduled call, sign out revokes (re-sign-in prompts consent again).
### Step 6: Identity: set `AppSettings.UserDisplayName` default from the Google profile if the user hasn't customized it; exclude the user's email from attendee vocabulary
**Verify**: unit test on the vocabulary filter.

## Test plan

DPAPI store tests, loopback receiver tests, mapping fixture tests (≥ 8), vocabulary exclusion test, manual end-to-end with a real account.

## Done criteria

- [ ] `dotnet build windows/Cue.sln -c Debug` → `0 Warning(s)`, `0 Error(s)`
- [ ] `dotnet test windows/Cue.sln --filter "Category!=Device"` → `Failed: 0`
- [ ] `dotnet format windows/Cue.sln --verify-no-changes` exits 0
- [ ] Upstream untouched: `git diff --stat main -- Sources Tests Package.swift scripts Resources .github/workflows/ci.yml .github/workflows/release.yml LICENSE` prints nothing
- [ ] `plans/README.md` status row for this plan updated
- [ ] No real client secret or token in git (`git log -p -- windows | Select-String "GOCSPX-|ya29\."` → nothing)
- [ ] Operator verified sign-in, meeting detection, and sign-out with a real account

## STOP conditions

- The drift check shows an in-scope upstream Swift file changed and the facts in "Current state" no longer match.
- A verification step fails twice after a reasonable fix attempt.
- The work appears to require editing anything outside `windows/` and `plans/README.md` (upstream Swift sources are read-only).
- The owner has not provided OAuth client credentials — finish everything testable with fakes, leave the manual step `BLOCKED: needs OAuth client`, and report.
- Google rejects the loopback flow for the client type — report the exact error.

## Maintenance notes

- Refresh tokens can be revoked by the user in their Google account; the `NeedsReconnect` path must stay quiet during calls.
- If Microsoft Graph is added later, implement it behind the same `IAccountProvider`/`ICalendarProvider` interfaces.

## Carry-over from plan 021 (binding)

- Register the real provider in `Composition/CompositionRoot.cs` in place of `NullCalendarProvider`.
- Update the "Calendar and account" row in `Readiness/ReadinessService.cs` and the "Calendar sign-in is not
  available yet" text under "Calendar context" in `Settings/SettingsWindow.xaml`.
