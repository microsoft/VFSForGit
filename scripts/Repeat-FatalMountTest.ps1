param(
    [ValidateRange(1, 2000)]
    [int]$Count = 100,
    [Parameter(Mandatory)]
    [string]$CoverageSessionId
)

$ErrorActionPreference = 'Stop'
$directory = Join-Path $PWD 'evidence'
$executable = Join-Path $PWD 'out\GVFS.CommandLine.Tests\bin\Release\net10.0-windows10.0.17763.0\win-x64\publish\GVFS.CommandLine.Tests.exe'
$testName = 'GVFS.CommandLine.Tests.FatalMountTelemetryTests.FatalExitRemainsBoundedWithoutResponsiveShutdown(False,True)'
New-Item -ItemType Directory -Force -Path $directory | Out-Null
$revision = git -C src rev-parse HEAD
if ($LASTEXITCODE -ne 0) { throw 'Cannot identify the tested revision.' }
@{
    SourceCommit = $revision
    HarnessCommit = (git -C harness rev-parse HEAD)
    ExecutableHash = (Get-FileHash $executable).Hash
    TestName = $testName
    Iterations = $Count
    StartedUtc = [DateTime]::UtcNow
    OS = [Environment]::OSVersion.ToString()
    Architecture = $env:PROCESSOR_ARCHITECTURE
    Runtime = (& dotnet --list-runtimes | Out-String)
} | ConvertTo-Json | Set-Content (Join-Path $directory 'manifest.json')
$records = [System.Collections.Generic.List[object]]::new()
for ($iteration = 1; $iteration -le $Count; $iteration++) {
    $stem = Join-Path $directory ('iteration-{0:D4}' -f $iteration)
    & Microsoft.CodeCoverage.Console.exe connect $CoverageSessionId $executable "--test=$testName" --workers=4 "--result=$stem.xml" > "$stem.log" 2>&1
    $exitCode = $LASTEXITCODE
    if (-not (Test-Path "$stem.xml")) { throw "Missing XML at iteration $iteration. Exit code: $exitCode" }
    [xml]$result = Get-Content "$stem.xml" -Raw
    $cases = @($result.SelectNodes('//test-case'))
    if ($cases.Count -ne 1 -or $cases[0].fullname -ne $testName -or
        [int]$result.'test-run'.total -ne 1 -or $cases[0].result -notin @('Passed', 'Failed') -or
        $exitCode -notin @(0, 1)) {
        throw "Invalid experiment at iteration $iteration. Inspect $stem.xml and $stem.log."
    }

    $failed = $cases[0].result -eq 'Failed'
    $message = if ($failed) { $cases[0].failure.message.InnerText } else { '' }
    $targetFailure = $failed -and $message -like '*Expected: not String containing "Telemetry pipe flush timed out"*'
    $record = [pscustomobject]@{
        Iteration = $iteration
        TargetFailures = [int]$targetFailure
        OtherFailures = [int]($failed -and -not $targetFailure)
        Duration = $result.'test-run'.duration
        ExitCode = $exitCode
        Message = $message
    }
    $records.Add($record)
    $record | ConvertTo-Json -Compress | Add-Content (Join-Path $directory 'results.jsonl')
    if ($iteration % 25 -eq 0 -or $failed) {
        Write-Output ("{0}/{1}: target failures {2}, other failures {3}" -f $iteration, $Count,
            ($records | Measure-Object TargetFailures -Sum).Sum, ($records | Measure-Object OtherFailures -Sum).Sum)
    }
}
$records | ConvertTo-Json -Depth 4 | Set-Content (Join-Path $directory 'results.json')
Copy-Item "$stem.xml" TestResult.xml
$target = ($records | Measure-Object TargetFailures -Sum).Sum
$other = ($records | Measure-Object OtherFailures -Sum).Sum
"Source: $revision. Executions: $Count. Target failures: $target. Other failures: $other." | Tee-Object -FilePath (Join-Path $directory 'summary.txt')
if ($target -gt 0 -or $other -gt 0) { exit 1 }
