# Prifol file safety review

The review branch includes a copy-only safety component. It does not change
the installed app, add/remove buttons, or the uninstaller. Do not use an
existing installer to exercise this code.

`VerifiedFolderCopy` checks available space, rejects nested destinations and
reparse points, copies ordinary file data into a new staging directory, and
compares counts, file lengths, SHA-256 content, and source inventory before
renaming the result into an unused destination. It preserves last-write
timestamps and empty folders. The source is never removed. ACLs, alternate data
streams and other specialised filesystem metadata are not guaranteed. Do not
treat this as a complete Windows system backup or use it on a directory other
programs are actively changing.

A failed or interrupted operation may leave a staging directory with an
incomplete marker beside the intended destination. Its files are not a verified
backup, and may be plaintext if the intended target was an ordinary drive.
Never delete or modify the source based on that marker. The marker does not
record filenames, paths, or credentials. Cleanup or resumption of interrupted
copies, safe removal of a verified source, locked-vault drive ownership, and
installer integration are not part of this unit.

Run the dependency-free synthetic test project with .NET 8:

    dotnet run --project tests/VerifiedFolderCopy.Tests/VerifiedFolderCopy.Tests.csproj -c Release

## Recovery acceptance criteria for later integration

- The installer generates a unique cryptographically random recovery key per
  setup, plus any enabled mail codes. The user does not pick recovery material.
- The documented launch command is wv. The user chooses the password shared
  by the app and vault; the launch command neither verifies nor bypasses it.
- Skipping mail fields leaves the app fully usable in recovery-key-only mode.
- A wrong SMTP app password gives a plain retry-or-skip error; setup can
  continue without mail. Do not send real mail in automated tests.
- A stored hash alone cannot recover an encrypted volume secret. Do not claim
  recovery until the encrypted key-wrap design and retry/failure paths have
  been verified with new synthetic vaults.
