# Microsoft Store packaging

The Windows Store edition is a self-contained x64 WPF app for Windows 11. Its identity and publisher are set in [AppxManifest.xml](../../installer/msix/AppxManifest.xml) from the Partner Center Product identity page. It uses a separate encrypted local index, starts without requesting elevation, and lets the Store handle updates. The package version is independent of the direct-download app version in `frontend/package.json`.

The Store build uses SQLite3 Multiple Ciphers in SQLCipher 4 mode. Windows Data Protection API protects the randomly generated database key for the current Windows user. WindOcean migrates an existing Store index in place and needs its associated key file when reopening it. Package distribution includes the upstream license notices.

## Build the candidate

Install the .NET 10 SDK and Windows SDK packaging tools, then run from the repository root:

```powershell
./scripts/Package-WindowsMsix.ps1
```

The script finds `MakeAppx.exe` in the current path or a standard Windows SDK installation. Use `-MakeAppx` to specify another location. It writes the unsigned package to `artifacts/store/` and prints its SHA-256 hash. The **Windows Store package** GitHub Actions workflow builds the same candidate and saves it as a workflow artifact. Use `-PackageVersion` for a subsequent Store release and `-OutputDirectory` to rebuild a candidate locally at the same version.

## Validate before submission

1. On a clean Windows 11 x64 test machine, sign a copy using a trusted test certificate whose subject matches the manifest `Publisher`. Install the signed copy as a standard user. Keep the original for Partner Center.
2. Verify startup, scanning, export, and SQLite writes. Check that Store and direct-download copies can coexist, and that a newer MSIX preserves Store scan history. Verify uninstall behavior and the absence of GitHub update prompts in the Store edition.
3. Check hard-link and CompactOS accounting on NTFS. Move a disposable file to the Windows Recycle Bin and restore it there. Verify that changes to the selected file, disabled recycling, and unsupported drives leave the file in place. Validate Docker and NuGet recovery separately, including denied access and missing prerequisites.
4. Verify the Partner Center display name against the manifest and update the privacy policy to describe the encrypted local index and exported reports. Windows App Certification Kit is an optional local precheck.

## Partner Center privacy wording

WindOcean Clean stores its scan index, history, and settings in an encrypted SQLite database in your Windows user profile. Windows Data Protection API protects the database key for your Windows user account. The Store edition processes scan data on your device. Reports you export are separate files, and WindOcean omits full paths by default.
