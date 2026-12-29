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

5. Open <http://localhost:9900> on the server and sign in.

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

## Several servers for one site

List all of them in the site's settings and choose how to share the requests: each server in turn, the least busy one, or the first one that is up, with the others as standbys.

- The proxy checks one page on every server every 10 seconds. Two failed checks in a row take a server out of use until it answers again. You can choose the page and the interval.
- If a server can't be reached, the request goes to another one, and the visitor only notices a short delay. If a server breaks off before it has answered, only requests that just read something are repeated, so no order is placed twice.
- For maintenance, switch a server off in the site's settings. Requests that are already running finish normally.

## Traffic log

The files are in `C:\ProgramData\ReverseProxy\logs`, one per day: `traffic-2026-12-29.csv`. They contain the time, client, request, result, site, server, bytes received and sent, and duration. Files are deleted after 30 days, or earlier if they take up more than 5000 MB together. Both limits are under *Settings*.

What follows the `?` in an address is left out by default, because it often contains passwords or tokens.

In Excel, open the files with *Data*, *From Text/CSV*. If Excel refuses today's file because the proxy is still writing to it, copy the file and open the copy.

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
- The program is not digitally signed. If your company only allows signed programs, sign `ReverseProxy.exe` and the two scripts with your own certificate first.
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
```

`dist/ReverseProxy` then has everything `install.ps1` needs. The version number is in `Directory.Build.props`.

To run the tests:

```powershell
dotnet test
```

They use high ports on localhost only. Some briefly add certificates to your own certificate store and remove them again.
