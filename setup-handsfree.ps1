# One-time setup (run elevated): lets AirPodsBar switch the AirPods' hands-free (mic) service
# on and off without an admin prompt every time. Creates two on-demand scheduled tasks that run
# hfp.exe with highest privileges for this user only. They have no triggers: they only run when
# AirPodsBar asks for them. Remove with: Unregister-ScheduledTask -TaskPath '\AirPodsBar\' -Confirm:$false
param([string]$Mac = '', [string]$User = "$env:USERDOMAIN\$env:USERNAME")
if (-not $Mac) {   # the address AirPodsBar is using (settings.txt), written on its first run
    $cfg = Join-Path $env:USERPROFILE '.airpods-autoswitch\app\settings.txt'
    $line = Get-Content $cfg -ErrorAction SilentlyContinue | Where-Object { $_ -like 'mac=*' } | Select-Object -First 1
    if ($line) { $Mac = $line.Substring(4).Trim() } else { throw 'Start AirPodsBar once first, or pass -Mac' }
}

$hfp = Join-Path $env:USERPROFILE '.airpods-autoswitch\app\hfp.exe'
if (-not (Test-Path $hfp)) { throw "hfp.exe not found at $hfp - run install-startup.ps1 first" }

$principal = New-ScheduledTaskPrincipal -UserId $User -LogonType Interactive -RunLevel Highest
$settings  = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
             -ExecutionTimeLimit (New-TimeSpan -Minutes 1) -MultipleInstances IgnoreNew -StartWhenAvailable
foreach ($state in 'On', 'Off') {
    $action = New-ScheduledTaskAction -Execute $hfp -Argument ("{0} {1}" -f $state.ToLower(), $Mac)
    Register-ScheduledTask -TaskPath '\AirPodsBar\' -TaskName "HandsFree $state" -Action $action `
        -Principal $principal -Settings $settings -Force | Out-Null
}
Get-ScheduledTask -TaskPath '\AirPodsBar\' | Select-Object TaskName, State | Format-Table -AutoSize
