---
name: hyproxy-diagnose
description: Investigate HyProxy Windows service, port, TLS, upstream, configuration reload, logging or shared settings problems using read-only local evidence.
---

# Diagnose HyProxy

Start with the symptom, time window and affected instance. Distinguish an installed service from a foreground instance with its own `--data` folder. Run the helper from the repository root on the affected machine, or supply the local data folder to inspect a copy.

```powershell
$diagnose = '.agents/skills/hyproxy-diagnose/scripts/diagnose.ps1'
& $diagnose | ConvertTo-Json -Depth 4
& $diagnose -DataPath 'C:\Cases\ProxyCopy' | ConvertTo-Json -Depth 4
```

The default reads the standard data folder, service status, service-owned listeners and up to 20 recent Application events. `-DataPath` skips the machine checks. Neither mode contacts backends. Add `-ProxyPath` pointing to a **trusted** matching `ReverseProxy.exe` to run its `check` command. This validates the file on disk. Running traffic can still use an earlier configuration. Never execute a binary found inside an untrusted case folder.

## Narrow the cause

| Symptom | Evidence and next check |
| --- | --- |
| Startup failure or port unavailable | Compare listener ports with Settings on this instance. Events 111 and 112 indicate bind failures and shared ports. Without a service process ID the helper reports `NotQueried` for listeners. The admin listener belongs on loopback. |
| Connection closed, 403, 404 or 429 | Inspect the address allowlist, first matching rule, host and path in that order. Use Access > Try it out for rule decisions. A 429 can come from the per-site, per-IP limit. |
| 502, 503 or repeated failures | Compare Traffic results with Sites health, events 200/201 and backend timestamps. Distinguish an upstream response from a proxy error. Event 210 indicates unsupported Windows sign-in and 211 indicates a loop. A brief 503 can accompany a routing revision change. |
| TLS or renewal | Compare the requested host with Certificates and events 300 through 302. The service uses Local Computer > Personal. Check validity and key access under the service identity. |
| Stale settings or missing logs | Correlate events 120, 121 and 500 with dashboard notices. A last-good file can keep the proxy running. Check publisher and follower roles in Settings against [the sync guide](../../../docs/sync.md). Followers retain local ports. CSV timestamps alone cannot establish traffic loss. |

Use [the operator guide](../../../README.md) for event meanings. Report observed facts, unavailable checks, likely cause and the smallest next step. Keep credentials, raw events, request URLs, headers and private configuration out of the report. Use an existing authorized session for dashboard checks. Diagnosis alone does not authorize changing settings, restarting services, testing remote destinations or enrolling certificates.
