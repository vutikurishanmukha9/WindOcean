<p align="center">
  <img src="frontend/public/apple-touch-icon.png" alt="WindOcean Clean app icon" width="84" height="84">
</p>

# WindOcean Clean

WindOcean Clean is a native, offline storage analyzer. It measures accessible files, explains which applications own the allocation, and compares repeated scans of the same drive or folder. The desktop apps keep scan metadata on your device and scan with the current user's permissions.

## Microsoft Store

**[WindOcean Clean on the Microsoft Store](https://apps.microsoft.com/detail/9PCLKHZ3RQBS?hl=en-us&gl=US)** · [India Store listing](https://apps.microsoft.com/detail/9PCLKHZ3RQBS?hl=en-in&gl=IN)

Six Faces publishes WindOcean Clean for Windows 11 x64 on the Microsoft Store.

## Windows

The Windows source includes features planned for a future Microsoft Store update, including the Recycle Bin tab and the redesigned App updates panel.

To build and launch the Windows desktop app from source, use PowerShell 7 and the .NET 10 SDK.

~~~powershell
.\scripts\Start-Windocean.ps1
~~~

Choose a drive or folder and select **Scan**. **Files and folders** opens with the largest individual files ranked by allocated size. In **Overview**, select a treemap folder to drill down or a file tile to locate it in the list. Select an eligible file and choose **Move to Recycle Bin…** to review its location and allocation. Windows can restore the file from the Recycle Bin, and it may still use space on the drive. Scan the same scope again to refresh the storage totals. In **Applications**, select an app to see its measured installation and data, confidence, and evidence paths. **Coverage** lists examples of skipped or unreadable paths. Run a second scan of the same scope to see observed changes and the largest changes by owner and folder in **Timeline**. Press **Ctrl+F** to open file search.

Open **Recycle Bin** to find files and folders still in the Windows Recycle Bin. You can search by name or original location, sort by size or deletion date, and request that Windows restore the selected item.

Choose **Cloud files** in **Files and folders** to see supported cloud placeholders, their logical size, and measured local allocation. **Coverage** shows cloud files whose local allocation was unknown. Pick **GB** or **GiB** in **Settings → Storage units**. Reports keep the original byte counts.

After scanning a drive with Windows-managed storage, open **Coverage → Windows system storage** to see which locations the scan measured and which Windows manages separately. Select a location for details and its Windows Settings shortcut when available.

Open **What changed** after a comparable scan to see changes by application, folder, and tracked project. Select a group to inspect the paths behind it. Add tracked project folders in **Settings**. Comparable whole-volume scans show the change in used space alongside the indexed change and the unexplained difference.

Open **Recovery**, choose Docker build cache or NuGet HTTP cache, and select **Preview**. Review the items and approve removal to run the action. WindOcean measures the cache and Windows free space again and saves both results in the **Timeline**. Docker recovery uses the local Docker Desktop Linux engine and supports up to 200 private, unused build-cache records per preview. Docker's cache measurement is inside its Linux engine. WindOcean displays the observed Windows drive change separately. NuGet recovery uses the standard local HTTP cache.

Select **Export** to save JSON or CSV. The privacy prompt defaults to omitting file and folder paths. The Microsoft Store edition encrypts the local scan index, and Windows protects the encryption key for the current user. **Settings → Local index folder** shows the index location. The standalone Windows build uses **%LOCALAPPDATA%\Windocean Clean\storage.sqlite** by default. Set **WINDOCEAN_DATA_DIRECTORY** before launching that build to use a different folder.

The Microsoft Store manages updates for the Store edition. In **Settings → App updates**, select **Open Microsoft Store** to open WindOcean Clean’s listing.

~~~powershell
dotnet test .\backend\Windocean.Tests\Windocean.Tests.csproj -c Release
.\scripts\Publish-Windocean.ps1
.\scripts\Test-WindowsDesktop.ps1
~~~

The standalone publish writes a self-contained app to **artifacts/native-win-x64**. Run **Windocean.exe** from that folder. To build an x64 MSI, install WiX 5 or newer and the matching `WixToolset.Util.wixext` extension, then run **scripts/Package-WindowsMsi.ps1**. Pass a signing certificate thumbprint and RFC 3161 timestamp URL to sign the executable and installer with SignTool. A separate **scripts/Build-DownloadPage.ps1** packages the portable ZIP and, when Inno Setup is available, the per-user setup executable for the download site.

Use **-RequireSigned**, **-CertificateThumbprint**, and an HTTPS **-TimestampUrl** to produce a signed Windows release with signature and timestamp verification. The download page builder uses these settings for the Inno installer as well. The interactive uninstaller offers to remove the default local SQLite index and scan history.

The MSI and EXE installers both install for the current user. Uninstall an older machine-wide MSI or the other installer edition before switching. Keep the local index when uninstalling to carry your scan history across.

Use matching, pinned WiX CLI and `WixToolset.Util.wixext` versions in automated MSI builds. The MSI uses the WiX close-applications action to check that WindOcean has exited before an upgrade.

Run `./scripts/Publish-Windocean.ps1 -SingleFile` to build the standalone executable in `artifacts/single-win-x64`. To publish a signed release after v0.2.3, configure signing and push a stable version tag that matches `frontend/package.json` at the tagged commit. The Windows workflow publishes the executable and its SHA-256 checksum after signing approval, signature verification, and a smoke test.

## Code signing policy

Microsoft signs packages distributed through the Microsoft Store. Standalone Windows releases on GitHub through v0.2.3 are unsigned. The GitHub release workflow requires a verified signature and timestamp for future releases. Releases signed through the Foundation program would credit [SignPath.io](https://about.signpath.io/) and [SignPath Foundation](https://signpath.org/).

The repository maintainer, [Shanmukh](https://github.com/vutikurishanmukha9), is responsible for commits, reviews, and approving release signing requests. The desktop app processes scans locally and network transfer of reports depends on what the user does with exported files. See the [desktop privacy policy](shared/docs/desktop-privacy.md) and the [SignPath setup guide](shared/docs/signpath.md).

## macOS

The SwiftUI source targets Apple silicon and macOS 14 or later. Build and test with Xcode and Swift 6 on a Mac.

~~~sh
swift test --package-path macos
bash scripts/Package-Mac.sh
open "artifacts/macos/Windocean Clean.app"
~~~

The packaging script builds a local app bundle and DMG. For distribution, set **WINDOCEAN_MAC_SIGN_IDENTITY** to a Developer ID Application identity and **WINDOCEAN_NOTARY_PROFILE** to a stored Notary Tool keychain profile. The app stores metadata under **~/Library/Application Support/Windocean Clean**. The **Coverage** view shows skipped and unreadable paths and points to macOS Full Disk Access settings. JSON export omits full paths.

## Storage accounting

| Measurement | Meaning |
| --- | --- |
| Volume used | Total capacity minus free space reported by the operating system. On APFS it can describe a shared container. |
| Indexed allocation | Allocated blocks reported for accessible files in the selected scope. Hard-linked allocation counts once. |
| Logical size | File length. Sparse and compressed files can have a different allocated size. |
| Unexplained usage | The difference between a comparable whole-volume reading and indexed allocation, when that calculation is available. Protected paths and filesystem overhead can contribute. APFS clones, snapshots, and shared extents prevent a reliable physical reconciliation. |
| Observed growth | The change in measured allocation between consecutive scans with a matching scope, volume identity, rule version, and coverage. |

The index retains the latest detailed file list and up to 30 summaries with bounded change records per scope. Use **Settings** to keep fewer summaries. Cancelled or interrupted scans leave the last completed index available. Scan results are observations collected over time. They cannot identify which process wrote a file or establish how much space deletion would recover.

Windows ownership uses uninstall registry locations and versioned path rules. macOS ownership uses application bundle IDs and known paths. Both preserve ambiguous claims as shared or unattributed. Application discovery and APFS accounting still require validation on their target platforms.

## Browser demo

The separate download site uses sample data. Run **npm ci** and **npm run dev** from **frontend** to try the demo in a browser.

To preview local release files generated by **scripts/Build-DownloadPage.ps1**, run **npm run preview** or set **VITE_DOWNLOADS_BASE** to `/dist/downloads/` before starting the dev server.

The production build emits `_headers` for static hosts that support it. If your host uses another format, apply the same response headers in its configuration.

## Project layout

| Directory | Contents |
| --- | --- |
| [backend/Windocean](backend/Windocean) | Windows WPF shell, Win32 scanner, attribution, and SQLite storage |
| [backend/Windocean.Tests](backend/Windocean.Tests) | Windows measurement, migration, and snapshot tests |
| [macos](macos) | SwiftUI shell, Darwin scanner, SQLite storage, and fixture tests |
| [shared/schemas](shared/schemas) | Common JSON report schema |
| [rules](rules) | Windows application and developer path rules |
| [installer](installer) and [scripts](scripts) | Launch, publish, package, and smoke-test tooling |

Scanning is read-only. Windows recovery requires a separate preview and confirmation. Duplicate hashing, process monitoring, forecasting, and the local assistant are later roadmap phases. See the [desktop privacy and accounting notes](shared/docs/desktop-privacy.md) for the storage and release boundaries.

## Font licenses

The browser demo includes [font licenses](frontend/public/licenses/).
