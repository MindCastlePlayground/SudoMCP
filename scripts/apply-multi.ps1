# Upgrade only the interactive tray and stdio entry; existing brokers and workers keep their connections.
param([string]$Source = (Join-Path $PSScriptRoot '..\artifacts\multi'), [switch]$TrayOnly)
$ErrorActionPreference = 'Stop'
$target = Join-Path $env:ProgramFiles 'PwshMCP'
$tray = Join-Path $target 'PwshMcp.Tray.exe'
$task = 'TaskHub Daemon pwshmcp'
$backup = Join-Path $target ('backup-multi-' + (Get-Date -Format yyyyMMdd-HHmmss))
$bases = @('PwshMcp.Tray')
if (-not $TrayOnly) { $bases += 'PwshMcp.Agent' }
$files = foreach ($base in $bases) {
    foreach ($suffix in 'exe','dll','pdb','deps.json','runtimeconfig.json') { "$base.$suffix" }
}
function Get-PwshTrayProcess {
    Get-Process -Name 'PwshMcp.Tray' -ErrorAction SilentlyContinue | Where-Object Path -eq $tray
}
function Stop-PwshTray {
    if ((Get-ScheduledTask -TaskName $task).State -eq 'Running') { Stop-ScheduledTask -TaskName $task }
    $daemon = Get-CimInstance Win32_Process -Filter "Name='taskhub-daemon-host.exe'" |
        Where-Object { $_.CommandLine -like '*pwshmcp.toml*' }
    foreach ($d in $daemon) { Stop-Process -Id $d.ProcessId -Force -ErrorAction SilentlyContinue }
    foreach ($proc in (Get-PwshTrayProcess)) {
        Stop-Process -InputObject $proc -Force
        if (-not $proc.WaitForExit(8000)) { throw 'Tray did not exit' }
    }
}
function Start-PwshTray {
    Start-ScheduledTask -TaskName $task
    $limit = (Get-Date).AddSeconds(24)
    do {
        Start-Sleep -Milliseconds 600
        $proc = Get-PwshTrayProcess
        if ($proc) {
            Start-Sleep -Seconds 2
            if (Get-PwshTrayProcess) { Write-Output "Tray running $($proc.Id)"; return }
        }
    } while ((Get-Date) -lt $limit)
    throw 'Tray daemon did not restart the tray'
}
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Requires the installed admin executor'
}
$null = Get-ScheduledTask -TaskName $task
foreach ($name in $files) {
    if (-not (Test-Path -LiteralPath (Join-Path $Source $name) -PathType Leaf)) { throw "Missing $name" }
}
New-Item -ItemType Directory -Path $backup | Out-Null
Write-Output "Backup $backup"
foreach ($name in $files) {
    $path = Join-Path $target $name
    if (Test-Path -LiteralPath $path) { Copy-Item -LiteralPath $path -Destination $backup }
}
try {
    Stop-PwshTray
    foreach ($name in $files) {
        $src = Join-Path $Source $name
        $dest = Join-Path $target $name
        Copy-Item -LiteralPath $src -Destination $dest -Force
        if ((Get-FileHash -LiteralPath $src).Hash -ne (Get-FileHash -LiteralPath $dest).Hash) { throw "Copy mismatch $name" }
    }
    Start-PwshTray
    Write-Output "Installed $((Get-Item -LiteralPath $tray).VersionInfo.ProductVersion)"
} catch {
    $cause = $_
    Stop-PwshTray
    foreach ($saved in (Get-ChildItem -LiteralPath $backup -File)) {
        Copy-Item -LiteralPath $saved.FullName -Destination $target -Force
    }
    Start-PwshTray
    throw $cause
}
