# Plan 042: Post-v1.0 spike — Microsoft Graph (Microsoft 365 / Outlook) calendar provider

> **Executor instructions**: This is a **post-v1.0 design/spike plan**. Do NOT
> start this before v1.0 ships unless explicitly prioritized by the owner. Do
> not add MSAL NuGet packages to `Cue.sln` during the spike; produce the spike
> design report and prototype findings so the owner can make a go/no-go call.
> Update the status row in `plans/README.md` when done.
>
> **Drift check (run first)**: `git diff --stat 116186a..HEAD -- windows/src/Cue.Core/Accounts/IAccountProvider.cs windows/src/Cue.Core/Calendar/ICalendarProvider.cs windows/src/Cue.Platform.Windows/Calendar/SelectedCalendarProvider.cs windows/src/Cue.Platform.Windows/Google/DpapiDataStore.cs`
> If any in-scope reference file changed since this plan was written, note the
> changes in the spike report before proceeding.

## Status

- **Priority**: P3
- **Effort**: M
- **Risk**: LOW
- **Depends on**: plans/040-v1-operator-qa-runbook-and-script.md (scheduled post-v1.0)
- **Category**: direction
- **Planned at**: commit `116186a`, 2026-12-10

## Why this matters

`docs/WINDOWS_PORT_PLAN.md` (§3.1, §9), `plans/README.md:116`, and `plans/023-sign-in-with-google-and-calendar.md` explicitly designed `IAccountProvider`, `ICalendarProvider`, and `SelectedCalendarProvider` so a Microsoft Graph (Outlook / Microsoft 365) provider can slot in cleanly after Google Calendar. Many Windows business users are on Microsoft 365 tenants that disable private ICS URLs and do not use Google Calendar. Because Entra ID app registration, multi-tenant publisher verification, and enterprise admin-consent policies carry operational trade-offs similar to Google OAuth verification, a focused spike should validate the auth, token cache, and Graph event-mapping contract before committing to full implementation.

## Current state

- `windows/src/Cue.Core/Accounts/IAccountProvider.cs` — existing account abstraction (`SignInAsync`, `SignOutAsync`, `CurrentAccount`, `StateChanged`, calendar list selection).
- `windows/src/Cue.Core/Calendar/ICalendarProvider.cs` — existing calendar abstraction (`FetchCurrentMeetingAsync(DateTimeOffset now, CancellationToken)` -> `CalendarFetchResult`).
- `windows/src/Cue.Core/Calendar/CalendarMeetingSelector.cs` — ported 1:1 scoring & best-meeting selection (`SelectBestMeeting`), reused unchanged by every provider.
- `windows/src/Cue.Platform.Windows/Calendar/SelectedCalendarProvider.cs` — routes between Google and ICS providers; ready for a third provider option.
- `windows/src/Cue.Platform.Windows/Google/DpapiDataStore.cs` — DPAPI `CurrentUser` encrypted local store pattern (`%LOCALAPPDATA%\Cue\auth`).

## Commands you will need

Run from `windows/`:

| Purpose | Command | Expected on success |
|---|---|---|
| Full CI test suite | `dotnet test Cue.sln -c Release --filter "Category!=Device"` | all pass, `Failed: 0` |

## Scope

**In scope** (spike & design doc only):
- `windows/QA/GRAPH_CALENDAR_SPIKE.md` (create — architecture, Entra/admin-consent requirements, Graph API mapping spec, security/redaction checklist, and go/no-go)
- Optional isolated spike project under `windows/spikes/GraphSpike/` (excluded from `Cue.sln`, matching `windows/spikes/*` isolation rule)
- `plans/README.md` (status row update only)

**Out of scope**:
- Adding `Microsoft.Identity.Client` (MSAL) or `Microsoft.Graph` to `windows/Directory.Packages.props` or `Cue.sln`.
- Editing `windows/src/**` or `macos/**`.
- Creating or committing any real Entra client IDs, tenant IDs, or access tokens.

## Git workflow

- Branch: `win/042-spike-microsoft-graph-calendar-provider` from `main`
- Commit style: `docs(win): add Microsoft Graph calendar provider spike and design (plan 042)`
- Do NOT push or open a PR unless instructed.

## Steps

### Step 1: Audit existing account/calendar contracts and multi-provider UI impact

Read:
- `windows/src/Cue.Core/Accounts/IAccountProvider.cs`
- `windows/src/Cue.Core/Calendar/ICalendarProvider.cs`
- `windows/src/Cue.Platform.Windows/Calendar/SelectedCalendarProvider.cs`
- `windows/src/Cue.Platform.Windows/Google/GoogleEventMapper.cs`
- `windows/src/Cue.App/Settings/AccountViewModel.cs`

Document in `windows/QA/GRAPH_CALENDAR_SPIKE.md`:
1. Whether `IAccountProvider` fits Microsoft Graph cleanly as-is or needs minor generalization (e.g., provider name, multi-account vs single active calendar source selection in `SelectedCalendarProvider`).
2. Exact field mapping from Graph `GET /me/calendarView` (with `Prefer: outlook.timezone="UTC"`, `startDateTime`/`endDateTime` window `now - 2h .. now + 12h`) into `CalendarMeetingContext`:
   - `subject`, `start`/`end`, `isAllDay`, `isCancelled`, `attendees` (`emailAddress`, `status.response`), `location.displayName`, `onlineMeeting.joinUrl` (Teams link exact match, analogous to Google Meet `conferenceData`), `bodyPreview` (sanitized + escaped via plan 031's `EscapePromptDelimiters`).
3. Whether plain `HttpClient` + `System.Text.Json` against Graph REST v1.0 is tighter and lighter than pulling in the heavyweight `Microsoft.Graph` SDK (avoiding extra transitive dependencies and Authenticode signer allowlist entries in `UpdatePackageVerifier`).

**Verify**: Mapping covers all fields of `CalendarMeetingContext` with zero unmapped required properties.

### Step 2: Specify auth flow, DPAPI token cache, security boundaries, and Entra operational requirements

Document in `windows/QA/GRAPH_CALENDAR_SPIKE.md`:
1. **Auth flow:** MSAL.NET (`Microsoft.Identity.Client`) public client with system browser + loopback redirect `http://127.0.0.1` + PKCE (`WithUseEmbeddedWebView(false)`), minimal scopes `openid profile email User.Read Calendars.Read` (confirm `Calendars.Read` vs `Calendars.ReadBasic` — `Calendars.Read` is needed for attendees and `onlineMeeting.joinUrl`).
2. **Token persistence & redaction:** DPAPI `CurrentUser` cache (using `ProtectedData` or `Microsoft.Identity.Client.Extensions.Msal` DPAPI helper) under `%LOCALAPPDATA%\Cue\auth`; log redaction patterns for Microsoft access/refresh tokens (`LogRedactor.cs`); sign-out clearing token cache.
3. **Entra ID operational requirements (owner tasks):**
   - Multi-tenant + personal Microsoft accounts registration (`common` authority).
   - Publisher verification (requires MPN ID) so enterprise users don't see "unverified publisher".
   - Admin consent risk: many corporate M365 tenants restrict unapproved third-party apps from requesting `Calendars.Read` without IT admin approval — document how Cue surfaces `AADSTS65001` / admin-consent-required errors gracefully and recommends the ICS fallback or CLI MCP connector.
4. **License & signing impact:** MIT license notice for MSAL + Microsoft-signed DLL impact on `UpdatePackageVerifier` (plan 035).

**Verify**: All four areas have concrete, non-hand-wavy answers and explicit open questions for the owner.

### Step 3: Write go/no-go summary and implementation plan breakdown

End `windows/QA/GRAPH_CALENDAR_SPIKE.md` with:
- Clear **GO / DEFER** recommendation with trade-offs.
- Concrete 1-plan or 2-plan breakdown (models/mapper + fixtures first; MSAL + UI wiring second) ready to author if the owner approves GO.

**Verify** (from `windows/`):
```powershell
dotnet test Cue.sln -c Release --filter "Category!=Device"
```
→ Exit 0, `Failed: 0`, and `git status` shows only `windows/QA/GRAPH_CALENDAR_SPIKE.md`, optional `windows/spikes/GraphSpike/`, and `plans/README.md`.

## Test plan

- Spike plan: design completeness review + `dotnet test Cue.sln -c Release --filter "Category!=Device"` exits 0 (zero impact on production solution).

## Done criteria

- [ ] `windows/QA/GRAPH_CALENDAR_SPIKE.md` covers contract fit, Graph `/me/calendarView` -> `CalendarMeetingContext` mapping, MSAL/DPAPI/redaction design, Entra admin-consent trade-offs, and go/no-go recommendation
- [ ] No changes to `windows/src/**` or `windows/Directory.Packages.props`
- [ ] `plans/README.md` status row updated

## STOP conditions

Stop and report back (do not improvise) if:
- `IAccountProvider` or `SelectedCalendarProvider` was refactored after `116186a` in a way that invalidates the multi-provider assumption.
- An interactive MSAL test against a live Microsoft account is requested without an Entra client ID — document the offline design and mark live verification as an owner-gated prerequisite (just like Google OAuth in plan 023).

## Maintenance notes

- Do not add the full `Microsoft.Graph` SDK if plain `HttpClient` + `System.Text.Json` covers `/me/calendarView` and `/me/calendars` cleanly — fewer transitive assemblies keep Velopack installer size and `UpdatePackageVerifier` surface small.
