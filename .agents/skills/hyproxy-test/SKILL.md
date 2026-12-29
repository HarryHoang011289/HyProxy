---
name: hyproxy-test
description: Run HyProxy's targeted tests or full verification, diagnose failures in local or GitHub Actions runs, and distinguish platform-specific skips from missing coverage.
---

# Verify HyProxy

Run [verify.ps1](scripts/verify.ps1) with PowerShell 7.2 or later. It locates the solution from its own directory. The examples use repository-root paths.

```powershell
$verify = '.agents/skills/hyproxy-test/scripts/verify.ps1'
pwsh -NoProfile -File $verify -Suite DotNet -Filter 'FullyQualifiedName~ConfigStoreTests|FullyQualifiedName~RoutingTests'
pwsh -NoProfile -File $verify
```

## Select checks by impact

- For .NET changes, select a matching class from `tests/ReverseProxy.Tests`. Omit `-Filter` for the full .NET suite. A test run with no passing cases fails even if VSTest returns success.
- For rule edits and polling races use `-Suite JavaScript`. For navigation, session or form changes use `-Suite Browser`. The latter rebuilds the embedded assets and launches an isolated Edge session against a temporary proxy.
- For installation, certificate enrollment or the diagnostic helper use `-Suite PowerShell`. Windows PowerShell injects upgrade failures and uses mock service and enrollment providers and an offline folder. Never point a fixture at production data.
- For reload and performance checks run `TrafficReloadTests` in isolation. The README development checks describe `HYPROXY_LOAD_SECONDS` and detailed output. Report successful throughput, 503 count, latency and sampled test-process memory separately.
- For full verification run without arguments on Windows. See [development prerequisites](../../../README.md#development-checks). The script stops at the first failing suite. Run independent suites separately when needed.
- Windows skips the TCP backlog timeout case. Use `-Suite LinuxTimeout` on Linux or verify the `linux-connect-timeout` job on the same GitHub commit before claiming full coverage. For release packaging see `$hyproxy-release`.

## Investigate failures

Read the first failing assertion and stack trace. The .NET runner prints a unique TRX path under `tests/ReverseProxy.Tests/TestResults`. Compare the failing case in isolation with the parallel suite. Check encoding, file sharing and loopback bindings when behavior differs by host. Preserve the original behavior being tested. Use controlled synchronization for ordering problems and the existing `ManualTime` for tests of time-based policy.

If asked to fix the failure, add a regression case, run it and recheck the affected suite. For CI use the failing job log at the requested SHA. Report the exact scope, counts, skipped and unavailable checks, and any difference between local and CI results. Do not rerun a failing job indefinitely.
