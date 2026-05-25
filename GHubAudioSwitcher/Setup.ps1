#Requires -RunAsAdministrator

$exe = Join-Path $PSScriptRoot "GHubAudioSwitcher.exe"

if (-not (Test-Path $exe)) {
    Write-Error "GHubAudioSwitcher.exe not found in $PSScriptRoot"
    exit 1
}

$action    = New-ScheduledTaskAction -Execute $exe
$trigger   = New-ScheduledTaskTrigger -AtLogon -User $env:USERNAME
$settings  = New-ScheduledTaskSettingsSet -ExecutionTimeLimit 0 -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1) -StartWhenAvailable
$principal = New-ScheduledTaskPrincipal -UserId $env:USERNAME -LogonType Interactive -RunLevel Highest
Register-ScheduledTask -TaskName "GHubAudioSwitcher" -Action $action -Trigger $trigger -Settings $settings -Principal $principal -Force

Start-ScheduledTask -TaskName "GHubAudioSwitcher"
Write-Host "GHubAudioSwitcher is running. It will start automatically at every login."
