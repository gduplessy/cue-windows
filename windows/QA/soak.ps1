# Plan 025 step 2: replay a long call through Cue.Harness and sample the process.
# Stub backends by default (free). -RealCli spends the signed-in CLI's plan quota for the whole duration.
# Plan 029: handles are judged by the median of each 15-minute window, not by single samples.
param(
    [int]$Minutes = 180,
    [int]$SampleSeconds = 30,
    [switch]$RealCli,
    [switch]$HandleTypes, # also record the harness's handles by object type in handle-types.csv
    [string]$OutDirectory = (Join-Path $env:TEMP "cue-soak")
)
$ErrorActionPreference = 'Stop'
$windows = Split-Path $PSScriptRoot -Parent
$out = [IO.Directory]::CreateDirectory($OutDirectory).FullName

# Repeat the sample call back to back. A pass number keeps lines from being exact repeats.
$sample = Get-Content (Join-Path $windows 'tools\Cue.Harness\samples\demo.txt') |
    Where-Object { $_ -match '^\[(\d+):(\d\d)\]\s+(you|remote):\s*(.+)$' } |
    ForEach-Object { [pscustomobject]@{ At = [int]$Matches[1] * 60 + [int]$Matches[2]; Who = $Matches[3]; Text = $Matches[4] } }
$length = $sample[-1].At + 6
$lines = for ($pass = 0; $pass * $length -lt $Minutes * 60; $pass++) {
    foreach ($line in $sample) {
        $at = $pass * $length + $line.At
        if ($at -ge $Minutes * 60) { break }
        '[{0:00}:{1:00}] {2}: {3} (topic {4})' -f [math]::Floor($at / 60), ($at % 60), $line.Who, $line.Text, ($pass + 1)
    }
}
$transcript = Join-Path $out 'soak-transcript.txt'
Set-Content $transcript $lines

# Run from a copy so the solution can be rebuilt while the soak runs.
dotnet build (Join-Path $windows 'tools\Cue.Harness') -c Release | Out-Null
if ($LASTEXITCODE) { throw 'Harness build failed.' }
$built = Get-ChildItem (Join-Path $windows 'tools\Cue.Harness\bin\Release') -Recurse -Filter Cue.Harness.exe | Select-Object -First 1
$bin = Join-Path $out 'bin'
Remove-Item $bin -Recurse -Force -ErrorAction SilentlyContinue
Copy-Item $built.DirectoryName $bin -Recurse

$arguments = @('--transcript', "`"$transcript`"", '--out', "`"$(Join-Path $out 'run')`"", '--speed', '1')
if ($RealCli) { $arguments += '--real-cli' }
$prompts = Join-Path $env:TEMP 'Cue\prompts'
$process = Start-Process (Join-Path $bin 'Cue.Harness.exe') $arguments -PassThru -WindowStyle Hidden `
    -RedirectStandardOutput (Join-Path $out 'harness.out.txt') -RedirectStandardError (Join-Path $out 'harness.err.txt')
$null = $process.Handle # keeps ExitCode readable after exit

function Get-Descendants([int]$Id) {
    $all = Get-CimInstance Win32_Process -Property ProcessId, ParentProcessId, Name
    $queue = @($Id)
    while ($queue) {
        $next = @($all | Where-Object { $_.ParentProcessId -in $queue -and $_.Name -ne 'conhost.exe' })
        $next
        $queue = @($next.ProcessId)
    }
}

$csv = Join-Path $out 'samples.csv'
$typesCsv = Join-Path $out 'handle-types.csv'
Remove-Item $csv, $typesCsv -ErrorAction SilentlyContinue # an earlier run's samples would skew the medians
if ($HandleTypes) { . (Join-Path $PSScriptRoot 'HandleTypes.ps1') }
$start = Get-Date
$tick = 0
while (-not $process.HasExited) {
    $process.Refresh()
    if ($process.HasExited) { break }
    [pscustomobject]@{
        Minute      = [math]::Round(((Get-Date) - $start).TotalMinutes, 1)
        WorkingMB   = [math]::Round($process.WorkingSet64 / 1MB, 1)
        PrivateMB   = [math]::Round($process.PrivateMemorySize64 / 1MB, 1)
        Handles     = $process.HandleCount
        Threads     = $process.Threads.Count
        Children    = @(Get-Descendants $process.Id).Count
        PromptFiles = @(Get-ChildItem $prompts -File -ErrorAction SilentlyContinue).Count
        CpuSeconds  = [math]::Round($process.TotalProcessorTime.TotalSeconds, 1)
    } | Export-Csv $csv -Append -NoTypeInformation
    if ($HandleTypes) {
        $minute = [math]::Round(((Get-Date) - $start).TotalMinutes, 1)
        foreach ($pair in [CueHandleTypes]::Count($process.Id).GetEnumerator()) {
            [pscustomobject]@{ Minute = $minute; Type = $pair.Key; Count = $pair.Value } | Export-Csv $typesCsv -Append -NoTypeInformation
        }
    }
    $tick++ # fixed cadence: the time spent sampling does not accumulate
    $wait = $start.AddSeconds($tick * $SampleSeconds) - (Get-Date)
    $null = $process.WaitForExit([math]::Max(0, [int]$wait.TotalMilliseconds))
}
$process.WaitForExit()
"exit $($process.ExitCode) after $([math]::Round(((Get-Date) - $start).TotalMinutes, 1)) min; samples in $csv"

function Get-Median($Values) {
    $sorted = @($Values | ForEach-Object { [double]$_ } | Sort-Object)
    ($sorted[[math]::Floor(($sorted.Count - 1) / 2)] + $sorted[[math]::Floor($sorted.Count / 2)]) / 2
}

# Samples taken after -Minutes belong to shutdown, not to a window.
$windowMinutes = 15
$baseline = $null
$windows = @(Import-Csv $csv | Where-Object { [double]$_.Minute -lt $Minutes } |
    Group-Object { [int][math]::Floor([double]$_.Minute / $windowMinutes) } |
    Sort-Object { [int]$_.Name } |
    ForEach-Object {
        $median = Get-Median $_.Group.Handles
        if ($null -eq $baseline) { $baseline = $median }
        $from = [int]$_.Name * $windowMinutes
        $range = $_.Group.Handles | ForEach-Object { [int]$_ } | Measure-Object -Minimum -Maximum
        [pscustomobject]@{
            Window        = '{0}-{1}' -f $from, [math]::Min($from + $windowMinutes, $Minutes)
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

$expected = [math]::Ceiling($Minutes / $windowMinutes)
$outside = @($windows | Where-Object { [math]::Abs($_.MedianHandles - $baseline) -gt 0.05 * $baseline })
$verdict = if ($process.ExitCode -or $windows.Count -lt $expected -or $windows.Count -lt 2) { 'INCOMPLETE' }
    elseif ($outside) { 'FAIL' }
    else { 'PASS' }
"handle medians within 5% of the first window: $verdict ($($windows.Count) of $expected windows, $($outside.Count) outside)"
exit $process.ExitCode
