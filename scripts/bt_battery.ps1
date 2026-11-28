# Bluetooth battery via Windows PnP property DEVPKEY_Bluetooth_Battery
# {104EA319-6EE2-4701-BD47-8DDBF425BBE5}, format 2 — same source as Settings app.
# HaloBattery (HeyOkay) uses the identical approach. Output lines: "Name|Pct"
$ErrorActionPreference = 'SilentlyContinue'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$devs = @(Get-PnpDevice -PresentOnly | Where-Object { $_.InstanceId -match '^(BTHENUM|BTHLE|BTHLEDEVICE)\\' })
if ($devs.Count -eq 0) { exit }
$bat = @{}
$props = @(Get-PnpDeviceProperty -InstanceId $devs.InstanceId -KeyName '{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2' |
    Where-Object { $_.Data -ne $null })
foreach ($p in $props) { $bat[$p.InstanceId] = $p.Data }
$out = @{}
foreach ($d in $devs) {
    if (-not $bat.ContainsKey($d.InstanceId) -or -not $d.FriendlyName) { continue }
    $n = $d.FriendlyName -replace ' (Hands-Free.*|Avrcp.*|Stereo)$', ''
    if (-not $out.ContainsKey($n) -or $bat[$d.InstanceId] -gt $out[$n]) { $out[$n] = $bat[$d.InstanceId] }
}
$out.GetEnumerator() | ForEach-Object { "{0}|{1}" -f $_.Key, $_.Value }
