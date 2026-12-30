[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Executable,
    [ValidateRange(2, 20)][int]$Passes = 3,
    [ValidateRange(1, 240)][int]$FolderCount = 50,
    [ValidateRange(1, 1000)][int]$FilesPerFolder = 100,
    [ValidateRange(10, 600)][int]$TimeoutSeconds = 120
)

$ErrorActionPreference = 'Stop'
$executablePath = (Resolve-Path -LiteralPath $Executable).Path
$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
$fixture = [IO.Directory]::CreateTempSubdirectory('windocean-benchmark-').FullName
$scanFolder = Join-Path $fixture 'files'
$fileCount = $FolderCount * $FilesPerFolder
$fileContent = [byte[]]::new(8192)
[Random]::new(42).NextBytes($fileContent)
$passed = $false

try {
    for ($folderNumber = 0; $folderNumber -lt $FolderCount; $folderNumber++) {
        $folder = [IO.Directory]::CreateDirectory((Join-Path $scanFolder "folder-$folderNumber"))
        for ($fileNumber = 0; $fileNumber -lt $FilesPerFolder; $fileNumber++) {
            [IO.File]::WriteAllBytes((Join-Path $folder.FullName "file-$fileNumber.bin"), $fileContent)
        }
    }

    $indexFolder = Join-Path $fixture 'index'
    $observedAllocation = $null
    $runs = foreach ($pass in 1..$Passes) {
        $reportPath = Join-Path $fixture "report-$pass.json"
        $start = [Diagnostics.ProcessStartInfo]::new($executablePath)
        $start.UseShellExecute = $false
        $start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
        $start.Environment['WINDOCEAN_DATA_DIRECTORY'] = $indexFolder
        foreach ($argument in @('--scan-folder', $scanFolder, '--report', $reportPath)) {
            $start.ArgumentList.Add($argument)
        }

        $startedAt = [DateTimeOffset]::UtcNow
        $timer = [Diagnostics.Stopwatch]::StartNew()
        $process = [Diagnostics.Process]::Start($start)
        try {
            if (!$process.WaitForExit($TimeoutSeconds * 1000)) {
                $process.Kill()
                $process.WaitForExit()
                throw "Run $pass exceeded the timeout."
            }
            $timer.Stop()
            $report = Get-Content -LiteralPath $reportPath -Raw | ConvertFrom-Json
            if ($process.ExitCode -ne 0 -or $report.error) {
                throw "Run $pass failed. $($report.error)"
            }
            if ($report.files -ne $fileCount -or $report.directories -ne ($FolderCount + 1) -or
                $report.unreadablePaths -ne 0 -or $report.skippedPaths -ne 0 -or $report.allocatedBytes -le 0) {
                throw "Run $pass returned unexpected counts, coverage, or allocation."
            }
            if ($null -ne $observedAllocation -and $report.allocatedBytes -ne $observedAllocation) {
                throw "Run $pass returned a different allocation for the same files."
            }
            if ($pass -gt 1 -and (!$report.comparison -or $report.comparison.limitation -or
                $report.comparison.added -ne 0 -or $report.comparison.removed -ne 0 -or
                $report.comparison.resized -ne 0 -or $report.comparison.renamed -ne 0 -or
                $report.comparison.netAllocatedBytes -ne 0)) {
                throw "Run $pass returned an invalid comparison for an unchanged fixture."
            }
            $observedAllocation = $report.allocatedBytes
            $scanMs = [Math]::Round((([DateTimeOffset]$report.finishedAt) - $startedAt).TotalMilliseconds)
            [pscustomobject]@{
                Run = $pass
                Index = if ($pass -eq 1) { 'new' } else { 'existing' }
                ScanAndExportMs = $timer.ElapsedMilliseconds
                StartupAndScanMs = if ($scanMs -ge 0 -and $scanMs -le $timer.ElapsedMilliseconds) { $scanMs }
                FinalizeAndExportMs = if ($scanMs -ge 0 -and $scanMs -le $timer.ElapsedMilliseconds) { $timer.ElapsedMilliseconds - $scanMs }
                Files = $report.files
                AllocatedBytes = $observedAllocation
            }
        }
        finally { $process.Dispose() }
    }

    [pscustomobject]@{
        Executable = $executablePath
        FileSystem = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($fixture)).DriveFormat
        FixtureFiles = $fileCount
        BytesPerFile = $fileContent.Length
        Runs = @($runs)
    } | ConvertTo-Json -Depth 4
    $passed = $true
}
finally {
    if ($passed) {
        $resolved = (Resolve-Path -LiteralPath $fixture).Path
        if ((Split-Path -Parent $resolved).TrimEnd('\') -eq $tempRoot -and
            (Split-Path -Leaf $resolved) -like 'windocean-benchmark-*') {
            Remove-Item -LiteralPath $resolved -Recurse -Force
        }
    } else {
        Write-Warning "Benchmark files are in $fixture"
    }
}
