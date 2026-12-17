[CmdletBinding()]
param(
    [string]$Source = (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts\update')
)

$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'update.ps1') -Source $Source
