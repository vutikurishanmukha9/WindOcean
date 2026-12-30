[CmdletBinding()]
param(
    [string]$Dotnet = 'dotnet',
    [string]$MakeAppx,
    [string]$OutputDirectory,
    [version]$PackageVersion,
    [version]$MaxVersionTested
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$packageSource = Join-Path $root 'installer/msix'
[xml]$manifest = Get-Content -Raw -LiteralPath (Join-Path $packageSource 'AppxManifest.xml')
$identity = $manifest.Package.Identity
$device = $manifest.Package.Dependencies.TargetDeviceFamily

if ($PackageVersion) { $identity.SetAttribute('Version', $PackageVersion.ToString()) }
$version = [version]$identity.Version
if ($version.Major -lt 1 -or $version.Revision -ne 0 -or
    $version.Major -gt 65535 -or $version.Minor -gt 65535 -or $version.Build -gt 65535) {
    throw 'Use a four-part Store package version with a nonzero major version, components up to 65535, and a zero revision.'
}

if ($MaxVersionTested) {
    if ($MaxVersionTested.Revision -lt 0 -or $MaxVersionTested -lt [version]$device.MinVersion) {
        throw 'MaxVersionTested must have four parts and be at least the minimum Windows version declared in the manifest.'
    }
    $device.SetAttribute('MaxVersionTested', $MaxVersionTested.ToString())
}

if (!$MakeAppx) {
    $MakeAppx = (Get-Command makeappx.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source
    if (!$MakeAppx -and ${env:ProgramFiles(x86)}) {
        $sdkBin = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10/bin'
        if (Test-Path -LiteralPath $sdkBin -PathType Container) {
            $sdk = Get-ChildItem -LiteralPath $sdkBin -Directory |
                Where-Object { $_.Name -match '^\d+\.\d+\.\d+\.\d+$' -and
                    (Test-Path -LiteralPath (Join-Path $_.FullName 'x64/makeappx.exe') -PathType Leaf) } |
                Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
            if ($sdk) { $MakeAppx = Join-Path $sdk.FullName 'x64/makeappx.exe' }
        }
    }
    if (!$MakeAppx) { throw 'MakeAppx.exe was not found. Install the Windows SDK packaging tools or pass -MakeAppx with its path.' }
}

if (!$OutputDirectory) { $OutputDirectory = Join-Path $root 'artifacts/store' }
$output = [IO.Directory]::CreateDirectory($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory))
$packageName = "Windocean-Clean-$version-win-x64.msix"
$packagePath = Join-Path $output.FullName $packageName
if (Test-Path -LiteralPath $packagePath) { throw "Package already exists: $packagePath. Choose another output folder or version." }

$stage = $output.CreateSubdirectory(('stage-' + [guid]::NewGuid().ToString('N')))
try {
    $payload = $stage.CreateSubdirectory('payload').FullName
    $project = Join-Path $root 'backend/Windocean/Windocean.csproj'
    & $Dotnet publish $project -c Release -r win-x64 --self-contained -o $payload `
        '-p:DistributionChannel=MicrosoftStore' '-p:PublishSingleFile=false' '-p:DebugType=none' '-p:DebugSymbols=false'
    if ($LASTEXITCODE -ne 0) { throw 'Windocean Clean Store publish failed.' }

    $manifest.Save((Join-Path $payload 'AppxManifest.xml'))
    Copy-Item -LiteralPath (Join-Path $packageSource 'Assets') -Destination $payload -Recurse
    Copy-Item -LiteralPath (Join-Path $packageSource 'ThirdPartyNotices.txt') -Destination $payload
    $stagedPackage = Join-Path $stage.FullName $packageName
    & $MakeAppx pack /d $payload /p $stagedPackage /h SHA256
    if ($LASTEXITCODE -ne 0) { throw 'MSIX packaging failed.' }

    [IO.File]::Move($stagedPackage, $packagePath)
    Get-FileHash -LiteralPath $packagePath -Algorithm SHA256
}
finally {
    if (Test-Path -LiteralPath $stage.FullName -PathType Container) {
        try {
            $item = Get-Item -LiteralPath $stage.FullName -Force
            if ($item.Parent.FullName -eq $output.FullName -and $item.Name -cmatch '^stage-[0-9a-f]{32}$' -and
                !($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                Remove-Item -LiteralPath $item.FullName -Recurse -Force
            }
        } catch { Write-Warning "Could not remove MSIX staging: $($_.Exception.Message)" }
    }
}
