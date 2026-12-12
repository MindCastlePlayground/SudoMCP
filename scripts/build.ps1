param([ValidateSet('Debug','Release')][string]$Configuration='Release',[string]$Output='artifacts\app')
$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
$out=if([IO.Path]::IsPathRooted($Output)){$Output}else{Join-Path $root $Output}
dotnet publish (Join-Path $root 'src\SudoMcp.Host\SudoMcp.Host.csproj') -m:1 -c $Configuration -o $out --nologo -v quiet
if($LASTEXITCODE -ne 0){throw 'Host publish failed'}
# The Host and Agent builds share an SDK project. Publish them separately so the SDK
# cannot prune the other entry point as a stale file from a prior publish.
$agentDir=Join-Path $root "artifacts\agent-$Configuration"
dotnet publish (Join-Path $root 'src\SudoMcp.Host\SudoMcp.Host.csproj') -p:AgentEntry=true -m:1 -c $Configuration -o $agentDir --nologo -v quiet
if($LASTEXITCODE -ne 0){throw 'Agent entry publish failed'}
Copy-Item -Path (Join-Path $agentDir 'SudoMcp.Agent.*') -Destination $out -Force
dotnet publish (Join-Path $root 'src\SudoMcp.Admin\SudoMcp.Admin.csproj') -m:1 -c $Configuration -o $out --nologo -v quiet
if($LASTEXITCODE -ne 0){throw 'Admin launcher publish failed'}
dotnet publish (Join-Path $root 'src\SudoMcp.Tray\SudoMcp.Tray.csproj') -m:1 -c $Configuration -o $out --nologo -v quiet
if($LASTEXITCODE -ne 0){throw 'Tray publish failed'}
foreach ($entry in 'Host','Admin','Tray','Agent') {
    foreach ($ext in 'exe','dll','deps.json','runtimeconfig.json') {
        if (-not (Test-Path -LiteralPath (Join-Path $out "SudoMcp.$entry.$ext") -PathType Leaf)) { throw "Incomplete publish: SudoMcp.$entry.$ext" }
    }
}
Get-ChildItem -LiteralPath $out -File | ForEach-Object { [pscustomobject]@{Name=$_.Name;SHA256=(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash} } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $root 'artifacts\manifest.json') -Encoding utf8
Write-Output $out
