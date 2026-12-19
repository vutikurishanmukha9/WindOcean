# Desktop privacy and accounting

The native window, scanner, and SQLite index run in a single desktop process under the current user. The scanners open local paths for metadata and skip linked, offline, or out-of-scope entries. Windows reads application inventory from local registry views and bundled rules. macOS reads app bundle metadata and applies local path patterns. The desktop runtime works offline with local metadata. The browser sample uses its own fixture data.

File paths, modification times, size, ownership evidence, and file identity are sensitive local metadata. SQLite databases use each platform's per-user application data location by default. Windows prevents concurrent writers from opening the same app index. macOS commits the detailed index and summary together in SQLite. Report export is user-initiated and path redaction is the default. Windows can include paths by explicit choice. Users can recognize the redacted portable format by its common version and platform fields.

The Windows update check requests public release metadata from GitHub. The request contains no file paths, scan data, or account credentials. Startup checks can be turned off in Settings. Scanning and reviewing the local index work offline.

Filesystem traversal can race with file moves, permission changes, and mount events. Windows skips reparse and offline entries and rechecks file attributes on the measurement handle. macOS uses metadata-only queries and skips symlinks, dataless entries, firmlink aliases and mount crossings. A changed volume or coverage boundary invalidates growth comparison. Scans containing the same excluded paths can compare the measured subset. APFS sharing, reserved space, unreadable data, and live changes limit physical accounting.

Windows recovery requires user confirmation after a preview. The NuGet action verifies the path and identity from the same handle used to remove each reviewed cache file. The Docker action targets reviewed cache IDs through the local Docker Desktop Linux engine. The local index keeps recovery estimates, measured cache change, observed Windows free-space change, and results. An interrupted action requires a fresh preview. Same-user malware can access local files using the user's permissions.

Distribution signing and Mac notarization are separate release steps. Validate signed install, update, and uninstall on test hosts before distribution. Benchmark access, cancellation, and accounting on representative NTFS and APFS fixtures before making performance or parity claims.
