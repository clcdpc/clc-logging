$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'PackageLogAssertions.ps1')

function Test-WorkerLogs($Name, [datetime]$StartDate, [datetime]$EndDate, [hashtable]$Files, $ExpectedError = '') {
    $dataDirectory = Join-Path $fixtureRoot.FullName $Name 'Worker-data'
    $logDirectory = (New-Item -ItemType Directory -Path (Join-Path $dataDirectory 'Logs') -Force).FullName
    foreach ($file in $Files.GetEnumerator()) {
        Set-Content -LiteralPath (Join-Path $logDirectory $file.Key) -Value $file.Value
    }
    try {
        Assert-PlaintextPackageLogs Worker $dataDirectory $StartDate $EndDate
    }
    catch {
        if ($_.Exception.Message -ceq $ExpectedError) { return }
        throw
    }
    if ($ExpectedError) { throw "$Name unexpectedly passed." }
}

$fixtureRoot = [IO.Directory]::CreateTempSubdirectory('Clc.Logging.PackageLogTests-')
$originalCulture = [cultureinfo]::CurrentCulture
try {
    $beforeMidnight = [datetime]::new(2026, 12, 1, 23, 59, 59)
    $afterMidnight = $beforeMidnight.AddSeconds(2)
    $firstFile = 'Worker-data-2026-12-01.log'
    $secondFile = 'Worker-data-2026-12-02.log'
    $events = @(
        '2026-12-01 23:59:59.100 -05:00 [INFO] Microsoft.Hosting.Lifetime - Application started'
        '2026-12-01 23:59:59.200 -05:00 [INFO] Worker - Worker processed 3'
        '2026-12-01 23:59:59.300 -05:00 [INFO] Microsoft.Hosting.Lifetime - Application is shutting down'
        '2026-12-01 23:59:59.400 -05:00 [INFO] Worker - Worker disposed'
    )
    Test-WorkerLogs same-day $beforeMidnight $beforeMidnight @{ $firstFile = $events }
    Test-WorkerLogs with-writer-lock $beforeMidnight $beforeMidnight @{ $firstFile = $events; '.clc-logging-writer.lock' = 'lock' }
    foreach ($culture in @('th-TH', 'ar-SA')) {
        [cultureinfo]::CurrentCulture = [cultureinfo]::GetCultureInfo($culture)
        Test-WorkerLogs $culture $beforeMidnight $beforeMidnight @{ $firstFile = $events }
    }
    [cultureinfo]::CurrentCulture = $originalCulture

    Test-WorkerLogs midnight $beforeMidnight $afterMidnight @{
        $firstFile = $events[0..1]
        $secondFile = $events[2..3] -creplace '^2026-12-01 23:59:59', '2026-12-02 00:00:00'
    }
    Test-WorkerLogs midnight-with-one-file $beforeMidnight $afterMidnight @{ $firstFile = $events }

    foreach ($unexpected in @('Worker-data-2026-12-03.log', 'Other-data-2026-12-01.log', 'Worker-data-2026-12-1.log', 'Worker-data-2026-12-01_1.log')) {
        Test-WorkerLogs $unexpected $beforeMidnight $afterMidnight @{ $firstFile = $events; $unexpected = 'unexpected' } `
            "Unexpected conventional log filename: $unexpected"
    }
    Test-WorkerLogs missing $beforeMidnight $afterMidnight @{} 'Missing conventional logs for Worker-data.'
    Test-WorkerLogs lock-only $beforeMidnight $afterMidnight @{ '.clc-logging-writer.lock' = 'lock' } 'Missing conventional logs for Worker-data.'
}
finally {
    [cultureinfo]::CurrentCulture = $originalCulture
    $target = [IO.Path]::GetFullPath($fixtureRoot.FullName)
    $tempRoot = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
    if ((Split-Path $target -Parent) -ne $tempRoot -or $fixtureRoot.Name -notlike 'Clc.Logging.PackageLogTests-*') {
        throw 'Unexpected package log fixture cleanup target.'
    }
    Remove-Item -LiteralPath $target -Recurse -Force
}
Write-Output 'Package log verification checks passed.'
