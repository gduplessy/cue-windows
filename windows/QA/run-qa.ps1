<#
.SYNOPSIS
    Helper script for Cue for Windows v1.0 operator QA (see windows/QA/V1_CHECKLIST.md).

.DESCRIPTION
    Provides repeatable sub-actions for local hardware QA without touching the operator's
    real %APPDATA%\Cue, %LOCALAPPDATA%\Cue, or Documents\Cue Calls folders:
      - Help           : Print usage and exit 0.
      - DeviceTests    : Run `dotnet test Cue.sln -c Release --filter "Category=Device"` from windows/.
      - LaunchIsolated : Build and launch Cue.App with `--data-root <TEMP>\cue-qa-<timestamp>`.
      - SummarizeLogs  : Summarize AEC, call-detector/auto-end, stealth, and WARN/ERROR counts
                         from cue.log without printing raw transcripts or tokens.
      - Soak           : Run `windows/QA/soak.ps1 -RealCli -HandleTypes -Minutes <N>`.

.EXAMPLE
    pwsh -NoProfile -File windows/QA/run-qa.ps1 -Action Help

.EXAMPLE
    pwsh -NoProfile -File windows/QA/run-qa.ps1 -Action LaunchIsolated

.EXAMPLE
    pwsh -NoProfile -File windows/QA/run-qa.ps1 -Action SummarizeLogs -LogDir "$env:TEMP\cue-qa-20261211-120000\Local\Cue\Logs"
#>
[CmdletBinding()]
param(
    [ValidateSet('Help', 'DeviceTests', 'LaunchIsolated', 'SummarizeLogs', 'Soak')]
    [string]$Action = 'Help',

    [string]$DataRoot,

    [string]$LogDir,

    [ValidateRange(1, 1440)]
    [int]$Minutes = 120,

    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',

    [switch]$NoBuild,

    [switch]$StubSoak
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$qaDir = $PSScriptRoot
$windowsDir = Split-Path $qaDir -Parent

function Show-Usage {
    @'
Cue for Windows — Operator QA Helper (windows/QA/run-qa.ps1)
Checklist: windows/QA/V1_CHECKLIST.md

Usage:
  pwsh -NoProfile -File windows/QA/run-qa.ps1 -Action <Action> [options]

Actions:
  Help             Show this help text and exit 0.
  DeviceTests      Run `dotnet test Cue.sln -c Release --filter "Category=Device"` from windows/
                   and print a pass/fail/skip summary.
  LaunchIsolated   Build and launch Cue.App with an isolated `--data-root` under %TEMP%
                   (verified CLI switch in windows/src/Cue.App/App.xaml.cs).
                   Note: quit any running Cue tray instance first (SingleInstance mutex).
  SummarizeLogs    Summarize `[aec]` (min/median/max ERLE & delay ms, total resyncs),
                   `[call-detector]` / `[auto-end]` transitions, `[stealth]` readbacks,
                   and WARN/ERROR counts from `cue.log`. Never prints raw transcripts or tokens.
  Soak             Invoke `windows/QA/soak.ps1 -RealCli -HandleTypes -Minutes <N>` (default 120).

Options:
  -DataRoot <path>       Custom isolated data root for LaunchIsolated
                         (default: %TEMP%\cue-qa-<yyyyMMdd-HHmmss>).
  -LogDir <path>         Log folder, isolated data root, or specific .log file for SummarizeLogs
                         (default: most recent cue.log across %LOCALAPPDATA%\Cue\Logs and %TEMP%\cue-qa-*).
  -Minutes <int>         Duration for Soak (default: 120; use 180 for the 3-hour soak).
  -Configuration <cfg>   Build/test configuration: Release (default) or Debug.
  -NoBuild               Skip `dotnet build` in LaunchIsolated if Cue.App.exe is already built.
  -StubSoak              Omit `-RealCli` in Soak for a free stub-agent dry run.
'@
}

function Get-Median {
    param([double[]]$Values)

    if (-not $Values -or $Values.Count -eq 0) {
        return $null
    }
    $sorted = @($Values | Sort-Object)
    $count = $sorted.Count
    $mid = [int][math]::Floor($count / 2)
    if (($count % 2) -eq 1) {
        return [double]$sorted[$mid]
    }
    return ([double]$sorted[$mid - 1] + [double]$sorted[$mid]) / 2.0
}

function Format-MetricStats {
    param(
        [double[]]$Values,
        [string]$Unit
    )

    if (-not $Values -or $Values.Count -eq 0) {
        return 'n=0'
    }
    $measure = $Values | Measure-Object -Minimum -Maximum
    $median = Get-Median -Values $Values
    return ('n={0} min={1:F1}{4} median={2:F1}{4} max={3:F1}{4}' -f $Values.Count, $measure.Minimum, $median, $measure.Maximum, $Unit)
}

function Invoke-DeviceTests {
    Write-Host "Running Category=Device tests ($Configuration) in $windowsDir ..."
    $outputLines = [System.Collections.Generic.List[string]]::new()
    Push-Location $windowsDir
    try {
        & dotnet test Cue.sln -c $Configuration --filter 'Category=Device' 2>&1 | ForEach-Object {
            $line = $_.ToString()
            $outputLines.Add($line)
            Write-Host $line
        }
        $exitCode = $LASTEXITCODE
    }
    finally {
        Pop-Location
    }

    $passed = 0
    $failed = 0
    $skipped = 0
    $total = 0
    $matchedProjects = 0
    foreach ($line in $outputLines) {
        if ($line -match '(?:Passed|Failed)!\s+-\s+Failed:\s*(\d+),\s*Passed:\s*(\d+),\s*Skipped:\s*(\d+),\s*Total:\s*(\d+)') {
            $failed += [int]$Matches[1]
            $passed += [int]$Matches[2]
            $skipped += [int]$Matches[3]
            $total += [int]$Matches[4]
            $matchedProjects++
        }
    }

    Write-Host ''
    Write-Host '=== DeviceTests Summary ==='
    if ($matchedProjects -gt 0) {
        Write-Host ("Projects: {0} | Passed: {1} | Failed: {2} | Skipped: {3} | Total: {4}" -f $matchedProjects, $passed, $failed, $skipped, $total)
    }
    else {
        Write-Host 'No xUnit/VSTest summary lines parsed (check output above).'
    }
    Write-Host ("ExitCode: {0}" -f $exitCode)
    return $exitCode
}

function Invoke-LaunchIsolated {
    $root = if ([string]::IsNullOrWhiteSpace($DataRoot)) {
        Join-Path $env:TEMP ('cue-qa-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
    }
    else {
        [System.IO.Path]::GetFullPath($DataRoot)
    }

    $null = [System.IO.Directory]::CreateDirectory($root)
    $appProj = Join-Path $windowsDir 'src\Cue.App\Cue.App.csproj'

    if (-not $NoBuild) {
        Write-Host "Building Cue.App ($Configuration)..."
        Push-Location $windowsDir
        try {
            & dotnet build $appProj -c $Configuration
            if ($LASTEXITCODE -ne 0) {
                throw "Cue.App build failed with exit code $LASTEXITCODE."
            }
        }
        finally {
            Pop-Location
        }
    }

    $binRoot = Join-Path $windowsDir "src\Cue.App\bin\$Configuration"
    $exe = Get-ChildItem -Path $binRoot -Filter 'Cue.App.exe' -Recurse -File -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTimeUtc -Descending |
        Select-Object -First 1

    if ($null -eq $exe) {
        throw "Cue.App.exe not found under '$binRoot'. Run without -NoBuild first."
    }

    $roamingDir = Join-Path $root 'Roaming\Cue'
    $localDir = Join-Path $root 'Local\Cue'
    $logsDir = Join-Path $localDir 'Logs'
    $docsDir = Join-Path $root 'Documents'

    Write-Host "Launching $($exe.FullName) --data-root `"$root`" ..."
    $proc = Start-Process -FilePath $exe.FullName -ArgumentList @('--data-root', $root) -PassThru

    Write-Host ''
    Write-Host '=== Isolated Cue QA Session ==='
    Write-Host "PID            : $($proc.Id)"
    Write-Host "Data root      : $root"
    Write-Host "Settings dir   : $roamingDir"
    Write-Host "Local data dir : $localDir"
    Write-Host "Log folder     : $logsDir"
    Write-Host "Exports root   : $docsDir"
    Write-Host 'Note           : If another Cue instance is already running, SingleInstance will focus it and this copy will exit.'
    Write-Host 'After QA, run  :'
    Write-Host "  pwsh -NoProfile -File windows/QA/run-qa.ps1 -Action SummarizeLogs -LogDir `"$logsDir`""
    return 0
}

function Resolve-LogFile {
    param([string]$RequestedPath)

    if (-not [string]::IsNullOrWhiteSpace($RequestedPath)) {
        if (Test-Path -LiteralPath $RequestedPath -PathType Leaf) {
            return (Get-Item -LiteralPath $RequestedPath).FullName
        }
        if (Test-Path -LiteralPath $RequestedPath -PathType Container) {
            $direct = Join-Path $RequestedPath 'cue.log'
            if (Test-Path -LiteralPath $direct -PathType Leaf) {
                return (Get-Item -LiteralPath $direct).FullName
            }
            $isolated = Join-Path $RequestedPath 'Local\Cue\Logs\cue.log'
            if (Test-Path -LiteralPath $isolated -PathType Leaf) {
                return (Get-Item -LiteralPath $isolated).FullName
            }
            $anyLog = Get-ChildItem -LiteralPath $RequestedPath -Filter '*.log' -File -ErrorAction SilentlyContinue |
                Sort-Object LastWriteTimeUtc -Descending |
                Select-Object -First 1
            if ($null -ne $anyLog) {
                return $anyLog.FullName
            }
            throw "No cue.log or *.log file found under '$RequestedPath'."
        }
        throw "Log path not found: '$RequestedPath'."
    }

    $candidates = [System.Collections.Generic.List[System.IO.FileInfo]]::new()
    if (-not [string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
        $defaultLog = Join-Path $env:LOCALAPPDATA 'Cue\Logs\cue.log'
        if (Test-Path -LiteralPath $defaultLog -PathType Leaf) {
            $candidates.Add((Get-Item -LiteralPath $defaultLog))
        }
    }
    if (-not [string]::IsNullOrWhiteSpace($env:TEMP) -and (Test-Path -LiteralPath $env:TEMP -PathType Container)) {
        Get-ChildItem -LiteralPath $env:TEMP -Directory -Filter 'cue-qa-*' -ErrorAction SilentlyContinue | ForEach-Object {
            $qaLog = Join-Path $_.FullName 'Local\Cue\Logs\cue.log'
            if (Test-Path -LiteralPath $qaLog -PathType Leaf) {
                $candidates.Add((Get-Item -LiteralPath $qaLog))
            }
        }
    }

    $latest = $candidates | Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
    if ($null -eq $latest) {
        throw 'No cue.log found under %LOCALAPPDATA%\Cue\Logs or %TEMP%\cue-qa-*. Pass -LogDir explicitly.'
    }
    return $latest.FullName
}

function Add-Count {
    param(
        [hashtable]$Map,
        [string]$Key
    )
    if ($Map.ContainsKey($Key)) {
        $Map[$Key] = [int]$Map[$Key] + 1
    }
    else {
        $Map[$Key] = 1
    }
}

function Format-CountMap {
    param([hashtable]$Map)
    if ($Map.Count -eq 0) {
        return 'none'
    }
    $parts = foreach ($entry in ($Map.GetEnumerator() | Sort-Object Name)) {
        '{0}={1}' -f $entry.Name, $entry.Value
    }
    return ($parts -join ', ')
}

function Invoke-SummarizeLogs {
    $logFile = Resolve-LogFile -RequestedPath $LogDir
    $lines = @(Get-Content -LiteralPath $logFile -Encoding UTF8)

    $firstTs = $null
    $lastTs = $null
    $errorCount = 0
    $warnCount = 0
    $errorByCategory = @{}
    $warnByCategory = @{}

    # AEC metrics
    $aecLines = 0
    $erleValues = [System.Collections.Generic.List[double]]::new()
    $delayValues = [System.Collections.Generic.List[double]]::new()
    $clockValues = [System.Collections.Generic.List[double]]::new()
    $resyncLines = 0
    $totalResyncs = 0
    $aecEnabledCount = 0
    $aecBypassedCount = 0
    $hfpTrueCount = 0
    $hfpFalseCount = 0

    # Call-detector & auto-end transitions (categorized counts only; never raw text)
    $callDetectorLines = 0
    $autoEndLines = 0
    $detectorTransitions = @{}

    # Stealth readbacks
    $stealthLines = 0
    $stealthReadbacks = @{}
    $stealthBadReadbacks = 0

    $inv = [System.Globalization.CultureInfo]::InvariantCulture

    foreach ($line in $lines) {
        if ($line -notmatch '^(?<ts>\d{4}-\d{2}-\d{2}T[^\s]+)?\s*\[(?<level>INFO|WARN|ERROR)\]\s*\[(?<cat>[^\]]+)\]\s*(?<msg>.*)$') {
            continue
        }

        $ts = $Matches['ts']
        if (-not [string]::IsNullOrEmpty($ts)) {
            if ($null -eq $firstTs) { $firstTs = $ts }
            $lastTs = $ts
        }

        $level = $Matches['level'].ToUpperInvariant()
        $category = $Matches['cat'].Trim().ToLowerInvariant()
        $msg = $Matches['msg']

        if ($level -eq 'ERROR') {
            $errorCount++
            Add-Count -Map $errorByCategory -Key $category
        }
        elseif ($level -eq 'WARN') {
            $warnCount++
            Add-Count -Map $warnByCategory -Key $category
        }

        switch ($category) {
            'aec' {
                $aecLines++
                if ($msg -match '(?i)\berle=([\-+]?\d+(?:\.\d+)?)\s*dB') {
                    $erleValues.Add([double]::Parse($Matches[1], $inv))
                }
                if ($msg -match '(?i)\bdelay=([\-+]?\d+(?:\.\d+)?)\s*ms') {
                    $delayValues.Add([double]::Parse($Matches[1], $inv))
                }
                if ($msg -match '(?i)\bclock=([\-+]?\d+(?:\.\d+)?)\s*ppm') {
                    $clockValues.Add([double]::Parse($Matches[1], $inv))
                }
                if ($msg -match '(?i)\bresyncs=(\d+)') {
                    $resyncLines++
                    $totalResyncs += [int]::Parse($Matches[1], $inv)
                }
                if ($msg -match '(?i)\baec=enabled\b') { $aecEnabledCount++ }
                if ($msg -match '(?i)\baec=bypassed\b') { $aecBypassedCount++ }
                if ($msg -match '(?i)\bhfp=true\b') { $hfpTrueCount++ }
                if ($msg -match '(?i)\bhfp=false\b') { $hfpFalseCount++ }
            }
            'call-detector' {
                $callDetectorLines++
                if ($msg -match '(?i)entering sleep') { Add-Count -Map $detectorTransitions -Key 'sleep' }
                elseif ($msg -match '(?i)woke from sleep') { Add-Count -Map $detectorTransitions -Key 'wake' }
                elseif ($msg -match '(?i)Tracked conferencing app terminated') { Add-Count -Map $detectorTransitions -Key 'tracked-app-terminated' }
                elseif ($msg -match '(?i)call detected') { Add-Count -Map $detectorTransitions -Key 'call-detected' }
                elseif ($msg -match '(?i)call ended') { Add-Count -Map $detectorTransitions -Key 'call-ended' }
                elseif ($msg -match '(?i)Transient audio session inspection error|audio session enumeration failed') { Add-Count -Map $detectorTransitions -Key 'inspection-error' }
                elseif ($msg -match '(?i)Poll failed') { Add-Count -Map $detectorTransitions -Key 'poll-failed' }
                else { Add-Count -Map $detectorTransitions -Key 'other-detector-event' }
            }
            'auto-end' {
                $autoEndLines++
                if ($msg -match '(?i)Entered soft-pause countdown') { Add-Count -Map $detectorTransitions -Key 'soft-pause-entered' }
                elseif ($msg -match '(?i)Cancelled soft-pause countdown') { Add-Count -Map $detectorTransitions -Key 'soft-pause-cancelled' }
                elseif ($msg -match '(?i)Auto-finalizing call') { Add-Count -Map $detectorTransitions -Key 'auto-finalized' }
                elseif ($msg -match '(?i)late-bound manual session') { Add-Count -Map $detectorTransitions -Key 'late-bound-manual' }
                elseif ($msg -match '(?i)Auto-end disabled') { Add-Count -Map $detectorTransitions -Key 'auto-end-disabled' }
                elseif ($msg -match '(?i)Tick failed') { Add-Count -Map $detectorTransitions -Key 'auto-end-tick-failed' }
                else { Add-Count -Map $detectorTransitions -Key 'other-auto-end-event' }
            }
            'stealth' {
                $stealthLines++
                if ($msg -match '(?i)requested\s+(0x[0-9a-f]+),\s*readback\s+(0x[0-9a-f]+)(?:,\s*error\s+(\d+))?') {
                    $req = $Matches[1].ToLowerInvariant()
                    $rb = $Matches[2].ToLowerInvariant()
                    $err = if ($Matches[3]) { $Matches[3] } else { '0' }
                    $key = "req=$req->readback=$rb(err=$err)"
                    Add-Count -Map $stealthReadbacks -Key $key
                    if ($req -eq '0x11' -and $rb -ne '0x11') {
                        $stealthBadReadbacks++
                    }
                }
                elseif ($msg -match '(?i)readback[\s:=]+(0x[0-9a-f]+)') {
                    $rb = $Matches[1].ToLowerInvariant()
                    $key = "readback=$rb"
                    Add-Count -Map $stealthReadbacks -Key $key
                }
                else {
                    Add-Count -Map $stealthReadbacks -Key 'unparsed-stealth-event'
                }
            }
        }
    }

    Write-Host '=== Cue Log Summary (redacted: metrics & structured counts only) ==='
    Write-Host "Log file       : $logFile"
    Write-Host "Lines read     : $($lines.Count)"
    if ($null -ne $firstTs) {
        Write-Host "Time span      : $firstTs .. $lastTs"
    }
    Write-Host ''
    Write-Host '--- Severity counts ---'
    Write-Host ("ERROR          : {0} ({1})" -f $errorCount, (Format-CountMap -Map $errorByCategory))
    Write-Host ("WARN           : {0} ({1})" -f $warnCount, (Format-CountMap -Map $warnByCategory))
    Write-Host ''
    Write-Host '--- AEC ([aec]) ---'
    Write-Host "Lines          : $aecLines (aec=enabled: $aecEnabledCount, aec=bypassed: $aecBypassedCount, hfp=true: $hfpTrueCount, hfp=false: $hfpFalseCount)"
    Write-Host ("ERLE           : {0}" -f (Format-MetricStats -Values $erleValues.ToArray() -Unit ' dB'))
    Write-Host ("Delay          : {0}" -f (Format-MetricStats -Values $delayValues.ToArray() -Unit ' ms'))
    if ($clockValues.Count -gt 0) {
        Write-Host ("Clock corr     : {0}" -f (Format-MetricStats -Values $clockValues.ToArray() -Unit ' ppm'))
    }
    Write-Host "Total resyncs  : $totalResyncs (across $resyncLines stop/stat line(s))"
    Write-Host ''
    Write-Host '--- Call Detector & Auto-End ([call-detector], [auto-end]) ---'
    Write-Host "Lines          : call-detector=$callDetectorLines, auto-end=$autoEndLines"
    Write-Host ("Transitions    : {0}" -f (Format-CountMap -Map $detectorTransitions))
    Write-Host ''
    Write-Host '--- Stealth ([stealth]) ---'
    Write-Host "Lines          : $stealthLines"
    Write-Host ("Readbacks      : {0}" -f (Format-CountMap -Map $stealthReadbacks))
    if ($stealthBadReadbacks -gt 0) {
        Write-Host "ALERT          : $stealthBadReadbacks stealth warning(s) reported a non-0x11 readback when 0x11 was requested."
    }
    return 0
}

function Invoke-Soak {
    $soakScript = Join-Path $qaDir 'soak.ps1'
    if (-not (Test-Path -LiteralPath $soakScript -PathType Leaf)) {
        throw "Soak script not found: '$soakScript'."
    }
    $soakArgs = @{
        Minutes     = $Minutes
        HandleTypes = $true
    }
    if (-not $StubSoak) {
        $soakArgs['RealCli'] = $true
    }
    Write-Host ("Invoking {0} (Minutes={1}, RealCli={2}, HandleTypes=True)..." -f $soakScript, $Minutes, (-not $StubSoak))
    & $soakScript @soakArgs
    return $LASTEXITCODE
}

switch ($Action) {
    'Help' {
        Show-Usage
        exit 0
    }
    'DeviceTests' {
        exit (Invoke-DeviceTests)
    }
    'LaunchIsolated' {
        exit (Invoke-LaunchIsolated)
    }
    'SummarizeLogs' {
        exit (Invoke-SummarizeLogs)
    }
    'Soak' {
        exit (Invoke-Soak)
    }
}
