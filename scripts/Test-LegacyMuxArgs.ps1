# Regression check for custom mux arguments written for 1.1.3 and earlier.
#
# Up to 1.1.3 a non-zero audio sync offset added a filter graph whose output was labelled [a],
# so custom mux arguments had to use -map "[a]". 1.1.4 shifts the audio with -ss / -itsoffset and
# no [a] exists; FfmpegEncoder.MigrateLegacyMuxArgs rewrites that map to -map 1:a:0 unless the
# arguments define their own filter graph.
#
# Part 1 calls MigrateLegacyMuxArgs from the built DLL (no game needed).
# Part 2 (only with -Ffmpeg) runs the mux the way the mod builds it, with the old preset and the
# migrated one, on each FFmpeg given. -InputFfmpeg must have lavfi (the full build) to make the
# test clips; the AETC slim build does not.
#
# Windows PowerShell 5.1 (the DLL targets .NET Framework 4.8.1):
#   powershell -NoProfile -File scripts\Test-LegacyMuxArgs.ps1 `
#     -Ffmpeg "ThirdParty\FFmpeg\ffmpeg.exe,<slim>\ffmpeg.exe" -InputFfmpeg ThirdParty\FFmpeg\ffmpeg.exe

param(
    [string]$Dll = (Join-Path $PSScriptRoot "..\bin\Release\net481\ADOFAI.EditorTweaks.ChartRendering.dll"),
    [string[]]$Ffmpeg = @(),
    [string]$InputFfmpeg = ""
)

$ErrorActionPreference = "Stop"
$failures = 0

$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path $Dll))
$type = $assembly.GetType("ADOFAI.EditorTweaks.ChartRendering.Features.ChartRendering.FfmpegEncoder", $true)
$method = $type.GetMethod("MigrateLegacyMuxArgs", [Reflection.BindingFlags]"NonPublic,Static")

function Migrate([string]$text) {
    $arguments = [object[]]@($text, $false)
    $result = $method.Invoke($null, $arguments)
    return @{ Text = $result; Changed = [bool]$arguments[1] }
}

$cases = @(
    @{ In = '-map 0:v:0 -map "[a]" -c:v copy -c:a aac -b:a 320k'; Out = '-map 0:v:0 -map 1:a:0 -c:v copy -c:a aac -b:a 320k' },
    @{ In = '-map 0:v:0 -map [a] -c:v copy'; Out = '-map 0:v:0 -map 1:a:0 -c:v copy' },
    @{ In = "-map 0:v:0 -map '[a]'"; Out = '-map 0:v:0 -map 1:a:0' },
    @{ In = '-map "[a]" -map 0:v:0'; Out = '-map 1:a:0 -map 0:v:0' },
    # The user's own filter graph may define its own [a]: leave it exactly as written.
    @{ In = '-filter_complex "[1:a]volume=2[a]" -map 0:v:0 -map "[a]" -c:v copy'; Out = $null },
    @{ In = '-lavfi "[1:a]volume=2[a]" -map 0:v -map [a]'; Out = $null },
    @{ In = '-filter_complex_script f.txt -map "[a]"'; Out = $null },
    # Not the mod's label, or not a -map target.
    @{ In = '-map 0:v:0 -map 1:a:0 -c:v copy'; Out = $null },
    @{ In = '-map "[ab]" -c:v copy'; Out = $null },
    @{ In = '-metadata title=[a] -map 1:a:0'; Out = $null },
    @{ In = ''; Out = $null }
)

foreach ($case in $cases) {
    $expected = if ($null -eq $case.Out) { $case.In } else { $case.Out }
    $actual = Migrate $case.In
    $ok = ($actual.Text -ceq $expected) -and ($actual.Changed -eq ($null -ne $case.Out))
    if (-not $ok) { $failures++ }
    Write-Host ("{0}  [{1}] -> [{2}]" -f $(if ($ok) { "PASS" } else { "FAIL" }), $case.In, $actual.Text)
}

if ($Ffmpeg.Count -gt 0) {
    if (-not $InputFfmpeg) { throw "-InputFfmpeg (a build with lavfi) is needed to make the test clips." }
    $InputFfmpeg = (Resolve-Path $InputFfmpeg).Path
    # With -File a comma list arrives as one string.
    $Ffmpeg = @($Ffmpeg | ForEach-Object { $_ -split ',' } | Where-Object { $_ } | ForEach-Object { (Resolve-Path $_).Path })
    $dir = Join-Path ([IO.Path]::GetTempPath()) ("aetc-muxtest-" + [Guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Path $dir | Out-Null
    try {
        $video = Join-Path $dir "video.mp4"
        $audio = Join-Path $dir "audio.wav"
        & $InputFfmpeg -v error -y -f lavfi -i "testsrc2=s=320x240:r=30:d=2" -c:v mpeg4 $video
        & $InputFfmpeg -v error -y -f lavfi -i "sine=f=440:d=2:r=48000" $audio
        $legacy = '-map 0:v:0 -map "[a]" -c:v copy -c:a aac -b:a 320k -movflags +faststart'
        $migrated = (Migrate $legacy).Text
        foreach ($exe in $Ffmpeg) {
            foreach ($offset in @("-ss 0.1", "-itsoffset 0.1")) {
                foreach ($run in @(@{ Name = "legacy"; Args = $legacy; Expect = $false }, @{ Name = "migrated"; Args = $migrated; Expect = $true })) {
                    $out = Join-Path $dir "out.mp4"
                    # Same shape as FfmpegEncoder.BuildMuxArguments with custom mux arguments.
                    $line = "-v error -y -i `"$video`" $offset -i `"$audio`" $($run.Args) -f mp4 `"$out`""
                    $process = Start-Process -FilePath $exe -ArgumentList $line -NoNewWindow -Wait -PassThru -RedirectStandardError (Join-Path $dir "err.txt")
                    $succeeded = $process.ExitCode -eq 0
                    $ok = $succeeded -eq $run.Expect
                    if (-not $ok) { $failures++ }
                    Write-Host ("{0}  {1} {2} {3}: exit {4}" -f $(if ($ok) { "PASS" } else { "FAIL" }), (Split-Path -Leaf (Split-Path -Parent $exe)), $offset, $run.Name, $process.ExitCode)
                }
            }
        }
    }
    finally {
        Remove-Item -Recurse -Force $dir
    }
}

if ($failures -gt 0) { Write-Host "$failures failure(s)."; exit 1 }
Write-Host "All passed."
