#Requires -Version 7.2
[CmdletBinding()]
param([Parameter(Mandatory)][ValidateNotNullOrEmpty()][string]$IisExpressPath)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'IIS Express verification requires Windows.' }
$exe = Get-Item -LiteralPath $IisExpressPath
if ($exe.PSIsContainer -or $exe.Name -ne 'iisexpress.exe') { throw 'Supply the path to iisexpress.exe.' }
$signature = Get-AuthenticodeSignature -LiteralPath $exe.FullName
if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch '(^|,\s*)O=Microsoft Corporation(,|$)') {
    throw 'IIS Express must have a valid Microsoft signature.'
}

function Start-HyProxyIisOrigin([string]$Name) {
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    try {
        $listener.Start()
        $port = $listener.LocalEndpoint.Port
        if ($port -lt 1024) { throw 'Expected an unprivileged port.' }
    } finally { $listener.Stop() }

    $instance = Join-Path $work $Name
    $site = Join-Path $instance 'site'
    [void][IO.Directory]::CreateDirectory($site)
    [IO.File]::WriteAllText((Join-Path $site 'ready.txt'), $Name)
    $config = Join-Path $instance 'config'
    Copy-Item -LiteralPath (Join-Path $exe.DirectoryName 'config/templates/PersonalWebServer') -Destination $config -Recurse
    $file = Join-Path $config 'applicationhost.config'
    $xml = [xml][IO.File]::ReadAllText($file)
    $bindings = $xml.SelectNodes('//sites/site/bindings/binding')
    $root = $xml.SelectSingleNode('//site[@name="WebSite1"]/application[@path="/"]/virtualDirectory[@path="/"]')
    $pools = $xml.SelectNodes('//*[@applicationPool="Clr4IntegratedAppPool"]')
    if ($bindings.Count -ne 1 -or $bindings[0].bindingInformation -ne ':8080:localhost' -or
        $bindings[0].protocol -ne 'http' -or !$root -or $root.physicalPath -ne '%IIS_SITES_HOME%\WebSite1' -or !$pools.Count) {
        throw 'Unexpected IIS Express PersonalWebServer template. No instance was started from it.'
    }
    $root.SetAttribute('physicalPath', $site)
    $bindings[0].SetAttribute('bindingInformation', "127.0.0.1:$($port):")
    foreach ($pool in $pools) { $pool.SetAttribute('applicationPool', 'UnmanagedClassicAppPool') }
    $xml.Save($file)

    $start = [Diagnostics.ProcessStartInfo]::new($exe.FullName)
    $start.WorkingDirectory = $instance
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.Arguments = '/config:"' + $file + '" /site:WebSite1 /systray:false'
    foreach ($key in 'IIS_USER_HOME', 'IIS_SITES_HOME', 'APPDATA', 'LOCALAPPDATA', 'TEMP', 'TMP') {
        $start.Environment[$key] = $instance
    }
    $start.Environment['IIS_BIN'] = $exe.DirectoryName
    $process = [Diagnostics.Process]::Start($start)
    $children.Add($process)
    $output = $process.StandardOutput.ReadToEndAsync()
    $errors = $process.StandardError.ReadToEndAsync()

    # Connect only to loopback, with the Host header the proxy will send.
    $handler = [Net.Http.HttpClientHandler]::new()
    $handler.UseProxy = $false
    $handler.AllowAutoRedirect = $false
    $client = [Net.Http.HttpClient]::new($handler)
    $client.DefaultRequestHeaders.Host = "$Name.example.test"
    $client.Timeout = [TimeSpan]::FromSeconds(2)
    try {
        $timer = [Diagnostics.Stopwatch]::StartNew()
        while ($timer.Elapsed.TotalSeconds -lt 15) {
            if ($process.HasExited) { throw "IIS Express exited for $Name. $($output.Result) $($errors.Result)" }
            try { $response = $client.GetAsync("http://127.0.0.1:$port/ready.txt").GetAwaiter().GetResult() }
            catch { Start-Sleep -Milliseconds 100; continue }
            try {
                $bytes = $response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
                if ([int]$response.StatusCode -ne 200 -or [Text.Encoding]::UTF8.GetString($bytes) -cne $Name) {
                    throw "Unexpected readiness response for $Name on port $port ($($response.StatusCode))."
                }
                return $port
            } finally { $response.Dispose() }
        }
        throw "IIS Express did not start for $Name on port $port."
    } finally { $client.Dispose() }
}

$children = [Collections.Generic.List[Diagnostics.Process]]::new()
$tempRoot = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath())
$leaf = 'hyproxy-iis-' + [guid]::NewGuid().ToString('N')
$work = (New-Item -ItemType Directory -Path (Join-Path $tempRoot $leaf)).FullName
try {
    # Only the child test process inherits the opt-ins. Leave the caller's environment untouched.
    $test = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $test.UseShellExecute = $false
    $test.WorkingDirectory = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).ProviderPath
    $test.Environment['HYPROXY_IIS_PORTAL_PORT'] = [string](Start-HyProxyIisOrigin 'portal')
    $test.Environment['HYPROXY_IIS_PAYROLL_PORT'] = [string](Start-HyProxyIisOrigin 'payroll')
    $test.Environment['HYPROXY_TEST_PORT_443'] = '1'
    [void]$test.Environment.Remove('HYPROXY_SYNC_ROLE')
    [void]$test.Environment.Remove('HYPROXY_SYNC_DIRECTORY')
    foreach ($argument in 'test', 'ReverseProxy.slnx', '-c', 'Release', '--filter', 'FullyQualifiedName~SharedHttpsTests',
        '--logger', 'console;verbosity=detailed', '--results-directory', $work, '--logger', 'trx;LogFileName=iis.trx') {
        $test.ArgumentList.Add($argument)
    }
    $runner = [Diagnostics.Process]::Start($test)
    $children.Add($runner)
    $runner.WaitForExit()
    if ($runner.ExitCode -ne 0) { throw "dotnet test exited with code $($runner.ExitCode)." }
    $report = [xml][IO.File]::ReadAllText((Join-Path $work 'iis.trx'))
    $counts = $report.TestRun.ResultSummary.Counters
    if ([int]$counts.passed -lt 1 -or $counts.passed -ne $counts.total) { throw 'Shared HTTPS tests did not all run and pass.' }
} finally {
    foreach ($child in $children) {
        try {
            if (!$child.HasExited) { $child.Kill($true); $child.WaitForExit() }
        } finally { $child.Dispose() }
    }
    $directory = Get-Item -LiteralPath $work -Force
    if ($directory.Parent.FullName -ne $tempRoot -or $directory.Name -ne $leaf -or $directory.LinkType) {
        throw 'Unexpected temporary folder. Skipping removal.'
    }
    Remove-Item -LiteralPath $directory.FullName -Recurse -Force
}
