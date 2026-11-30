[CmdletBinding()]
param(
    [string]$Agent = (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts/win-x64/Windocean.exe')
)

$ErrorActionPreference = 'Stop'
$agentPath = (Get-Item -LiteralPath $Agent).FullName
$server = 'http://127.0.0.1:8765'
$occupied = [Environment]::GetLogicalDrives()
$letter = 90..68 | ForEach-Object { "$([char]$_):" } | Where-Object { "$_\" -notin $occupied } | Select-Object -First 1
if (!$letter) { throw 'The smoke test needs one unused drive letter.' }

$fixture = [IO.Directory]::CreateTempSubdirectory('windocean-smoke-').FullName
$disk = Join-Path $fixture 'disk'
$data = Join-Path $fixture 'index'
$log = Join-Path $fixture 'agent.log'
$errors = Join-Path $fixture 'agent-errors.log'
$priorData = $env:WINDOCEAN_DATA_DIRECTORY
$mapped = $false
$process = $null
try {
    $hidden = [IO.Directory]::CreateDirectory((Join-Path $disk 'private'))
    $hidden.Attributes = $hidden.Attributes -bor [IO.FileAttributes]::Hidden
    [IO.File]::WriteAllBytes((Join-Path $hidden.FullName 'fixture.bin'), [byte[]]::new(65536))
    & subst.exe $letter $disk
    if ($LASTEXITCODE -ne 0) { throw 'Could not map the synthetic test drive.' }
    $mapped = $true
    $env:WINDOCEAN_DATA_DIRECTORY = $data
    $process = Start-Process -FilePath $agentPath -ArgumentList '--headless' -WindowStyle Hidden -PassThru -RedirectStandardOutput $log -RedirectStandardError $errors

    function Request-Local($Path, [hashtable]$Options = @{}) {
        Invoke-WebRequest -Uri "$server$Path" -NoProxy -TimeoutSec 12 -SkipHttpErrorCheck @Options
    }

    $ready = $false
    for ($attempt = 0; $attempt -lt 35; $attempt++) {
        if ($process.HasExited) { throw "The test agent stopped early. Logs are in $fixture." }
        try {
            $dashboard = Request-Local '/'
            $ready = $dashboard.StatusCode -eq 200 -and $dashboard.Content -match 'Windocean Clean'
        }
        catch [System.Net.Http.HttpRequestException] {}
        if ($ready) { break }
        Start-Sleep -Milliseconds 200
    }
    if (!$ready) { throw "The dashboard did not start. Logs are in $fixture." }

    $asset = [regex]::Match($dashboard.Content, '/assets/[^"]+\.js').Value
    if (!$asset -or (Request-Local $asset).StatusCode -ne 200) { throw 'The published dashboard JavaScript is missing.' }
    foreach ($icon in @('/favicon.ico', '/apple-touch-icon.png')) {
        $iconHref = [regex]::Match($dashboard.Content, ('href="({0}(?:\?[^"]*)?)"' -f [regex]::Escape($icon))).Groups[1].Value
        if (!$iconHref) { throw "The published dashboard does not link to $icon." }
        $response = Request-Local $iconHref
        if ($response.StatusCode -ne 200 -or [string]$response.Headers['Content-Type'] -notmatch '^image/') {
            throw "The published dashboard cannot serve $icon as an image."
        }
    }
    if ((Request-Local '/api/drives').StatusCode -ne 401) { throw 'The API accepted a request without a session.' }
    $clientHeaders = @{ 'X-Windocean-Client' = 'local-ui' }
    $foreignHeaders = $clientHeaders.Clone()
    $foreignHeaders.Origin = 'https://example.org'
    if ((Request-Local '/api/session' @{ Headers = $foreignHeaders }).StatusCode -ne 403) { throw 'The API accepted a cross-origin request.' }

    $session = Request-Local '/api/session' @{ Headers = $clientHeaders }
    $headers = @{ 'X-Windocean-Session' = ($session.Content | ConvertFrom-Json).token }
    $drive = "$letter\"
    $driveParam = [Uri]::EscapeDataString($drive)
    $driveList = (Request-Local '/api/drives' @{ Headers = $headers }).Content | ConvertFrom-Json
    if ($drive -notin $driveList.root) { throw 'The synthetic drive was not discoverable.' }
    $started = Request-Local '/api/scans' @{
        Headers = $headers; Method = 'POST'; ContentType = 'application/json'; Body = @{ Root = $drive } | ConvertTo-Json -Compress
    }
    if ($started.StatusCode -ne 202) { throw "Scan start failed with HTTP $($started.StatusCode)." }
    $id = ($started.Content | ConvertFrom-Json).id
    $events = Request-Local "/api/scans/$id/events" @{ Headers = $headers }
    $terminal = $events.Content -split '\r?\n' | Where-Object { $_.StartsWith('data: ') } | Select-Object -Last 1
    if (!$terminal -or ($terminal.Substring(6) | ConvertFrom-Json).status -ne 'completed') {
        throw "The synthetic scan did not complete. Logs are in $fixture."
    }
    $overview = (Request-Local "/api/storage/overview?root=$driveParam" @{ Headers = $headers }).Content | ConvertFrom-Json
    $hiddenRows = (Request-Local "/api/files/hidden?scanId=$id" @{ Headers = $headers }).Content | ConvertFrom-Json
    if ($overview.scan.files -ne 1 -or $overview.scan.allocatedBytes -lt 65536 -or 'fixture.bin' -notin $hiddenRows.name) {
        throw 'The synthetic scan returned unexpected measurements.'
    }
    Write-Output 'Passed published dashboard and icons, API authentication, cross-origin rejection, drive discovery, live scan events, and hidden-file results.'
}
finally {
    if ($process -and !$process.HasExited) { Stop-Process -Id $process.Id }
    if ($mapped) { & subst.exe $letter /D }
    $env:WINDOCEAN_DATA_DIRECTORY = $priorData
}
