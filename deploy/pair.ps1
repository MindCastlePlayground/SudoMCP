param(
    [string]$AliasName = "Messenger",
    [string]$EnvironmentPrefix = "MESSENGER_SERVER",
    [Parameter(Mandatory)][string]$SubmitUsers,
    [int]$Port = 9476
)
$ErrorActionPreference = "Stop"
$dir = Join-Path $env:LOCALAPPDATA "SudoMCP\remotes"
New-Item -ItemType Directory -Path $dir -Force | Out-Null
$subject = "CN=SudoMCP-$([Environment]::MachineName)-$env:USERNAME"
$pub = Join-Path $dir 'device.cer'
$previous = if (Test-Path -LiteralPath $pub) {
    [Security.Cryptography.X509Certificates.X509Certificate2]::new($pub).Thumbprint
}
$cert = Get-ChildItem Cert:\CurrentUser\My | Where-Object {
    ($_.Thumbprint -eq $previous -or $_.Subject -eq $subject) -and $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date).AddDays(7)
} | Sort-Object @{Expression={$_.Thumbprint -eq $previous};Descending=$true},@{Expression='NotAfter';Descending=$true} | Select-Object -First 1
if (-not $cert) {
    $cert = New-SelfSignedCertificate -Type Custom -Subject $subject -CertStoreLocation Cert:\CurrentUser\My -KeyAlgorithm RSA -KeyLength 3072 -KeyExportPolicy NonExportable -KeyUsage DigitalSignature -HashAlgorithm SHA256 -NotAfter (Get-Date).AddYears(2) -TextExtension @("2.5.29.37={text}1.3.6.1.5.5.7.3.2")
}
Export-Certificate -Cert $cert -FilePath $pub -Force | Out-Null
python -B (Join-Path $PSScriptRoot "install.py") --prefix $EnvironmentPrefix --name $AliasName --port $Port --users $SubmitUsers --public $pub
if ($LASTEXITCODE -ne 0) { throw "SudoMCP installation failed" }
