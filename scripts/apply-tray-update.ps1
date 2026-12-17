[CmdletBinding()]
param(
    [string]$Source = (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts\update'),
    [string]$Log,
    [string]$Task
)

$ErrorActionPreference = 'Stop'
if ($PSBoundParameters.ContainsKey('Log') -or $PSBoundParameters.ContainsKey('Task')) {
    throw 'Log and Task are no longer supported. Supply a complete signed update package with -Source.'
}
& (Join-Path $PSScriptRoot 'update.ps1') -Source $Source
