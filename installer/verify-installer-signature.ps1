param(
    [Parameter(Mandatory)][string]$InstallerPath,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-fA-F]{64}\z')][string]$ExpectedSignerSha256
)

$ErrorActionPreference = 'Stop'
$signature = Get-AuthenticodeSignature -LiteralPath $InstallerPath
if ($signature.Status -ne 'Valid' -or $signature.SignatureType -ne 'Authenticode' -or $null -eq $signature.SignerCertificate) {
    throw 'The installer does not have a valid Authenticode signature.'
}

$sha256 = [System.Security.Cryptography.SHA256]::Create()
try {
    $actual = [BitConverter]::ToString($sha256.ComputeHash($signature.SignerCertificate.RawData)).Replace('-', '')
    if ($actual -ine $ExpectedSignerSha256) {
        throw 'The installer was signed by a different publisher certificate.'
    }
} finally { $sha256.Dispose() }
