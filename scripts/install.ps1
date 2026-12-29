#Requires -Version 5.1
#Requires -PSEdition Desktop
#Requires -RunAsAdministrator

<#
.SYNOPSIS
Installs the reverse proxy on this Windows server, or updates it.

.DESCRIPTION
First checks that the ports are free. If another program, such as IIS, already uses one of them, the script says
which one it is and changes nothing.

To update, run the install.ps1 of the new version without any parameters. Settings, password and logs stay.

.PARAMETER Allow
Who may use the proxy: addresses (10.0.0.25), blocks (10.0.0.0/8) or ranges (10.0.0.10-10.0.0.50), separated by
commas. Without it, only this server itself can connect until you allow addresses on the admin page.

.PARAMETER HttpPort
The port for http://. 0 switches it off.

.PARAMETER HttpsPort
The port for https://. 0 switches it off.

.PARAMETER AdminPort
The port of the admin page, which can only be opened on this server.

.PARAMETER Address
The only IP address of this server to listen on, to leave the others to another program. * means all of them.

.PARAMETER CheckPorts
Only checks the ports and changes nothing.

.EXAMPLE
powershell -ExecutionPolicy Bypass -File .\install.ps1 -CheckPorts

.EXAMPLE
powershell -ExecutionPolicy Bypass -File .\install.ps1 -Allow 10.0.0.0/8,192.168.1.20
#>
[CmdletBinding(PositionalBinding = $false)]
param(
    [string[]] $Allow = @(),
    [ValidateRange(0, 65535)] [int] $HttpPort = 80,
    [ValidateRange(0, 65535)] [int] $HttpsPort = 443,
    [ValidateRange(1, 65535)] [int] $AdminPort = 9900,
    [string] $Address = '*',
    [switch] $CheckPorts
)

Set-StrictMode -Version 2
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$ServiceName = 'ReverseProxy'
$NewExe = Join-Path $PSScriptRoot 'ReverseProxy.exe'
$ProgramFolder = Join-Path $env:ProgramFiles 'ReverseProxy'
$Exe = Join-Path $ProgramFolder 'ReverseProxy.exe'
$IncomingExe = Join-Path $ProgramFolder 'ReverseProxy.new.exe'
$PreviousExe = Join-Path $ProgramFolder 'ReverseProxy.previous.exe'
$DataFolder = Join-Path $env:ProgramData 'ReverseProxy'
$ConfigFile = Join-Path $DataFolder 'config.json'

function Stop-Installation([string] $Reason) {
    Write-Host ''
    Write-Host $Reason -ForegroundColor Red
    exit 1
}

# Runs a Windows tool and stops the installation if the tool reports an error.
function Invoke-Tool([string] $Tool, [string[]] $Arguments) {
    $output = & $Tool @Arguments
    if ($LASTEXITCODE -ne 0) {
        Stop-Installation "$Tool failed: $($output -join ' ')"
    }
}

# The IIS sites that use a port, according to IIS's own settings file.
function Get-IisSite([int] $Port) {
    $file = Join-Path $env:windir 'System32\inetsrv\config\applicationHost.config'
    if (Test-Path $file) {
        $settings = New-Object System.Xml.XmlDocument
        $settings.Load($file)
        foreach ($site in $settings.SelectNodes('/configuration/system.applicationHost/sites/site')) {
            # A binding looks like *:80:intranet.example.com
            if ($site.SelectNodes('bindings/binding') | Where-Object { $_.GetAttribute('bindingInformation') -match ":${Port}:[^:]*$" }) {
                $site.GetAttribute('name')
            }
        }
    }
}

# Names the program behind a process number the way an administrator knows it.
function Get-ProgramName([int] $Id, [int] $Port) {
    if ($Id -eq 4) {
        # The web server built into Windows (HTTP.sys) runs in the system process. IIS uses it, and so do some other services.
        $sites = @(Get-IisSite $Port)
        if ($sites.Count -gt 0) {
            return "IIS (site $($sites -join ', '))"
        }

        return 'a Windows service. To see which one, run: netsh http show servicestate view=requestq'
    }

    $process = Get-Process -Id $Id -ErrorAction SilentlyContinue
    $name = if ($process) { "$($process.ProcessName).exe" } else { "process $Id" }
    $services = @(Get-CimInstance Win32_Service -Filter "ProcessId = $Id" | ForEach-Object { $_.DisplayName })
    if ($services.Count -gt 0) {
        return "$name (service $($services -join ', '))"
    }

    return $name
}

function Test-ReservedPort([int] $Port) {
    foreach ($line in netsh.exe interface ipv4 show excludedportrange protocol=tcp) {
        if ($line -match '^\s*(\d+)\s+(\d+)' -and $Port -ge [int] $Matches[1] -and $Port -le [int] $Matches[2]) {
            return $true
        }
    }

    return $false
}

# Says why the proxy can't use a port. Returns nothing if it can.
function Get-PortProblem([int] $Port, [string] $Address, [int] $OwnProcess) {
    # Another program on just one address of this server counts too: it would take a part of the traffic.
    $listeners = @(Get-NetTCPConnection -State Listen -LocalPort $Port -ErrorAction SilentlyContinue)
    $listeners = @($listeners | Where-Object { $Address -eq '*' -or $_.LocalAddress -in $Address, '0.0.0.0', '::' })
    $others = @($listeners | Where-Object { $_.OwningProcess -ne $OwnProcess } | ForEach-Object { $_.OwningProcess } | Select-Object -Unique)
    if ($others.Count -gt 0) {
        return "in use by $(@($others | ForEach-Object { Get-ProgramName $_ $Port }) -join ' and ')"
    }

    if ($listeners.Count -gt 0) {
        return # Only the proxy itself, which is about to be updated.
    }

    # The list above doesn't show everything that can be in the way, so try it out.
    try {
        $listener = if ($Address -ne '*') {
            New-Object System.Net.Sockets.TcpListener ([System.Net.IPAddress]::Parse($Address)), $Port
        }
        elseif ([System.Net.Sockets.Socket]::OSSupportsIPv6) {
            [System.Net.Sockets.TcpListener]::Create($Port) # IPv4 and IPv6
        }
        else {
            New-Object System.Net.Sockets.TcpListener ([System.Net.IPAddress]::Any), $Port
        }

        $listener.Start()
        $listener.Stop()
    }
    catch {
        $cause = $_.Exception.GetBaseException()
        if (Test-ReservedPort $Port) {
            return 'reserved by Windows. To see all reserved ports, run: netsh interface ipv4 show excludedportrange protocol=tcp'
        }

        if ($Address -ne '*' -and $cause -is [System.Net.Sockets.SocketException] -and $cause.SocketErrorCode -eq 'AddressNotAvailable') {
            return "$Address is not an address of this server"
        }

        return "not available: $($cause.Message)"
    }
}

# Creates the folder for settings, password and logs. Only administrators and the service itself get access.
function Initialize-DataFolder {
    $security = New-Object System.Security.AccessControl.DirectorySecurity
    $security.SetSecurityDescriptorSddlForm('O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)', 'Owner, Group, Access')
    if (-not (Test-Path $DataFolder)) {
        [System.IO.Directory]::CreateDirectory($DataFolder, $security) | Out-Null
        return
    }

    # Every user of this server may create folders in ProgramData, and could have put settings of their own into this one.
    $owner = (Get-Acl $DataFolder).GetOwner([System.Security.Principal.SecurityIdentifier]).Value
    if ($owner -notin 'S-1-5-18', 'S-1-5-32-544') {
        Stop-Installation "The folder $DataFolder already exists and belongs to $((Get-Acl $DataFolder).Owner), not to the administrators. Look at what is in it, delete it, and run this script again."
    }

    (Get-Item $DataFolder).SetAccessControl($security)
}

function Set-AdminPassword {
    Write-Host 'Choose a password for the admin page, with at least 12 characters.'
    $OutputEncoding = New-Object System.Text.UTF8Encoding $false # Otherwise characters such as umlauts would get lost.
    while ($true) {
        $password, $repeated = 'New password', 'Repeat it' | ForEach-Object {
            (New-Object System.Net.NetworkCredential '', (Read-Host $_ -AsSecureString)).Password
        }

        if ($password -cne $repeated) {
            Write-Host 'The two passwords are different. Please try again.'
            continue
        }

        $password | & $NewExe set-password
        if ($LASTEXITCODE -eq 0) {
            return
        }
    }
}

# Exchanges the program file while the service is stopped. Windows allows renaming even if the program is still running.
function Switch-Program([string] $From, [string] $KeepAs) {
    if (Test-Path $Exe) {
        Move-Item $Exe $KeepAs -Force
    }

    Move-Item $From $Exe
}

# Starts the service and waits until the admin page answers.
function Start-Proxy([int] $Port) {
    try {
        Start-Service $ServiceName
    }
    catch {
        Write-Host $_.Exception.Message
        return $false
    }

    for ($i = 0; $i -lt 30; $i++) {
        try {
            Invoke-WebRequest "http://localhost:$Port/api/hello" -UseBasicParsing -TimeoutSec 5 | Out-Null
            return $true
        }
        catch {
            Start-Sleep -Seconds 1
        }
    }

    return $false
}

# --- What is there already? ---

if (-not [Environment]::Is64BitProcess) {
    Stop-Installation 'Please run this script in the normal (64-bit) Windows PowerShell on 64-bit Windows.'
}

if (-not (Test-Path $NewExe)) {
    Stop-Installation 'ReverseProxy.exe is missing. Extract the whole zip file first, then run install.ps1 from that folder.'
}

if ($PSScriptRoot -eq $ProgramFolder) {
    Stop-Installation "Please extract the zip file to another folder, such as Downloads. This script copies the program to $ProgramFolder itself."
}

$service = Get-CimInstance Win32_Service -Filter "Name = '$ServiceName'"
if ($service -and $service.PathName.Trim('"') -ne $Exe) {
    Stop-Installation "There already is a service called $ServiceName that belongs to another program: $($service.PathName)"
}

$hasConfig = Test-Path $ConfigFile
if ($hasConfig) {
    $settings = & $NewExe show
    if ($LASTEXITCODE -ne 0) {
        Stop-Installation "The settings in $ConfigFile can't be used, for the reason above. Nothing was changed."
    }

    $listen = ($settings -join "`n" | ConvertFrom-Json).listen
    if ($PSBoundParameters.Keys | Where-Object { $_ -in 'Allow', 'HttpPort', 'HttpsPort', 'AdminPort', 'Address' }) {
        Write-Host 'This server already has settings for the proxy. They stay as they are, so what you gave this script is ignored.'
        Write-Host 'Use the admin page to change them.'
    }
}
else {
    $listen = [pscustomobject] @{ address = $Address; httpPort = $HttpPort; httpsPort = $HttpsPort; adminPort = $AdminPort }
}

# --- Are the ports free? ---

$ownProcess = if ($service) { [int] $service.ProcessId } else { 0 }
$ports = @(
    [pscustomobject] @{ Name = 'HTTP'; Number = $listen.httpPort; Address = $listen.address }
    [pscustomobject] @{ Name = 'HTTPS'; Number = $listen.httpsPort; Address = $listen.address }
    [pscustomobject] @{ Name = 'admin page'; Number = $listen.adminPort; Address = '127.0.0.1' }
)
$busy = @()
foreach ($port in $ports | Where-Object { $_.Number }) {
    $problem = Get-PortProblem -Port $port.Number -Address $port.Address -OwnProcess $ownProcess
    if ($problem) {
        $busy += $port.Name
        Write-Host "Port $($port.Number) ($($port.Name)): $problem" -ForegroundColor Yellow
    }
    else {
        Write-Host "Port $($port.Number) ($($port.Name)): OK"
    }
}

# An update can go ahead without a port that the proxy didn't have before either. Only the admin page must work,
# because it shows whether the new version does.
if ($busy.Count -gt 0 -and ($CheckPorts -or -not $service -or 'admin page' -in $busy)) {
    Write-Host @"

Nothing was installed or changed. What you can do:

  - If IIS uses the port, give its sites other ports, such as 8080 (IIS Manager, Bindings), and run this script again.
    Then publish those sites through the proxy, with http://localhost:8080 as their server.
  - If nobody needs the other program any more, stop it and run this script again.
  - Let the proxy use other ports: .\install.ps1 -HttpPort 8080 -HttpsPort 8443
    Visitors then have to type the port as well: http://intranet.example.com:8080
  - Give the proxy an IP address of its own. README.md explains how.
"@
    if ($hasConfig) {
        Write-Host ''
        Write-Host "The ports come from an earlier installation. To change them, edit $ConfigFile."
    }

    exit 1
}

if ($CheckPorts) {
    exit 0
}

# --- Settings and password ---

Initialize-DataFolder
if (-not (Test-Path (Join-Path $DataFolder 'admin-password.json'))) {
    Set-AdminPassword
}

if (-not $hasConfig) {
    $options = @('init', '--http-port', $HttpPort, '--https-port', $HttpsPort, '--admin-port', $AdminPort)
    if ($Address -ne '*') {
        $options += '--address', $Address
    }

    if ($Allow) {
        $options += '--allow', ($Allow -join ',')
    }

    & $NewExe $options
    if ($LASTEXITCODE -ne 0) {
        Stop-Installation 'The proxy can''t use these settings, for the reason above. Correct them and run this script again.'
    }
}

# --- Program and service ---

Write-Host "Installing to $ProgramFolder..."
New-Item $ProgramFolder -ItemType Directory -Force | Out-Null
Copy-Item $NewExe $IncomingExe -Force
Unblock-File $IncomingExe
New-Item (Join-Path $ProgramFolder 'docs') -ItemType Directory -Force | Out-Null
foreach ($file in 'uninstall.ps1', 'renew-certificate.ps1', 'README.md', 'docs\sync.md') {
    Copy-Item (Join-Path $PSScriptRoot $file) (Join-Path $ProgramFolder $file) -Force
    Unblock-File (Join-Path $ProgramFolder $file)
}

if (-not (Test-Path "HKLM:\SYSTEM\CurrentControlSet\Services\EventLog\Application\$ServiceName")) {
    New-EventLog -LogName Application -Source $ServiceName
}

if ($service) {
    Stop-Service $ServiceName
}

Switch-Program -From $IncomingExe -KeepAs $PreviousExe
if (-not $service) {
    # It runs as the system account, because only that can read the keys of all certificates, also after each renewal.
    New-Service $ServiceName -BinaryPathName "`"$Exe`"" -DisplayName 'Reverse proxy' -StartupType Automatic -Description 'Receives web requests and passes them on to the servers behind it.' | Out-Null
}

# Windows restarts the service if it ever crashes: after 5 seconds, then 30, then 60.
Invoke-Tool sc.exe 'failure', $ServiceName, 'reset=', '86400', 'actions=', 'restart/5000/restart/30000/restart/60000'

try {
    if (-not (Get-NetFirewallRule -Name $ServiceName -ErrorAction SilentlyContinue)) {
        # Firewall commands don't follow this script's $ErrorActionPreference, so they need the parameter.
        New-NetFirewallRule -Name $ServiceName -DisplayName 'Reverse proxy' -Direction Inbound -Action Allow -Protocol TCP -Program $Exe -ErrorAction Stop | Out-Null
    }
}
catch {
    Write-Warning "The Windows firewall could not be set up: $($_.Exception.Message) If a firewall is active on this server, open the ports there."
}

if (-not (Start-Proxy $listen.adminPort)) {
    $where = 'Event Viewer shows the reason: Windows Logs, Application, source ReverseProxy or .NET Runtime.'
    if ($service -and (Test-Path $PreviousExe)) {
        Stop-Service $ServiceName -ErrorAction SilentlyContinue
        Switch-Program -From $PreviousExe -KeepAs $IncomingExe
        if (Start-Proxy $listen.adminPort) {
            Stop-Installation "The new version did not start, so the previous one is running again. $where"
        }
    }

    Stop-Installation "The service does not start. $where"
}

Write-Host ''
Write-Host 'The reverse proxy is running.' -ForegroundColor Green
Write-Host "Admin page, only on this server: http://localhost:$($listen.adminPort)"
if (-not $hasConfig -and -not $Allow) {
    Write-Host 'So far, only this server itself can connect to the proxy. Allow your visitors'' addresses on the admin page, under Access.'
}

if (-not ('msedge.exe', 'chrome.exe', 'firefox.exe' | Where-Object { Test-Path "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\$_" })) {
    Write-Host 'The admin page needs Microsoft Edge, Chrome or Firefox, and this server seems to have none of them.'
    Write-Host 'Install one, or open the page from your own computer through an SSH tunnel. README.md explains how.'
}
