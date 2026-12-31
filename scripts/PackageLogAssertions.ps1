function Read-PackageLogLines($DataDirectory, [datetime]$StartDate, [datetime]$EndDate, [string]$Subdirectory) {
    $application = Split-Path $DataDirectory -Leaf
    $logDirectory = Join-Path $DataDirectory 'Logs'
    if ($Subdirectory) { $logDirectory = Join-Path $logDirectory $Subdirectory }
    $logs = @(if (Test-Path -LiteralPath $logDirectory -PathType Container) {
        Get-ChildItem -LiteralPath $logDirectory -File -Force | Where-Object { $_.Name -cne '.clc-logging-writer.lock' }
    })
    if ($logs.Count -eq 0) { throw "Missing conventional logs for $application." }

    $expected = for ($date = $StartDate.Date; $date -le $EndDate.Date; $date = $date.AddDays(1)) {
        "$($date.ToString('yyyy-MM-dd', [cultureinfo]::InvariantCulture)).log"
    }
    foreach ($log in $logs) {
        if ($log.Name -cnotin $expected) { throw "Unexpected conventional log filename: $($log.Name)" }
    }
    Get-Content -LiteralPath $logs.FullName
}

function Assert-PlaintextPackageLogs($Kind, $DataDirectory, [datetime]$StartDate, [datetime]$EndDate) {
    $lines = @(Read-PackageLogLines $DataDirectory $StartDate $EndDate)
    $expectedMessage = if ($Kind -eq 'Worker') { 'Worker - Worker processed 3' } else { 'Web.Sample - Web served 1' }
    $pattern = '^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} [+-]\d{2}:\d{2} \[INFO\] ' + [regex]::Escape($expectedMessage) + '$'
    $events = @($lines | Where-Object { $_ -cmatch $pattern })
    if ($events.Count -ne 1) { throw "$Kind expected one plaintext application event, found $($events.Count)." }
    if (@($lines | Where-Object { $_ -match '^\{' }).Count -ne 0) { throw "$Kind emitted JSON instead of plaintext." }
    if (@($lines | Where-Object { $_ -match '\[INFO\] Microsoft.Hosting.Lifetime - Application started' }).Count -ne 1) {
        throw "$Kind Microsoft hosting integration event was lost."
    }
    if (@($lines | Where-Object { $_ -match 'Microsoft.Hosting.Lifetime - Application is shutting down' }).Count -ne 1) {
        throw "$Kind shutdown event was lost."
    }
    if ($Kind -eq 'Worker' -and @($lines | Where-Object { $_ -match 'Worker - Worker disposed$' }).Count -ne 1) {
        throw 'Worker disposal event was lost.'
    }
}
