---
name: hyproxy-feature
description: Implement a HyProxy feature spanning multiple components, such as a new site option that changes forwarding and the admin dashboard. Use for end-to-end behavior changes and integration work.
---

# Deliver a HyProxy feature

Identify one observable outcome, the default for existing installations, and what a running request should see during a settings change. Trace a similar feature first. For a site option, `RequestsPerMinute` is a compact example. For changes to forwarding, trace `RequestHeaders`.

## Follow the affected paths

- For persisted settings, start in `src/ReverseProxy/Config/ProxyConfig.cs`. Use `$hyproxy-config` for validation, compatibility and how snapshots become active. Decide whether data belongs in portable settings or machine-local storage before adding a field.
- For traffic behavior, use `$hyproxy-proxy` to place the change in the middleware order in `Proxying/ProxyApp.cs`. Specify whether it runs once per visitor request or once per backend attempt. If users need to explain an outcome, account for its status, traffic record and dashboard display.
- For administration, use `$hyproxy-admin`. Check the API response, the initial form for a new item, editing existing items and saving through `Admin/Ui/state.js`. Preserve fields outside the editor's scope.
- For installation or operation changes, follow `CommandLine.cs` through the PowerShell scripts. Keep the help text and the operator steps in `README.md` consistent.

## Prove the behavior

Start with a focused example, then cover the relevant boundaries. A persisted option usually warrants an old file without the field, an invalid value, a save and reload, and a live request showing the configured behavior. Use `tests/ReverseProxy.Tests/TestProxy.cs` and `TestBackend.cs` for observable forwarding results. Use the browser smoke test if the operator workflow changes.

Use `$hyproxy-test` for the appropriate checks. Report default behavior, upgrade implications and any untested environment. Leave release numbering and external actions to the requested release workflow.
