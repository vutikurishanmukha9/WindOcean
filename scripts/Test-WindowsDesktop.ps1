[CmdletBinding()]
param(
    [string]$Executable = (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts/native-win-x64/Windocean.exe')
)

$ErrorActionPreference = 'Stop'
$executablePath = (Resolve-Path -LiteralPath $Executable).Path
$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$fixture = [IO.Directory]::CreateTempSubdirectory('windocean-native-').FullName
$target = Join-Path $fixture 'disk & samples'
$report = Join-Path $fixture 'storage report.json'
$previous = $env:WINDOCEAN_DATA_DIRECTORY
$passed = $false
try {
    $hidden = [IO.Directory]::CreateDirectory((Join-Path $target 'private'))
    $hidden.Attributes = $hidden.Attributes -bor [IO.FileAttributes]::Hidden
    $file = Join-Path $hidden.FullName 'before.bin'
    [IO.File]::WriteAllBytes($file, [byte[]]::new(65536))
    $env:WINDOCEAN_DATA_DIRECTORY = Join-Path $fixture 'index'

    function Invoke-FixtureScan {
        $start = [Diagnostics.ProcessStartInfo]::new($executablePath)
        $start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
        foreach ($argument in @('--scan-folder', $target, '--report', $report)) {
            $start.ArgumentList.Add($argument)
        }
        $process = [Diagnostics.Process]::Start($start)
        try {
            if (!$process.WaitForExit(30000)) {
                $process.Kill()
                if (!$process.WaitForExit(5000)) { Write-Warning 'The timed-out scan process did not exit after termination.' }
                throw 'The native fixture scan timed out.'
            }
            $result = Get-Content -Raw -LiteralPath $report | ConvertFrom-Json
            if ($process.ExitCode -ne 0 -or $result.error) { throw "The native fixture scan failed. $($result.error)" }
            return $result
        }
        finally { $process.Dispose() }
    }

    $first = Invoke-FixtureScan
    if ($first.files -ne 1 -or $first.allocatedBytes -lt 65536 -or $first.root -or $first.wholeVolume) {
        throw 'The first folder report returned unexpected accounting or privacy fields.'
    }
    $emptyHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([byte[]]::new(0))).Substring(0, 12)
    if (!$first.ruleVersion -or $first.ruleVersion.EndsWith($emptyHash, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The desktop app did not load its attribution rules.'
    }
    $renamed = Join-Path $hidden.FullName 'after.bin'
    Move-Item -LiteralPath $file -Destination $renamed
    [IO.File]::WriteAllBytes($renamed, [byte[]]::new(131072))
    $second = Invoke-FixtureScan
    if ($second.comparison.limitation -or $second.comparison.renamed -ne 1 -or $second.comparison.resized -ne 1 -or
        $second.comparison.netAllocatedBytes -ne ($second.allocatedBytes - $first.allocatedBytes) -or
        $second.changes[0].beforePath -or $second.changes[0].afterPath) {
        throw 'The second report returned unexpected snapshot or privacy fields.'
    }
    Write-Output 'Passed native folder scan, allocation, snapshot rename and resize, and redacted report export.'
    $passed = $true
}
finally {
    $env:WINDOCEAN_DATA_DIRECTORY = $previous
    if ($passed) {
        $resolved = (Resolve-Path -LiteralPath $fixture).Path
        if ((Split-Path -Parent $resolved).TrimEnd('\') -eq $tempRoot.TrimEnd('\') -and
            (Split-Path -Leaf $resolved) -like 'windocean-native-*') {
            Remove-Item -LiteralPath $resolved -Recurse -Force
        }
    } else {
        Write-Warning "Native desktop smoke-test files are in $fixture"
    }
}
