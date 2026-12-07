<#
  Plan 005 benchmark driver. Runs every candidate over the interim test set and appends JSON lines to
  results\<runId>.jsonl, then prints the aggregate table (see aggregate.ps1).

  Layout (nothing here is committed):
    %LOCALAPPDATA%\CueSpike\models\<model dirs>, silero_vad.onnx
    %LOCALAPPDATA%\CueSpike\testset\*.wav + .txt/.utt.tsv/.names.txt   (gen-tts / prep-libri output)
    %LOCALAPPDATA%\CueSpike\hotwords\<model>.<scenario>.txt               (built here)

  Usage: pwsh windows/spikes/SttSpike/bench.ps1 [-Candidates zip20m,parakeet] [-Phases fast1,fast2,rt2] [-Provider cpu]
#>
param(
  [string[]]$Candidates = @('zip20m', 'zip20m-hw', 'kroko', 'kroko-hw', 'zip0621', 'zip0621-hw', 'parakeet', 'twopass', 'nemotron'),
  [string[]]$Phases = @('fast1', 'fast2', 'rt2'),
  [string]$Provider = 'cpu',
  [int]$Threads = 2,
  [string]$RunId = (Get-Date -Format 'yyyyMMdd-HHmm')
)
$ErrorActionPreference = 'Stop'
# pwsh -File passes 'a,b' as one string
$Candidates = $Candidates | ForEach-Object { $_ -split ',' }
$Phases = $Phases | ForEach-Object { $_ -split ',' }
$root = Join-Path $env:LOCALAPPDATA 'CueSpike'
$models = Join-Path $root 'models'
$ts = Join-Path $root 'testset'
$hwDir = Join-Path $root 'hotwords'
$here = $PSScriptRoot
$exe = Join-Path $here 'bin\Release\net10.0-windows\win-x64\SttSpike.exe'
$out = Join-Path $here "results\$RunId.jsonl"
New-Item -ItemType Directory -Force (Join-Path $here 'results'), $hwDir | Out-Null
if (-not (Test-Path $exe)) { dotnet build $here -c Release | Out-Null }

$vad = Join-Path $models 'silero_vad.onnx'
$m = @{
  zip20m   = Join-Path $models 'sherpa-onnx-streaming-zipformer-en-20M-2023-02-17'
  kroko    = Join-Path $models 'sherpa-onnx-streaming-zipformer-en-kroko-2025-08-06'
  zip0621  = Join-Path $models 'sherpa-onnx-streaming-zipformer-en-2023-06-21'
  parakeet = Join-Path $models 'sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8'
  nemotron = Join-Path $models 'sherpa-onnx-nemotron-3.5-asr-streaming-0.6b-560ms-int8-2026-06-11'
}
# two-pass partials come from the best plain streaming model (decided after the first pass; see FINDINGS)
$twoPassStreaming = if ($env:TWOPASS_STREAMING) { $env:TWOPASS_STREAMING } else { 'zip0621' }

$scenarios = 's1-sales', 's2-standup', 's3-interview'
$libri = Get-ChildItem $ts -Filter 'libri-*.wav' | ForEach-Object { $_.FullName }
$names = $scenarios | ForEach-Object { Join-Path $ts "$_.mic.names.txt" }

function HotwordsFor([string]$model, [string]$scenario) {
  $f = Join-Path $hwDir "$(Split-Path $m[$model] -Leaf).$scenario.txt"
  if (-not (Test-Path $f)) {
    $src = if ($scenario -eq 'all') { $names -join ',' } else { Join-Path $ts "$scenario.mic.names.txt" }
    & $exe make-hotwords --tokens (Join-Path $m[$model] 'tokens.txt') --names $src --score 2.0 --out $f | Out-Null
  }
  $f
}

function CandidateArgs([string]$c, [string]$scenario) {
  $base = $c -replace '-hw$', ''
  switch ($base) {
    'parakeet' { return @('--kind', 'parakeet', '--model', $m.parakeet, '--vad', $vad) }
    'twopass' { return @('--kind', 'twopass', '--model', $m[$twoPassStreaming], '--model2', $m.parakeet, '--vad', $vad) }
    default {
      $a = @('--kind', 'zipformer', '--model', $m[$base])
      if ($c.EndsWith('-hw')) { $a += @('--hotwords', (HotwordsFor $base $scenario)) }
      return $a
    }
  }
}

function Invoke-Run([string]$c, [string]$phase, [string[]]$runArgs) {
  $label = "$c|$phase"
  $common = @('--provider', $Provider, '--threads', $Threads, '--label', $label, '--json', $out)
  Write-Host ">> $label $($runArgs | Select-Object -Last 3)"
  $log = & $exe run @runArgs @common 2>&1
  $log | Select-Object -Last 2 | ForEach-Object { Write-Host "   $_" }
  $log | Out-File -Append (Join-Path $here "results\$RunId.log")
}

foreach ($c in $Candidates) {
  if (-not (Test-Path $m[($c -replace '-hw$', '') -replace 'twopass', 'parakeet'])) { Write-Warning "skip $c (model missing)"; continue }
  if ($Phases -contains 'fast1') {
    foreach ($s in $scenarios) { foreach ($ch in 'mic', 'remote') {
      Invoke-Run $c 'fast1' ((CandidateArgs $c $s) + @('--wav', (Join-Path $ts "$s.$ch.wav")))
    } }
    foreach ($w in $libri) { Invoke-Run $c 'fast1' ((CandidateArgs $c 'all') + @('--wav', $w)) }
  }
  if ($Phases -contains 'fast2') {
    foreach ($s in $scenarios) {
      Invoke-Run $c 'fast2' ((CandidateArgs $c $s) + @('--wav', (Join-Path $ts "$s.mic.wav"), '--wav2', (Join-Path $ts "$s.remote.wav")))
    }
  }
  if ($Phases -contains 'rt2') {
    foreach ($s in $scenarios) {
      Invoke-Run $c 'rt2' ((CandidateArgs $c $s) + @('--wav', (Join-Path $ts "$s.mic.wav"), '--wav2', (Join-Path $ts "$s.remote.wav"), '--realtime'))
    }
  }
}
Write-Host "results: $out"
& (Join-Path $here 'aggregate.ps1') -Path $out
