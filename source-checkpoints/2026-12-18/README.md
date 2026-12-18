# WinVal source checkpoint · 18 December 2026

This directory is a source backup for review. It is deliberately separate from the product tree. It is not a release, installer, or approval to enable Move. No workflow or product file is modified by the checkpoint.

| Location | Contents and status |
|---|---|
| installed-copy-candidate | Exact generic C# source of the copy-only installer/application candidate and its synthetic tests. The integrated flow does not enable Move. |
| unwired-native-move-delta | Two generic Windows boundary/journal source files, relative to the identical shared Core of the copy-only candidate. They are not wired to the app or installer. |
| patches/installer-and-launcher-review.patch | Standalone reviewed launcher identity and fresh-install/rollback source patch, not applied to the product. |
| patches/backup-lifecycle-v3.patch | Standalone backup lifecycle source and tests, not wired to a Windows mount/dismount flow. |
| uninstall-export-v3-candidate | Standalone export verification candidate and synthetic tests. It does not run uninstall or remove the vault. |

Existing product/review code is inherited from the safety branch. Private QA fixture configurations, machine identifiers, installers, drivers, vaults, test data and logs are deliberately excluded. Checkpoint source bytes are individually recorded in source-manifest.json. Components have portable or isolated test evidence; the installed Move path and release prerequisites on clean Windows 10 and Windows 11 are not qualified. Do not merge this directory into a release build or run its test inputs against real user data.
