[CmdletBinding()]
param(
    [string]$Source = (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts\app'),
    [Parameter(Mandatory)][ValidateRange(1, [long]::MaxValue)][long]$Sequence,
    [Parameter(Mandatory,ParameterSetName='Publisher')][ValidatePattern('^[0-9A-Fa-f]{40}$')][string]$CertificateThumbprint,
    [Parameter(Mandatory,ParameterSetName='Local')][switch]$LocalPublisher,
    [string]$Output = (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts\update')
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression

$root = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
if (-not [IO.Path]::IsPathRooted($Source)) { $Source = Join-Path $root $Source }
if (-not [IO.Path]::IsPathRooted($Output)) { $Output = Join-Path $root $Output }
$Source = [IO.Path]::GetFullPath($Source)
$Output = [IO.Path]::GetFullPath($Output)
if (-not (Test-Path -LiteralPath $Source -PathType Container)) { throw "Source directory not found: $Source" }

if ($LocalPublisher) {
    $caller = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
    if (!$caller.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Local signing requires an administrator.' }
    $install = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'SudoMCP'
    $pin = [Security.Cryptography.X509Certificates.X509Certificate2]::new((Join-Path $install 'publisher.cer'))
    $cert = Get-Item -LiteralPath "Cert:\LocalMachine\My\$($pin.Thumbprint)"
    if ($cert.Subject -ne 'CN=SudoMCP Local Release' -or !$cert.Equals($pin)) { throw 'Local publisher does not match the installation.' }
    $pointer = Join-Path $install 'current.txt'
    if ((Test-Path -LiteralPath $pointer) -and $Sequence -le [long][IO.File]::ReadAllText($pointer)) { throw 'Choose a higher sequence.' }
} else {
    $cert = Get-Item -LiteralPath "Cert:\CurrentUser\My\$CertificateThumbprint" -ErrorAction Stop
}
if (-not $cert.HasPrivateKey) { throw 'The selected certificate has no private key.' }
$rsa = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($cert)
if (-not $rsa -or $rsa.KeySize -lt 2048) { throw 'An RSA signing key of at least 2048 bits is required.' }

$allowed = '^(SudoMcp\.(Host|Agent|Admin|Tray)\.(exe|dll|pdb|deps\.json|runtimeconfig\.json)|SudoMcp\.(Shared|Execution)\.(dll|pdb)|chime\.wav)$'
$files = @(Get-ChildItem -LiteralPath $Source -File | Where-Object Name -CMatch $allowed | Sort-Object Name)
$required = foreach ($entry in 'Host','Agent','Admin','Tray') {
    foreach ($extension in 'exe','dll','deps.json','runtimeconfig.json') { "SudoMcp.$entry.$extension" }
}
$required += 'SudoMcp.Shared.dll','SudoMcp.Execution.dll'
$present = @($files | ForEach-Object Name)
$missing = @($required | Where-Object { $_ -notin $present })
if ($missing.Count) { throw "Source is missing required files: $($missing -join ', ')" }
if (-not $files.Count) { throw 'No package files found.' }

$null = New-Item -ItemType Directory -Path $Output -Force
$token = [Guid]::NewGuid().ToString('N')
$stage = Join-Path $Output ".new-update-$token"
$null = New-Item -ItemType Directory -Path $stage
try {
    $zipPath = Join-Path $stage 'update.zip'
    $stream = [IO.MemoryStream]::new()
    try {
        $archive = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Create, $true)
        try {
            foreach ($file in $files) {
                $entry = $archive.CreateEntry($file.Name, [IO.Compression.CompressionLevel]::Optimal)
                $fileStream = [IO.File]::OpenRead($file.FullName)
                try {
                    $entryStream = $entry.Open()
                    try { $fileStream.CopyTo($entryStream) } finally { $entryStream.Dispose() }
                } finally { $fileStream.Dispose() }
            }
        } finally { $archive.Dispose() }
        $bytes = $stream.ToArray()
    } finally { $stream.Dispose() }

    $sha = [Security.Cryptography.SHA256]::Create()
    try { $hash = [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-', '') }
    finally { $sha.Dispose() }
    $message = "SudoMCP/v1`n$Sequence`n$hash`n"
    $data = [Text.Encoding]::ASCII.GetBytes($message)
    $signature = $rsa.SignData($data, [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)
    [IO.File]::WriteAllBytes($zipPath, $bytes)
    [IO.File]::WriteAllBytes((Join-Path $stage 'update.sig'), $signature)
    [IO.File]::WriteAllText((Join-Path $stage 'update.seq'), $Sequence.ToString([Globalization.CultureInfo]::InvariantCulture), [Text.Encoding]::ASCII)
    [IO.File]::WriteAllBytes((Join-Path $stage 'publisher.cer'), $cert.Export([Security.Cryptography.X509Certificates.X509ContentType]::Cert))

    foreach ($name in 'update.zip','update.sig','update.seq','publisher.cer') {
        Move-Item -LiteralPath (Join-Path $stage $name) -Destination (Join-Path $Output $name) -Force
    }
    Write-Output "Created update package in $Output (sequence $Sequence; SHA256 $hash)"
} finally {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
    $rsa.Dispose()
}
