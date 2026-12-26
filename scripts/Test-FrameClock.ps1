# Checks ChartRenderFrameClock from the built DLL (no game needed): even steps in a healthy render,
# and back in sync with the captured audio after samples are lost.
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\Test-FrameClock.ps1
param([string]$Dll = (Join-Path $PSScriptRoot "..\bin\Release\net481\ADOFAI.EditorTweaks.ChartRendering.dll"))

$ErrorActionPreference = "Stop"
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path $Dll))
$type = $assembly.GetType("ADOFAI.EditorTweaks.ChartRendering.Features.ChartRendering.ChartRenderFrameClock", $true)
$failures = 0

function Check([bool]$ok, [string]$text) {
    if (-not $ok) { $script:failures++ }
    Write-Host ("{0}  {1}" -f $(if ($ok) { "PASS" } else { "FAIL" }), $text)
}

# Audio captured after frame $i, in whole buffers. $lost samples go missing from frame $lossFrame on.
function Run([int]$rate, [int]$buffer, [int]$fps, [int]$seconds, [int]$lossFrame, [int]$lost) {
    $clock = [Activator]::CreateInstance($type, [object[]]@($fps, ($buffer / $rate)))
    $last = 0.0; $min = 9.0; $max = -9.0; $error = 0.0
    for ($i = 0; $i -le $fps * $seconds; $i++) {
        $samples = [long]$i * $rate / $fps
        if ($i -ge $lossFrame) { $samples = [Math]::Max([Math]::Min($samples, [long]$lossFrame * $rate / $fps), $samples - $lost) }
        $audio = [Math]::Floor($samples / $buffer + 1e-9) * $buffer / $rate
        $now = $clock.GetSeconds($i, $audio)
        if ($i -gt 0) { $min = [Math]::Min($min, $now - $last); $max = [Math]::Max($max, $now - $last) }
        $error = [Math]::Abs($now - $audio)
        $last = $now
    }
    return @{ Min = $min; Max = $max; Resyncs = $clock.ResyncCount; FinalError = $error }
}

foreach ($case in @(@(48000, 256, 30), @(48000, 256, 60), @(48000, 256, 120), @(48000, 256, 144), @(48000, 256, 187),
                    @(48000, 128, 240), @(48000, 64, 60), @(48000, 64, 240), @(44100, 256, 60), @(44100, 64, 240))) {
    $r = Run $case[0] $case[1] $case[2] 60 ([int]::MaxValue) 0
    $step = 1.0 / $case[2]
    Check (($r.Resyncs -eq 0) -and ([Math]::Abs($r.Min - $step) -lt 1e-9) -and ([Math]::Abs($r.Max - $step) -lt 1e-9)) `
        ("even steps: {0} Hz, buffer {1}, {2} FPS, resyncs {3}" -f $case[0], $case[1], $case[2], $r.Resyncs)
}

foreach ($lost in @(1600, 24000, 48000)) {
    $r = Run 48000 256 60 20 300 $lost
    Check (($r.Resyncs -gt 0) -and ($r.Min -ge 0) -and ($r.FinalError -le 1.5 * 256 / 48000 + 1e-9)) `
        ("{0} samples lost: back in sync, error {1:N1} ms, never backwards" -f $lost, ($r.FinalError * 1000))
}

if ($failures -gt 0) { Write-Host "$failures failure(s)."; exit 1 }
Write-Host "All passed."
