---
name: hyproxy-proxy
description: Change HyProxy's public request handling, including YARP routing, access checks, destination selection, retries, forwarding, TLS and traffic recording.
---

# Change request handling

Start with `src/ReverseProxy/Proxying/ProxyApp.cs`. Trace one request from connection admission to the backend and back. Identify where the behavior should run once per connection, once per request or once per forwarding attempt.

## Preserve the relevant boundaries

- **Admission and routing.** `ConnectionAdmission` filters addresses before TLS. `ProxyPipeline.CheckAddressAsync` also checks each request so a revoked client on an existing connection loses access. Host specificity takes precedence over path length. Keep `Config/ActiveConfig.PreviewAccess` consistent with the live site and destination decisions.
- **Access.** Use `Access/RequestPath` and `RuleSet` for the two path interpretations. A block can match either path. An allow must cover both. Keep disabled and rule-blocked servers out of every attempt, including when all eligible servers appear unhealthy.
- **Reload.** Read the request's settings from `RequestNote`. Preserve the route revision check in `FindSiteAsync` and the snapshot check in `CheckRulesAsync`. A mismatch can return 503 before forwarding. Once forwarding starts, keep transforms and log preferences on the captured snapshot.
- **Listeners and names.** Redirect only to HTTPS bound on the incoming interface. Test startup, busy ports, partial moves and swaps. Compare Unicode and ASCII names through `HostPattern.CanonicalHost`, preview, TLS and live routing.
- **Health.** Keep the dashboard test and YARP request factory together in `HealthProbe`. Include changes of probe identity in cluster settings and test immediate rechecks with a long interval. Exercise failover with a mix of healthy, unhealthy and disabled destinations.
- **Dispatch.** Rule filtering and rate limiting run outside `ServerRetry`. Affinity, balancing and passive health checks run inside it. Register a new balancing policy in `ProxyApp` and map it in `ActiveConfig.ToCluster`. Select from YARP's eligible destinations.
- **Retries.** Use `ServerRetry.IsSafeToRepeat` and `Failure` to distinguish a failed connection from an uncertain outcome after dispatch. Preserve the body check, cancellation and response-start guards. Reset per-attempt response, error and affinity state before trying another server.
- **Transforms.** Check `ForwardingTransforms` alongside `Config/HeaderValidation.cs` for header changes. Preserve original URL handling, WebSocket upgrades, loop detection and the Windows sign-in refusal.

## Demonstrate the change

Use `TestProxy` and `TestBackend` in `tests/ReverseProxy.Tests`. Assert what reached each backend as well as the client response. For access changes compare the preview with real requests. For retries count backend calls and check the logged outcome. For reloads hold one request open across a change, then send a second request. See `RuntimeTests.cs` for examples.
