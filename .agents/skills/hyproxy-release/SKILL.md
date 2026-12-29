---
name: hyproxy-release
description: Prepare and verify a HyProxy Windows x64 release, generate a ZIP and SHA-256 file, or carry out requested pull request, merge and GitHub release steps.
---

# HyProxy release

## Establish the version

Check `git status --short --branch`, the target branch, and `Directory.Build.props`. Keep the existing version unless the task requests a bump. HyProxy prints a three-part version from the assembly. Check the diff against the previous release when writing release notes. Include new defaults, upgrade requirements and rollback instructions, especially when an older build would reject new JSON fields.

## Build and verify

Use the development checks in `README.md` when preparing a release. Verify the separate Linux connection-timeout check in CI since Windows skips it. Keep test results separate from the packaging result.

From the repository root on Windows with PowerShell 7.2+ and .NET 10, run

```powershell
pwsh -NoProfile -File .agents/skills/hyproxy-release/scripts/package.ps1
```

Pass `-ExpectedVersion X.Y.Z` to check a requested version. Use `-OutputDirectory` to select a destination relative to the current directory or an absolute path. The default is the repository's `dist` directory. If an archive or checksum already exists, use the paths printed by this run. Existing files are preserved.

The script checks the self-contained executable, installer, uninstaller, renewal script, README and synchronization guide. When changing the distribution, keep its manifest, installer and uninstaller in agreement. Report both output paths and the SHA-256 digest. Packaging leaves installed services untouched.

The package check exercises the installer's version, init, check and show commands on isolated data. Keep the renewal script together with the executable providing the certificate lookup command. Verify the installer failure and rollback tests before publishing.

## Deliver only the requested changes

- For a PR, compare against the remote base and include only the requested files. Check for an existing PR on the branch before creating one. Summarize changes, test outcomes and untested integrations.
- For an authorized merge, verify CI and review requirements on the current PR head. If a job fails, inspect the failure before retrying. Merge the verified SHA and confirm the result on the base branch.
- Publish a tag or GitHub release only when requested. Package the exact release commit, confirm the version matches, and attach its ZIP and checksum together. Check for an existing tag or assets before publishing and preserve any conflicting release.
