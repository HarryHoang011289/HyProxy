---
name: hyproxy-review
description: Review a HyProxy pull request, working tree, release diff or named subsystem for concrete regressions, maintainability concerns and gaps in behavioral coverage. Use when the user asks for a review or risk assessment.
---

# Review HyProxy changes

Establish the comparison first. For a PR use its actual base, head and merge base. For local work check staged, unstaged and untracked files. For a release use the requested tag or revision. State the range and any missing evidence. Keep review-only requests read-only.

## Trace the observed behavior

Pick the relevant checks and follow a change from its input to a visible outcome. Paths below are under `src/ReverseProxy`.

- **Settings** — Compare `Config/ConfigCheck.cs` and its partials, `ConfigStore.cs` and `ConfigPublisher.cs`. Check a save racing a file edit, stale replacements, recovery and delivery order. Compare the reported version with the actual snapshot. Check that follower listeners remain local.
- **Traffic** — Read the middleware order in `Proxying/ProxyApp.cs`. Compare the selected route, rules, eligible servers and transforms for the same request. Check whether a retry could repeat a write, cross a rule boundary or consume quota twice. Compare the admin preview with the live decision.
- **Dashboard** — Inspect account authorization on the server, response shapes and ES module consumers. Trace a delayed poll or 409 through `Admin/Ui/state.js`. For renames and deletions check mixed-case references, shared destinations and empty rule conditions.
- **Operations** — Follow stop and failure paths in `Hosting/ProxyServer.cs`, `Traffic/TrafficLog.cs` and any affected watcher. Check the pending work, cancellation deadline and error reporting. Compare packaged paths against both installation and removal scripts.

## Report actionable findings

Give the most consequential findings first. For each, identify the file and line, triggering conditions, visible impact and a focused correction or regression test. Label inferred risks separately from reproduced failures. Use existing tests or isolated fixtures when they can resolve uncertainty. Keep stylistic preferences separate from defects. If no material findings remain, say so and name relevant coverage gaps and checks actually run.
