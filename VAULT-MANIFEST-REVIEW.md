# Vault manifest integrity review (H20 / F14 foundation)

The manifest codec reads and writes a flat JSON array. Every file has exactly
`relativePath`, `size`, `modifiedUtc`, and `sha256`. Relative paths are
canonical, slash-separated names within a selected folder, timestamps are UTC,
and digests are lowercase SHA-256. The reader rejects duplicate names, duplicate
or extra properties, traversal paths, and malformed sizes or hashes.

Capture streams file contents and rejects reparse points. Verification rejects
different names, counts, lengths, UTC modification times, or hashes. An invalid
input or unsuccessful same-directory replacement does not remove the existing
manifest; successful replacement rewrites rather than appends. Manifest methods
do not log, move files, delete originals, or use paths from manifest entries to
open files. That reduces risk during future uninstall integration, but does not
authenticate metadata or identify a mounted vault. Only a caller that owns the
mount and has quiesced writes may trust the captured snapshot. NTFS alternate
data streams and permissions are not covered.

Nothing is wired to a running installation, and no production manifest or event
log is read or changed. An eventual exporter must refuse to delete anything on
a mismatch and separately validate the authorized target and exact source mount.

Synthetic tests (including corruption, failure to replace, and schema):

    dotnet run --project tests/VaultManifest.Tests/VaultManifest.Tests.csproj -c Release
