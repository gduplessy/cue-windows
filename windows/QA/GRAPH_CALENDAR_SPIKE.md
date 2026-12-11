# Microsoft Graph (Microsoft 365 / Outlook) Calendar Provider — Spike & Design Report (Plan 042)

- **Status**: Post-v1.0 design spike (offline — no NuGet packages added, no production code modified)
- **Date**: 2026-12-11
- **Baseline commit**: `116186a` (planned at) → verified against current `HEAD`
- **Recommendation**: **CONDITIONAL GO (DEFER until after v1.0 ships and Entra registration / MPN publisher-verification status is confirmed by the owner)**

---

## 0. Drift check since `116186a`

Running `git diff --stat 116186a..HEAD` on the plan's four baseline contracts showed **zero drift**:

| File | Diff since `116186a` | Impact on multi-provider design |
|---|---|---|
| `windows/src/Cue.Core/Accounts/IAccountProvider.cs` | None | Multi-provider seam intact |
| `windows/src/Cue.Core/Calendar/ICalendarProvider.cs` | None | Unchanged |
| `windows/src/Cue.Platform.Windows/Calendar/SelectedCalendarProvider.cs` | None | Unchanged |
| `windows/src/Cue.Platform.Windows/Google/DpapiDataStore.cs` | None | Unchanged |

Two adjacent reference files **did** change since `116186a` and are accounted for throughout this report:

1. **`windows/src/Cue.Core/Calendar/CalendarModels.cs` (Plan 031)**: `CalendarMeetingContext.FormattedPromptBlock` now passes `Title`, `CalendarName`, every formatted `Attendee`, `Location`, `Url.OriginalString`, sanitized `Notes`, and `OtherNearbyTitles` through `PromptTemplates.EscapePromptDelimiters(...)`. Graph-sourced fields inherit this protection automatically.
2. **`windows/src/Cue.App/Settings/AccountViewModel.cs` (Plan 038)**: Added `_calendarLoadGeneration` (invalidated in `SignOutAsync` and `Refresh` to drop stale `ListCalendarsAsync` replies) and `internal CalendarSetup Setup` (consumed synchronously by `SettingsViewModel.BuildCalendarRow()`).
3. **Plan 035 hardening** in `windows/src/Cue.Platform.Windows/Updates/UpdatePackageVerifier.cs` and `windows/src/Cue.Core/Logging/LogRedactor.cs` is already on `HEAD` and is audited directly in §2.2 and §2.4.

No STOP condition was triggered on the contract layer. Live Entra ID interactive verification is marked as an owner-gated prerequisite because no Entra client ID exists yet (same pattern as Google OAuth in Plan 023 and `windows/RELEASING.md`).

---

## 1. Contract audit, multi-provider UI impact, Graph event mapping, and HTTP vs. SDK

### 1.1 Fit of existing contracts (`IAccountProvider`, `ICalendarAccount`, `ICalendarProvider`)

| Contract / Member | Fit for Microsoft Graph | Required generalization (at implementation time) |
|---|---|---|
| `IAccountProvider` (`IsConfigured`, `CurrentAccount`, `StateChanged`, `SignInAsync`, `SignOutAsync`) | **Clean fit** for state machine and lifecycle | Add provider metadata (e.g., `AccountProviderInfo(Id, DisplayName, CalendarDisplayName, PermissionsManageUrl, SupportsRemoteRevocation)`) so UI/readiness stop hardcoding `"Google"` and `myaccount.google.com/permissions`. |
| `SignInStatus` (`IAccountProvider.cs:25-44`) | **Mostly clean**, missing enterprise admin-consent signal | Add `SignInStatus.AdminConsentRequired` so `AADSTS90094` / `AADSTS65001` gets a tailored message instead of `SignInStatus.Failed`. |
| `ICalendarAccount` (`PrimaryCalendarId`, `HasCalendarAccess`, `CanListCalendars`, `EnsureCalendarScopeAsync`, `EnsureCalendarListScopeAsync`, `ListCalendarsAsync`, `SelectedCalendarIds`, `SetSelectedCalendarIds`, `CancelSignIn`) | **Clean fit** | Graph uses one scope (`Calendars.Read`) for both events and calendar listing. Once `Calendars.Read` is granted, `HasCalendarAccess` and `CanListCalendars` are both `true`, and `EnsureCalendarListScopeAsync` returns `SignInStatus.Success` immediately (no second browser prompt). `PrimaryCalendarId = "primary"` stays a Cue sentinel mapped internally to `/me/calendarView`. |
| `ICalendarProvider` (`FetchCurrentMeetingAsync(DateTimeOffset, CancellationToken)`) | **Exact fit** | None. `CallOrchestrator` and `CalendarMeetingSelector.SelectBestMeeting` remain completely unchanged. |
| `SelectedCalendarProvider` (`SelectedCalendarProvider.cs:9-19`) | **Needs extension from 2-way to N-way** | Currently hardcoded to one `ICalendarAccount` + one `ICalendarProvider` + `IcsFeed`/`IcsCalendarProvider`. Extend to accept `IReadOnlyList<CalendarAccountEntry>` (or active account router) + ICS fallback. |
| `AccountIdentity.WithDisplayNameFrom` (`IAccountProvider.cs:107-121`) | **Exact fit** | None; consumes `AccountInfo.Name` regardless of provider. |

### 1.2 Multi-provider UI, Readiness, and DI impact

Current Google-specific coupling identified in the app layer:

1. **`windows/src/Cue.App/Settings/AccountViewModel.cs`**:
   - Hardcodes `"Sign in with Google"` / `"Reconnect Google"` (line 77), `"Google sign-in is not set up..."` (lines 98, 278), `"Not used while Google Calendar is connected."` (line 110), Google revocation URL `myaccount.google.com/permissions` (lines 161–162), and `"Google reported that access was not allowed."` (line 279).
   - Holds a single `_account` field (`ICalendarAccount`).
   - Plan 038's `_calendarLoadGeneration` and `internal CalendarSetup Setup` remain valid; `_calendarLoadGeneration++` should also run whenever the active provider switches.
2. **`windows/src/Cue.App/Readiness/ReadinessService.cs` & `windows/src/Cue.App/Settings/SettingsViewModel.cs`**:
   - `ReadinessFix` (lines 30–32) names `SignInGoogle`, `ReconnectGoogle`, `ConnectCalendar`; `SettingsWindow.xaml` (lines 290–298) binds button text to those enum values; `SettingsViewModel.FixAsync` (lines 529–534) dispatches them.
   - `CalendarSetup` (`ReadinessService.cs:36`) lacks a provider display name.
   - Note that `ReadinessService.Calendar(...)` (lines 116–150) and `SettingsViewModel.BuildCalendarRow()` (lines 827–862) duplicate the same status-row logic and both hardcode `"Google Calendar connected"` / `"Reconnect Google"`. When generalizing for multi-provider, extract a single shared `ReadinessService.BuildCalendarRow(bool enabled, CalendarSetup setup)` helper and rename/generalize `ReadinessFix` to `SignInAccount` / `ReconnectAccount` / `ConnectCalendar` (with `CalendarSetup` carrying `ProviderDisplayName` and `CalendarDisplayName`, plus `AnyProviderConfigured`).
3. **`windows/src/Cue.App/Composition/CompositionRoot.cs`**:
   - Line 136 injects `() => p.GetRequiredService<GoogleAccountProvider>().CurrentAccount.Email` into `IcsCalendarProvider`. Generalize to read the active signed-in account's email (or match against all signed-in accounts' email addresses).

#### Single active OAuth account vs. simultaneous multi-account

**Recommendation: Single active OAuth account at a time (Google OR Microsoft), plus ICS fallback.**

- **When signed out**: Settings > *Account & Calendar* displays two buttons for whichever providers are configured (`Sign in with Google`, `Sign in with Microsoft`). Signing into one makes it the active account (`WindowsSettings` need not even store a separate picker if only one account is signed in at a time; signing out returns to both buttons).
- **Why single active account wins**:
  - `AccountIdentity.WithDisplayNameFrom`, `AccountViewModel`'s single `Calendars` checklist, `ReadinessService`'s single `CalendarRow`, and `IcsCalendarProvider`'s `userEmail` all model one identity.
  - Most Windows users live in either Google Workspace or Microsoft 365, not both concurrently for work meetings.
  - Avoids dual-token refresh complexity, confusing dual-account Settings chrome, and cross-provider duplicate-meeting noise.
- **Future extensibility**: Structuring `SelectedCalendarProvider` over a list of `(ICalendarAccount Account, ICalendarProvider Provider)` entries (picking the first with `HasCalendarAccess`, else ICS fallback, else the signed-in/configured provider) keeps single-account UX simple today while allowing a future `CompositeCalendarProvider` to merge Google + Graph events via `(ICalUId, StartDate)` without rewriting interfaces.

---

### 1.3 Microsoft Graph REST v1.0 query & `CalendarMeetingContext` field mapping

#### Queries & HTTP contract

1. **Fetch events (primary calendar, `id == ICalendarAccount.PrimaryCalendarId`)**:
   ```http
   GET https://graph.microsoft.com/v1.0/me/calendarView
       ?startDateTime={now - 2h in UTC ISO-8601 "O"}
       &endDateTime={now + 12h in UTC ISO-8601 "O"}
       &$top=100
       &$orderby=start/dateTime
       &$select=id,iCalUId,subject,start,end,isAllDay,isCancelled,isOnlineMeeting,isOrganizer,responseStatus,organizer,attendees,location,onlineMeeting,onlineMeetingUrl,bodyPreview
   Authorization: Bearer <access_token>
   Prefer: outlook.timezone="UTC"
   ```
2. **Fetch events (non-primary selected calendar)**:
   ```http
   GET https://graph.microsoft.com/v1.0/me/calendars/{Uri.EscapeDataString(calendarId)}/calendarView?startDateTime=...
   ```
3. **List calendars ("Choose calendars…")**:
   ```http
   GET https://graph.microsoft.com/v1.0/me/calendars?$top=100&$select=id,name,isDefaultCalendar
   ```
   - Map `isDefaultCalendar == true` to `CalendarChoice(ICalendarAccount.PrimaryCalendarId, name, IsPrimary: true)` (exact mirror of `GoogleAccountProvider.ListCalendarsAsync`, lines 261–266).
   - Unlike Google's `Events.List` response (which returns `events.Summary`), Graph's `calendarView` response does **not** repeat the calendar name; cache `(CalendarId -> Name)` in the local profile when listing calendars and fall back to `"Calendar"` for primary/unknown IDs.
4. **Identity enrichment (once on sign-in, if needed)**:
   ```http
   GET https://graph.microsoft.com/v1.0/me?$select=displayName,mail,userPrincipalName
   ```
   - Needed because in Microsoft 365 tenants, a user's `userPrincipalName` (UPN, e.g. `alex.smith@contoso.onmicrosoft.com`) can differ from their primary SMTP `mail` (`alex@contoso.com`), and invite `attendees[].emailAddress.address` uses the SMTP address. Storing both `mail` (as `AccountInfo.Email`) and `userPrincipalName` (as a secondary alias in local `Profile`) guarantees `IsUser(email)` excludes the user from external attendees and vocabulary.
5. **Operational parity with `GoogleCalendarProvider.cs`**:
   - Window: `LookBack = 2h`, `LookAhead = 12h`; `calendarView` expands recurring series server-side (matching Google's `SingleEvents = true`).
   - Cache: 5-minute in-memory cache (`CacheLifetime = 5m`), invalidated on `StateChanged`, guarded by `SemaphoreSlim(1, 1)`.
   - Timeout: 8-second total lookup budget (`_timeout = 8s`); on HTTP 429 or transient 5xx/network errors, do **not** stall the pre-call brief — return stale cache if available, else `CalendarAccessStatus.Denied`.
   - Pagination: follow `@odata.nextLink` up to `MaxPagesPerCalendar = 4` (max 400 events/calendar). **Security guard**: reject any `@odata.nextLink` whose parsed URI is not `https` on host `graph.microsoft.com` (never forward a `Bearer` token to an arbitrary redirect/link host).
   - Response cap: enforce a bounded body read (e.g., 4 MB per page, mirroring `IcsCalendarProvider.ReadBoundedStringAsync`).
   - Cross-calendar deduplication: `HashSet<(string, DateTimeOffset)>` keyed on `(item.ICalUId ?? item.Id ?? meeting.Title, meeting.StartDate)` (matching `GoogleCalendarProvider.cs:157`).
   - 401 retry: on HTTP 401, acquire token once with `forceRefresh: true` (MSAL `WithForceRefresh(true)`); if that fails with `MsalUiRequiredException`, call `MarkNeedsReconnect()` and return `Denied`.
   - Per-calendar 403/404 tolerance: a deleted or unshared secondary calendar logs a warning (`HTTP 403`/`404`) without failing the remaining selected calendars (matching `GoogleCalendarProvider.cs:167-172`).

#### Complete field mapping into `CalendarMeetingContext` and `CalendarAttendee`

Every constructor parameter of `CalendarMeetingContext` (`CalendarModels.cs:58-85`) and `CalendarAttendee` (`CalendarModels.cs:29-54`) is mapped below with zero unmapped required properties:

| `CalendarMeetingContext` property | Required | Graph `/me/calendarView` source & mapping rule | Edge cases & parity notes |
|---|---|---|---|
| **Event skip filter** (returns `null`) | — | Skip if `isCancelled == true`; OR `responseStatus?.response` equals `"declined"` (case-insensitive); OR any attendee matching `IsUser(email)` has `status?.response` equal to `"declined"`; OR `start?.dateTime` cannot be parsed. | Graph exposes the signed-in user's RSVP on top-level `responseStatus.response` even when the user is absent from `attendees[]`; checking both top-level and `attendees[]` matches `GoogleEventMapper.cs:20-34`. |
| `Title` (`string`) | Yes | `CalendarText.NonEmpty(source.subject) ?? "Untitled Event"` | Matches `GoogleEventMapper.cs:68`. Escaped in `FormattedPromptBlock` via `PromptTemplates.EscapePromptDelimiters`. |
| `CalendarName` (`string`) | Yes | `CalendarText.CalendarName(resolvedCalendarName)` | `CalendarText.CalendarName` replaces null/empty or email-shaped names (`@`) with `"Calendar"` so owner emails never reach match logs (`CalendarText.cs:36-38`). |
| `StartDate` (`DateTimeOffset`) | Yes | Parse `source.start.dateTime` (`DateTimeStyles.AssumeUniversal \| DateTimeStyles.AdjustToUniversal` when `source.start.timeZone` is `"UTC"`). | With `Prefer: outlook.timezone="UTC"`, Graph returns `"yyyy-MM-ddTHH:mm:ss.fffffff"` **without** trailing `Z` and `timeZone: "UTC"`. If a non-UTC Windows timezone name ever appears, resolve via `TimeZoneInfo.FindSystemTimeZoneById` before converting. |
| `EndDate` (`DateTimeOffset`) | Yes | Parse `source.end.dateTime` using same rule; fallback to `StartDate` if absent/unparseable. | Matches `GoogleEventMapper.cs:24`. |
| `IsAllDay` (`bool`) | Optional (default `false`) | `source.isAllDay == true` | `CalendarMeetingSelector.SelectBestMeeting` (`CalendarMeetingSelector.cs:21`) excludes all-day events (`!candidate.IsAllDay`), preserving 1:1 parity. |
| `Location` (`string?`) | Optional | `CalendarText.NonEmpty(source.location?.displayName)` | Often `"Microsoft Teams Meeting"` or a room/Zoom URL; `CalendarModels.DetectVideoConferenceLink` inspects `Location` too. |
| `Url` (`Uri?`) | Optional | Priority chain: `CalendarText.Link(source.onlineMeeting?.joinUrl)` → `CalendarText.Link(source.onlineMeetingUrl)` → `CalendarText.Link(source.location?.locationUri)` | `CalendarText.Link` enforces `http`/`https` absolute URIs only (`CalendarText.cs:40-44`). `onlineMeeting.joinUrl` is the canonical Teams link (`https://teams.microsoft.com/l/meetup-join/...` or `https://teams.live.com/meet/...`), analogous to Google's `conferenceData.entryPoints[video].uri`. |
| `HasVideoConferenceLink` / `HasPrimaryVideoConferenceLink` (`bool`) | Computed | Pass `hasVideoConferenceLink: source.isOnlineMeeting == true && url is not null ? true : null` | `CalendarModels.cs:111-121` already includes `"teams.microsoft"` and `"teams.live.com"` in `VideoConferenceHosts` (and `ContainsHostToken` handles `.com`/`.us` suffixes). Passing `true` only when Graph explicitly flags `isOnlineMeeting == true` with a valid join `url` also credits custom-domain Teams/corporate conferencing URLs; passing `null` otherwise preserves exact `DetectVideoConferenceLink` scoring (+15 for `url`/`location`, notes-only excluded from primary score). |
| `Notes` (`string?`) | Optional | `CalendarText.PlainText(source.bodyPreview)` | `bodyPreview` is Graph's plain-text preview (~255 chars, no HTML bloat). `CalendarMeetingContext.FormattedPromptBlock` then runs `SanitizeNotes(..., maxLength: 600)` — which **already** strips Microsoft Teams footers (`"microsoft teams need help?"`, `"microsoft teams meeting"`, `"join the meeting now"`, `CalendarModels.cs:575-581`) — and then escapes delimiter tags via Plan 031's `PromptTemplates.EscapePromptDelimiters` (`CalendarModels.cs:332-335`). *Trade-off note*: if future user feedback shows Zoom/Webex links buried past char 255 in Outlook invite bodies (when `onlineMeeting` is empty), `$select` can optionally switch from `bodyPreview` to `body` with header `Prefer: outlook.body-content-type="text"` without changing the mapper contract; starting with `bodyPreview` minimizes payload size and prompt-injection surface. |
| `Attendees` (`EquatableArray<CalendarAttendee>`) | Optional | Map `source.attendees[]` + `source.organizer` (see `CalendarAttendee` table below). | Skips current user (matching `mail` OR `userPrincipalName`), skips `type == "resource"` (rooms/equipment), skips `CalendarText.IsMachineAddress(email)`. Appends non-user organizer if absent from `attendees[]` (matching `GoogleEventMapper.cs:57-65`). |
| `OtherNearbyTitles` (`EquatableArray<string>`) | Optional | Default empty in mapper; populated by `CalendarMeetingSelector.SelectBestMeeting`. | Escaped in `FormattedPromptBlock` (`CalendarModels.cs:337-345`). |

`CalendarAttendee` field mapping:

| `CalendarAttendee` property | Graph source & rule |
|---|---|
| `Name` (`string`) | `CalendarText.AttendeeName(attendee.emailAddress?.name, email)` (display name, else local part before `@`, else `"Unknown"`) |
| `Email` (`string?`) | `CalendarText.Email(attendee.emailAddress?.address)` (lowercased, `mailto:` stripped; returns `null` for legacy Exchange X.500/DN strings lacking `@`, avoiding malformed emails in prompts or `VocabularyTerms`) |
| `IsCurrentUser` (`bool`) | `false` for emitted attendees (current user is excluded up front, matching `GoogleEventMapper.cs:46-49`) |
| `IsOrganizer` (`bool`) | `string.Equals(attendee.status?.response, "organizer", StringComparison.OrdinalIgnoreCase) \|\| (email is not null && email == organizerEmail)` (also note `source.isOrganizer == true` identifies the signed-in user as organizer even under an alias) |
| `Status` (`string`) | Map `attendee.status?.response` (case-insensitive): `"accepted"` → `"accepted"`, `"organizer"` → `"accepted"`, `"declined"` → `"declined"`, `"tentativelyAccepted"` → `"tentative"`, `"notResponded"` / `"none"` → `"pending"`, anything else → `"unknown"` (matches `GoogleEventMapper.cs:80-87` and `CalendarEventProvider.swift`). |

#### Prompt-injection & vocabulary check (Plan 027 + Plan 031)

- `CalendarMeetingContext.FormattedPromptBlock` (`CalendarModels.cs:291-349`) already applies `PromptTemplates.EscapePromptDelimiters` to `Title`, `CalendarName`, every formatted `Attendee`, `Location`, `Url`, sanitized `Notes`, and `OtherNearbyTitles`.
- `PromptTemplates.UntrustedDataRule` (`PromptTemplates.cs:279-280`) already covers `<CALENDAR_EVENT>` in both read-only and write guardrails.
- `CalendarModels.PersonalEmailDomains` (`CalendarModels.cs:353-363`) already excludes `"outlook"`, `"hotmail"`, `"live"`, and `"msn"`, so consumer Microsoft addresses will not pollute `VocabularyTerms`.
- `CalendarModels.CleanVocabularyTerm` (`CalendarModels.cs:384-396`) strips `<` and `>`, preventing delimiter injection through `VocabularyHintBlock`.
- Implementation tests must still include an adversarial Graph fixture with `</CALENDAR_EVENT>` and `</SYSTEM_INSTRUCTIONS>` in `subject`, `location.displayName`, `attendees[].emailAddress.name`, and `bodyPreview` verified end-to-end through `FormattedPromptBlock()`.

---

### 1.4 Plain `HttpClient` + `System.Text.Json` vs. `Microsoft.Graph` SDK

| Dimension | Plain `HttpClient` + `System.Text.Json` (**Recommended**) | `Microsoft.Graph` SDK (v5.x) |
|---|---|---|
| Endpoints needed by Cue | 3 read-only GETs (`/me`, `/me/calendars`, `/me/calendarView`) | Full 20,000+ type Graph OpenAPI client |
| Extra NuGet packages | **0** (built into .NET 10) | ~10–15 (`Microsoft.Graph`, `Microsoft.Graph.Core`, 5 `Microsoft.Kiota.*`, `Azure.Core`, `Std.UriTemplate`, `System.Memory.Data`, etc.) |
| Velopack package size impact (current ~80 MB full `.nupkg`) | **0 MB** | +25–35 MB uncompressed (~5–10 MB compressed) |
| `UpdatePackageVerifier.cs` (Plan 035) allowlist impact | **None** | `Azure.Core.dll` and `Std.UriTemplate.dll` do **not** match `MicrosoftDllPrefixes` (`"Microsoft."`, `"System."`) and would require allowlist changes + publisher verification |
| `THIRD_PARTY_NOTICES.md` impact | **None** | ~10+ new package rows and license entries to audit and track |
| Security & testability | Explicit `SocketsHttpHandler` (`AllowAutoRedirect = false`, `UseCookies = false`, bounded reads, strict `graph.microsoft.com` host check on `@odata.nextLink`); trivial `HttpMessageHandler` fake tests | Heavier Kiota middleware pipeline; default redirect/retry handlers must be audited and overridden |
| Implementation effort | ~150–200 LOC DTOs + client | ~80 LOC adapter code, offset by package/verifier/notice maintenance |

**Verdict**: Use **plain `HttpClient` + `System.Text.Json`** against Graph REST v1.0. Do **not** add `Microsoft.Graph`.

---

## 2. Auth flow, DPAPI token cache, security boundaries, Entra ops, and signing impact

### 2.1 Auth flow (MSAL.NET public client)

- **Library**: `Microsoft.Identity.Client` (MSAL.NET 4.x, MIT License).
- **Client type**: Public client (Authorization Code + PKCE S256; **no client secret**).
- **Configuration**: `MicrosoftOAuthConfig(string ClientId, string TenantId = "common")` loaded in priority order (mirroring `GoogleOAuthConfig.cs`):
  1. `%APPDATA%\Cue\microsoft-oauth.json` (developer override — also enables an enterprise BYO single-tenant `clientId` + `tenantId` escape hatch without rebuilding Cue).
  2. `{AppContext.BaseDirectory}\appsettings.oauth.microsoft.json` (empty placeholder in git, populated at release time from Actions variable `MICROSOFT_OAUTH_CLIENT_ID`).
  - Override `ToString()` so it prints only `MicrosoftOAuthConfig(configured)` / `MicrosoftOAuthConfig(empty)`.
- **Authority**: `https://login.microsoftonline.com/{TenantId}` (default `"common"`, supporting both multi-tenant Microsoft 365 Entra ID and personal Microsoft accounts).
- **Redirect & browser**:
  - `WithRedirectUri("http://127.0.0.1")` — MSAL binds an ephemeral loopback port on `127.0.0.1` only (satisfying `docs/WINDOWS_PORT_PLAN.md` §6: never `0.0.0.0`, no `localhost` IPv6 ambiguity).
  - `AcquireTokenInteractive(scopes).WithUseEmbeddedWebView(false)` — system browser only (supports corporate SSO, Conditional Access, Windows Hello / FIDO2 passkeys, and avoids WebView2).
  - Pass `SystemWebViewOptions` with Cue's minimal HTML confirmation strings (`"Cue received the reply from Microsoft. You can close this tab."`) and `OpenBrowserAsync` checking that the authorization URI is `https://login.microsoftonline.com/...` before calling `ShellOpener.OpenAddress`.
  - Wrap interactive calls with a linked `CancellationTokenSource` (5-minute timeout + `CancelSignIn()` hook, guarded by `_interactive = new SemaphoreSlim(1, 1)` matching `GoogleAccountProvider.cs:58,313`).
- **Scopes**:
  - Sign-in (identity): `User.Read` (MSAL automatically includes `openid`, `profile`, `offline_access`; explicitly include `email` as well).
  - Calendar access: `Calendars.Read`.
  - **Why `Calendars.Read` (not `Calendars.ReadBasic`)**: `Calendars.ReadBasic` omits `attendees`, `body`, `bodyPreview`, `onlineMeeting`, and `onlineMeetingUrl`, which breaks attendee briefs, attendee `VocabularyTerms`, and Teams conference-link matching/scoring. `Calendars.Read` also covers `GET /me/calendars`, so no second calendar-list permission prompt is required.
  - **Explicitly excluded**: `Mail.Read`, `Calendars.ReadWrite`, `OnlineMeetings.Read`, `Files.Read` — strict least privilege.
- **Background refresh & expiry**:
  - `AcquireTokenSilent(scopes, account)` refreshes access tokens silently from the local DPAPI cache.
  - Catch `MsalUiRequiredException` → transition to `AccountState.NeedsReconnect` (never launch a browser unexpectedly mid-call).
- **Sign-out**:
  - Entra ID / Microsoft identity platform does **not** expose an RFC 7009 token-revocation endpoint for public desktop clients (unlike Google's `https://oauth2.googleapis.com/revoke`).
  - `SignOutAsync()` cancels any pending sign-in, acquires the token gate, removes all accounts from MSAL (`RemoveAsync`), deletes `%LOCALAPPDATA%\Cue\auth\msal-cache.bin` and the local `microsoft-profile` record, and raises `StateChanged`.
  - UI message clearly tells the user local tokens were deleted from this PC and points to `myapps.microsoft.com` (work/school) or `account.live.com/consent/Manage` (personal) if they also want to revoke app consent in Microsoft.

### 2.2 DPAPI token cache & log redaction (`LogRedactor.cs`)

#### Token persistence (`MsalDpapiCache`)

- **Recommendation**: Implement a ~60-line `MsalDpapiCache` directly on MSAL's `ITokenCache.SetBeforeAccess` / `SetAfterAccess` callbacks using Cue's already-referenced `System.Security.Cryptography.ProtectedData` (avoiding `Microsoft.Identity.Client.Extensions.Msal`, whose main purpose is Linux/macOS keyring abstraction).
- **Storage details (mirroring `DpapiDataStore.cs`)**:
  - Path: `%LOCALAPPDATA%\Cue\auth\msal-cache.bin` (same directory as Google tokens, distinct filename so `DpapiDataStore.ClearAsync()` on Google does not collide if names are separated, or use a distinct entropy `"Cue.Msal.v1"` and dedicated filename).
  - Encryption: `ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser)` with `CryptographicOperations.ZeroMemory(plain)` immediately after protect/unprotect.
  - Atomic write: write to `msal-cache.bin.tmp` with `OwnerOnlyFile.Create` (owner-only protected DACL from `Cue.Platform.Windows/Security/OwnerOnlyFile.cs`) and `File.Move(tmp, path, overwrite: true)` under a `Lock`.
  - Corrupt/foreign file handling: catch `CryptographicException | IOException | UnauthorizedAccessException`, treat as empty cache, and transition to `NeedsReconnect` if a profile exists.
  - Known DPAPI boundary (already documented in `windows/QA/SECURITY_REVIEW.md` §S10): protects against other Windows users and offline disk reads, not other processes running as the same Windows user.

#### Log redaction audit (`windows/src/Cue.Core/Logging/LogRedactor.cs`)

Auditing `LogRedactor.cs` (lines 25–28, hardened in Plan 035) against Microsoft identity token formats shows **one partial coverage and three concrete gaps** that must be closed before shipping Graph auth:

| Secret / Token format | Covered by current `LogRedactor.cs`? | Required update when implementing |
|---|---|---|
| Standard 3-part Entra JWT (`eyJ….eyJ….sig`) | **Yes** (`eyJ[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]*`) | Keep |
| `Authorization: Bearer <token>` header | **Yes** (`(?<=\b[Bb][Ee][Aa][Rr][Ee][Rr]\s+)[A-Za-z0-9._~+/\-]{16,}=*`) | Keep (consider allowing `*` / `!` if MSA compact tokens ever appear in headers) |
| **5-part compact JWE Graph access token** (`eyJ….ek.iv.ct.tag` or empty key `eyJ…..iv.ct.tag`) | **No (partial)** — 3-part regex leaves trailing JWE segments exposed or misses empty segment 2 (`..`) | Extend JWT regex to match 3-to-5 dot-separated base64url segments: `eyJ[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]*\.[A-Za-z0-9_\-]{8,}(?:\.[A-Za-z0-9_\-]*){0,2}` |
| **Entra ID v2 refresh tokens & auth codes** (`0.A…` / `1.A…`) | **No** | Add `(?<![A-Za-z0-9._\-])[01]\.A[A-Za-z0-9_\-]{20,}(?:\.[A-Za-z0-9_\-]{10,})*` |
| **Personal Microsoft account (MSA) compact tokens/codes** (`EwB…` / `EwA…` / `M.C…`) | **No** | Add `(?<![A-Za-z0-9._\-])(?:Ew[A-Za-z0-9+/_\-]{40,}=*\|M\.[A-Z0-9_]+\.[A-Za-z0-9_\-!.*]{20,})` |
| **Query/form secret parameters** (`code=`, `refresh_token=`, `access_token=`, `id_token=`) | **No** | Add defensive key-value redaction for `(?<=\b(?:access_token\|refresh_token\|id_token)=)[^\s&"']+` |

**Defense-in-depth rules**:
- Never enable MSAL PII logging (`enablePiiLogging: false`, no PII callback wired).
- Log only `MsalException.ErrorCode` (e.g., `access_denied`, `consent_required`, `authentication_canceled`) and HTTP status codes — never `MsalException.Message` or Graph error bodies, which can echo tokens, UPNs, or tenant details.

### 2.3 Entra ID operational requirements (owner tasks)

1. **Entra ID App Registration**:
   - Register in Microsoft Entra admin center with **Supported account types**: *"Accounts in any organizational directory (Any Microsoft Entra ID tenant - Multitenant) and personal Microsoft accounts"* (`AzureADandPersonalMicrosoftAccount`).
   - Add **Mobile and desktop applications** redirect URI: `http://127.0.0.1` (and `http://localhost` for local tooling if desired). No client secret.
   - Declare delegated Microsoft Graph permissions: `openid`, `profile`, `email`, `offline_access`, `User.Read`, `Calendars.Read`.
   - Set publisher domain, privacy statement URL (stating local-only calendar reads, passed only to the user's chosen local CLI agent, no Cue cloud storage), and terms of service URL.
   - Add Actions variable `MICROSOFT_OAUTH_CLIENT_ID` in `.github/workflows/windows-release.yml` (parallel to `GOOGLE_OAUTH_CLIENT_ID` in `windows/RELEASING.md:61-62`).
2. **Publisher Verification (MPN / Microsoft AI Cloud Partner Program)**:
   - Multi-tenant Entra apps without a verified publisher display *"unverified"* on the consent prompt.
   - More importantly, Microsoft's default/recommended tenant consent policy blocks end users from consenting to **unverified** third-party apps requesting `Calendars.Read`.
   - Obtaining Publisher Verification requires a **verified business entity** enrolled in the Microsoft AI Cloud Partner Program (MPN ID) plus a verified DNS domain on the registering Entra tenant. An individual developer without a registered business entity cannot complete MPN vetting.
3. **Enterprise Admin Consent Risk (`AADSTS90094`, `AADSTS65001`, `AADSTS53003`)**:
   - Even **with** Publisher Verification, many corporate M365 tenants restrict user consent to Microsoft's "low-impact" permissions (`User.Read`, `openid`, `profile`, `email`, `offline_access`) and require IT admin approval for `Calendars.Read`.
   - Detection in MSAL: inspect `MsalServiceException` / `MsalUiRequiredException` for `ErrorCode` in `{"access_denied", "consent_required", "interaction_required"}` combined with `Classification == UiRequiredExceptionClassification.ConsentRequired` or `Message` containing `AADSTS90094` / `AADSTS65001` (match the error code only; never log the full message). Map to `SignInStatus.AdminConsentRequired`. (Map `AADSTS53003` Conditional Access blocks to `SignInStatus.AccessDenied` with a clear non-leaky detail.)
   - **Graceful fallback UX**:
     - Settings message: *"Your organization requires IT admin approval for Cue to read your Microsoft 365 calendar (`Calendars.Read`). You can ask your IT admin to approve Cue, use a published calendar ICS address below, or enable an approved calendar MCP server under Assistant."*
     - Note that locked-down M365 tenants frequently also disable public Outlook ICS publishing via Exchange `SharingPolicy`. Offering (a) an admin-consent documentation snippet (local-only, read-only `Calendars.Read`, zero cloud backend), (b) ICS fallback, (c) CLI MCP connector (`General > Assistant > MCP servers`), and (d) optional BYO single-tenant `microsoft-oauth.json` (`clientId` + `tenantId`) covers every corporate IT posture without blocking calls.

### 2.4 License & `UpdatePackageVerifier` (Plan 035) impact

- **New NuGet packages (only if GO is approved — NOT added during spike)**:
  1. `Microsoft.Identity.Client` (4.x) — **MIT License**, Copyright (c) Microsoft Corporation.
  2. `Microsoft.IdentityModel.Abstractions` (8.x, transitive) — **MIT License**, Copyright (c) Microsoft Corporation.
  - Total footprint: **2 managed IL DLLs** (~1.7 MB uncompressed), cross-architecture (`win-x64` and `win-arm64`, zero native binaries).
- **`UpdatePackageVerifier.cs` impact (Plan 035)**:
  - `UpdatePackageVerifier.cs:19,52-67,199-230` trusts any `.dll` signed by `"Microsoft Corporation"` whose filename starts with `"Microsoft."` (`MicrosoftDllPrefixes` includes `"Microsoft."`).
  - Both `Microsoft.Identity.Client.dll` and `Microsoft.IdentityModel.Abstractions.dll` are signed by Microsoft Corporation and start with `"Microsoft."` and end with `".dll"`.
  - **Result**: **Zero edits to `UpdatePackageVerifier.cs`** are required! (During implementation, add a verification check on the actual NuGet-extracted DLLs via `AuthenticodeVerifier.Verify` to confirm `SignatureInfo.Organization == "Microsoft Corporation"` on the exact pinned version.)
- **`THIRD_PARTY_NOTICES.md` impact**:
  - Add `Microsoft.Identity.Client` and `Microsoft.IdentityModel.Abstractions` (MIT) to the `NuGet packages` table and Microsoft Corporation MIT copyright paragraph. No Apache-2.0 NOTICE or native license redistribution required.

### 2.5 Open questions for the owner

1. **Publisher Verification (MPN ID)**: Does the owner have (or plan to obtain) a registered business entity with a Microsoft AI Cloud Partner Program (MPN) ID for Entra Publisher Verification? If not, corporate M365 user-consent hit rates will be low unless users/IT configure BYO client IDs or admin consent.
2. **Consumer vs. Enterprise priority**: Should v1.1 target `common` (both M365 work/school and personal `outlook.com` accounts) from day one, or M365 work/school only? (`common` is strongly recommended since it requires zero extra code and enables immediate self-testing on a personal Outlook account.)
3. **BYO Entra app registration (`tenantId` override)**: Should `%APPDATA%\Cue\microsoft-oauth.json` support an optional `"tenantId"` field (defaulting to `"common"`) and be documented for enterprise IT teams who prefer an internal single-tenant app registration? (Recommended: yes, ~5 LOC.)
4. **Invite body vs. `bodyPreview`**: Start with Graph's `bodyPreview` (~255 chars plain text, smallest payload & injection surface) or request `body` with `Prefer: outlook.body-content-type="text"` to catch Zoom/Webex links buried lower in Outlook descriptions? (Recommended: start with `bodyPreview`; revisit only if real-world testing shows missed Zoom links.)
5. **Single active account vs. simultaneous Google + Microsoft**: Confirm that single active OAuth account at a time (Google OR Microsoft, plus ICS fallback) is the right UX for v1.1 before investing in dual-account Settings chrome.

---

## 3. Go/No-Go Recommendation & Implementation Plan Breakdown

### Verdict: **CONDITIONAL GO — DEFER until post-v1.0**

- **Technical feasibility: GO.** The existing architecture (`IAccountProvider`, `ICalendarAccount`, `ICalendarProvider`, `CalendarMeetingSelector`, `CalendarModels`, `CalendarText`, `DpapiDataStore`, Plan 031 `EscapePromptDelimiters`, Plan 035 `UpdatePackageVerifier`) absorbs Microsoft Graph cleanly. Choosing `Microsoft.Identity.Client` + plain `HttpClient`/`System.Text.Json` + custom `MsalDpapiCache` adds only 2 MIT-licensed, Microsoft-signed DLLs (~1.7 MB), zero `UpdatePackageVerifier` allowlist expansion, and full `win-x64`/`win-arm64` compatibility.
- **Schedule / operational call: DEFER post-v1.0.**
  1. v1.0 still has two owner-gated external tracks open in `windows/RELEASING.md` (Google Cloud OAuth verification and Azure Trusted Signing). Opening a third external registration/verification track (Entra ID + MPN Publisher Verification) before v1.0 ships adds operational drag with zero v1.0 benefit.
  2. Enterprise value depends heavily on Publisher Verification (MPN ID) and clear admin-consent UX; confirming owner question #1 before writing MSAL wiring avoids building an integration that corporate M365 tenants reject out of the box.

### Ready-to-author 2-plan breakdown (when owner approves GO)

#### Plan A (e.g., Plan 043): Graph models, event mapper, HTTP calendar provider, and contract/redaction prep
- **Dependencies**: None beyond v1.0 baseline (adds **zero** NuGet packages).
- **Scope**:
  1. `Cue.Core`:
     - Add `AccountProviderInfo` metadata to `IAccountProvider` and `SignInStatus.AdminConsentRequired` to `IAccountProvider.cs`.
     - Extend `LogRedactor.cs` with 5-part JWE, Entra `0.A`/`1.A`, consumer MSA `Ew*`/`M.*`, and query-param token patterns + unit tests.
  2. `Cue.Platform.Windows/Microsoft/`:
     - `GraphModels.cs` (`System.Text.Json` DTOs for `/me`, `/me/calendars`, `/me/calendarView`).
     - `GraphEventMapper.cs` (full mapping from §1.3, Teams `onlineMeeting.joinUrl`, `responseStatus`, `type == "resource"`, alias `mail`+UPN exclusion, X.500 handling, `CalendarText.PlainText`).
     - `GraphCalendarProvider.cs` (`ICalendarProvider` over plain `HttpClient`, `Prefer: outlook.timezone="UTC"`, 8 s timeout, 5 min cache, 4-page `@odata.nextLink` host-validated pagination, `iCalUId` dedupe, 401 refresh retry, 429/5xx stale-cache fail-open).
  3. **Tests** (`Cue.Core.Tests`, `Cue.Platform.Tests`, all hermetic CI):
     - Recorded Graph JSON fixtures covering every edge case: standard Teams meeting, legacy `onlineMeetingUrl`, Zoom link in `location`, all-day event, expanded recurring instance, `isCancelled`, top-level & attendee `declined`, `type == "resource"` room, X.500 address, `mail != userPrincipalName`, multi-calendar `iCalUId` dedupe, cross-host `@odata.nextLink` rejection, 401 refresh + `NeedsReconnect`, 429 fail-open, and adversarial `</CALENDAR_EVENT>` / `</SYSTEM_INSTRUCTIONS>` end-to-end through `CalendarMeetingContext.FormattedPromptBlock()`.

#### Plan B (e.g., Plan 044): MSAL.NET public-client auth, DPAPI cache, multi-provider Settings/Readiness UI, and release wiring
- **Dependencies**: Plan A + owner decision on open questions §2.5 (Entra client ID can remain owner-gated for live verification, with full hermetic fake coverage in CI).
- **Scope**:
  1. Packaging & notices:
     - Pin `Microsoft.Identity.Client` in `windows/Directory.Packages.props` and reference in `Cue.Platform.Windows.csproj`.
     - Update `windows/THIRD_PARTY_NOTICES.md` (MIT entries for `Microsoft.Identity.Client` and `Microsoft.IdentityModel.Abstractions`).
     - Add empty `windows/src/Cue.App/appsettings.oauth.microsoft.json` placeholder, wire `MICROSOFT_OAUTH_CLIENT_ID` in `.github/workflows/windows-release.yml`, and add Microsoft Entra setup + verification checklist to `windows/RELEASING.md`.
  2. Auth & cache (`Cue.Platform.Windows/Microsoft/`):
     - `MicrosoftOAuthConfig.cs` (`microsoft-oauth.json` / `appsettings.oauth.microsoft.json`, optional `tenantId` default `"common"`).
     - `MsalDpapiCache.cs` (`ProtectedData` `CurrentUser` + `OwnerOnlyFile` + `CryptographicOperations.ZeroMemory` under `%LOCALAPPDATA%\Cue\auth\msal-cache.bin`).
     - `MicrosoftAccountProvider.cs` (`ICalendarAccount` backed by `IPublicClientApplication`, `http://127.0.0.1` + system browser + PKCE, `User.Read` + `Calendars.Read`, `AADSTS90094`/`AADSTS65001` → `AdminConsentRequired`, silent refresh + `NeedsReconnect`, local-wipe `SignOutAsync`).
  3. Multi-provider routing & UI (`Cue.Platform.Windows`, `Cue.App`):
     - Extend `SelectedCalendarProvider` to route across Google / Microsoft / ICS.
     - Update `CompositionRoot.AddCueCalendar` to register both providers and pass active account email to `IcsCalendarProvider`.
     - Generalize `AccountViewModel`, `SettingsWindow.xaml`, `ReadinessService`, and `SettingsViewModel` (deduplicate `BuildCalendarRow`, provider-neutral copy, `SignInAccount`/`ReconnectAccount` fixes, `AdminConsentRequired` guidance).
  4. **Tests & Verification**:
     - Hermetic CI tests: DPAPI cache round-trip/corrupt/delete, MSAL error classification (`AADSTS90094`/`AADSTS65001` → `AdminConsentRequired`, `MsalUiRequiredException` → `NeedsReconnect`), `SelectedCalendarProvider` multi-provider precedence, `AccountViewModel` & `ReadinessService` tests, and `AuthenticodeVerifier` check confirming MSAL DLLs pass `UpdatePackageVerifier.IsKnownDependency` with zero allowlist edits.
     - Owner-gated live QA checklist (in `windows/RELEASING.md`): personal `outlook.com` sign-in + meeting brief + calendar selection + sign-out; M365 tenant consent flow; locked-down M365 tenant `AdminConsentRequired` graceful fallback.
