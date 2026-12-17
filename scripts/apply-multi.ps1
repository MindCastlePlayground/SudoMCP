[CmdletBinding()]
param(
    [string]$Source = (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts\update'),
    [switch]$TrayOnly
)

$ErrorActionPreference = 'Stop'
if ($PSBoundParameters.ContainsKey('TrayOnly')) {
    throw 'TrayOnly is no longer supported. Supply a complete signed update package with -Source.'
}
& (Join-Path $PSScriptRoot 'update.ps1') -Source $Source
