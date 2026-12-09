# Plan 029: the soak's handle verdict, from the CSVs soak.ps1 writes. Dot-source it, then Get-SoakVerdict.
#
# PASS needs all of:
#   1. the last 15-minute window's median handle count is within 5% of the first window's;
#   2. no sustained climb: the medians of the last three windows do not rise window after window;
#   3. the swing is confined to Event and Thread handles that return to their floor (needs handle-types.csv, written
#      by soak.ps1 -HandleTypes). A type swings when its count moves by 10 or more over the run; it returns to its floor
#      when its lowest count in the last window is within a quarter of that range of its lowest count in the run.
# Without handle-types.csv a run that meets 1 and 2 is UNCONFIRMED, not PASS. Fewer than four windows is INCOMPLETE.
#
# History: plan 025 asked for every sample within 5% of the baseline; plan 029 first asked for every window median
# within 5% of the first. Three real-CLI runs then showed swings of up to +24% in single windows that always came back,
# so the rule was loosened to this one after seeing the data (see windows/QA/PARITY_REPORT.md). The recorded FAIL
# verdicts of the first two real-CLI runs stand: they were judged by the earlier rule.

function Get-Median($Values) {
    $sorted = @($Values | ForEach-Object { [double]$_ } | Sort-Object)
    ($sorted[[math]::Floor(($sorted.Count - 1) / 2)] + $sorted[[math]::Floor($sorted.Count / 2)]) / 2
}

function Get-SoakVerdict([string]$Directory, [int]$Minutes, [int]$ExitCode = 0, [int]$WindowMinutes = 15) {
    $csv = Join-Path $Directory 'samples.csv'
    $typesCsv = Join-Path $Directory 'handle-types.csv'
    # Samples taken after -Minutes belong to shutdown, not to a window.
    $baseline = $null
    $windows = @(Import-Csv $csv | Where-Object { [double]$_.Minute -lt $Minutes } |
        Group-Object { [int][math]::Floor([double]$_.Minute / $WindowMinutes) } |
        Sort-Object { [int]$_.Name } |
        ForEach-Object {
            $median = Get-Median $_.Group.Handles
            if ($null -eq $baseline) { $baseline = $median }
            $from = [int]$_.Name * $WindowMinutes
            $range = $_.Group.Handles | ForEach-Object { [int]$_ } | Measure-Object -Minimum -Maximum
            [pscustomobject]@{
                Window        = '{0}-{1}' -f $from, [math]::Min($from + $WindowMinutes, $Minutes)
                Samples       = $_.Count
                MedianHandles = $median
                DeltaPercent  = [math]::Round(($median - $baseline) / $baseline * 100, 1)
                MinHandles    = $range.Minimum
                MaxHandles    = $range.Maximum
                MedianWorkMB  = [math]::Round((Get-Median $_.Group.WorkingMB), 1)
                MaxChildren   = ($_.Group.Children | ForEach-Object { [int]$_ } | Measure-Object -Maximum).Maximum
                MaxPrompts    = ($_.Group.PromptFiles | ForEach-Object { [int]$_ } | Measure-Object -Maximum).Maximum
            }
        })
    $windows | Format-Table -AutoSize | Out-String -Width 200

    $expected = [math]::Ceiling($Minutes / $WindowMinutes)
    if ($ExitCode -or $windows.Count -lt $expected -or $windows.Count -lt 4) {
        return "handle verdict: INCOMPLETE ($($windows.Count) of $expected windows, exit $ExitCode)"
    }

    $last = $windows[-1]
    $lastOk = [math]::Abs($last.MedianHandles - $baseline) -le 0.05 * $baseline
    $m = $windows[-3..-1].MedianHandles
    $climbing = $m[0] -lt $m[1] -and $m[1] -lt $m[2]
    $notes = @("last window $($last.DeltaPercent)% from the first ($(if ($lastOk) { 'ok' } else { 'outside 5%' }))",
        "last three medians $($m -join ', ') ($(if ($climbing) { 'CLIMBING' } else { 'not climbing' }))")

    $confined = $null
    if (Test-Path $typesCsv) {
        # A type absent from a sample has no handles then. Window index per sample comes from its minute.
        $rows = @(Import-Csv $typesCsv | Where-Object { [double]$_.Minute -lt $Minutes })
        $sampleMinutes = @($rows.Minute | Sort-Object -Unique)
        $lastWindow = [int]($windows.Count - 1)
        $confined = $true
        $count = @{}
        foreach ($row in $rows) { $count["$($row.Minute)|$($row.Type)"] = [int]$row.Count }
        foreach ($type in ($rows.Type | Sort-Object -Unique)) {
            $perSample = @($sampleMinutes | ForEach-Object {
                [pscustomobject]@{ Window = [int][math]::Floor([double]$_ / $WindowMinutes); Count = [int]$count["$_|$type"] }
            })
            $min = ($perSample | Measure-Object Count -Minimum).Minimum
            $max = ($perSample | Measure-Object Count -Maximum).Maximum
            if ($max - $min -lt 10) { continue }
            if ($type -notin 'Event', 'Thread') {
                $confined = $false
                $notes += "$type swings $min-$max"
                continue
            }
            $lastMin = ($perSample | Where-Object { $_.Window -eq $lastWindow } | Measure-Object Count -Minimum).Minimum
            $returned = $lastMin -le $min + 0.25 * ($max - $min)
            if (-not $returned) { $confined = $false }
            $notes += "$type $min-$max, last window low $lastMin ($(if ($returned) { 'back at floor' } else { 'NOT back at floor' }))"
        }
    }

    $verdict = if (-not $lastOk -or $climbing -or $confined -eq $false) { 'FAIL' }
        elseif ($null -eq $confined) { 'UNCONFIRMED (no handle-types.csv; rerun with -HandleTypes)' }
        else { 'PASS' }
    "handle verdict: $verdict; $($notes -join '; ')"
}
