param(
    [Parameter(Mandatory)][string]$PrivateKey,
    [string]$Folder = "$PSScriptRoot\..\publish"
)
$ErrorActionPreference = 'Stop'
$path = Join-Path $Folder 'Collivon-Setup-x64.msi'
$version = [string]([xml](Get-Content -Raw -LiteralPath "$PSScriptRoot\Product.wxs")).Wix.Package.Version
$hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash
$rsa = [Security.Cryptography.RSA]::Create()
try {
    $rsa.ImportFromPem([IO.File]::ReadAllText((Resolve-Path -LiteralPath $PrivateKey).Path))
    $bytes = [Text.Encoding]::UTF8.GetBytes("$version|$hash")
    $signature = $rsa.SignData($bytes, [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pss)
    @{Version=$version; Hash=$hash; Signature=[Convert]::ToBase64String($signature)} |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $Folder 'release.json') -Encoding utf8
    [Convert]::ToBase64String($rsa.ExportSubjectPublicKeyInfo())
} finally { $rsa.Dispose() }
