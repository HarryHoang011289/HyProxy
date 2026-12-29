# Reverse proxy for Windows Server

Visitors connect to this program, and it passes their requests on to the web servers behind it.

- **Sites**: publishes any number of websites and APIs by host name, over HTTP and HTTPS, including WebSockets.
- **Several servers per site**: shares the requests between them and skips servers that are down.
- **Access**: only addresses in your list can connect. Rules block or allow clients, sites, paths and servers.
- **Traffic log**: one line per request in a CSV file per day.
- **Admin page**: shows live traffic and changes all settings, which take effect at once.

It is one `.exe` that runs as a Windows service. Nothing else needs to be installed.

## What you need

- Windows Server 2016 or later, 64-bit.
- Microsoft Edge, Chrome or Firefox on that server, for the admin page. Windows Server 2016 and 2019 only come with Internet Explorer, which is too old. If you can't install a browser there, see [Admin page from your own computer](#admin-page-from-your-own-computer).

## Install

1. Extract the zip file on the server, for example to `C:\Install\ReverseProxy`.
2. Open PowerShell **as an administrator** and go to that folder:

   ```powershell
   cd C:\Install\ReverseProxy
   ```

3. Check that ports 80, 443 and 9900 are free. This changes nothing. If a program uses one of them, the script names it.

   ```powershell
   powershell -ExecutionPolicy Bypass -File .\install.ps1 -CheckPorts
   ```

4. Install it. After `-Allow`, enter the addresses of your visitors, separated by commas without spaces.

   ```powershell
   powershell -ExecutionPolicy Bypass -File .\install.ps1 -Allow 10.0.0.0/8,192.168.1.20
   ```

   The script asks for a new password for the admin page, installs the service, opens the Windows firewall for it and starts it.

5. Open <http://localhost:9900> on the server and sign in as `admin` with the password you chose.

Other options of `install.ps1`: `-HttpPort`, `-HttpsPort` (0 switches one off), `-AdminPort` and `-Address`.

### If IIS or another program uses port 80 or 443

Choose one of these ways.

**Move IIS behind the proxy**, if visitors should reach its sites through the proxy:

1. In IIS Manager, open *Bindings* of each site and change port 80 to a free one, such as 8080. Remove the binding for port 443 or change its port as well.
2. Install the proxy.
3. Add each IIS site to the proxy, with `http://localhost:8080` as its server.

Don't open port 8080 in the Windows firewall. That way, nobody gets around the proxy.

**Give the proxy an IP address of its own**, if IIS has to stay as it is. In this example, the server has the fixed address 10.0.0.5, and 10.0.0.6 is free:

1. Add the second address. `SkipAsSource` keeps it out of DNS and away from the server's own connections. `Get-NetAdapter` shows the name of your network adapter.

   ```powershell
   New-NetIPAddress -InterfaceAlias Ethernet -IPAddress 10.0.0.6 -PrefixLength 24 -SkipAsSource $true
   ```

2. Limit IIS to the first address and to the server itself. This also applies to everything else that uses the web server built into Windows, such as remote management.

   ```powershell
   netsh http add iplisten ipaddress=10.0.0.5
   ```

   ```powershell
   netsh http add iplisten ipaddress=127.0.0.1
   ```

3. Restart the server.
4. Install the proxy with `-Address 10.0.0.6`.

**Use other ports**, if you only want to try it out: add `-HttpPort 8080 -HttpsPort 8443`. Visitors then have to type the port: `http://intranet.example.com:8080`.

## Publish a site

1. **Check whether the site uses Windows sign-in.** Such sites can't go through this version of the proxy, see [below](#sites-with-windows-sign-in).
2. **Add the site**: on the admin page, choose *Sites*, *Add site*. Enter the name visitors use, such as `intranet.example.com`, and the address of the server behind it, such as `http://10.0.0.11:8080`. *Test* shows whether the proxy can reach it.
3. **Add its certificate**, for `https://`: on the server, run `certlm.msc` and import the certificate with its private key (`.pfx`) into *Personal*. The proxy finds it by the host name within a minute. The same goes for a renewed certificate: no restart, no setting to change.
4. **Point the name to the proxy** in DNS.

The servers see the proxy's address as the client. The visitor's real address is in the `X-Forwarded-For` header. `X-Forwarded-Proto` and `X-Forwarded-Host` hold the original `http` or `https` and host name. To see visitors' addresses in the IIS log, open *Logging*, *Select Fields* in IIS Manager and add the request header `X-Forwarded-For`.

### HTTPS connections to your servers

HyProxy verifies the certificate of every HTTPS backend when forwarding requests, running health checks and using *Test*. Use a certificate valid for the requested host and issued by a CA that the service trusts on this machine. If you use a private CA, configure trust on every proxy in the group.

Older files with `acceptAnyCertificate: true` still load. This setting no longer disables certificate checks. A dashboard warning remains until you edit and save that site or remove the setting. Saving the site triggers a fresh health check when checks are enabled. Responses from probes using a previous TLS policy are discarded.

### Per-site limits and headers

In *Sites → Edit → More settings*, set *Requests per minute per client IP*. Zero (the default) disables limiting. Counts use fixed UTC minutes on each proxy. A client over its limit gets HTTP 429 with `Retry-After`. Clients behind the same NAT share a quota. Backend retries count once. At 100,000 distinct limited site and client pairs in a minute, new pairs must wait until the next minute.

Set request headers sent to backends and response headers returned to visitors, one per line, such as `X-Office: London`. Each replaces the existing value. Use printable ASCII. Transport, forwarding and authentication headers are reserved. Configured request headers also go to automatic and manual health checks. Keep secrets out of headers because the settings appear in exports, backups and synchronized files.

These are optional properties of each site in `config.json`. Existing sites start with no limit and no custom headers.

```json
{
  "requestsPerMinute": 120,
  "requestHeaders": { "X-Office": "London" },
  "responseHeaders": { "X-Frame-Options": "SAMEORIGIN" }
}
```

### Optional Windows certificate enrollment

For an enterprise Windows enrollment policy, use the included `renew-certificate.ps1` with a template approved for the exact server name and Server Authentication. Check its behavior first from an elevated Windows PowerShell session on the server.

```powershell
Set-Location 'C:\Program Files\ReverseProxy'
.\renew-certificate.ps1 -DnsName intranet.example.com -Template ProxyTls -WhatIf
```

Replace the example name and template with values approved by your certificate administrator. To automate, run the same command without `-WhatIf` daily in Windows Task Scheduler for each approved name, under an identity authorized to enroll into the machine store. Use a protected installation directory. The installer leaves scheduling off. Remove any scheduled invocation before uninstalling.

The script uses [Windows Get-Certificate](https://learn.microsoft.com/en-us/powershell/module/pki/get-certificate?view=windowsserver2025-ps). It checks exact DNS names, resumes a matching pending request and requests a replacement within 30 days of expiration or the last quarter of the lifetime, whichever is shorter. It leaves older certificates in place. Check trust and key access in *Certificates*. For public ACME or wildcard certificates, continue using your existing issuer and import workflow.

Keep the script beside its matching executable. It calls `ReverseProxy.exe certificate --host intranet.example.com` to check which usable exact-name certificate the proxy selects, preferring trusted chains and then newer issues. Run it with the same machine-store key access as the service. A wildcard alone does not suppress enrollment. If the selected certificate differs from the one just issued, the script reports the mismatch for review.

## Sites with Windows sign-in

Some internal sites sign visitors in with their Windows account, using NTLM or Kerberos. That sign-in belongs to one network connection, and the proxy shares its connections between visitors, so it does not pass such sign-ins on. Visitors would get a page that says so.

Check each site before you move it behind the proxy:

- **On IIS**: select the site in IIS Manager and open *Authentication*. Is *Windows Authentication* enabled?
- **On any server**: run this in PowerShell on a computer with Windows 10, Windows Server 2019 or later, with the address of the site:

  ```powershell
  curl.exe -skL -o NUL -D - http://10.0.0.11:8080/
  ```

  A line with `WWW-Authenticate: Negotiate` or `WWW-Authenticate: NTLM` means that the site uses Windows sign-in.

Leave sites with Windows sign-in where they are for now.

The admin page watches for this too. *Test* in the site's settings points it out. The list of sites does so as soon as a server asks for Windows sign-in, even if only certain pages need it.

## Who can connect

**Addresses.** Only the addresses under *Access* can use the proxy. Everybody else is cut off without an answer, and there is no sign-in prompt. After an installation without `-Allow`, only the server itself is in the list. *Turned away recently* shows who tried to connect, with a button to allow them.

If visitors reach the proxy through a firewall or router that replaces their address (NAT), the proxy sees only the address of that device. All visitors behind it are then allowed or refused together.

**Rules** block or allow requests by client, site, path or server. They are checked from top to bottom, and the first match decides. Whatever no rule matches is allowed. *Try it out* on the same page shows what would happen to a request.

When editing shared servers, review the listed changes to rule coverage before saving. A rule can still cover one site while losing another that moved to a new server. Cancel and adjust your rules first if the proposed coverage is wrong. If another administrator changes the same settings, reopen the editor to review the latest values.

## Several servers for one site

List all of them in the site's settings and choose how to share the requests: each server in turn, the least busy one, or the first one that is up, with the others as standbys.

- By default, the proxy checks one page on every enabled server every 10 seconds. Automatic checks and *Test* use the first non-wildcard site name. They use the server address instead if there is no such name or forwarding the original host is off. Status codes below 500 count as up unless you require a 200–299 response. *Test* also warns about unsupported Windows sign-in.
- The first result after startup or a change of probe settings takes effect immediately. After that, two failed checks in a row mark a working server down. If all enabled servers appear unhealthy, the proxy still tries servers allowed by the access rules.
- If a server can't be reached, the request goes to another one, and the visitor only notices a short delay. If a server breaks off before it has answered, only requests that just read something are repeated, so no order is placed twice.
- For maintenance, switch a server off in the site's settings. Requests that are already running finish normally.

## Traffic log

The files are in `C:\ProgramData\ReverseProxy\logs`, one per day: `traffic-2026-12-29.csv`. They contain the time, client, request, result, site, server, bytes received and sent, and duration. Files are deleted after 30 days, or earlier if they take up more than 5000 MB together. Both limits are under *Settings*.

HyProxy checks both limits at startup, every ten minutes and when opening a new file. Checks continue while the proxy is idle or file logging is off. A file held open by another application may have to wait for the next check.

The dashboard always omits the query string. CSV files omit it by default. To record parameter names, turn on *Settings → Traffic log → Include query parameter names in CSV files* (`log.queryStrings`). For example, `/items?color=blue&token=abc` appears as `/items?color&token`. HyProxy keeps only names made of ASCII letters, digits, dots, hyphens and underscores from `name=value` pairs. It omits values and bare fragments. Requests already in progress keep their original logging settings. Existing files keep their original contents until they expire.

In Excel, open the files with *Data*, *From Text/CSV*. If Excel refuses today's file because the proxy is still writing to it, copy the file and open the copy.

## Managing the proxy

Sessions expire after one hour without operator activity and after 12 hours in all cases. Automatic refreshes alone do not extend a session. Five consecutive failed sign-in or current-password checks for one account trigger a one-minute wait for that account. A successful check or 15 minutes without a failure clears its count. Each proxy also limits total password checks across all accounts to 30 in a rolling minute.

- **Traffic** shows counts for ten minutes, one hour or 24 hours. The longer views also show HTTP request count, mean duration and bytes transferred. History uses fixed intervals in memory and resets on service restart. CSV files remain available independently.
- **Accounts** lets the built-in `admin` create or remove named administrators. Each can view traffic, edit settings and change their own password. A removed account loses access immediately. The latest 200 dashboard actions are kept locally. Use *Refresh* to update the list. Manual file edits appear in the Windows event log separately.
- **Settings → Configuration history** exports JSON and restores or imports a full set of settings, including ports. Review the file first. A stale replacement is rejected. The previous file is backed up locally. Credentials, certificates, audit and traffic data are excluded. Back up `admin-password.json`, `admin-accounts.json` and `admin-audit.json` separately with administrator-only access.
- **Multiple servers** can share settings using one publisher and read-only followers. See [synchronization setup](docs/sync.md). Each machine keeps local ports, certificates, credentials and counters. The default is standalone.
- **Reloads** keep requests already forwarding on their chosen settings. A request caught between routing versions can briefly receive HTTP 503. Check *Events* if that persists.
- **Settings** shows configured and active ports separately. When a replacement port is busy, the proxy can keep its previous listener. HTTPS redirects follow the active listener on the incoming address. If none is available, visitors receive HTTP 503. Swapping ports can briefly interrupt new connections.

Before upgrading, keep a copy of your old settings with the previous executable. Older releases reject new JSON fields, so use the matching backup if you roll back.

### Upgrade and recovery

**Before upgrading**, check sites using `acceptAnyCertificate`. Replace invalid backend certificates or configure trust first. Otherwise those HTTPS connections will fail after the upgrade. Review older traffic logs separately if query logging was enabled, since those files may contain sensitive values.

1. Check for duplicate JSON properties and site paths with empty segments, semicolons or trailing dots. The new validator rejects these. Correct them before upgrading. No new settings fields are required.
2. If `config.json` is missing on an existing installation, restore a reviewed copy from `config.last-good.json` or `backups` in `C:\ProgramData\ReverseProxy`. Verify local ports and run `ReverseProxy.exe check`. A running publisher keeps its last valid settings and pauses publication until repaired. A follower without any usable local copy needs restored listener settings and a restart. Initialize local settings on each machine before enabling synchronization.
3. Run the new installer. It checks the service process, listener ownership and admin version. Public ports already unavailable before an upgrade can remain unavailable. If replacement or startup fails, the installer attempts to restore the previous executable, helper files and service state.
4. If automatic rollback also fails, keep the service stopped while checking the Application event log and the installed files. Restore the previous package (including the matching renewal script) and verified settings. Check `ReverseProxy.previous.exe` in the program folder if the old binary has been moved. Run `ReverseProxy.exe check` before starting the service, then verify the ports in *Settings*.

## Everyday tasks

Run these commands in PowerShell as an administrator.

| Task | How |
| --- | --- |
| Start, stop, restart | `Start-Service ReverseProxy`, `Stop-Service ReverseProxy`, `Restart-Service ReverseProxy` |
| Replace a forgotten password | `& 'C:\Program Files\ReverseProxy\ReverseProxy.exe' set-password` |
| Update | Extract the new version and run its `install.ps1` without options. Settings stay. If the new version doesn't start, the script goes back to the old one. |
| Back up the settings | Copy `C:\ProgramData\ReverseProxy\config.json`. The proxy also keeps the last 20 versions in `backups`, next to it. |
| Edit the settings by hand | Change `config.json`. The proxy notices within a few seconds. If there is a mistake in the file, it keeps the last good settings and reports the mistake on the admin page and in the event log. |
| Uninstall | `powershell -ExecutionPolicy Bypass -File 'C:\Program Files\ReverseProxy\uninstall.ps1'`. With `-RemoveData`, this also deletes settings, password and logs. |

### Admin page from your own computer

The admin page only answers on the server itself. If OpenSSH Server runs there, this makes it available on your computer until you close the window:

```powershell
ssh -L 9900:localhost:9900 administrator@server01
```

Then open <http://localhost:9900> on your computer. This also works for Server Core.

## If something doesn't work

| Problem | Likely cause |
| --- | --- |
| The browser says the connection was reset or closed | The visitor's address is not in the list. See *Access*, *Turned away recently*. |
| `https://` doesn't work, but `http://` does | There is no valid certificate for that name. See *Certificates*. |
| The browser reports too many redirects | The site itself insists on `https://`, but gets `http://` from the proxy. Switch that off in the site and use *Send visitors from http:// to https://* in the proxy instead. Or enter the server with `https://`. |
| "Site not reachable" | The proxy can't reach the server. *Sites* shows the reason. |
| The service doesn't start | See Event Viewer, *Windows Logs*, *Application*, source `ReverseProxy` or `.NET Runtime`. |

## Events for monitoring

The proxy writes important events to the Windows *Application* log under the source `ReverseProxy`:

| ID | Meaning |
| --- | --- |
| 100, 101 | Started, stopped |
| 110 | A port was opened or switched off |
| 111 | **A port can't be opened.** The proxy tries again every 10 seconds. |
| 112 | Another program uses the same port on one of the server's addresses |
| 120 | The settings were changed |
| 121 | The settings file has a mistake; the last good settings stay in use |
| 200, 201 | **A server is down**, a server is up again |
| 210 | A site asks for Windows sign-in |
| 211 | A server address leads back to the proxy itself |
| 300 | A visitor asked for a name without a valid certificate |
| 301 | **A certificate expires soon** |
| 302 | A certificate can't be used, for example because its key can't be read |
| 400, 401, 402 | Sign-in to the admin page, wrong password, password changed |
| 500 | The traffic log can't be written |

## Good to know

- The service runs as the Windows system account (LocalSystem). That lets it read the private keys of all certificates, including renewed ones, without extra permissions for each. Only administrators can open the folder with settings, password and logs.
- The program is not digitally signed. If your company only allows signed programs, sign `ReverseProxy.exe` and the scripts with your own certificate first.
- Visitors can use TLS 1.2 and, from Windows Server 2022 on, TLS 1.3. Older encryption is refused.
- It forwards web traffic only: no remote desktop, databases or mail.
- It contains .NET, ASP.NET Core and YARP, copyright .NET Foundation and Contributors, under the MIT license.

## Build it from the source code

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). In the folder with `ReverseProxy.slnx`:

```powershell
dotnet publish src/ReverseProxy -c Release -r win-x64 -o dist/ReverseProxy
```

```powershell
Copy-Item scripts/*.ps1, README.md dist/ReverseProxy
Copy-Item docs dist/ReverseProxy -Recurse -Force
```

`dist/ReverseProxy` then has everything `install.ps1` needs. The version number is in `Directory.Build.props`.

To run the tests:

```powershell
dotnet test
```

They use high ports on localhost only. Some briefly add certificates to your own certificate store and remove them again.

### Development checks

From a source checkout on Windows, use PowerShell 7.2 or later with .NET 10, Node 24, Python 3.12 and Edge. Install the test dependencies in a local folder, then run the same checks as CI.

```powershell
python -m pip install --target obj/ui-testing -r tests/ui/requirements.txt -r tests/skills/requirements.txt
$env:PYTHONPATH = (Resolve-Path obj/ui-testing).Path
python tests/skills/validate.py
pwsh -NoProfile -File .agents/skills/hyproxy-test/scripts/verify.ps1
```

The verification script runs Release tests, Node tests, PowerShell tests and an Edge smoke test against a temporary loopback service. The PowerShell tests simulate upgrade and rollback failures and certificate enrollment using isolated folders and test doubles. To focus on one area, append `-Suite JavaScript`, `-Suite Browser`, `-Suite PowerShell` or `-Suite DotNet -Filter 'FullyQualifiedName~RoutingTests'`. CI runs `-Suite LinuxTimeout` separately on Linux for the TCP backlog test that Windows skips.

The suite includes a short four-client loopback run that checks request and response headers across repeated settings changes. To measure a longer run in isolation, set `HYPROXY_LOAD_SECONDS` to 3–300 seconds.

```powershell
$env:HYPROXY_LOAD_SECONDS = '30'
dotnet test ReverseProxy.slnx -c Release --filter 'FullyQualifiedName~TrafficReloadTests' --logger 'console;verbosity=detailed'
Remove-Item Env:HYPROXY_LOAD_SECONDS
```

Compare runs on the same machine. The report separates successful requests from reload responses (HTTP 503) and gives successful requests per second, median and 95th percentile latency (capped at one second) and sampled working set. Memory includes the test host, clients and backend. This test disables CSV logging.

To build a checked ZIP and SHA-256 file in `dist`, run the following from the source checkout. The script derives the version from `Directory.Build.props`, runs `version`, `init`, `check` and `show` on the packaged executable with isolated settings and verifies each ZIP entry. It preserves existing packages.

```powershell
pwsh -NoProfile -File .agents/skills/hyproxy-release/scripts/package.ps1
```

### Project skills

The source repository includes a workflow index in `AGENTS.md` and eight Codex skills in `.agents/skills`. For example, ask `$hyproxy-review` to review a branch or `$hyproxy-config` to extend a setting. The verification, packaging and read-only diagnostic scripts also work directly from PowerShell without Codex.

To inspect an offline data folder, use `pwsh -NoProfile -File .agents/skills/hyproxy-diagnose/scripts/diagnose.ps1 -DataPath 'C:\Cases\ProxyCopy'`. Omit `-DataPath` to inspect the local installation. The summary excludes raw settings, event messages and traffic records.
