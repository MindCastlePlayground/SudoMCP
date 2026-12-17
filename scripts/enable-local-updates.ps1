#Requires -Version 5.1
#Requires -RunAsAdministrator
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'

# Enroll a local build machine without replacing the running desktop baseline.
# The private key must not be available to programs running at medium integrity.
$root = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'SudoMCP'
$pin = Join-Path $root 'publisher.cer'
$admin = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
$trusted = @($admin.Value, 'S-1-5-18')
$dir = Get-Item -LiteralPath $root -Force
for ($p = $dir; $p; $p = $p.Parent) {
    if ($p.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Unexpected link: $p" }
}
$acl = Get-Acl -LiteralPath $root
if ($acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -notin $trusted) { throw 'Untrusted install owner.' }
$write = [Security.AccessControl.FileSystemRights]'Write, Delete, DeleteSubdirectoriesAndFiles, ChangePermissions, TakeOwnership'
foreach ($rule in $acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])) {
    if ($rule.AccessControlType -eq 'Allow' -and ($rule.FileSystemRights -band $write) -and $rule.IdentityReference.Value -notin $trusted) {
        throw 'Installation must be writable only by Administrators and SYSTEM.'
    }
}
if (Test-Path -LiteralPath $pin) { throw 'A publisher is already pinned. Refusing to replace it.' }
if (Test-Path -LiteralPath (Join-Path $root 'current.txt')) { throw 'Existing release pointer without publisher. Repair the baseline first.' }
$hostFile = Get-Item -LiteralPath (Join-Path $root 'SudoMcp.Host.exe')
if ([version]$hostFile.VersionInfo.FileVersion -lt [version]'0.6.1.0') { throw 'Install a hot-update capable desktop baseline first.' }

$security = [Security.AccessControl.FileSecurity]::new()
$security.SetSecurityDescriptorSddlForm('O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)')
$cert = New-SelfSignedCertificate -Subject 'CN=SudoMCP Local Release' -Type CodeSigningCert `
    -CertStoreLocation 'Cert:\LocalMachine\My' -Provider 'Microsoft Software Key Storage Provider' `
    -KeyAlgorithm RSA -KeyLength 3072 -HashAlgorithm SHA256 -KeyExportPolicy NonExportable `
    -SecurityDescriptor $security -NotAfter (Get-Date).AddYears(5)
$temp = Join-Path $root ('.publisher-' + [guid]::NewGuid().ToString('N'))
try {
    $rsa = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($cert)
    if ($rsa -isnot [Security.Cryptography.RSACng] -or !$rsa.Key.IsMachineKey -or [int]$rsa.Key.ExportPolicy -ne 0) {
        throw 'Expected a non-exportable machine key.'
    }
    $keyPath = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) ('Microsoft\Crypto\Keys\' + $rsa.Key.UniqueName)
    Set-Acl -LiteralPath $keyPath -AclObject $security
    $keyAcl = Get-Acl -LiteralPath $keyPath
    if (!$keyAcl.AreAccessRulesProtected -or $keyAcl.GetOwner([Security.Principal.SecurityIdentifier]).Value -notin $trusted) {
        throw 'Unprotected signing key.'
    }
    foreach ($rule in $keyAcl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])) {
        if ($rule.AccessControlType -eq 'Allow' -and $rule.IdentityReference.Value -notin $trusted) {
            throw 'Unexpected access to signing key.'
        }
    }
    [IO.File]::WriteAllBytes($temp, $cert.Export([Security.Cryptography.X509Certificates.X509ContentType]::Cert))
    $fileAcl = Get-Acl -LiteralPath $temp
    $fileAcl.SetOwner($admin)
    Set-Acl -LiteralPath $temp -AclObject $fileAcl
    [IO.File]::Move($temp, $pin)
    Write-Output 'Local publisher pinned. No processes restarted.'
} finally {
    if ($rsa) { $rsa.Dispose() }
    if ([IO.File]::Exists($temp)) { [IO.File]::Delete($temp) }
}
