#requires -Version 7.5
$ErrorActionPreference = 'Stop'
$dll = Resolve-Path "$PSScriptRoot/../bin/Release/net9.0-windows10.0.19041.0/BatteryFlyout.dll"
$type = [Reflection.Assembly]::LoadFrom($dll.Path).GetType('BatteryFlyout.Collector')
$read = $type.GetMethod('ReadOutput',[Reflection.BindingFlags]'Static,NonPublic')
$psi = [Diagnostics.ProcessStartInfo]::new("$env:SystemRoot/System32/WindowsPowerShell/v1.0/powershell.exe",'-NoProfile -Command Write-Output ok')
if ($read.Invoke($null,@($psi,5000)).Trim() -ne 'ok') { throw 'Missing output' }
$psi = [Diagnostics.ProcessStartInfo]::new("$env:SystemRoot/System32/WindowsPowerShell/v1.0/powershell.exe",'-NoProfile -Command Start-Sleep -Seconds 30')
$watch = [Diagnostics.Stopwatch]::StartNew()
try {
    $read.Invoke($null,@($psi,500))
    throw 'Expected timeout'
} catch {
    if ($_.Exception.GetBaseException() -isnot [TimeoutException]) { throw }
}
if ($watch.Elapsed.TotalSeconds -gt 5) { throw 'Timeout too slow' }
"PASS: output and timeout ($($watch.ElapsedMilliseconds) ms)"
