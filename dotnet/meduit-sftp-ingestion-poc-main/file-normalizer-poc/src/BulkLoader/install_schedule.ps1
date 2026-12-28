# Registers the Windows scheduled task that runs BulkLoader by itself twice a day (2026-12-28).
#
# Run ONCE on the SFTP server, in Windows PowerShell "Run as administrator", from the BulkLoader folder:
#   powershell -ExecutionPolicy Bypass -File .\install_schedule.ps1
# Optional: -Times "06:00","18:00"   -TaskName "Meduit BulkLoader"   -Folder "E:\BulkLoader"
#
# The task runs "BulkLoader.exe scheduled" as the Windows account you type in (use the account that runs BulkLoader and
# ShareNormalizer today: it has the snow.exe connection and can read the E:\ folders). It runs whether or not that
# account is logged on. When a load is still running at the next start time, that start only writes one line to
# E:\BulkLoader\runs\scheduled.log and ends - the running load already plans again every hour by itself.
#
# Remove it again:  Unregister-ScheduledTask -TaskName "Meduit BulkLoader" -Confirm:$false

param(
    [string[]]$Times = @("06:00", "18:00"),
    [string]$TaskName = "Meduit BulkLoader",
    [string]$Folder = $PSScriptRoot
)

$exe = Join-Path $Folder "BulkLoader.exe"
$conf = Join-Path $Folder "bulkloader.conf"
if (-not (Test-Path $exe)) { throw "BulkLoader.exe not found in $Folder" }
if (-not (Test-Path $conf)) { throw "bulkloader.conf not found in $Folder" }

$cred = Get-Credential -Message "Windows account the task runs as (the one that runs BulkLoader today, e.g. DOMAIN\user)"

$action = New-ScheduledTaskAction -Execute $exe -Argument "scheduled --config `"$conf`"" -WorkingDirectory $Folder
$triggers = @($Times | ForEach-Object { New-ScheduledTaskTrigger -Daily -At $_ })
# no time limit (a load can run for days), never a second copy, start late if the server was off at the time
$settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew -StartWhenAvailable `
    -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 15)

Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $triggers -Settings $settings `
    -User $cred.UserName -Password $cred.GetNetworkCredential().Password -RunLevel Highest -Force | Out-Null

Get-ScheduledTask -TaskName $TaskName | Select-Object TaskName, State
Write-Host ""
Write-Host "Registered '$TaskName': BulkLoader.exe scheduled at $($Times -join ', ') every day, as $($cred.UserName)."
Write-Host "Start it now once to check:  Start-ScheduledTask -TaskName `"$TaskName`""
Write-Host "Then look at:                $(Join-Path $Folder 'runs\scheduled.log') and the newest run folder's bulkloader_*.log"
