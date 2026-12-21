# Installs PodPC to %USERPROFILE%\.airpods-autoswitch\app, starts it at login (Startup
# shortcut) and starts it now. Run build.cmd first. Re-run after rebuilding.
# Uninstall: tray icon > Quit, delete "PodPC" from shell:startup, delete %USERPROFILE%\.airpods-autoswitch
# -Mac picks which paired AirPods to use (Bluetooth address, no colons); otherwise the one already
# configured, else the first paired AirPods found.
param([string]$Mac = '')
$ErrorActionPreference = 'Stop'
$src = $PSScriptRoot
$app = Join-Path $env:USERPROFILE '.airpods-autoswitch\app'
if (-not (Test-Path (Join-Path $src 'PodPC.exe'))) { throw 'Run build.cmd first' }

# stop the running copy and the older Python version
Get-Process PodPC, AirPodsBar -ErrorAction SilentlyContinue | Stop-Process -Force   # AirPodsBar: the name before the rename
Get-CimInstance Win32_Process -Filter "Name='pythonw.exe'" |
  Where-Object { $_.CommandLine -like '*autoswitch.py*' } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
Start-Sleep -Milliseconds 500

New-Item -ItemType Directory -Force $app | Out-Null
Copy-Item (Join-Path $src 'PodPC.exe') $app -Force
Copy-Item (Join-Path $src 'hfp.exe') $app -Force
Remove-Item (Join-Path $app 'AirPodsBar.exe') -ErrorAction SilentlyContinue

$cfg = Join-Path $app 'settings.txt'
$pods = @(Get-PnpDevice -ErrorAction SilentlyContinue | ForEach-Object {
  if ($_.InstanceId -match '^BTHENUM\\\{0000110B-0000-1000-8000-00805F9B34FB\}_VID&0001004C_PID&([0-9A-F]{4})\\.*&([0-9A-F]{12})_C') {
    [pscustomobject]@{ Mac = $Matches[2].ToUpper(); Model = $Matches[1].ToUpper(); Name = $_.FriendlyName } } })
if (-not $Mac) {
  $line = Get-Content $cfg -ErrorAction SilentlyContinue | Where-Object { $_ -like 'mac=*' } | Select-Object -First 1
  if ($line) { $Mac = $line.Substring(4).Trim() }
}
if (-not $Mac -and $pods) { $Mac = @($pods)[0].Mac; if (@($pods).Count -gt 1) { "Several AirPods are paired; using $Mac. Re-run with -Mac to pick another:"; $pods | Format-Table -AutoSize | Out-String | Write-Host } }
if (-not $Mac) { throw 'No paired AirPods found: pair them in Bluetooth settings first' }
$model = (@($pods | Where-Object Mac -eq $Mac) + [pscustomobject]@{ Model = '2027' })[0].Model
$args0 = "--mac $Mac --model $model"

$startup = [Environment]::GetFolderPath('Startup')
Remove-Item (Join-Path $startup 'AirPods AutoSwitch.lnk') -ErrorAction SilentlyContinue   # old Python launcher
Remove-Item (Join-Path $startup 'AirPods.lnk') -ErrorAction SilentlyContinue              # before the PodPC rename
$exe = Join-Path $app 'PodPC.exe'
$sh = (New-Object -ComObject WScript.Shell).CreateShortcut((Join-Path $startup 'PodPC.lnk'))
$sh.TargetPath = $exe
$sh.Arguments = $args0
$sh.WorkingDirectory = $app
$sh.Description = 'AirPods battery popup and iPhone/PC auto-switching'
$sh.Save()

Start-Process -FilePath $exe -ArgumentList "$args0 --show" -WorkingDirectory $app
Start-Sleep 3
"Installed: $exe"
"Running: " + [bool](Get-Process PodPC -ErrorAction SilentlyContinue)
"Startup shortcut: " + (Join-Path $startup 'PodPC.lnk')
