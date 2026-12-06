#requires -Version 7.0
$ErrorActionPreference = 'Stop'
$dir = Join-Path $HOME '.aspnet/anonymous-survey'
$cert = Join-Path $dir 'localhost.crt'
$key = Join-Path $dir 'localhost.key'
if ((Test-Path $cert) -and (Test-Path $key)) {
    Write-Host "Existing certificate in $dir"
    return
}
if ((Test-Path $cert) -or (Test-Path $key)) { throw "Incomplete certificate pair in $dir" }
[IO.Directory]::CreateDirectory($dir) | Out-Null
$rsa = [Security.Cryptography.RSA]::Create(2048)
try {
    $req = [Security.Cryptography.X509Certificates.CertificateRequest]::new(
        'CN=localhost', $rsa, [Security.Cryptography.HashAlgorithmName]::SHA256,
        [Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $san = [Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder]::new()
    $san.AddDnsName('localhost')
    $san.AddIpAddress([Net.IPAddress]::Loopback)
    $req.CertificateExtensions.Add($san.Build())
    $now = [DateTimeOffset]::UtcNow
    $leaf = $req.CreateSelfSigned($now.AddMinutes(-5), $now.AddDays(365))
    [IO.File]::WriteAllText($key, $rsa.ExportPkcs8PrivateKeyPem())
    [IO.File]::WriteAllText($cert, $leaf.ExportCertificatePem())
    Write-Host "Local certificate in $dir"
} finally {
    $rsa.Dispose()
}
