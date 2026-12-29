# Run under Windows PowerShell or pwsh. All certificate operations are local test doubles.
$ErrorActionPreference = 'Stop'
$scriptFile = Join-Path $PSScriptRoot '../../scripts/renew-certificate.ps1'
$parameters = @{ DnsName = 'office.example.com'; Template = 'ProxyTls' }
$fake = @{ submitted = 0; retrieved = 0; personal = @(); waiting = @(); selected = $null; status = 0 }
$testCertificate = [pscustomobject]@{
    NotBefore = (Get-Date).AddDays(-1)
    NotAfter = (Get-Date).AddDays(60)
    Thumbprint = 'IssuedTest'
}
function Get-Item($LiteralPath) {
    if ((Split-Path -Leaf $LiteralPath) -ne 'ReverseProxy.exe') { throw 'Unexpected executable.' }
    [pscustomobject]@{ FullName = 'Invoke-FixtureProxy' }
}
function Invoke-FixtureProxy {
    if (($args -join ' ') -ne "certificate --host $($parameters.DnsName)") { throw 'Unexpected lookup.' }
    Set-Variable -Scope 1 -Name LASTEXITCODE -Value $fake.status -WhatIf:$false
    @{ thumbprint = $fake.selected } | ConvertTo-Json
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
        $fake.selected = $testCertificate.Thumbprint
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
$fake.status = 2
try {
    & $scriptFile @parameters
    throw 'An incompatible executable did not stop enrollment.'
} catch {
    if ($_.Exception.Message -notlike 'Certificate lookup failed*') { throw }
}
$fake.status = 0
$testCertificate.NotBefore = (Get-Date).AddDays(-60)
$testCertificate.NotAfter = (Get-Date).AddDays(1)
# The CLI selected the trusted certificate. A longer-lived duplicate must not mask it.
$fake.personal += [pscustomobject]@{
    NotBefore = (Get-Date).AddDays(-1)
    NotAfter = (Get-Date).AddDays(90)
    Thumbprint = 'Untrusted'
}
& $scriptFile @parameters
if ($fake.submitted -ne 2) { throw 'Expiring certificate missed.' }
Write-Output 'Certificate workflow tests passed.'
