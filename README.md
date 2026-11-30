<p align="center">
  <img src="frontend/public/apple-touch-icon.png" alt="Windocean Clean app icon" width="84" height="84">
</p>

<h1 align="center">Windocean Clean</h1>

<p align="center"><strong>See where your disk space goes.</strong></p>

<p align="center">
  A Windows x64 desktop app for finding large files, inspecting app storage, and tracking drive usage across scans.
</p>

<p align="center">
  <a href="https://github.com/vutikurishanmukha9/WindOcean/actions/workflows/windows.yml"><img src="https://github.com/vutikurishanmukha9/WindOcean/actions/workflows/windows.yml/badge.svg?branch=main" alt="Windows build status"></a>
</p>

<p align="center">
  <a href="#run-the-windows-app">Windows app</a> ·
  <a href="#try-the-browser-demo">Browser demo</a> ·
  <a href="#package-a-windows-download">Package a download</a> ·
  <a href="#how-windocean-measures-storage">How it measures storage</a>
</p>

## What you can find

| View | What it shows |
| --- | --- |
| **Overview and treemap** | Drive capacity, storage by category, and the files and folders that account for the most disk space. |
| **Applications** | Allocated space in installation folders and recognized app data, including caches and extensions. |
| **Large files and developer storage** | Size-ranked files, dependency folders, and recognized developer data such as virtual disks. |
| **Scan history** | Drive usage at each completed scan, so you can see when storage grew. |

> Scans are read-only. Windocean runs with your Windows user permissions and keeps scan metadata and history on your PC.

## Run the Windows app

| Requirement | Details |
| --- | --- |
| Operating system | Windows 10 or 11, x64 |
| Desktop runtime | [Microsoft WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/#download) |
| Build tools | [PowerShell 7](https://learn.microsoft.com/powershell/scripting/install/installing-powershell-on-windows), [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), and [Node.js](https://nodejs.org/) 22.12 or newer |

From a PowerShell 7 terminal:

```powershell
git clone https://github.com/vutikurishanmukha9/WindOcean.git
cd WindOcean
.\scripts\Start-Windocean.ps1
```

This builds the frontend and opens the Windows app. Choose a drive and select **Scan drive**. After it finishes, open **Overview** or **Applications** to drill into the results. **Scan coverage** shows inaccessible paths and entries the scanner skipped. Canceling a scan keeps the last completed result available.

### If you already have a package

- **Installer** Run the Windows setup executable, then open **Windocean Clean** from the Start menu.
- **Portable ZIP** Extract the full archive to a folder and run **Windocean.exe**.

The packages include the .NET runtime. WebView2 renders the app’s interface inside its own window. The app works offline once that runtime is available.

## Try the browser demo

```powershell
cd frontend
npm ci
npm run dev
```

Open the Vite URL in your browser and expand **Interactive demo**. Choose a sample drive and try a simulated scan. For an example of application attribution, select **Applications → Visual Studio Code** from the Windows sample drive and compare the installation with the storage it uses elsewhere.

## Package a Windows download

Run from the repository root on Windows:

```powershell
.\scripts\Build-DownloadPage.ps1
```

The script builds a self-contained Windows x64 app and stages the download site under `frontend/dist`. The portable ZIP and its SHA-256 metadata are written to `frontend/dist/downloads`. When `ISCC.exe` is on `PATH` or provided with `-InnoCompiler`, the site also includes a Windows installer.

Preview the packaged site and test its download links:

```powershell
cd frontend
npm run preview
```

For a standalone desktop build, run [`Publish-Windocean.ps1`](scripts/Publish-Windocean.ps1). It writes the executable and runtime files to `artifacts/win-x64`.

## How Windocean measures storage

| Measurement | What it represents |
| --- | --- |
| **Drive usage** | Used space reported by Windows for the entire volume. |
| **Indexed allocation** | Disk space occupied by the accessible files Windocean measured. Shared hard-linked allocation is counted once. |
| **Logical size** | The length of a file’s main data stream. |
| **Attributed storage** | Indexed allocation matched to recognized app directories or registered installation paths. Files with unclear ownership stay unattributed. |

Filesystem metadata, protected paths, and linked or offline entries can account for differences between Windows drive usage and the scan total. The scanner records coverage alongside the results.

Windocean keeps the latest completed file index and usage history in `%LOCALAPPDATA%\Windocean Clean\storage.sqlite`. Set `WINDOCEAN_DATA_DIRECTORY` before launch to choose another local folder.

## Development

```powershell
dotnet test .\backend\Windocean.Tests\Windocean.Tests.csproj
.\scripts\Publish-Windocean.ps1
.\scripts\Test-LocalAgent.ps1
```

The smoke test starts the published app in headless mode and scans a synthetic Windows drive fixture.

| Directory | Contents |
| --- | --- |
| [`frontend/`](frontend/) | React and TypeScript interface, interactive demo, and download page. |
| [`backend/Windocean/`](backend/Windocean/) | Windows Forms host, local scanner, and SQLite index. |
| [`backend/Windocean.Tests/`](backend/Windocean.Tests/) | Tests for measurement, attribution, and scan storage. |
| [`rules/`](rules/) | Browser and developer-tool attribution rules. |
| [`scripts/`](scripts/) · [`installer/`](installer/) | Build, packaging, smoke-test scripts, and the Inno Setup definition. |

## License

Windocean Clean is released under the [MIT License](LICENSE). The [font licenses](frontend/public/licenses/) are included separately.
