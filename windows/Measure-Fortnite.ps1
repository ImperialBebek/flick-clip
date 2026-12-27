[CmdletBinding()]
param([string] $PresentMon = "$env:LOCALAPPDATA\FlickDev\PresentMon.exe",
      [ValidateRange(8,120)][int] $Seconds = 30)
$ErrorActionPreference = 'Stop'
$game = Get-Process -Name 'FortniteClient-Win64-Shipping' | Select-Object -First 1
$exe = (Get-Process Flick | Select-Object -First 1).Path
if ((Get-FileHash $PresentMon).Hash -ne '809C339627136CB618B1C702A330045614D90BED42A9A4C74F0D817D8142845A') {
    throw 'Expected the official PresentMon 2.6.1 x64 binary.'
}
function Invoke-Recorder([string] $Command) {
    $result = (& $exe $Command | Out-String).Trim()
    if (!$result -or $result.StartsWith('ERROR:')) { throw "Flick $Command failed. $result" }
    Write-Host $result
    return $result
}
if ((Invoke-Recorder status) -match '^recording') { throw 'Pause Flick before starting this test. It clears the buffer.' }
$folder = Join-Path $env:TEMP ("FlickFPS-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $folder | Out-Null
$csv = "$folder\frames.csv"
$duration = 4 * ($Seconds + 5) + 45
$arguments = "--process_id $($game.Id) --session_name FlickFPS --qpc_time --v1_metrics --no_console_stats --no_track_input --no_track_display --no_track_gpu --output_file ""$csv"" --timed $duration --terminate_after_timed"
$trace = Start-Process -FilePath $PresentMon -Verb RunAs -WindowStyle Hidden -ArgumentList $arguments -PassThru
Write-Host "PresentMon PID $($trace.Id) in $folder"
Add-Type -TypeDefinition 'using System; using System.Runtime.InteropServices; public static class GameFocus { [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow(); }'
$shell = New-Object -ComObject WScript.Shell
$null = $shell.AppActivate($game.Id)
$deadline = [DateTime]::UtcNow.AddSeconds(20)
while ([GameFocus]::GetForegroundWindow() -ne $game.MainWindowHandle) {
    if ([DateTime]::UtcNow -gt $deadline) { throw 'Fortnite did not receive focus.' }
    Start-Sleep -Milliseconds 250
    $game.Refresh()
}
$segments = @()
try {
    foreach ($state in 'off','on','off','on') {
        if ($trace.HasExited -or $game.HasExited) { throw 'Game or trace stopped early.' }
        if ($state -eq 'on') { $null = Invoke-Recorder resume }
        if ($state -eq 'off' -and $segments.Count -gt 0) { $null = Invoke-Recorder pause }
        Start-Sleep -Seconds 5
        $status = Invoke-Recorder status
        if (($state -eq 'on') -ne ($status -match '^recording') -or
            ($state -eq 'on' -and $status -notmatch 'buffered=[1-9].*Recording Fortnite')) { throw 'Recorder state mismatch.' }
        if ($state -eq 'on') {
            $children = Get-CimInstance Win32_Process -Filter "Name='ffmpeg.exe'"
            foreach ($child in $children) {
                if ($child.CommandLine -match '(gfxcapture|ddagrab)=') { Write-Host "Video source $($Matches[1])" }
            }
        }
        $start = [Diagnostics.Stopwatch]::GetTimestamp()
        $focused = 0
        for ($i = 0; $i -lt $Seconds; $i++) {
            $game.Refresh()
            if ([GameFocus]::GetForegroundWindow() -eq $game.MainWindowHandle) { $focused++ }
            Start-Sleep -Seconds 1
        }
        $segments += [pscustomobject]@{ Mode=$state; FocusSeconds=$focused; Start=$start; End=[Diagnostics.Stopwatch]::GetTimestamp() }
        $segments | Export-Csv "$folder\segments.csv" -NoTypeInformation
    }
} finally {
    $null = Invoke-Recorder pause
}
$trace.WaitForExit()
$frames = Import-Csv $csv
$chain = ($frames | Group-Object SwapChainAddress | Sort-Object Count -Descending | Select-Object -First 1).Name
$results = foreach ($part in $segments) {
    $sample = @($frames | Where-Object { $_.SwapChainAddress -eq $chain -and [long]$_.QPCTime -ge $part.Start -and [long]$_.QPCTime -lt $part.End })
    if ($sample.Count -lt 2) { throw "Insufficient frame data in $folder" }
    $times = @($sample | ForEach-Object { [double]$_.MsBetweenPresents } | Sort-Object)
    [pscustomobject]@{ Mode=$part.Mode; FocusSeconds=$part.FocusSeconds; Frames=$times.Count; FPS=1000/($times | Measure-Object -Average).Average; P99ms=$times[[int][Math]::Floor(0.99*$times.Count)] }
}
$results | Export-Csv "$folder\results.csv" -NoTypeInformation
$results
$off = @($results | Where-Object Mode -eq 'off')
$on = @($results | Where-Object Mode -eq 'on')
if ($results | Where-Object FocusSeconds -ne $Seconds) {
    Write-Warning 'Fortnite lost focus. Do not use this run to judge recording overhead.'
} elseif ([Math]::Abs($off[0].FPS - $off[1].FPS) / $off[0].FPS -gt 0.03 -or
          [Math]::Abs($on[0].FPS - $on[1].FPS) / $on[0].FPS -gt 0.03) {
    Write-Warning 'Repeated samples varied by more than 3%. Check for idle throttling or scene changes.'
} else {
    $baseline = ($off | Measure-Object FPS -Average).Average
    $recording = ($on | Measure-Object FPS -Average).Average
    Write-Host ('Observed average FPS loss {0:F2}% at a baseline of {1:F2} FPS. A frame cap can mask overhead.' -f (100 * (1 - $recording / $baseline)), $baseline)
}
