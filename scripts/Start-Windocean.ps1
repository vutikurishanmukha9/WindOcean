[CmdletBinding()]
param(
    [string]$Dotnet = 'dotnet'
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$project = Join-Path $projectRoot 'backend/Windocean/Windocean.csproj'
& $Dotnet run --project $project --no-launch-profile
if ($LASTEXITCODE -ne 0) { throw 'Windocean Clean stopped with an error.' }
