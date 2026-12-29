#Requires -Version 5.1
# Exercise only the installer functions under test. Never run the elevated script or contact Windows services.
Set-StrictMode -Version 2
$ErrorActionPreference = 'Stop'
$scriptPath = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../scripts/install.ps1')).Path
$tokens = $errors = $null
$tree = [Management.Automation.Language.Parser]::ParseFile($scriptPath, [ref]$tokens, [ref]$errors)
if ($errors) { throw $errors[0].Message }
foreach ($name in 'Start-Proxy', 'Test-RecoveryNeeded', 'Install-Program', 'Install-SupportFiles') {
    $function = $tree.Find({
        param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
    }, $false)
    . ([scriptblock]::Create($function.Extent.Text))
}

$ServiceName = 'HyProxyTest'
$ProgramFolder = Join-Path ([IO.Path]::GetTempPath()) ('HyProxy installer ' + [guid]::NewGuid().ToString('N'))
$PackageFolder = $DataFolder = $ProgramFolder
$Exe = Join-Path $ProgramFolder 'app'
$PreviousExe = Join-Path $ProgramFolder 'previous'
$IncomingExe = Join-Path $ProgramFolder 'incoming'
$helper = Join-Path $ProgramFolder 'renew-certificate.ps1'
$service = [pscustomobject]@{ State = 'Running' }
$listen = [pscustomobject]@{ adminPort = 9900 }
$ports = @(
    [pscustomobject]@{ Name = 'admin page'; Number = 9900; Address = '127.0.0.1' }
    [pscustomobject]@{ Name = 'IPv6 admin page'; Number = 9900; Address = '::1' }
    [pscustomobject]@{ Name = 'HTTP'; Number = 80; Address = '*' }
    [pscustomobject]@{ Name = 'HTTPS'; Number = 0; Address = '*' }
)
$busy = @()

function Get-ProxyVersion($Program) { [IO.File]::ReadAllText($Program) }
function Stop-Service { $fake.running = $null }
function Start-Service {
    $fake.running = Get-ProxyVersion $Exe
    if ($failure -eq 'rollback') { throw 'Service unavailable.' }
    if ($failure -eq 'start' -and $fake.running -eq '2.0.0') { throw 'Cannot start.' }
}
function New-Service { throw 'Unexpected service creation.' }
function Invoke-Tool { if ($failure -eq 'sc') { throw 'Could not set service options.' } }
function Start-Sleep {}
function Get-CimInstance {
    $path = if ($failure -eq 'path' -and $fake.running -eq '2.0.0') { 'Other' } else { $Exe }
    [pscustomobject]@{ ProcessId = 42; State = 'Running'; PathName = '"'+$path+'"' }
}
function Get-NetTCPConnection($OwningProcess, $State) {
    if ($OwningProcess -ne 42 -or $State -ne 'Listen') { throw 'Incorrect process filter.' }
    if ($fake.running -eq '2.0.0' -and $failure -eq 'ownership') { return }
    [pscustomobject]@{ LocalAddress = '127.0.0.1'; LocalPort = 9900 }
    if ($fake.running -eq '2.0.0' -and $failure -eq 'ipv6') { return }
    [pscustomobject]@{ LocalAddress = '::1'; LocalPort = 9900 }
    if ($fake.running -eq '2.0.0' -and $failure -eq 'public') { return }
    [pscustomobject]@{ LocalAddress = '::'; LocalPort = 80 }
}
function Invoke-RestMethod($Uri, [switch]$UseBasicParsing, $TimeoutSec, $MaximumRedirection) {
    if ($Uri -ne 'http://127.0.0.1:9900/api/hello' -or $MaximumRedirection -ne 0) { throw 'Wrong probe.' }
    if ($fake.running -eq '2.0.0') {
        $fake.probes++
        if ($failure -eq 'unrelated') { return 'HTTP 200' }
        if ($failure -eq 'version') { return [pscustomobject]@{ version = '1.0.0'; passwordSet = $true } }
    }
    [pscustomobject]@{ version = $fake.running; passwordSet = $true }
}
function Move-Item($LiteralPath, $Destination, [switch]$Force) {
    if ($failure -eq 'first move' -and $LiteralPath -eq $Exe) { throw 'First move failed.' }
    if ($failure -eq 'second move' -and $LiteralPath -eq $IncomingExe) { throw 'Second move failed.' }
    [IO.File]::Move($LiteralPath, $Destination)
}
function Copy-Item($LiteralPath, $Destination, [switch]$Force) {
    if ($failure -eq 'helper' -and $Destination -like '*README.md') { throw 'Helper copy failed.' }
    [IO.File]::WriteAllText($Destination, 'new')
}
function Unblock-File {}

$lastGood = Join-Path $DataFolder 'config.last-good.json'
$backups = Join-Path $DataFolder 'backups'
$docs = Join-Path $ProgramFolder 'docs'
try {
    [void][IO.Directory]::CreateDirectory($docs)
    if (!(Test-RecoveryNeeded)) { throw 'Missing settings on an existing service must stop installation.' }
    & {
        $service = $null
        if (Test-RecoveryNeeded) { throw 'New installations may initialize.' }
        [IO.File]::WriteAllText($lastGood, '{}')
        if (!(Test-RecoveryNeeded)) { throw 'Last good settings missed.' }
        [IO.File]::Delete($lastGood)
        [void][IO.Directory]::CreateDirectory($backups)
        if (!(Test-RecoveryNeeded)) { throw 'Backups missed.' }
    }

    foreach ($failure in 'first move', 'second move', 'sc', 'start', 'path', 'ownership', 'ipv6', 'public', 'unrelated', 'version', 'helper', 'rollback', 'none') {
        $fake = @{ running = '1.0.0'; probes = 0 }
        [IO.File]::WriteAllText($Exe, '1.0.0')
        [IO.File]::WriteAllText($IncomingExe, '2.0.0')
        [IO.File]::WriteAllText($helper, 'old')
        try {
            Install-Program
            if ($failure -ne 'none' -or $fake.running -ne '2.0.0' -or [IO.File]::ReadAllText($helper) -ne 'new') {
                throw "Unexpected upgrade result ($failure)."
            }
        }
        catch {
            if ($failure -eq 'rollback' -and $_.Exception.Message -like '*Rollback also failed*' -and (Get-ProxyVersion $Exe) -eq '1.0.0') {
                continue
            }
            if ($failure -eq 'none' -or $_.Exception.Message -notlike '*Restored the previous version*') { throw }
            if ((Get-ProxyVersion $Exe) -ne '1.0.0' -or $fake.running -ne '1.0.0' -or [IO.File]::ReadAllText($helper) -ne 'old') {
                throw "Rollback failed ($failure)."
            }
            if ($failure -in 'ownership', 'path' -and $fake.probes) { throw 'Contacted an unrelated listener.' }
        }
    }
    Write-Output 'Installer checks passed.'
}
finally {
    foreach ($file in 'app', 'previous', 'incoming', 'uninstall.ps1', 'renew-certificate.ps1', 'README.md', 'docs\sync.md', 'config.last-good.json') {
        [IO.File]::Delete((Join-Path $ProgramFolder $file))
    }
    foreach ($path in $backups, $docs, $ProgramFolder) {
        if ([IO.Directory]::Exists($path)) { [IO.Directory]::Delete($path) }
    }
}
