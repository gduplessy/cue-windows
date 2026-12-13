# Releasing Cue for Windows

Windows releases use `win-v*` tags and `.github/workflows/windows-release.yml`. The macOS process
(`macos/docs/RELEASING.md`, `release.yml`, `v*` tags) is unrelated; do not push `v*` tags to this fork.

## Status

**Code signing is BLOCKED**: Azure Trusted Signing is not provisioned and `SignerPin.Current` is null. Until both
are done:

- only unsigned builds can be packed (workflow artifacts, or a draft for a prerelease tag);
- Cue checks for updates but will not install one; Settings sends the user to the release page.

The Windows preview series uses unsigned prereleases. Preview 3 (`win-v0.1.0-preview.3`) adds [Visual Intelligence](QA/VISUAL_INTELLIGENCE.md) for x64. Check both full packages for the vision worker, model installer, project metadata and lockfile. The optional runtime and model weights are provisioned separately on the user's PC.

## Names

| Thing | Value |
|---|---|
| Velopack package id | `CueWindows` (installs to `%LOCALAPPDATA%\CueWindows`; **never** `Cue`, which holds logs and models) |
| Channels | `win-x64`, `win-arm64` |
| Update package | `CueWindows-<ver>-<rid>-full.nupkg` |
| Installer | `Cue-<ver>-<rid>-Setup.exe` |
| Also published | `releases.<rid>.json`, `RELEASES-<rid>`, `SHA256SUMS.txt` |

No delta packages: Cue verifies the signer of every program file in a package before applying it, so it downloads
full packages only (about 80 MB).

## One-time setup (owner)

1. Create the Azure Trusted Signing account, identity validation and certificate profile.
2. Create an Entra app registration with a federated credential for this repository, and give it the
   "Trusted Signing Certificate Profile Signer" role. A federated credential matches one subject (a tag pattern or
   an environment), so check it covers `win-v*` tag runs.
3. In the repository's Actions settings add:
   - secrets `AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID`
   - variables `AZURE_TRUSTED_SIGNING_ENDPOINT`, `AZURE_TRUSTED_SIGNING_ACCOUNT`, `AZURE_TRUSTED_SIGNING_PROFILE`
4. Restrict who can push `win-v*` tags (a tag ruleset): whoever can push one can publish an update.

Never put any of these values in a file.

## Google sign-in client (owner)

**BLOCKED: no OAuth client exists yet.** Sign-in, consent and calendar reads have only run against fakes. Without a
client the app shows "not set up" and offers a calendar address instead.

1. In Google Cloud, create a project and enable the **Google Calendar API**.
2. Configure the OAuth consent screen (external), with these scopes and nothing else:
   - `openid`, `email`, `profile`
   - `https://www.googleapis.com/auth/calendar.events.readonly`
   - `https://www.googleapis.com/auth/calendar.calendarlist.readonly` (only requested when the user picks
     "Choose calendars")
3. Set the publishing status to **In production**. In "Testing", refresh tokens expire after 7 days.
4. Create an OAuth client of type **Desktop app**.
5. For development, write `%APPDATA%\Cue\oauth.json` (never commit it):

   ```json
   { "clientId": "<client id>", "clientSecret": "<client secret>" }
   ```

6. For releases, add the Actions variable `GOOGLE_OAUTH_CLIENT_ID` and secret `GOOGLE_OAUTH_CLIENT_SECRET`. The
   workflow writes them into the packaged `appsettings.oauth.json`.
7. Apply for verification: homepage, privacy policy URL, a justification for each calendar scope and a demo video.
   Until it is granted, users see an "unverified app" warning and the project is capped at 100 users. The privacy
   policy must say that calendar data is read on the user's PC, sent only to the CLI agent the user chose, and
   never stored on a server by Cue.

Then verify with a real account:

- [ ] Sign in; the consent screen lists only the scopes above; Settings shows the account.
- [ ] A test event two minutes ahead with a guest: starting a call names it after the event.
- [ ] "Choose calendars" lists calendars and the ticks survive a restart.
- [ ] Sign out; `myaccount.google.com/permissions` no longer lists Cue, and `%LOCALAPPDATA%\Cue\auth` holds no
      token files.
- [ ] Revoke access at Google while signed in: the next call shows "Reconnect Google" and still works.

## Pin the signer (once, before the first signed release)

1. Run the workflow by hand (`version` = `0.0.1`, `unsigned` off). It signs, uploads the artifacts, then fails at
   "Verify signed packages against the compiled signer pin". That failure is expected.
2. Install or unzip the artifact and read the signer:

   ```powershell
   $s = (Get-AuthenticodeSignature .\Cue.App.exe).SignerCertificate
   $s.Subject
   $chain = [System.Security.Cryptography.X509Certificates.X509Chain]::new(); $null = $chain.Build($s)
   $chain.ChainElements.Certificate | ForEach-Object { '{0}  {1}' -f $_.GetCertHashString('SHA256'), $_.Subject }
   $s.Extensions.EnhancedKeyUsages.Value
   ```

3. Set `SignerPin.Current` (`windows/src/Cue.Platform.Windows/Updates/SignerPin.cs`):
   - `Subject`: exactly as printed;
   - `ChainSha256Thumbprints`: an issuing CA or root above the leaf. Trusted Signing leaf certificates last days,
     so never pin the leaf;
   - `RequiredEku`: the `1.3.6.1.4.1.311.97.…` identity EKU, which is stable for your validated identity. Pin it:
     a shared Microsoft CA alone does not identify you.
4. Commit and run again. The verification step must pass.

## Release

1. CI green on the commit to release.
2. `git tag win-v1.2.3; git push origin win-v1.2.3`
3. The workflow publishes x64 and arm64, signs, packs, checks the pin and creates the release. A version with a
   suffix (`win-v1.2.3-test`) or an unsigned build is created as a **draft**; a signed plain version is published
   and installed copies will offer it.

Version numbers come from the tag (`-p:Version`). Cue ignores drafts and prereleases, so a `-test` tag never
reaches users. It asks GitHub for the *latest* release, so keep non-Windows releases out of this repository.

## What an installed copy verifies before applying an update

1. Every URL and redirect is HTTPS on a GitHub download host.
2. The package's SHA-256 matches `SHA256SUMS.txt`.
3. Every `.exe`, `.dll` and other program file has a valid signature: the pinned publisher, or Microsoft / the .NET
   Foundation for their own dependency files (plus the publishers of `Newtonsoft.Json.dll` and `NodaTime.dll`, each
   for that file only). Cue's files and Velopack's updater must be the pinned publisher.
4. The signed `Cue.App.dll` carries the release's version (no replaying an old signed build).

Not covered by signatures: non-program files such as `Cue.App.runtimeconfig.json` and `deps.json`, which only the
checksum protects. Someone who can publish releases in this repository controls both.

The first install is protected only by Setup.exe's own signature.

## Certificate rotation

If the subject, identity EKU or pinned CA will change, first ship a release signed by the **old** identity whose
`SignerPin.cs` accepts the new values, then switch. Otherwise installed copies can only be updated by hand. A new
certificate also resets SmartScreen reputation.

## Local pack (unsigned, for testing)

From `windows/`:

```powershell
dotnet tool restore
dotnet publish src/Cue.App/Cue.App.csproj -c Release -r win-x64 --self-contained true -p:Version=0.0.1 -o release/publish
dotnet vpk pack --packId CueWindowsQa --packTitle "Cue QA" --packVersion 0.0.1 --packDir release/publish --mainExe Cue.App.exe --icon brand/icons/cue.ico --channel win-x64 --runtime win-x64 --delta None --noPortable --outputDir release/qa
```

The `Qa` id keeps a test install apart from a real one. Then:

- install: `release\qa\CueWindowsQa-win-x64-Setup.exe`
- update or roll back: `& "$env:LOCALAPPDATA\CueWindowsQa\Update.exe" apply --package <full path to a .nupkg>`
- uninstall: Windows Settings > Apps

## Operator checks (open)

- [ ] Two test tags produce draft releases with all artifacts.
- [ ] Signed `win-v0.0.1` installs from Setup.exe without a SmartScreen "unknown publisher" warning.
- [ ] In-app update `win-v0.0.1` -> `win-v0.0.2` (check, download, verify, relaunch). Needs two published,
      non-prerelease releases, so use throwaway version numbers below the first real one and delete them after.
- [ ] Rollback to `win-v0.0.1` with `Update.exe apply --package`.
- [ ] arm64 install on an arm64 machine (never run).
