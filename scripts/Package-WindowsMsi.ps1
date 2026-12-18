[CmdletBinding()]
param(
    [string]$Dotnet = 'dotnet',
    [string]$Wix = 'wix',
    [string]$SignTool = 'signtool.exe',
    [string]$CertificateThumbprint,
    [string]$TimestampUrl,
    [switch]$RequireSigned
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$artifacts = [IO.Directory]::CreateDirectory((Join-Path $root 'artifacts')).FullName
$version = (Get-Content -Raw -LiteralPath (Join-Path $root 'frontend/package.json') | ConvertFrom-Json).version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'The MSI needs a three-part release version.' }
$null = Get-Command $Wix

$stage = Join-Path $artifacts ('msi-build-' + [Guid]::NewGuid().ToString('N'))
$payload = Join-Path $stage 'payload'
$filename = "Windocean-Clean-$version-win-x64.msi"
try {
    $publish = @{
        Dotnet = $Dotnet; OutputDirectory = $payload; SignTool = $SignTool
        CertificateThumbprint = $CertificateThumbprint; TimestampUrl = $TimestampUrl; RequireSigned = $RequireSigned
    }
    & (Join-Path $PSScriptRoot 'Publish-Windocean.ps1') @publish
    $msi = Join-Path $stage $filename
    $source = Join-Path $root 'installer/Windocean.wxs'
    & $Wix build -arch x64 -ext WixToolset.Util.wixext -d "PublishDirectory=$payload" -d "ReleaseVersion=$version" -out $msi $source
    if ($LASTEXITCODE -ne 0) { throw 'WiX could not build the MSI.' }
    if ($CertificateThumbprint) {
        & $SignTool sign /sha1 $CertificateThumbprint /fd SHA256 /tr $TimestampUrl /td SHA256 $msi
        if ($LASTEXITCODE -ne 0) { throw 'MSI signing failed.' }
        & $SignTool verify /pa /tw $msi
        if ($LASTEXITCODE -ne 0) { throw 'MSI signature verification failed.' }
    }
    Copy-Item -LiteralPath $msi -Destination (Join-Path $artifacts $filename)
    Write-Output (Join-Path $artifacts $filename)
}
finally {
    if (Test-Path -LiteralPath $stage) {
        $resolved = (Resolve-Path -LiteralPath $stage).Path
        if ((Split-Path -Parent $resolved) -eq $artifacts -and (Split-Path -Leaf $resolved) -like 'msi-build-*') {
            Remove-Item -LiteralPath $resolved -Recurse -Force
        }
    }
}
