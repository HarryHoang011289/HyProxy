<#
.SYNOPSIS
Enroll or renew an exact DNS name through the machine's configured Windows enrollment policy.
Run once per day for each approved name. No certificate is removed. Use -WhatIf for a dry run.
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)][ValidateLength(1,253)]
    [ValidatePattern('^(?:[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\.)+[a-zA-Z]{2,63}$')]
    [string]$DnsName,
    [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string]$Template,
    [ValidateRange(1,365)][int]$RenewDays = 30
)
$ErrorActionPreference = 'Stop'
$now = Get-Date
$store = 'Cert:\LocalMachine\My'

function Test-ProxyCertificate($Certificate) {
    $eku = $Certificate.Extensions | Where-Object { $_.Oid.Value -eq '2.5.29.37' }
    $Certificate.HasPrivateKey -and
        ($Certificate.DnsNameList.Punycode -contains $DnsName) -and
        ($eku.EnhancedKeyUsages.Value -contains '1.3.6.1.5.5.7.3.1') -and
        $Certificate.NotBefore -le $now -and $Certificate.NotAfter -gt $now
}

$current = Get-ChildItem -LiteralPath $store | Where-Object { Test-ProxyCertificate $_ } |
    Sort-Object -Property NotAfter -Descending | Select-Object -First 1

if ($current) {
    # Avoid re-enrolling every day for short-lived certificates.
    $window = [Math]::Min([double]$RenewDays, ($current.NotAfter - $current.NotBefore).TotalDays / 4)
    if ($current.NotAfter -gt $now.AddDays($window)) {
        Write-Output "$DnsName is covered until $($current.NotAfter)."
        return
    }
}

# Resume a pending request instead of submitting another one on every run.
$pending = @(Get-ChildItem -LiteralPath 'Cert:\LocalMachine\Request' |
    Where-Object { $_.Subject -eq "CN=$DnsName" })
if ($pending.Count -gt 1) { throw "Several pending requests for $DnsName. Review them in certlm.msc." }
if (!$PSCmdlet.ShouldProcess($DnsName, "Enroll a server certificate using $Template")) { return }

if ($pending.Count -eq 1) {
    $result = Get-Certificate -Request $pending[0]
} else {
    $result = Get-Certificate -Template $Template -SubjectName "CN=$DnsName" -DnsName $DnsName -CertStoreLocation $store
}
if ($result.Status -eq 'Pending') {
    Write-Warning "The request for $DnsName is awaiting approval. It will be checked again on the next run."
    return
}
if ($result.Status -ne 'Issued') { throw "Enrollment failed for $DnsName ($($result.Status))." }
$issued = Get-ChildItem -LiteralPath $store | Where-Object { $_.Thumbprint -eq $result.Certificate.Thumbprint }
if (!$issued -or !(Test-ProxyCertificate $issued)) {
    throw "Check the issued certificate for $DnsName in certlm.msc. It needs a valid server key and DNS name."
}
Write-Output "Installed a certificate for $DnsName valid until $($issued.NotAfter)."
