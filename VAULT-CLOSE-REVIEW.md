# Vault close review (G17)

The panel now skips dismount when it never successfully mounted a vault.
Before mounting, it refuses a W: drive letter that is already in use. An
ordinary close requests a non-forced dismount only after the panel recorded a
successful mount, and keeps the window open if the drive is still mounted.
It does not change the existing access command, executable names, installer,
or service.

Run the synthetic close-state tests without mounting a volume:

    dotnet run --project tests/VaultClose.Tests/VaultClose.Tests.csproj -c Release

These tests do not exercise VeraCrypt, WinForms lifecycle, session or idle
auto-lock, shutdown, or another process replacing the drive after the panel
mounted. Those retain their existing limitations and need a fresh Windows VM
with a synthetic vault before release. This change is not a release.
