---
name: hyproxy-admin
description: Build or fix HyProxy's embedded admin dashboard and management API, including account and session flows, status polling, forms and configuration edits.
---

# Change the admin experience

Map the user action to its page module in `src/ReverseProxy/Admin/Ui`, the request in `api.js` and the owning handler in `Admin`. Keep browser state, API responses and persisted settings consistent.

## Choose the owning component

- `AdminApp.cs` hosts the loopback-only app and enforces Host, content policy and API session checks. `AccountApi.cs` maps account routes separately. Keep owner-only account operations enforced on the server and audit relevant mutations without passwords, bodies or session keys.
- `AdminApi.cs` connects settings, status and diagnostics handlers. For access previews call `ActiveConfig.PreviewAccess`. For live status reuse a single configuration snapshot and keep the polling response bounded.
- `Ui/app.js` registers pages. Follow the `title` and `open(page)` convention. Return an update callback that preserves active controls during polling. Use `dom.js` text nodes and local ES modules so embedded pages work under the existing content policy. Check the embedded resource glob when adding assets.

## Handle edits

- Use `form.js` to associate server field paths with controls. Use `state.js` to save a cloned configuration against its version. Capture every affected section with `remember` before editing. A 409 allows one refresh and retry when those sections are unchanged. Full imports and restores keep the operator's original version and never retry automatically.
- Keep delayed polls from replacing newer saves. Use the session abort signal for pending work. Publish live data and settings together only when their versions agree. Exercise follower mode, interrupted responses, sign-out and re-login.
- Display both `wanted` and `open` from live listener status. Send unsaved host aliases, original-host preference, path, validated request headers and strictness to the server test.
- Compare effective site and server pairs for multi-site rules even when their address list stays unchanged.
- Keep site and rule transformations in `site-edit.js`. Track original row addresses through insertions and deletions, preserve shared references and show affected rules before saving. Empty conditions mean any value, so losing the last reference must never silently expand a rule.

## Test the interaction

Use `AdminPageTests`, `AccountTests` or `AdminSessionTests` for the API contract and authorization. Use `tests/ui/site-edit.test.mjs` for isolated edit and race cases. Rebuild Release before running `tests/ui/smoke.py` because the executable embeds the UI. Extend the Edge flow for the changed interaction and verify the result after a reload.
