# SPDX-License-Identifier: GPL-3.0-only
# Only the Windows-hosted Actions test VM may run this synthetic desktop.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$App,
    [Parameter(Mandatory)][string]$DataDir,
    [Parameter(Mandatory)][string]$ReportDir
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:RUNNER_OS -ne 'Windows' -or $env:GITHUB_ACTIONS -ne 'true') {
    throw 'Disposable Windows runner required'
}
$dir = Join-Path $env:RUNNER_TEMP ('rdp-peer-' + [guid]::NewGuid().ToString('N'))
$null = New-Item $dir -ItemType Directory
$peer = $null
$cert = $null
$leaf = $null
$key = [Security.Cryptography.RSA]::Create(2048)
$env:RDPSYNC_TEST_RDP_PASSWORD = [guid]::NewGuid().ToString('N')
try {
    # The normal ActiveX authentication settings stay in effect. Trust only this
    # disposable non-CA loopback leaf, then remove that exact certificate.
    $request = [Security.Cryptography.X509Certificates.CertificateRequest]::new(
        'CN=127.0.0.1', $key, [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $names = [Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder]::new()
    $names.AddIpAddress([Net.IPAddress]::Loopback)
    $names.AddDnsName('127.0.0.1')
    $request.CertificateExtensions.Add($names.Build())
    $request.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509BasicConstraintsExtension]::new($false, $false, 0, $true))
    $usage = [Security.Cryptography.OidCollection]::new()
    $null = $usage.Add([Security.Cryptography.Oid]::new('1.3.6.1.5.5.7.3.1'))
    $request.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension]::new($usage, $false))
    $cert = $request.CreateSelfSigned([DateTimeOffset]::UtcNow.AddMinutes(-1), [DateTimeOffset]::UtcNow.AddMinutes(15))
    [IO.File]::WriteAllText((Join-Path $dir 'peer.pem'), $cert.ExportCertificatePem())
    [IO.File]::WriteAllText((Join-Path $dir 'peer-key.pem'), $key.ExportPkcs8PrivateKeyPem())
    $leaf = [Security.Cryptography.X509Certificates.X509Certificate2]::new($cert.RawData)
    $store = [Security.Cryptography.X509Certificates.X509Store]::new('Root','LocalMachine')
    try { $store.Open('ReadWrite'); $store.Add($leaf) } finally { $store.Close() }

    & (Join-Path $PSScriptRoot 'New-TestFrame.ps1') -Directory $dir
    & (Join-Path $PSScriptRoot 'New-TestFrame.ps1') -Directory $dir -AfterKey
    $binary = Join-Path $env:RUNNER_TEMP 'rdpsync-cargo\debug\examples\rdpsync_loopback.exe'
    $peer = Start-Process -FilePath $binary -WorkingDirectory $dir -NoNewWindow -PassThru
    $ready = $false
    for ($n = 0; $n -lt 30; $n++) {
        if ($peer.HasExited) { throw "RDP fixture exited before accepting connections ($($peer.ExitCode))." }
        if (Get-NetTCPConnection -OwningProcess $peer.Id -State Listen -LocalAddress '127.0.0.1' -LocalPort 33939 -ErrorAction SilentlyContinue) {
            $ready = $true
            break
        }
        Start-Sleep -Milliseconds 250
    }
    if (!$ready) { throw 'RDP fixture did not bind its loopback socket.' }
    $classPath = Join-Path $env:RUNNER_TEMP 'rdpsync-ssh-jars\*'
    java --class-path "$classPath" windows/fixtures/ssh/WindowsSshFixture.java "$App" "$DataDir" "$ReportDir"
    $desktopExit = $LASTEXITCODE
    $active = Test-Path (Join-Path $dir 'rdp-active')
    $keySeen = Test-Path (Join-Path $dir 'rdp-key')
    $tpkt = Join-Path $dir 'rdp-x224'
    $count = if (Test-Path $tpkt) { [int][IO.File]::ReadAllText($tpkt) } else { 0 }
    Write-Host "RDP peer observed a $count-byte TPKT/X.224 request, active display=$active, matching key=$keySeen"
    $path = Join-Path $ReportDir 'ui-acceptance-report.json'
    if (Test-Path $path) {
        $report = Get-Content $path -Raw | ConvertFrom-Json -AsHashtable
        $report.rdpPeer = @{
            x224RequestBytes = $count
            activeDisplay = $active
            expectedKey = $keySeen
            connectionError = Test-Path (Join-Path $dir 'rdp-error')
        }
        $report | ConvertTo-Json -Depth 12 | Set-Content $path -Encoding utf8
    }
    if ($desktopExit -ne 0 -or $count -lt 11 -or !$active -or !$keySeen) { throw "Desktop peer acceptance failed ($desktopExit)." }
} finally {
    $env:RDPSYNC_TEST_RDP_PASSWORD = $null
    if ($peer -and !$peer.HasExited) { $peer.Kill(); $peer.WaitForExit() }
    if ($leaf) {
        try { $store.Open('ReadWrite'); $store.Remove($leaf) } finally { $store.Close(); $leaf.Dispose() }
    }
    if ($cert) { $cert.Dispose() }
    $key.Dispose()
    [IO.Directory]::Delete($dir, $true)
}
