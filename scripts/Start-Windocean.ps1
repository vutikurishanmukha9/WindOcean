[CmdletBinding()]
param(
    [Alias('NoBrowser')]
    [switch]$Headless,
    [string]$Dotnet = 'dotnet'
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$frontend = Join-Path $projectRoot 'frontend'
$agent = Join-Path $projectRoot 'backend/Windocean'
$agentProject = Join-Path $agent 'Windocean.csproj'

Get-Command npm.cmd, $Dotnet -ErrorAction Stop | Out-Null
Push-Location $frontend
try {
    if (!(Test-Path 'node_modules/.package-lock.json') -or
        (Get-Item 'package-lock.json').LastWriteTimeUtc -gt (Get-Item 'node_modules/.package-lock.json').LastWriteTimeUtc) {
        & npm.cmd ci --no-audit --no-fund
        if ($LASTEXITCODE -ne 0) { throw 'Dashboard dependency installation failed.' }
    }
    & npm.cmd run build -- --outDir (Join-Path $agent 'wwwroot') --emptyOutDir
    if ($LASTEXITCODE -ne 0) { throw 'Dashboard build failed.' }
}
finally { Pop-Location }

$agentArgs = @('run', '--project', $agentProject, '--no-launch-profile')
if ($Headless) { $agentArgs += @('--', '--headless') }
& $Dotnet @agentArgs
if ($LASTEXITCODE -ne 0) { throw 'Windocean Clean stopped with an error.' }
