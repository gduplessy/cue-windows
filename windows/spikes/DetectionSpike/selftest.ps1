# Plan 006 self-test driver: runs the scenarios that need no meeting app or account.
# Usage (from repo root):  pwsh windows/spikes/DetectionSpike/selftest.ps1 -Out <dir>
# Starts the recorder, then drives: a tone from a test process, a short mic capture from a test
# process, and Chrome/Edge playback + synthetic web call pages in ISOLATED throwaway profiles
# (separate --user-data-dir; the user's own browser profiles are never touched).
# Writes <dir>\timeline.csv (recorder) and <dir>\markers.csv (ground-truth event times).
param([Parameter(Mandatory)][string]$Out)
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
New-Item -ItemType Directory -Force $Out | Out-Null
$markers = Join-Path $Out 'markers.csv'
'utc,event' | Set-Content $markers
function Mark($e) { "{0},{1}" -f [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ss.fffZ'), $e | Add-Content $markers; Write-Host "MARK $e" }

& dotnet build $here -c Debug --nologo -v q | Out-Null
$exe = Join-Path $here 'bin\Debug\net10.0-windows\DetectionSpike.exe'
$rec = Start-Process $exe -ArgumentList @('--out', $Out, '--duration', '170', '--redact-titles', '--quiet') -PassThru -WindowStyle Hidden
Start-Sleep 4

Mark 'tone:start'; & $exe --play-tone 8 | Out-Null; Mark 'tone:end'
Start-Sleep 4
Mark 'capture:start'; & $exe --capture 8 | Out-Null; Mark 'capture:end'
Start-Sleep 4

function Run-Browser($name, $path) {
  $profile = Join-Path $Out "$name-profile"
  $common = @("--user-data-dir=$profile", '--no-first-run', '--no-default-browser-check',
              '--autoplay-policy=no-user-gesture-required', '--use-fake-ui-for-media-stream')
  $play = ([Uri](Join-Path $here 'assets\playback.html')).AbsoluteUri + '?s=12'
  Mark "${name}-playback:start"
  Start-Process $path -ArgumentList ($common + @('--new-window', $play)) | Out-Null
  Start-Sleep 12; Mark "${name}-playback:end(page pauses)"
  Start-Sleep 6
  $call = ([Uri](Join-Path $here 'assets\fakecall.html')).AbsoluteUri + '?s=15'
  Mark "${name}-fakecall:start"
  Start-Process $path -ArgumentList ($common + @('--new-window', $call)) | Out-Null
  Start-Sleep 15; Mark "${name}-fakecall:end(hang-up, tab open)"
  Start-Sleep 8
  Mark "${name}:close"
  Get-CimInstance Win32_Process | Where-Object { $_.CommandLine -like "*$profile*" } |
    ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
  Start-Sleep 5
}

Run-Browser 'chrome' "$env:ProgramFiles\Google\Chrome\Application\chrome.exe"
Run-Browser 'edge' "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe"
Mark 'done'
$rec.WaitForExit()
Write-Host "timeline: $(Join-Path $Out 'timeline.csv')"
