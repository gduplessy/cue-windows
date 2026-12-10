# Plan 035: Harden `UpdatePackageVerifier`, `IcsCalendarProvider`, OIDC ID-token checks, `LinkLauncher`, `LogRedactor`, and stale prompt cleanup

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat 116186a..HEAD -- windows/src/Cue.Platform.Windows/Updates/UpdatePackageVerifier.cs windows/src/Cue.Platform.Windows/Calendar/IcsCalendarProvider.cs windows/src/Cue.Platform.Windows/Google/GoogleAccountProvider.cs windows/src/Cue.Platform.Windows/Shell/LinkLauncher.cs windows/src/Cue.Core/Agents/WindowsPromptDelivery.cs windows/src/Cue.Core/Logging/LogRedactor.cs`
> If any in-scope file changed since this plan was written, compare the
> "Current state" excerpts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P1
- **Effort**: M
- **Risk**: LOW
- **Depends on**: plans/030-fix-intermittent-tests.md
- **Category**: security
- **Planned at**: commit `116186a`, 2026-12-10

## Why this matters

Before enabling signed auto-updates (`SignerPin.Current`) and real Google/ICS calendars for v1.0 users, five defensive trust boundaries need tightening:
1. `UpdatePackageVerifier` does not block zip-slip entry names (`..`, rooted paths) or unverified non-PE scripts/installers (`.ps1`, `.cmd`, `.bat`, `.msi`, `.vbs`, `.hta`), does not require `Update.exe` to carry Cue's signer, and trusts any non-`Cue*` binary signed by `"Microsoft Corporation"` or `"Community Toolkit (.NET Foundation)"` without pinning filenames.
2. `IcsCalendarProvider` allows automatic redirects (permitting an HTTPS secret ICS URL to downgrade to plaintext HTTP or redirect to loopback/private/link-local services) and runs `Ical.Net` `Calendar.Load` + `GetOccurrences` synchronously under `_gate` with no timeout.
3. `GoogleAccountProvider.ReadIdentity` parses JWT claims while citing OIDC Core 3.1.3.7, but omits the mandatory `iss`, `aud`, and `exp` validations required by that section.
4. `LinkLauncher` breaks `/select,"<path>"` quoting when revealing a directory URI ending in `\` (escaping the closing quote) and omits high-risk Windows executable/container extensions (`.msix`, `.msixbundle`, `.appinstaller`, `.iso`, `.vhd`, `.vhdx`, `.com`, `.pif`, `.jse`, `.vbe`, `.wsf`, `.wsh`, `.reg`, `.cpl`, `.chm`, `.dll`, `.jar`) from `BlockedExtensions`.
5. `WindowsPromptDelivery.DeleteLeftOverPromptFiles` catches `IOException` outside the `foreach` loop so one locked file aborts cleanup of all remaining crash-leftover `sys-*.txt` prompt files for the life of the process; `LogRedactor.Token()` matches `Bearer ` case-sensitively and misses URL-encoded `4%2F0` OAuth codes and `sk-ant-`/`sk-` CLI keys.

## Current state

- `windows/src/Cue.Platform.Windows/Updates/UpdatePackageVerifier.cs:23,49-56,106-117`:
  ```csharp
  private static readonly string[] DependencyPublishers = ["Microsoft Corporation", "Community Toolkit (.NET Foundation)"];
  ...
  foreach (var entry in package.Entries)
  {
      var name = Uri.UnescapeDataString(entry.FullName).Replace('\\', '/');
      var fileName = name[(name.LastIndexOf('/') + 1)..];
      if (fileName.Length == 0 || !IsProgram(entry, fileName)) { continue; }
  ...
  var ours = fileName.StartsWith("Cue", StringComparison.OrdinalIgnoreCase)
      || fileName.Equals("Squirrel.exe", StringComparison.OrdinalIgnoreCase);
  ```
- `windows/src/Cue.Platform.Windows/Calendar/IcsCalendarProvider.cs:33-44,93-98,115-118,160-167`:
  - `new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All })` — default `AllowAutoRedirect = true`, no private-IP blocking.
  - `Ical.Net.Calendar.Load(text)` and `calendar.GetOccurrences<CalendarEvent>(from)` run synchronously under `_gate` with no time bound.
- `windows/src/Cue.Platform.Windows/Google/GoogleAccountProvider.cs:453-470` — `ReadIdentity(string? idToken)` reads only `email` and `name`, never checking `iss`, `aud`, or `exp`.
- `windows/src/Cue.Platform.Windows/Shell/LinkLauncher.cs:25-28,80-87` — `BlockedExtensions` has 11 extensions; line 87 builds `$"/select,\"{path}\""` without stripping trailing `\`.
- `windows/src/Cue.Core/Agents/WindowsPromptDelivery.cs:166-196` — `try { foreach (...) File.Delete(file); } catch (...)` aborts the loop on first locked file; `SweptDirectories.TryAdd` prevents retrying.
- `windows/src/Cue.Core/Logging/LogRedactor.cs:24-27` — `Token()` uses `RegexOptions.CultureInvariant` (case-sensitive `Bearer `), no `4%2F0`, no `sk-ant-`/`sk-`.

## Commands you will need

Run from `windows/`:

| Purpose | Command | Expected on success |
|---|---|---|
| Build | `dotnet build Cue.sln -c Release` | exit 0, 0 warnings, 0 errors |
| Targeted security tests | `dotnet test Cue.sln -c Release --no-build --filter "FullyQualifiedName~SignerVerificationTests\|FullyQualifiedName~IcsCalendarProviderTests\|FullyQualifiedName~GoogleAuthTests\|FullyQualifiedName~LinkLauncherTests\|FullyQualifiedName~WindowsPromptDeliveryTests\|FullyQualifiedName~LogRedactor"` | all pass, `Failed: 0` |
| Full CI test suite | `dotnet test Cue.sln -c Release --no-build --filter "Category!=Device"` | all pass, `Failed: 0` |
| Format check | `dotnet format Cue.sln --verify-no-changes` | exit 0 |

## Scope

**In scope**:
- `windows/src/Cue.Platform.Windows/Updates/UpdatePackageVerifier.cs`
- `windows/src/Cue.Platform.Windows/Calendar/IcsCalendarProvider.cs`
- `windows/src/Cue.Platform.Windows/Google/GoogleAccountProvider.cs`
- `windows/src/Cue.Platform.Windows/Shell/LinkLauncher.cs`
- `windows/src/Cue.Core/Agents/WindowsPromptDelivery.cs`
- `windows/src/Cue.Core/Logging/LogRedactor.cs`
- `windows/tests/Cue.Platform.Tests/Updates/SignerVerificationTests.cs`
- `windows/tests/Cue.Platform.Tests/Calendar/IcsCalendarProviderTests.cs`
- `windows/tests/Cue.Platform.Tests/Google/GoogleAuthTests.cs`
- `windows/tests/Cue.Platform.Tests/Google/FakeGoogle.cs` (update test JWT builder to emit valid `iss`/`aud`/`exp`)
- `windows/tests/Cue.Platform.Tests/Shell/LinkLauncherTests.cs`
- `windows/tests/Cue.Core.Tests/WindowsPromptDeliveryTests.cs`
- `windows/tests/Cue.Core.Tests/PersistenceAndSecurityTests.cs` (or new `LogRedactorTests.cs`)
- `plans/README.md` (status row update only)

**Out of scope**:
- `SignerPin.Current` (remains `null` until Azure Trusted Signing is provisioned).
- `windows/src/Cue.Core/Updates/ReleaseUpdater.cs` (already follows redirects manually over HTTPS allowlist).
- `macos/` and `windows/spikes/`.

## Git workflow

- Branch: `win/035-harden-update-verifier-ics-oidc-and-links` from `main`
- Commit style: `fix(win): harden update verifier, ICS fetch, OIDC token checks, links and redaction (plan 035)`
- Do NOT push or open a PR unless instructed.

## Steps

### Step 1: Harden `UpdatePackageVerifier`

In `windows/src/Cue.Platform.Windows/Updates/UpdatePackageVerifier.cs`:
1. Validate every zip entry's normalized `name` before skipping non-programs:
   - Reject entries starting with `/` or containing a `..` path segment, a drive letter (`:`), or control characters (throw `ReleaseUpdaterError.ExtractionFailed`).
2. Reject unverified non-PE executable/script/installer payloads inside the archive (`.ps1`, `.psm1`, `.psd1`, `.bat`, `.cmd`, `.vbs`, `.vbe`, `.js`, `.jse`, `.wsf`, `.wsh`, `.hta`, `.msi`, `.msp`, `.msix`, `.scr`, `.com`, `.pif`, `.cpl`, `.reg`, `.lnk`) — throw `ReleaseUpdaterError.InstallFailed` if any such entry is present.
3. Include `"Update.exe"` alongside `"Squirrel.exe"` and `"Cue*"` in `ours` (must match `pin.Matches(signature)`).
4. Restrict `DependencyPublishers` (`Microsoft Corporation`, `Community Toolkit (.NET Foundation)`) to files whose names match expected runtime/toolkit prefixes (e.g., `System.*`, `Microsoft.*`, `CommunityToolkit.*`, `clr*`, `coreclr.dll`, `hostfxr.dll`, `hostpolicy.dll`, `mscordaccore.dll`, `mscordbi.dll`, `mscorlib.dll`, `netstandard.dll`, `WindowsBase.dll`, `Presentation*`, `ReachFramework.dll`, `UIAutomation*`, `DirectWriteForwarder.dll`, `PenImc_cor3.dll`, `wpfgfx_cor3.dll`, `D3DCompiler_47_cor3.dll`, `vcruntime*`, `msvcp*`, `api-ms-win-*`, `ucrtbase.dll`, `concrt140.dll`, `dbgshim.dll`, `createdump.exe`, `clretwrc.dll`, `clrgc.dll`, `clrjit.dll`, `System.*.Native.dll` — verify against `Cue.App` `dotnet publish` / existing `SignerVerificationTests.cs` so no legitimate .NET 10 WPF self-contained runtime file is rejected!). If the exact runtime file list varies between x64/arm64, validate against `lib/app/` + known prefix/extension allowlist rather than accepting arbitrary Microsoft-signed binaries (e.g., `cmd.exe`, `powershell.exe`, `msbuild.exe`).

**Verify** (from `windows/`):
```powershell
dotnet build Cue.sln -c Release
dotnet test tests/Cue.Platform.Tests -c Release --no-build --filter "FullyQualifiedName~SignerVerificationTests"
```
→ Exit 0, `Failed: 0`.

### Step 2: Harden `IcsCalendarProvider` against HTTP downgrades, SSRF, and recurrence DoS

In `windows/src/Cue.Platform.Windows/Calendar/IcsCalendarProvider.cs`:
1. Add an internal IP-safety helper (`IsBlockedAddress(IPAddress ip)`) rejecting loopback (`127.0.0.0/8`, `::1`), unspecified (`0.0.0.0`, `::`), link-local (`169.254.0.0/16`, `fe80::/10`), RFC1918 private (`10/8`, `172.16/12`, `192.168/16`), CGNAT (`100.64/10`), and IPv6 ULA (`fc00::/7`) — unwrapping IPv4-mapped IPv6 addresses (`IsIPv4MappedToIPv6`) before checking.
2. In `IcsFeed.Parse`: also reject `uri.HostNameType` literal IP addresses that are blocked, and `localhost` / `*.localhost`.
3. When `handler is null`, construct `SocketsHttpHandler` with:
   - `AutomaticDecompression = DecompressionMethods.All`
   - `AllowAutoRedirect = false`
   - `ConnectCallback`: resolve DNS via `Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct)`, reject if any/all resolved addresses are blocked (fail closed on blocked IP), then connect a `Socket` to the first allowed IP and return `new NetworkStream(socket, ownsSocket: true)`.
4. Replace `_client.GetStringAsync(address, cancellationToken)` with a manual redirect loop (max 5 redirects):
   - Follow `301`/`302`/`303`/`307`/`308` ONLY when the resolved `Location` URI has scheme `https` (never `http` or other schemes) and passes `IcsFeed.Parse`.
   - Enforce `MaxBytes` on the response stream (do not rely solely on `MaxResponseContentBufferSize` with streaming reads).
5. Run `Ical.Net.Calendar.Load(text)` and `Meetings(cache.Calendar, now, _userEmail())` off-thread with a bounded timeout (e.g., 5 seconds via `Task.Run(...).WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)`) so a pathological `RRULE` cannot wedge `_gate` permanently. (Also dispose `_gate` in `Dispose()` only if safe or keep `_client.Dispose()` clean.)

**Verify** (from `windows/`):
```powershell
dotnet build Cue.sln -c Release
dotnet test tests/Cue.Platform.Tests -c Release --no-build --filter "FullyQualifiedName~IcsCalendarProviderTests"
```
→ Exit 0, `Failed: 0`.

### Step 3: Validate OIDC `iss`, `aud`, and `exp` in `GoogleAccountProvider.ReadIdentity`

In `windows/src/Cue.Platform.Windows/Google/GoogleAccountProvider.cs`:
1. Change `ReadIdentity(string? idToken)` to accept `string expectedClientId, DateTimeOffset now` (passing `_config.ClientId` and `_timeProvider.GetUtcNow()` / `DateTimeOffset.UtcNow`).
2. Validate per OIDC Core 3.1.3.7:
   - `iss` is `"https://accounts.google.com"` or `"accounts.google.com"`.
   - `aud` equals `expectedClientId` (exact ordinal match).
   - `exp` is a numeric Unix timestamp and `DateTimeOffset.FromUnixTimeSeconds(exp) > now - TimeSpan.FromMinutes(5)` (allowing 5 min clock skew).
   - Return `null` (and log a sanitized warning, never logging the token) if any check fails, and wrap Base64/`JsonException` parsing so malformed tokens return `null` instead of throwing.
3. Update `windows/tests/Cue.Platform.Tests/Google/FakeGoogle.cs` so test ID tokens include valid `iss`, `aud`, and future `exp`.

**Verify** (from `windows/`):
```powershell
dotnet build Cue.sln -c Release
dotnet test tests/Cue.Platform.Tests -c Release --no-build --filter "FullyQualifiedName~GoogleAuthTests"
```
→ Exit 0, `Failed: 0`.

### Step 4: Harden `LinkLauncher`, `WindowsPromptDelivery` sweep, and `LogRedactor`

1. In `windows/src/Cue.Platform.Windows/Shell/LinkLauncher.cs`:
   - For `uri.IsFile`: trim trailing `\` (`path = path.TrimEnd('\\')`), reject bare drive roots (`path.Length < 4`, e.g., `C:` or `C:\`), and reject ASCII control characters (`< 0x20`). Check `_exists(path)` on the normalized path before building `$"/select,\"{path}\""`.
   - Expand `BlockedExtensions` with: `".msix"`, `".msixbundle"`, `".appinstaller"`, `".iso"`, `".vhd"`, `".vhdx"`, `".com"`, `".pif"`, `".jse"`, `".vbe"`, `".wsf"`, `".wsh"`, `".reg"`, `".cpl"`, `".chm"`, `".dll"`, `".jar"`.
2. In `windows/src/Cue.Core/Agents/WindowsPromptDelivery.cs`:
   - In `DeleteLeftOverPromptFiles(string tempDir)`: wrap each `File.GetLastWriteTimeUtc`/`File.Delete` *inside* the `foreach` loop in `try/catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)`, while keeping an outer `try/catch` around `Directory.EnumerateFiles` (and return `bool` so `SweptDirectories` only records the directory as swept when enumeration succeeded).
3. In `windows/src/Cue.Core/Logging/LogRedactor.cs`:
   - Update `Token()` regex so:
     - `Bearer ` matches case-insensitively (`(?i:Bearer)\s+[A-Za-z0-9._~+/\-]{16,}=*` or `(?<=(?i:Bearer)\s+)` — keep C# regex syntax valid under `[GeneratedRegex]`!).
     - Google OAuth authorization codes match both `4/0...` and URL-encoded `4%2F0...` (case-insensitive `%2[fF]`).
     - Anthropic and OpenAI API key shapes (`sk-ant-[A-Za-z0-9_\-]{16,}`, `sk-(?:proj-)?[A-Za-z0-9_\-]{20,}`) are also redacted to `[token]`.

**Verify** (from `windows/`):
```powershell
dotnet build Cue.sln -c Release --no-incremental
dotnet test Cue.sln -c Release --no-build --filter "Category!=Device"
dotnet format Cue.sln --verify-no-changes
```
→ 0 warnings, 0 errors, `Failed: 0`, `dotnet format` exits 0.

## Test plan

- `SignerVerificationTests.cs`: zip-slip entry (`../evil.dll`), script payload (`lib/app/run.ps1`), `Update.exe` signed by non-pinned publisher, and unexpected Microsoft-signed executable (`powershell.exe`) all rejected.
- `IcsCalendarProviderTests.cs`: `https://` → `http://` redirect rejected; `https://localhost/...` and `https://127.0.0.1/...` and private IP `10.0.0.1` rejected; valid `https://` → `https://` redirect (up to 5 hops) succeeds; >5 redirects fails closed.
- `GoogleAuthTests.cs`: ID token with wrong `iss`, wrong `aud`, or expired `exp` is rejected; valid `iss`/`aud`/`exp` succeeds.
- `LinkLauncherTests.cs`: `file:///C:/Users/foo/` (existing dir) produces `/select,"C:\Users\foo"` without trailing backslash; `file:///C:/` refused; `.msix`, `.iso`, `.wsf`, `.reg` HTTP URLs return `CopyOnly`.
- `WindowsPromptDeliveryTests.cs`: one locked stale `sys-*.txt` file does not prevent a second stale `sys-*.txt` file in the same folder from being deleted.
- `LogRedactor` tests: lowercase `bearer <token>`, URL-encoded `code=4%2F0...`, and `sk-ant-...` / `sk-proj-...` (synthetic fake test strings only, never real credentials) are redacted to `[token]`.

## Done criteria

- [ ] `dotnet build Cue.sln -c Release --no-incremental` (from `windows/`) exits 0 with 0 warnings
- [ ] `dotnet test Cue.sln -c Release --no-build --filter "Category!=Device"` exits 0 with `Failed: 0`, including all new security tests
- [ ] `dotnet format Cue.sln --verify-no-changes` exits 0
- [ ] No files outside the in-scope list are modified (`git status`)
- [ ] `plans/README.md` status row updated

## STOP conditions

Stop and report back (do not improvise) if:
- `dotnet publish src/Cue.App/Cue.App.csproj -c Release -r win-x64 --self-contained true` emits a legitimate Microsoft-signed or CommunityToolkit-signed binary whose filename would be rejected by Step 1's allowlist — inspect the actual published DLL/EXE list and report any unexpected filename.
- `IcsCalendarProviderTests` uses a `localhost`/`127.0.0.1` fake HTTP test server that triggers `IcsFeed.Parse`'s private-IP check — note that `IcsCalendarProvider` tests pass a custom `HttpMessageHandler` (`FakeHttpHandler`), so test URLs should use a public-style example host like `https://calendar.example.test/cal.ics`; if a test relies on real loopback, report before weakening production checks.
- Any cited code block in "Current state" does not match the live file.

## Maintenance notes

- When Azure Trusted Signing is provisioned and `windows-release.yml` runs `ReleasePackageSatisfiesTheCompiledPin`, Step 1's dependency filename rules will automatically validate every shipped DLL/EXE in both `win-x64` and `win-arm64` packages.
- Never put real credentials or tokens in test fixtures; use clearly synthetic shapes (as `LogRedactor.cs:23` does with `GOCSP[X]-`).
