---
name: hyproxy-config
description: Develop HyProxy's JSON settings schema, validation, compatibility, live reload, conflict handling, backups, restore and publisher or follower synchronization.
---

# Change configuration safely

Work from `src/ReverseProxy/Config`. Identify which input paths the change affects. Local files, dashboard saves, imports, restores and follower updates can reach the same runtime settings through different code.

## Schema and validation

1. Define the setting and its absent-field behavior in `ProxyConfig.cs`. Read a fixture from the older format before changing serialization. `ConfigJson` accepts comments and trailing commas but rejects unknown or repeated properties and numeric enum values. Check `AdminApp` JSON options too. Document any downgrade constraint.
2. Put normalization and field errors in the relevant `ConfigCheck` partial, such as `SiteValidation.cs` or `RuleValidation.cs`. Use indexed JSON field paths that the dashboard can highlight. Resolve references to configured names and addresses while preserving rule order and scope.
3. Trace the value through `ActiveConfig` or its direct runtime consumer. Check whether the CLI, admin editor, export and synchronization should expose it. Credentials and private keys stay outside the shared configuration.

## Persistence and publication

- For edits, follow `ConfigStore.Save`. Reconcile pending disk changes before comparing `basedOn`, keep a backup and check the expected file contents again before replacement. Import and restore use the same validation and conflict handling. Resolve backup IDs through `ConfigHistory`.
- Pair configuration and version from one `ConfigSnapshot`. Its content hash tests equality. Preserve commit order through `ConfigPublisher`, which queues under the writer lock and delivers outside it. Check both listener and YARP consumers if delivery changes.
- Preserve the last working settings on invalid edits and startup recovery. Only a fresh standalone instance creates settings automatically. Check `ConfigFile.HasRecoveryData`, CLI `init` and `scripts/install.ps1` together. A deliberate repair should retain a backup of the damaged file.
- For synchronization, read `docs/sync.md`. Keep the single writer lease, follower write restrictions, machine-local listener settings and restart cache. Use temporary folders in tests. A local folder test covers the protocol but cannot establish network-share permissions or availability.
- Restart both roles without `config.json`. A publisher must suspend publication until repair. A follower can recover its own listeners from `config.last-good.json` and rebuild the cache. Without a valid local copy, it must wait for repair and restart.

## Verify the affected paths

Use `ConfigCheckTests` and `SettingsTests` for defaults, invalid values and round trips. Use `ConfigStoreTests` for stale versions, edits before the next poll, delayed subscribers, failed writes, recovery and synchronization. For runtime effects, verify routing or bound ports after reload. For API changes, check the returned field errors and HTTP 409 responses in `AdminPageTests`.

For duplicate properties, send raw JSON through the API and test file edits, imports, restores and follower updates. Confirm the active version and sites stay unchanged. For conflicts, race a valid manual edit against a save and verify the later writer sees the updated version. For synchronization, interrupt both reads and writes, then verify recovery with different publisher and follower ports.
