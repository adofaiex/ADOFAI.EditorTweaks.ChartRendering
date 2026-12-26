# Checks the settings page free-space filter against the built DLL.
param([string]$Dll = (Join-Path $PSScriptRoot "..\bin\Release\net481\ADOFAI.EditorTweaks.ChartRendering.dll"))

$ErrorActionPreference = "Stop"
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path $Dll))
$ns = "ADOFAI.EditorTweaks.ChartRendering.Features"
$failures = 0

function Check([bool]$ok, [string]$text) {
    if (-not $ok) { $script:failures++ }
    Write-Host ("{0}  {1}" -f $(if ($ok) { "PASS" } else { "FAIL" }), $text)
}

$type = $assembly.GetType("$ns.WebUi.WebUiStateBuilder+DriveReading", $true)
$accept = $type.GetMethod("Accept")
$start = [DateTime]::UtcNow
function Read-Drive($reading, [long]$free, [double]$seconds) { $accept.Invoke($reading, @($free, $start.AddSeconds($seconds))) }
$gb = 1GB
$r = [Activator]::CreateInstance($type, $true)
Check ((Read-Drive $r 0 0) -eq -1) "first reading is 0: unknown, no warning"
Check ((Read-Drive $r (248 * $gb) 5) -eq 248 * $gb) "good reading is used at once"
Check ((Read-Drive $r 0 10) -eq 248 * $gb) "short drop to 0: last good value"
Check ((Read-Drive $r (247 * $gb) 15) -eq 247 * $gb) "recovers"
Check (((Read-Drive $r 0 20) -eq 247 * $gb) -and ((Read-Drive $r 0 25) -eq 247 * $gb) -and ((Read-Drive $r 0 33) -eq 0)) "disk really full: reported once it lasts"

if ($failures -gt 0) { Write-Host "$failures failure(s)."; exit 1 }
Write-Host "All passed."
