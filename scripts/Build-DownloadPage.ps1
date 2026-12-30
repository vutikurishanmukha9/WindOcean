[CmdletBinding()]
param(
    [string]$Dotnet = 'dotnet',
    [string]$InnoCompiler,
    [string]$SignTool = 'signtool.exe',
    [string]$CertificateThumbprint,
    [string]$TimestampUrl,
    [switch]$RequireSigned
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$frontend = Join-Path $projectRoot 'frontend'
$artifacts = Join-Path $projectRoot 'artifacts'
$version = (Get-Content -Raw -LiteralPath (Join-Path $frontend 'package.json') | ConvertFrom-Json).version
if ($version -notmatch '^\d+\.\d+\.\d+(?:-[a-zA-Z0-9.-]+)?$') { throw 'Invalid Windows release version.' }

$compiler = if ($InnoCompiler) {
    (Resolve-Path -LiteralPath $InnoCompiler).Path
} else {
    (Get-Command ISCC.exe -ErrorAction SilentlyContinue).Source
}
if ($RequireSigned -and !$compiler) {
    throw 'A signed download release requires Inno Setup.'
}
$timestamp = $null
if ($CertificateThumbprint -and (
    $CertificateThumbprint -notmatch '^[0-9a-fA-F]{40}$' -or
    ![Uri]::TryCreate($TimestampUrl, [UriKind]::Absolute, [ref]$timestamp) -or
    $timestamp.Scheme -ne 'https' -or !$timestamp.Host -or $timestamp.UserInfo)) {
    throw 'Provide a SHA-1 certificate thumbprint and an HTTPS RFC 3161 timestamp URL.'
}
if ($compiler -and $CertificateThumbprint) {
    $SignTool = (Get-Command $SignTool -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    if ([IO.Path]::GetExtension($SignTool) -ine '.exe') { throw 'Use a SignTool executable to sign the installer.' }
}

New-Item -Path $artifacts -ItemType Directory -Force | Out-Null
$artifacts = (Resolve-Path -LiteralPath $artifacts).Path
$staging = Join-Path $artifacts ("download-build-" + [Guid]::NewGuid().ToString('N'))
New-Item -Path $staging -ItemType Directory | Out-Null

try {
    $payload = Join-Path $staging 'win-x64'
    $publish = @{
        Dotnet = $Dotnet; OutputDirectory = $payload; SignTool = $SignTool
        CertificateThumbprint = $CertificateThumbprint; TimestampUrl = $TimestampUrl; RequireSigned = $RequireSigned
    }
    & (Join-Path $PSScriptRoot 'Publish-Windocean.ps1') @publish

    $files = [ordered]@{}
    if ($compiler) {
        $installerName = "Windocean-Clean-$version-win-x64-setup"
        $installer = Join-Path $projectRoot 'installer/Windocean.iss'
        $signing = @()
        if ($CertificateThumbprint) {
            $quotedTool = '$q' + $SignTool.Replace('$', '$$') + '$q'
            $quotedTimestamp = '$q' + ([uri]$TimestampUrl).AbsoluteUri.Replace('$', '$$') + '$q'
            $command = "$quotedTool sign /sha1 $CertificateThumbprint /fd SHA256 /tr $quotedTimestamp /td SHA256 " + '$f'
            $signing = @('/DReleaseSigning', "/SWindoceanRelease=$command")
        }
        & $compiler "/DPayloadDirectory=$payload" "/DReleaseVersion=$version" "/O$staging" "/F$installerName" @signing $installer
        if ($LASTEXITCODE -ne 0) { throw 'The Windows installer could not be compiled.' }
        $files['installer'] = Join-Path $staging "$installerName.exe"
        if ($CertificateThumbprint) {
            & $SignTool verify /pa /tw $files['installer']
            if ($LASTEXITCODE -ne 0) { throw 'Windows installer signature or timestamp verification failed.' }
        }
    }

    $portable = Join-Path $staging "Windocean-Clean-$version-win-x64.zip"
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($payload, $portable, [IO.Compression.CompressionLevel]::Optimal, $false)
    $files['portable'] = $portable

    Push-Location $frontend
    try {
        if (!(Test-Path 'node_modules/.package-lock.json') -or
            (Get-Item 'package-lock.json').LastWriteTimeUtc -gt (Get-Item 'node_modules/.package-lock.json').LastWriteTimeUtc) {
            & npm.cmd ci --no-audit --no-fund
            if ($LASTEXITCODE -ne 0) { throw 'Website dependency installation failed.' }
        }
        & npm.cmd run build
        if ($LASTEXITCODE -ne 0) { throw 'The download page build failed.' }
    }
    finally { Pop-Location }

    $downloads = Join-Path $frontend 'dist/downloads'
    New-Item -Path $downloads -ItemType Directory -Force | Out-Null
    $packages = foreach ($kind in $files.Keys) {
        $file = Get-Item -LiteralPath $files[$kind]
        Copy-Item -LiteralPath $file.FullName -Destination $downloads
        [ordered]@{
            kind = $kind
            fileName = $file.Name
            bytes = $file.Length
            sha256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        }
    }
    $manifest = [ordered]@{ version = $version; packages = @($packages) } | ConvertTo-Json -Depth 4
    [IO.File]::WriteAllText((Join-Path $downloads 'release.json'), $manifest)
    Write-Output "Download site: $(Join-Path $frontend 'dist')"
}
finally {
    if (Test-Path -LiteralPath $staging -PathType Container) {
        try {
            $item = Get-Item -LiteralPath $staging -Force
            if ($item.Parent.FullName -eq $artifacts -and $item.Name -cmatch '^download-build-[0-9a-f]{32}$' -and
                !($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                Remove-Item -LiteralPath $item.FullName -Recurse -Force
            }
        } catch { Write-Warning "Could not remove download staging: $($_.Exception.Message)" }
    }
}
