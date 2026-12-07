<#
  Aggregates bench.ps1 JSON lines into the FINDINGS metrics table (markdown).
  Label format: "<candidate>|<phase>", phase in fast1 (1 channel, as fast as possible), fast2 (mic+remote
  concurrently, as fast as possible), rt2 (mic+remote concurrently at real-time pace).
#>
param([Parameter(Mandatory)][string[]]$Path)
$rows = $Path | ForEach-Object { Get-Content $_ } | Where-Object { $_ } | ForEach-Object { $_ | ConvertFrom-Json }
function Pct($xs, $p) {
  $s = @($xs | Sort-Object); if ($s.Count -eq 0) { return [double]::NaN }
  $i = $p * ($s.Count - 1); $lo = [math]::Floor($i); $hi = [math]::Ceiling($i)
  return $s[$lo] + ($s[$hi] - $s[$lo]) * ($i - $lo)
}
function F($x, $fmt) { if ($null -eq $x -or [double]::IsNaN([double]$x)) { 'n/a' } else { ([double]$x).ToString($fmt, [cultureinfo]::InvariantCulture) } }

$cands = $rows | ForEach-Object { $_.Label.Split('|')[0] } | Select-Object -Unique
"| Candidate | Size (MB) | Peak RAM 1ch / 2ch (MB) | RTF 1ch | RTF 2ch | CPU % (2ch real-time, of 12 logical) | Final latency p50 / p95 (s, 2ch real-time) | WER TTS calls | WER LibriSpeech | Name recall |"
"|---|---|---|---|---|---|---|---|---|---|"
foreach ($c in $cands) {
  $f1 = @($rows | Where-Object Label -eq "$c|fast1")
  $f2 = @($rows | Where-Object Label -eq "$c|fast2")
  $rt = @($rows | Where-Object Label -eq "$c|rt2")
  $tts = @($f1 | Where-Object { $_.Wavs[0] -notlike 'libri-*' })
  $lib = @($f1 | Where-Object { $_.Wavs[0] -like 'libri-*' })
  $sum = { param($xs, $p) ($xs | Measure-Object -Property $p -Sum).Sum }
  $werT = if ($tts) { 100 * (& $sum $tts 'WerErrors') / (& $sum $tts 'RefWords') } else { $null }
  $werL = if ($lib) { 100 * (& $sum $lib 'WerErrors') / (& $sum $lib 'RefWords') } else { $null }
  $nh = & $sum $tts 'NamesHit'; $nt = & $sum $tts 'NamesTotal'
  $rtf1 = if ($f1) { (& $sum $f1 'WallSec') / (& $sum $f1 'AudioSec') } else { $null }
  $rtf2 = if ($f2) { (& $sum $f2 'WallSec') / (& $sum $f2 'AudioSec') } else { $null }
  $cpu = if ($rt) { (($rt | ForEach-Object { $_.CpuPercent * $_.WallSec } | Measure-Object -Sum).Sum) / (& $sum $rt 'WallSec') } else { $null }
  $d = @($rt | ForEach-Object { $_.Delays })
  $size = (@($f1) + @($rt) | Select-Object -First 1).ModelBytes / 1MB
  $ram1 = ($f1 | Measure-Object -Property PeakWorkingSetMB -Maximum).Maximum
  $ram2 = ($rt + $f2 | Measure-Object -Property PeakWorkingSetMB -Maximum).Maximum
  $noFinal = & $sum $rt 'UtterancesWithoutFinal'
  "| $c | $(F $size 'F0') | $(F $ram1 'F0') / $(F $ram2 'F0') | $(F $rtf1 'F3') | $(F $rtf2 'F3') | $(F $cpu 'F1') | $(F (Pct $d 0.5) 'F2') / $(F (Pct $d 0.95) 'F2')$(if ($noFinal) { " ($noFinal no-final)" }) | $(F $werT 'F1')% | $(F $werL 'F1')% | $nh/$nt |"
}
