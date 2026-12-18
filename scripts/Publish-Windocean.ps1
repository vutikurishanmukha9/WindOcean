[CmdletBinding()]
param(
    [string]$Dotnet = 'dotnet',
    [string]$OutputDirectory,
    [string]$SignTool = 'signtool.exe',
    [string]$CertificateThumbprint,
    [string]$TimestampUrl,
    [switch]$RequireSigned
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$agent = Join-Path $projectRoot 'backend/Windocean'
$publish = if ($OutputDirectory) { $OutputDirectory } else { Join-Path $projectRoot 'artifacts/native-win-x64' }

if ($RequireSigned -and !$CertificateThumbprint) { throw 'A code-signing certificate thumbprint is required.' }
if ($CertificateThumbprint) {
    if ($CertificateThumbprint -notmatch '^[0-9A-Fa-f]{40}$') { throw 'The certificate thumbprint must contain 40 hexadecimal characters.' }
    if ($TimestampUrl -notmatch '^https?://[^/\s]+') { throw 'Provide the RFC 3161 timestamp URL for release signing.' }
    $null = Get-Command $SignTool -ErrorAction Stop
}

& $Dotnet publish (Join-Path $agent 'Windocean.csproj') -c Release -r win-x64 --self-contained -o $publish
if ($LASTEXITCODE -ne 0) { throw 'Windocean Clean publish failed.' }

if ($CertificateThumbprint) {
    $executable = Join-Path $publish 'Windocean.exe'
    & $SignTool sign /sha1 $CertificateThumbprint /fd SHA256 /tr $TimestampUrl /td SHA256 $executable
    if ($LASTEXITCODE -ne 0) { throw 'Desktop executable signing failed.' }
    & $SignTool verify /pa /tw $executable
    if ($LASTEXITCODE -ne 0) { throw 'Desktop executable signature or timestamp verification failed.' }
}
