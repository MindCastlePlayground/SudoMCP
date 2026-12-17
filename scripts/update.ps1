#Requires -Version 7.4
[CmdletBinding()]
param([string]$Source = (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts\update'))
$ErrorActionPreference = 'Stop'

$root = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
if (-not [IO.Path]::IsPathRooted($Source)) { $Source = Join-Path $root $Source }
$Source = [IO.Path]::GetFullPath($Source)
foreach ($name in 'update.zip','update.sig','update.seq') {
    if (-not (Test-Path -LiteralPath (Join-Path $Source $name) -PathType Leaf)) { throw "Missing update file: $name" }
}

$install = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'SudoMCP'
$hostExe = Join-Path $install 'SudoMcp.Host.exe'
if (-not (Test-Path -LiteralPath $hostExe -PathType Leaf)) { throw "Installed updater not found: $hostExe" }
if (-not (Test-Path -LiteralPath (Join-Path $install 'publisher.cer') -PathType Leaf)) {
    throw 'Missing publisher.cer. Enroll a compatible local build machine with enable-local-updates.ps1 or install a trusted publisher. No files replaced.'
}
if (-not ('SudoMcp.Shared.AdminClient' -as [type])) { Add-Type -Path (Join-Path $install 'SudoMcp.Shared.dll') }
$coordinator = [SudoMcp.Shared.AdminClient]::new()
function Get-SudoMcpRelease {
    $reply = $coordinator.SendAsync([SudoMcp.Shared.AdminRequest]::new(),[Threading.CancellationToken]::None).GetAwaiter().GetResult()
    if (!$reply.Ok -or !$reply.Ready -or $null -eq $reply.Release) { throw 'Administrator coordinator is not ready for hot updates.' }
    return $reply.Release
}
function Test-SudoMcpTray([string]$Directory) {
    $exe = Join-Path $Directory 'SudoMcp.Tray.exe'
    foreach ($proc in Get-Process -Name SudoMcp.Tray -ErrorAction SilentlyContinue) {
        if ($proc.SessionId -eq [Diagnostics.Process]::GetCurrentProcess().SessionId -and $proc.Path -eq $exe) { return $true }
    }
    return $false
}
$before = Get-SudoMcpRelease
$previous = if ($before -eq '0') { $install } else { Join-Path $install "releases\$before" }
$hadTray = Test-SudoMcpTray $previous
$updatesRoot = [IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA 'SudoMCP\updates'))
$null = New-Item -ItemType Directory -Path $updatesRoot -Force
$id = [Guid]::NewGuid().ToString('N').ToLowerInvariant()
$destination = [IO.Path]::GetFullPath((Join-Path $updatesRoot $id))
$prefix = $updatesRoot.TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
if (-not $destination.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) -or $id -notmatch '^[0-9a-f]{32}$') {
    throw 'Generated update path failed its safety check.'
}
$temp = Join-Path $updatesRoot ('.stage-' + $id)

try {
    $null = New-Item -ItemType Directory -Path $temp
    foreach ($name in 'update.zip','update.sig','update.seq') {
        $sourceFile = Join-Path $Source $name
        $stagedFile = Join-Path $temp $name
        Copy-Item -LiteralPath $sourceFile -Destination $stagedFile
        if ((Get-FileHash -LiteralPath $sourceFile -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $stagedFile -Algorithm SHA256).Hash) {
            throw "Copy verification failed: $name"
        }
    }
    $sequence = [IO.File]::ReadAllText((Join-Path $temp 'update.seq'))
    if ($sequence -cnotmatch '\A[1-9][0-9]{0,18}\z' -or [long]$sequence -le [long]$before) { throw 'Update sequence must increase.' }
    [IO.Directory]::Move($temp, $destination)
    Write-Output "Starting installed updater for package $id"
    $lines = @(& $hostExe 'update' $id 2>&1 | ForEach-Object { $_.ToString() })
    $exitCode = $LASTEXITCODE
    foreach ($line in $lines) { Write-Output $line }
    if ($exitCode -ne 0) { throw "Updater exited with code $exitCode. Check current.txt before retrying. No automatic retry." }
    if ((Get-SudoMcpRelease) -ne $sequence) { throw 'Coordinator did not confirm the requested release.' }
    if ($hadTray) {
        $next = Join-Path $install "releases\$sequence"
        $until = [DateTime]::UtcNow.AddSeconds(45)
        while (!(Test-SudoMcpTray $next)) {
            if ([DateTime]::UtcNow -ge $until) { throw "Release $sequence activated, tray handoff not confirmed. Do not resubmit." }
            Start-Sleep -Milliseconds 500
        }
        $reply = '{"op":"snapshot"}' | & $hostExe ctl | ConvertFrom-Json
        if ($LASTEXITCODE -ne 0 -or !$reply.ok) { throw "Release $sequence activated, broker health unknown." }
    }
    Write-Output "Release $sequence confirmed by the installed coordinator. Tray switch checked: $hadTray."
} finally {
    foreach ($path in $temp, $destination) {
        if (-not (Test-Path -LiteralPath $path)) { continue }
        $full = [IO.Path]::GetFullPath($path)
        if ($full.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) -and
            ([IO.Path]::GetFileName($full) -eq $id -or [IO.Path]::GetFileName($full) -eq ('.stage-' + $id))) {
            Remove-Item -LiteralPath $full -Recurse -Force
        }
    }
}
