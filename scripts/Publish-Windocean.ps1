[CmdletBinding()]
param(
    [string]$Dotnet = 'dotnet',
    [string]$OutputDirectory,
    [string]$SignTool = 'signtool.exe',
    [string]$CertificateThumbprint,
    [string]$TimestampUrl,
    [switch]$RequireSigned,
    [switch]$SingleFile
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$agent = Join-Path $projectRoot 'backend/Windocean'
$publish = if ($OutputDirectory) {
    $OutputDirectory
} elseif ($SingleFile) {
    Join-Path $projectRoot 'artifacts/single-win-x64'
} else {
    Join-Path $projectRoot 'artifacts/native-win-x64'
}

if ($RequireSigned -and !$CertificateThumbprint) { throw 'A code-signing certificate thumbprint is required.' }
if ($CertificateThumbprint) {
    if ($CertificateThumbprint -notmatch '^[0-9A-Fa-f]{40}$') { throw 'The certificate thumbprint must contain 40 hexadecimal characters.' }
    $timestamp = $null
    if (![uri]::TryCreate($TimestampUrl, [UriKind]::Absolute, [ref]$timestamp) -or
        $timestamp.Scheme -ne 'https' -or !$timestamp.Host -or $timestamp.UserInfo) {
        throw 'Provide an HTTPS RFC 3161 timestamp URL for release signing.'
    }
    $null = Get-Command $SignTool -ErrorAction Stop
}

$publishOptions = @()
if ($SingleFile) {
    $publishOptions = @(
        '-p:PublishSingleFile=true'
        '-p:IncludeNativeLibrariesForSelfExtract=true'
        '-p:EnableCompressionInSingleFile=true'
        '-p:DebugType=embedded'
    )
}
& $Dotnet publish (Join-Path $agent 'Windocean.csproj') -c Release -r win-x64 --self-contained -o $publish @publishOptions
if ($LASTEXITCODE -ne 0) { throw 'Windocean Clean publish failed.' }

if ($CertificateThumbprint) {
    $releaseFiles = @(Join-Path $publish 'Windocean.exe')
    if (!$SingleFile) { $releaseFiles += Join-Path $publish 'Windocean.dll' }
    foreach ($releaseFile in $releaseFiles) {
        & $SignTool sign /sha1 $CertificateThumbprint /fd SHA256 /tr $TimestampUrl /td SHA256 $releaseFile
        if ($LASTEXITCODE -ne 0) { throw "Signing failed for $releaseFile." }
        & $SignTool verify /pa /tw $releaseFile
        if ($LASTEXITCODE -ne 0) { throw "Signature or timestamp verification failed for $releaseFile." }
    }
}
