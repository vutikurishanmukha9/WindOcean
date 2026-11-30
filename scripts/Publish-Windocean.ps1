[CmdletBinding()]
param(
    [string]$Dotnet = 'dotnet',
    [string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$frontend = Join-Path $projectRoot 'frontend'
$agent = Join-Path $projectRoot 'backend/Windocean'
$publish = if ($OutputDirectory) { $OutputDirectory } else { Join-Path $projectRoot 'artifacts/win-x64' }

Push-Location $frontend
try {
    if (!(Test-Path 'node_modules/.package-lock.json') -or
        (Get-Item 'package-lock.json').LastWriteTimeUtc -gt (Get-Item 'node_modules/.package-lock.json').LastWriteTimeUtc) {
        & npm.cmd ci --no-audit --no-fund
        if ($LASTEXITCODE -ne 0) { throw 'Frontend dependency installation failed.' }
    }
    & npm.cmd run build -- --outDir (Join-Path $agent 'wwwroot') --emptyOutDir
    if ($LASTEXITCODE -ne 0) { throw 'Frontend build failed.' }
}
finally { Pop-Location }

& $Dotnet publish (Join-Path $agent 'Windocean.csproj') -c Release -r win-x64 --self-contained -o $publish
if ($LASTEXITCODE -ne 0) { throw 'Windocean Clean publish failed.' }
