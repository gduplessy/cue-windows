# Plan 033: Protect memory and settings files from transient Windows/OneDrive read locks

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat 116186a..HEAD -- windows/src/Cue.Core/Memory/MarkdownMemoryStore.Persistence.cs windows/src/Cue.Core/Memory/MarkdownMemoryStore.cs windows/src/Cue.Core/Models/SettingsStorage.cs windows/src/Cue.Core/Models/SettingsStore.cs`
> If any in-scope file changed since this plan was written, compare the
> "Current state" excerpts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P1
- **Effort**: S
- **Risk**: LOW
- **Depends on**: plans/030-fix-intermittent-tests.md
- **Category**: bug
- **Planned at**: commit `116186a`, 2026-12-10

## Why this matters

`MarkdownMemoryStore.WriteBytesAtomic` already retries 8 times (~1.4 s) to survive OneDrive and antivirus sharing locks, but the read side (`ReadRawFile`, `LoadMetadata`) reads once with default `FileShare.Read` and silently converts `IOException`/`UnauthorizedAccessException` into `null` — indistinguishable from "file does not exist". When `ApplyPatch` hits a brief read lock on an existing `MEMORY.md` or entity file, it assumes the file doesn't exist, creates a fresh blank stub, and `WriteBytesAtomic` (which *does* retry) overwrites the user's real note — permanently wiping prior facts and verbatim `## Your Notes` and making 1-click Undo delete the file. Similarly, `FileSettingsStorage` lacks sharing-violation retries and `SettingsStore`'s constructor does not catch read/backup I/O exceptions, and `ListMarkdownRelativePaths` disagrees with `ComputeEntityIndexSignature` on case sensitivity (`.MD`) and hidden files on NTFS.

## Current state

- `windows/src/Cue.Core/Memory/MarkdownMemoryStore.Persistence.cs:27-51, 109-158`:
  ```csharp
  private string? ReadRawFile(string relativePath)
  {
      ...
      if (!File.Exists(path)) { return null; }
      try
      {
          return StrictUtf8.GetString(File.ReadAllBytes(path));
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
      {
          return null;
      }
  }
  ```
  - `LoadMetadata()` (lines 109–133) does the same (`File.ReadAllBytes(path)` with no retry, returning `null` on `IOException`/`UnauthorizedAccessException`).
  - `ListMarkdownRelativePaths` (lines 141–158) uses `Directory.GetFileSystemEntries` (includes directories and `FileAttributes.Hidden`) with case-sensitive `EndsWith(".md", StringComparison.Ordinal)`, while `ComputeEntityIndexSignature` (lines 160–189) uses `DirectoryInfo.GetFiles()`, skips `FileAttributes.Hidden`, and compares `.md` with `StringComparison.OrdinalIgnoreCase`.
- `windows/src/Cue.Core/Memory/MarkdownMemoryStore.cs:1004-1005, 1045-1048, 1187-1196, 1372-1375` — `ApplyPatch` (and `CompactDeterministic` / `UndoLastUpdate`) call `ReadRawFile` and `LoadMetadata` before writing back.
- `windows/src/Cue.Core/Models/SettingsStorage.cs:51, 66-87`:
  ```csharp
  public byte[]? Read() => File.Exists(SettingsPath) ? File.ReadAllBytes(SettingsPath) : null;
  ...
  private void WriteAtomically(string path, byte[] data)
  {
      ...
      File.Move(tempPath, path, overwrite: true);
  }
  finally
  {
      if (File.Exists(tempPath)) { File.Delete(tempPath); }
  }
  ```
- `windows/src/Cue.Core/Models/SettingsStore.cs:44, 62` — constructor calls `storage.Read()` and `storage.WriteCorruptedBackup(data)` with no `IOException`/`UnauthorizedAccessException` guard.

## Commands you will need

Run from `windows/`:

| Purpose | Command | Expected on success |
|---|---|---|
| Build | `dotnet build Cue.sln -c Release` | exit 0, 0 warnings, 0 errors |
| Memory & settings tests | `dotnet test tests/Cue.Core.Tests -c Release --no-build --filter "FullyQualifiedName~MemoryStoreTests\|FullyQualifiedName~MemorySyncContentionTests\|FullyQualifiedName~VocabularyAndSettingsTests"` | all pass, `Failed: 0` |
| Full CI test suite | `dotnet test Cue.sln -c Release --no-build --filter "Category!=Device"` | all pass, `Failed: 0` |
| Format check | `dotnet format Cue.sln --verify-no-changes` | exit 0 |

## Scope

**In scope**:
- `windows/src/Cue.Core/Memory/MarkdownMemoryStore.Persistence.cs`
- `windows/src/Cue.Core/Memory/MarkdownMemoryStore.cs`
- `windows/src/Cue.Core/Models/SettingsStorage.cs`
- `windows/src/Cue.Core/Models/SettingsStore.cs`
- `windows/tests/Cue.Core.Tests/MemorySyncContentionTests.cs`
- `windows/tests/Cue.Core.Tests/MemoryStoreTests.cs`
- `windows/tests/Cue.Core.Tests/VocabularyAndSettingsTests.cs`
- `plans/README.md` (status row update only)

**Out of scope**:
- `MemoryPathGuardTests` / `MarkdownMemoryStore.PathSecurity.cs` (path traversal rules are unchanged).
- `SettingsViewModel.cs` debouncing (plan 038).
- `macos/` and `windows/spikes/`.

## Git workflow

- Branch: `win/033-onedrive-memory-read-and-settings-io` from `main`
- Commit style: `fix(win-core): retry memory/settings reads on sharing locks and fail closed on mutation (plan 033)`
- Do NOT push or open a PR unless instructed.

## Steps

### Step 1: Add retry-aware reads and fail-closed mutation reads in `MarkdownMemoryStore`

1. In `windows/src/Cue.Core/Memory/MarkdownMemoryStore.Persistence.cs`:
   - Add `internal static byte[]? ReadBytesWithRetry(string path, bool throwOnLockFailure)`:
     - If `!File.Exists(path)` return `null`.
     - Retry up to `WriteAttempts` (8) with the same exponential backoff as `WriteBytesAtomic` (`FirstRetryDelayMilliseconds << (attempt - 1)` capped at `MaxRetryDelayMilliseconds`).
     - Open with `new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)` and read to a `byte[]` (if `FileNotFoundException` occurs because the file vanished, return `null`).
     - On `IOException` or `UnauthorizedAccessException` after all retries: throw if `throwOnLockFailure` is `true`, otherwise return `null`.
   - Keep `ReadRawFile(string relativePath)` for read-only hydration/search paths (using `ReadBytesWithRetry(path, throwOnLockFailure: false)` so brief locks succeed and corrupt UTF-8 still returns `null`).
   - Add `ReadRawFileForMutation(string relativePath)` using `ReadBytesWithRetry(path, throwOnLockFailure: true)` (still returning `null` if the file genuinely does not exist or has invalid UTF-8, while throwing `IOException`/`UnauthorizedAccessException` if an existing file remains locked after all retries).
   - Update `LoadMetadata(bool throwOnLockFailure = false)` to use `ReadBytesWithRetry(path, throwOnLockFailure)`.
2. In `windows/src/Cue.Core/Memory/MarkdownMemoryStore.cs`:
   - Inspect all call sites of `ReadRawFile` and `LoadMetadata` inside mutating methods (`ApplyPatch`, `UndoLastUpdate`, `CompactDeterministic`). Switch them to `ReadRawFileForMutation` / `LoadMetadata(throwOnLockFailure: true)` so an unreadable locked existing file aborts the mutation safely instead of overwriting the file with a blank stub or resetting vault counters.
   - Verify `ApplyPatch`'s caller (`CallOrchestrator.Memory.cs`) already catches exceptions from `ApplyPatch` and surfaces/logs them without crashing (read-only check; do not edit `CallOrchestrator.Memory.cs` unless a STOP condition triggers).
3. In `windows/src/Cue.Core/Memory/MarkdownMemoryStore.Persistence.cs` (`ListMarkdownRelativePaths`, lines 141–158):
   - Use `new DirectoryInfo(dirPath).GetFiles()` (skipping `FileAttributes.Hidden` and dotfiles starting with `.`), matching `.md` with `StringComparison.OrdinalIgnoreCase`, ordered by `StringComparer.Ordinal` — bringing it into exact agreement with `ComputeEntityIndexSignature`.

**Verify** (from `windows/`):
```powershell
dotnet build Cue.sln -c Release
dotnet test tests/Cue.Core.Tests -c Release --no-build --filter "FullyQualifiedName~MemoryStoreTests|FullyQualifiedName~MemorySyncContentionTests"
```
→ Exit 0, `Failed: 0`.

### Step 2: Harden `FileSettingsStorage` and `SettingsStore` startup I/O

1. In `windows/src/Cue.Core/Models/SettingsStorage.cs`:
   - In `Read()`: if `!File.Exists(SettingsPath)` return `null`; otherwise read via `FileStream(..., FileShare.ReadWrite | FileShare.Delete)` with bounded retry on `IOException`/`UnauthorizedAccessException` (e.g., 6 attempts, 20–200 ms backoff).
   - In `WriteAtomically(string path, byte[] data)`: retry `File.Replace` (when target exists) / `File.Move(..., overwrite: true)` on transient `IOException`/`UnauthorizedAccessException` (same pattern as `MarkdownMemoryStore.WriteBytesAtomic`), and wrap `File.Delete(tempPath)` in `finally` with `catch (IOException) {}` / `catch (UnauthorizedAccessException) {}` so cleanup never masks the original write exception.
2. In `windows/src/Cue.Core/Models/SettingsStore.cs`:
   - In the constructor (lines 44–67): wrap `storage.Read()` in `try/catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)` — log a warning via `_log?.LogWarning(...)` and fall back to `AppSettings.Default` without crashing startup (and do NOT overwrite the unreadable settings file on disk!).
   - Inside `catch (JsonException error)` (line 62): wrap `storage.WriteCorruptedBackup(data)` in `try/catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)` so a backup-write error logs a warning and still completes recovery to defaults.

**Verify** (from `windows/`):
```powershell
dotnet build Cue.sln -c Release --no-incremental
dotnet test Cue.sln -c Release --no-build --filter "Category!=Device"
dotnet format Cue.sln --verify-no-changes
```
→ 0 warnings, 0 errors, `Failed: 0`, `dotnet format` exits 0.

## Test plan

- In `windows/tests/Cue.Core.Tests/MemorySyncContentionTests.cs`:
  - Test that `ApplyPatch` holding an exclusive lock (`FileShare.None`) on an existing entity note for 300 ms succeeds after retrying and preserves existing `## Your Notes` and prior facts.
  - Test that `ApplyPatch` when an existing entity note stays exclusively locked (`FileShare.None`) past the retry budget throws `IOException` and leaves the original file completely intact (not wiped to a stub).
- In `windows/tests/Cue.Core.Tests/MemoryStoreTests.cs`:
  - Test that an entity file with uppercase `.MD` extension is discovered by `ListMarkdownRelativePaths` / stats, while a hidden `.md` file or directory named `fake.md` is ignored.
- In `windows/tests/Cue.Core.Tests/VocabularyAndSettingsTests.cs`:
  - Test `SettingsStore` constructor with a throwing `ISettingsStorage.Read()` falls back to `AppSettings.Default` without throwing or calling `Write()`.
  - Test `SettingsStore` constructor when `WriteCorruptedBackup` throws `IOException` still recovers to defaults (`DidRecoverFromCorruption == true`).
  - Test `FileSettingsStorage.Write` + `Read` survive a brief contending `FileShare.Read` reader on `settings.json`.

## Done criteria

- [ ] `dotnet build Cue.sln -c Release --no-incremental` (from `windows/`) exits 0 with 0 warnings
- [ ] `dotnet test Cue.sln -c Release --no-build --filter "Category!=Device"` exits 0 with `Failed: 0`, including all new tests
- [ ] `dotnet format Cue.sln --verify-no-changes` exits 0
- [ ] No files outside the in-scope list are modified (`git status`)
- [ ] `plans/README.md` status row updated

## STOP conditions

Stop and report back (do not improvise) if:
- Any caller of `ApplyPatch`, `UndoLastUpdate`, or `CompactDeterministic` in `CallOrchestrator.Memory.cs` does not catch `IOException` and would crash the app — report the exact call site so scope can include it.
- Any ported Swift test in `MemoryStoreTests` expects unreadable/locked files during `ApplyPatch` to silently overwrite with a stub.
- The code at the cited lines in `MarkdownMemoryStore.Persistence.cs`, `SettingsStorage.cs`, or `SettingsStore.cs` does not match the excerpts.

## Maintenance notes

- Keep `ReadRawFile` (best-effort for read-only hydration) separate from `ReadRawFileForMutation` (fail-closed for writes) so read-only call start stays resilient while mutations can never destroy user notes.
- If `FileSettingsStorage` write retry timings are changed later, coordinate with plan 038's debounced Settings writes so UI-thread saves remain rare.
