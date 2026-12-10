# Plan 004 step 5 harness: start the spike in cleanup mode, wait for READY, taskkill /F the spike, list survivors.
# Usage: pwsh windows/spikes/CliSpike/run-cleanup.ps1 -Variant v2 -Kind fake
param([ValidateSet('v1','v1-delayed','v2')][string]$Variant = 'v2', [ValidateSet('fake','claude')][string]$Kind = 'fake')
$ErrorActionPreference = 'Stop'
$exe = Join-Path $PSScriptRoot 'bin/Debug/net10.0-windows/CliSpike.exe'
$log = Join-Path $env:TEMP "clispike-$Variant-$Kind.log"
$pidFile = Join-Path $env:TEMP "clispike-$Variant-$Kind.pids"
Remove-Item $log, $pidFile -ErrorAction SilentlyContinue
$pingBefore = @(Get-Process ping -ErrorAction SilentlyContinue).Count

$spike = Start-Process -FilePath $exe -ArgumentList 'cleanup', $Variant, $Kind -RedirectStandardOutput $log -PassThru -WindowStyle Hidden
$deadline = (Get-Date).AddMinutes(3)
while (-not ((Test-Path $log) -and (Select-String -Path $log -Pattern 'READY' -Quiet))) {
    if ((Get-Date) -gt $deadline -or $spike.HasExited) { Get-Content $log; throw "spike did not reach READY" }
    Start-Sleep -Milliseconds 500
}
Get-Content $log
$tree = Get-Content $pidFile | ForEach-Object { $p = $_ -split ' ', 3; [pscustomobject]@{ Pid = [int]$p[0]; Parent = [int]$p[1]; Exe = $p[2] } }
$childPid = $tree[0].Pid

taskkill /F /PID $spike.Id | Out-Null
Start-Sleep -Seconds 3

$survivors = foreach ($t in $tree) {
    $live = Get-Process -Id $t.Pid -ErrorAction SilentlyContinue
    if ($live -and $live.ProcessName -eq [IO.Path]::GetFileNameWithoutExtension($t.Exe)) { $t }
}
$directKids = @(Get-CimInstance Win32_Process | Where-Object { $_.ParentProcessId -eq $childPid })
$pingAfter = @(Get-Process ping -ErrorAction SilentlyContinue).Count
"RESULT variant=$Variant kind=$Kind tree=$($tree.Count) survivors=$(@($survivors).Count) childrenOfChild=$($directKids.Count) ping(before/after)=$pingBefore/$pingAfter"
$survivors | ForEach-Object { "  SURVIVOR $($_.Pid) $($_.Exe)" }
# Tidy up anything that escaped so repeated runs stay independent.
$survivors | ForEach-Object { Stop-Process -Id $_.Pid -Force -ErrorAction SilentlyContinue }
