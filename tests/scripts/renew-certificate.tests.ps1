# Run under Windows PowerShell or pwsh. All certificate operations are local test doubles.
$ErrorActionPreference = 'Stop'
$scriptFile = Join-Path $PSScriptRoot '../../scripts/renew-certificate.ps1'
$parameters = @{ DnsName = 'office.example.com'; Template = 'ProxyTls' }
$fake = @{ submitted = 0; retrieved = 0; personal = @(); waiting = @() }
$testCertificate = [pscustomobject]@{
    HasPrivateKey = $true
    DnsNameList = @([pscustomobject]@{ Punycode = $parameters.DnsName })
    Extensions = @([pscustomobject]@{
        Oid = [pscustomobject]@{ Value = '2.5.29.37' }
        EnhancedKeyUsages = @([pscustomobject]@{ Value = '1.3.6.1.5.5.7.3.1' })
    })
    NotBefore = (Get-Date).AddDays(-1)
    NotAfter = (Get-Date).AddDays(60)
    Thumbprint = 'IssuedTest'
}
function Get-ChildItem($LiteralPath) {
    if ($LiteralPath -eq 'Cert:\LocalMachine\My') { return $fake.personal }
    if ($LiteralPath -eq 'Cert:\LocalMachine\Request') { return $fake.waiting }
    throw 'Unexpected store.'
}
function Get-Certificate($Template, $SubjectName, $DnsName, $CertStoreLocation, $Request) {
    if ($Request) {
        $fake.retrieved++
        $fake.personal = @($testCertificate)
        $fake.waiting = @()
        return @{ Status = 'Issued'; Certificate = $testCertificate }
    }
    if ($DnsName -ne $parameters.DnsName -or $Template -ne 'ProxyTls' -or $CertStoreLocation -ne 'Cert:\LocalMachine\My') {
        throw 'Incorrect enrollment arguments.'
    }
    $fake.submitted++
    $fake.waiting = @([pscustomobject]@{ Subject = $SubjectName })
    return @{ Status = 'Pending' }
}
& $scriptFile @parameters -WhatIf
if ($fake.submitted) { throw 'Dry run attempted enrollment.' }
& $scriptFile @parameters
& $scriptFile @parameters
& $scriptFile @parameters
if ($fake.submitted -ne 1 -or $fake.retrieved -ne 1) { throw 'Pending request or current certificate mishandled.' }
$testCertificate.NotBefore = (Get-Date).AddDays(-60)
$testCertificate.NotAfter = (Get-Date).AddDays(1)
& $scriptFile @parameters
if ($fake.submitted -ne 2) { throw 'Expiring certificate missed.' }
Write-Output 'Certificate workflow tests passed.'
