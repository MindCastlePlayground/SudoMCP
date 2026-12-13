[CmdletBinding()]
param([string]$Source = (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts\update'))
$ErrorActionPreference = 'Stop'

$root = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
if (-not [IO.Path]::IsPathRooted($Source)) { $Source = Join-Path $root $Source }
$Source = [IO.Path]::GetFullPath($Source)
foreach ($name in 'update.zip','update.sig','update.seq') {
    if (-not (Test-Path -LiteralPath (Join-Path $Source $name) -PathType Leaf)) { throw "Missing update file: $name" }
}

$install = Join-Path $env:ProgramFiles 'SudoMCP'
$hostExe = Join-Path $install 'SudoMcp.Host.exe'
if (-not (Test-Path -LiteralPath $hostExe -PathType Leaf)) { throw "Installed updater not found: $hostExe" }
if (-not (Test-Path -LiteralPath (Join-Path $install 'publisher.cer') -PathType Leaf)) {
    throw 'Hot updates are not configured. Install the desktop baseline once with -PublisherCertificate before updating.'
}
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
    [IO.Directory]::Move($temp, $destination)
    Write-Output "Starting installed updater for package $id"
    $lines = @(& $hostExe 'update' $id 2>&1 | ForEach-Object { $_.ToString() })
    $exitCode = $LASTEXITCODE
    foreach ($line in $lines) { Write-Output $line }
    if ($exitCode -ne 0) { throw "Updater exited with code $exitCode." }
    Write-Output 'Updater completed successfully.'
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
