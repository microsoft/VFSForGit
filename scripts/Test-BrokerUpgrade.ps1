[CmdletBinding(DefaultParameterSetName = 'Scenario')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Scenario')]
    [string]$BuildDirectory,
    [Parameter(Mandatory, ParameterSetName = 'Scenario')]
    [ValidateSet('unmounted', 'mounted')]
    [string]$Scenario,
    [string]$TestRoot = 'C:\BrokerUpgradeTest',
    [string]$LogDirectory = 'broker-logs',
    [Parameter(ParameterSetName = 'Scenario')]
    [switch]$CollectLogsOnly,
    [Parameter(Mandatory, ParameterSetName = 'SelfTest')]
    [switch]$SelfTest
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Copy-Diagnostics([string]$Source, [string]$Destination, [string[]]$Extensions = @('.log', '.json', '.jsonl', '.xml', '.txt')) {
    if (-not (Test-Path $Source)) { return }
    Get-ChildItem $Source -Recurse -File |
        Where-Object { $_.Extension -in $Extensions } |
        ForEach-Object {
            $target = Join-Path $Destination ([IO.Path]::GetRelativePath($Source, $_.FullName))
            New-Item -ItemType Directory -Force -Path (Split-Path $target) | Out-Null
            Copy-Item $_.FullName $target -Force
        }
}

function Invoke-Checked([string]$File, [string[]]$Arguments, [int]$TimeoutSeconds = 120) {
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $File
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($start)
    $null = $process.SafeHandle
    $script:ownedProcesses.Add($process)
    $stdoutPath = Join-Path $logs "native-$($script:ownedProcesses.Count).stdout.log"
    $stderrPath = Join-Path $logs "native-$($script:ownedProcesses.Count).stderr.log"
    $stdout = [IO.File]::Open($stdoutPath, [IO.FileMode]::Create, [IO.FileAccess]::Write, [IO.FileShare]::ReadWrite)
    $stderr = [IO.File]::Open($stderrPath, [IO.FileMode]::Create, [IO.FileAccess]::Write, [IO.FileShare]::ReadWrite)
    $cancellation = [Threading.CancellationTokenSource]::new()
    $script:nativeOutput.Add(@{
        Process = $process; Stdout = $stdout; Stderr = $stderr; Cancellation = $cancellation; Closed = $false
        OutputTask = $process.StandardOutput.BaseStream.CopyToAsync($stdout, $cancellation.Token)
        ErrorTask = $process.StandardError.BaseStream.CopyToAsync($stderr, $cancellation.Token)
    })
    $completed = $process.WaitForExit($TimeoutSeconds * 1000)
    $entry = @{
        File = $File; Arguments = $Arguments; ProcessId = $process.Id
        ProcessStartUtc = $process.StartTime.ToUniversalTime().ToString('O')
        TimeoutSeconds = $TimeoutSeconds; Completed = $completed
        StdoutLog = $stdoutPath; StderrLog = $stderrPath
        ExitCode = $(if ($completed) { $process.ExitCode } else { $null })
    }
    $entry | ConvertTo-Json -Compress | Add-Content (Join-Path $logs 'native.jsonl')
    if (-not $completed) { throw "'$File' exceeded its $TimeoutSeconds-second deadline. The owned process remains for VM teardown." }
    if ($process.ExitCode -ne 0) { throw "'$File' failed with exit code $($process.ExitCode)." }
}

function Complete-NativeOutput([switch]$RequireComplete) {
    $budget = [Diagnostics.Stopwatch]::StartNew()
    foreach ($capture in $script:nativeOutput) {
        if ($capture.Closed) { continue }
        $failure = $null
        $drained = $false
        try {
            $remaining = [int][Math]::Max(0, 2000 - $budget.ElapsedMilliseconds)
            try {
                $drained = [Threading.Tasks.Task]::WhenAll(
                    [Threading.Tasks.Task[]]@($capture.OutputTask, $capture.ErrorTask)).Wait($remaining)
                if (-not $drained) { $failure = 'The shared two-second output drain deadline expired.' }
            } catch {
                $failure = $_.Exception.ToString()
            }
        } catch {
            $failure = $_.Exception.ToString()
        } finally {
            if (-not $drained) {
                try { $capture.Cancellation.Cancel() } catch { $failure = $_.Exception.ToString() }
            }
            $streams = @($capture.Stdout, $capture.Stderr, $capture.Cancellation)
            try { $streams += @($capture.Process.StandardOutput, $capture.Process.StandardError) } catch { $failure = $_.Exception.ToString() }
            foreach ($stream in $streams) {
                try { $stream.Dispose() } catch { $failure = $_.Exception.ToString() }
            }
            $capture.Closed = $true
        }
        try {
            @{
                ProcessId = $capture.Process.Id; Complete = ($drained -and -not $failure)
                StdoutStatus = $capture.OutputTask.Status.ToString()
                StderrStatus = $capture.ErrorTask.Status.ToString()
                StdoutFile = $capture.Stdout.Name; StderrFile = $capture.Stderr.Name
                Error = $failure
            } | ConvertTo-Json -Compress | Add-Content (Join-Path $logs 'output-capture.jsonl')
        } catch { $failure = $_.Exception.ToString() }
        if ($failure) {
            if ($RequireComplete) { throw "Native output capture failed: $failure" }
            Write-Warning "Native output capture is incomplete: $failure" -WarningAction Continue
        }
    }
}

function Capture-Process([int]$ProcessId, [string]$ExpectedPath, [Nullable[datetime]]$ExpectedStartUtc = $null) {
    $process = $null
    try {
        $process = [Diagnostics.Process]::GetProcessById($ProcessId)
        $null = $process.SafeHandle
        if ($null -ne $ExpectedStartUtc -and $process.StartTime.ToUniversalTime() -ne $ExpectedStartUtc) {
            $process.Dispose()
            return $null
        }
        if (-not $process.HasExited -and $process.Path -ne $ExpectedPath) {
            throw "Process $ProcessId does not use '$ExpectedPath'."
        }
        if ($process.HasExited -and $null -eq $ExpectedStartUtc) {
            throw "Process $ProcessId exited before its image identity was captured."
        }
        $script:ownedProcesses.Add($process)
        return $process
    } catch {
        if ($process) { $process.Dispose() }
        $cause = $_.Exception
        while ($cause.InnerException) { $cause = $cause.InnerException }
        if ($cause -is [ArgumentException] -or
            ($cause -is [ComponentModel.Win32Exception] -and $cause.NativeErrorCode -in @(87, 1168))) {
            return $null
        }
        throw
    }
}

function Wait-ExactProcess([Diagnostics.Process]$Process, [int]$TimeoutSeconds = 30) {
    if ($Process -and -not $Process.WaitForExit($TimeoutSeconds * 1000)) {
        throw "Process $($Process.Id), generation $($Process.StartTime.ToUniversalTime().ToString('O')), did not exit."
    }
}

function Test-TaskCompletion($Started, $Result, [string]$Nonce, $Info, [string]$State, [datetime]$NotBeforeUtc) {
    if (-not $Started -or -not $Result) { return $false }
    if ($Started.Nonce -ne $Nonce -or $Result.Nonce -ne $Nonce -or
        $Started.ProcessId -ne $Result.ProcessId -or
        [DateTimeOffset]$Started.ProcessStartUtc -ne [DateTimeOffset]$Result.ProcessStartUtc) {
        throw 'The client run identity or nonce does not match.'
    }
    if ($Info.LastRunTime.ToUniversalTime() -lt $NotBeforeUtc.AddSeconds(-1) -or
        $State -in @('Running', 'Queued') -or $Info.LastTaskResult -in @(0x41300, 0x41301, 0x41303, 0x41325)) {
        return $false
    }
    if ($Info.LastTaskResult -ne 0) { throw "The standard-user task failed with result $($Info.LastTaskResult)." }
    return $true
}

function Assert-TaskLogonDefinition([xml]$Definition) {
    $namespaces = [Xml.XmlNamespaceManager]::new($Definition.NameTable)
    $namespaces.AddNamespace('t', 'http://schemas.microsoft.com/windows/2004/02/mit/task')
    $principal = $Definition.SelectSingleNode('/t:Task/t:Principals/t:Principal', $namespaces)
    if (-not $principal) { throw 'The task principal is absent.' }
    $logon = $principal.SelectSingleNode('t:LogonType', $namespaces)
    $level = $principal.SelectSingleNode('t:RunLevel', $namespaces)
    if (-not $logon -or $logon.InnerText -ne 'Password' -or
        ($level -and $level.InnerText -ne 'LeastPrivilege')) {
        throw 'The task does not use a real password logon with a limited token.'
    }
}

function Assert-RegisteredPrincipal($Principal) {
    if (-not $Principal) { throw 'The registered task principal is absent.' }
    $level = $Principal.CimInstanceProperties['RunLevel']
    $logon = $Principal.CimInstanceProperties['LogonType']
    if (-not $level -or $null -eq $level.Value -or [int]$level.Value -ne 0 -or
        -not $logon -or $null -eq $logon.Value -or [int]$logon.Value -ne 1) {
        throw 'The registered CIM principal does not report Limited run level and Password logon.'
    }
}

function Read-WarningPaths([string[]]$Files) {
    foreach ($file in $Files) {
        foreach ($line in [IO.File]::ReadLines($file)) {
            if ($line -match '\] DebugUpdateTestMode (\{.*\})$') {
                $warning = $Matches[1] | ConvertFrom-Json
                if (-not $warning.Path -or $warning.Message -notlike 'DEBUG UPDATE TEST MODE:*') {
                    throw "Malformed persisted bypass warning in '$file'."
                }
                $warning.Path
            }
        }
    }
}

function Assert-WarningEvidence($Record, [string[]]$StageLogs, [string]$HelperLog,
    [string[]]$PayloadLogs, [string]$PayloadDirectory) {
    $stageWarnings = @(Read-WarningPaths $StageLogs)
    $helperWarnings = @(Read-WarningPaths @($HelperLog))
    if ($stageWarnings -notcontains $Record.StagedInstallerPath -or $helperWarnings -notcontains $Record.StagedInstallerPath) {
        throw 'The positive staged installer lacks a persisted service or helper bypass warning.'
    }
    $payloadWarnings = @(Read-WarningPaths $PayloadLogs)
    foreach ($name in @(
        'GVFS.exe', 'GVFS.Mount.exe', 'GVFS.Hooks.exe', 'GVFS.Service.exe',
        'GitHooksLoader.exe', 'GVFS.ReadObjectHook.exe',
        'GVFS.PostIndexChangedHook.exe', 'GVFS.VirtualFileSystemHook.exe'
    )) {
        $expected = Join-Path $PayloadDirectory $name
        if ($payloadWarnings -notcontains $expected) { throw "The new service lacks a persisted bypass warning for '$expected'." }
    }
    return @{
        AttemptId = $Record.AttemptId; StagedInstallerPath = $Record.StagedInstallerPath
        StageLogFiles = $StageLogs; HelperLogFile = $HelperLog
        PayloadLogFiles = $PayloadLogs; PayloadPaths = $payloadWarnings
    }
}

function Wait-TerminalArchive([string]$Path, [string]$AttemptId, [string]$Version,
    [int]$TimeoutMilliseconds = 30000, [int]$RetryMilliseconds = 100,
    [scriptblock]$ReadFile = { param($Name) [IO.File]::ReadAllText($Name) }) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $lastError = $null
    do {
        try {
            $record = (& $ReadFile $Path) | ConvertFrom-Json
            if ([guid]$record.AttemptId -ne [guid]$AttemptId -or $record.ExpectedVersion -ne $Version -or
                $record.State -ne 5 -or -not $record.CleanupComplete -or $record.InstallerExitCode -ne 0 -or
                -not $record.HelperProcessId -or -not $record.HelperStartTimeUtc) {
                throw 'The protected terminal record does not prove a completed successful installer.'
            }
            return $record
        } catch {
            $cause = $_.Exception
            while ($cause.InnerException) { $cause = $cause.InnerException }
            if ($cause -isnot [IO.FileNotFoundException] -and $cause -isnot [IO.DirectoryNotFoundException] -and
                -not ($cause -is [IO.IOException] -and ($cause.HResult -band 0xffff) -in @(32, 33))) {
                throw
            }
            $lastError = $cause.Message
        }
        $remaining = $TimeoutMilliseconds - $timer.ElapsedMilliseconds
        if ($remaining -le 0) { break }
        Start-Sleep -Milliseconds ([int][Math]::Min($RetryMilliseconds, $remaining))
    } while ($true)
    throw [TimeoutException]::new("The archive publication deadline expired for '$Path'. Last error: $lastError")
}

function Assert-StoppedServiceSnapshot($Snapshot) {
    if (-not $Snapshot -or $Snapshot.State -ne 'Stopped') {
        throw 'SCM does not prove that GVFS.Service is stopped.'
    }
}

function Assert-ActiveInstallation([string]$Version) {
    $expectedDirectory = Join-Path $installRoot "Versions\$Version"
    $current = Get-Item (Join-Path $installRoot 'Current') -Force
    if (-not ($current.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        $current.LinkTarget.TrimEnd('\') -ne $expectedDirectory) {
        throw "Current does not point at '$expectedDirectory': $($current.LinkTarget)."
    }
    $expectedService = Join-Path $expectedDirectory 'GVFS.Service.exe'
    (Get-Service 'GVFS.Service').WaitForStatus([ServiceProcess.ServiceControllerStatus]::Running, [TimeSpan]::FromSeconds(30))
    $service = Get-CimInstance Win32_Service -Filter "Name='GVFS.Service'"
    if ($service.State -ne 'Running' -or
        $service.PathName -notmatch ('^"?' + [regex]::Escape($expectedService) + '"?(?:\s|$)')) {
        throw "Incorrect SCM registration or service state: $($service | ConvertTo-Json -Compress)."
    }
    $process = Capture-Process $service.ProcessId $expectedService
    if (-not $process) { throw 'The service exited before its process identity was captured.' }
    if ($process.Path -ne $expectedService -or $process.MainModule.FileVersionInfo.FileVersionRaw -ne [version]$Version) {
        throw "The service process does not run version $Version from '$expectedService'."
    }
    Write-Host "SCM and process $($process.Id) use $expectedService."
    return $process
}

function Get-MountProcess([string]$Version) {
    $processes = @(Get-CimInstance Win32_Process -Filter "Name='GVFS.Mount.exe'" |
        Where-Object { $_.CommandLine -like "*$repo*" })
    if ($processes.Count -ne 1) { throw "Expected one mount process for '$repo', found $($processes.Count)." }
    $expected = Join-Path $installRoot "Versions\$Version\GVFS.Mount.exe"
    $process = Capture-Process $processes[0].ProcessId $expected
    if (-not $process) { throw 'The mount exited before its process identity was captured.' }
    if ($process.Path -ne $expected -or $process.MainModule.FileVersionInfo.FileVersionRaw -ne [version]$Version) {
        throw "The mount process does not use '$expected'."
    }
    return $process
}

function Assert-GitStatus {
    Invoke-Checked $git @('-C', (Join-Path $repo 'src'), 'status', '--porcelain') -TimeoutSeconds 60
}

function Assert-ExpectedFailure([scriptblock]$Action, [string]$Context) {
    $rejected = $false
    try { & $Action | Out-Null } catch { $rejected = $true }
    if (-not $rejected) { throw "The negative self-test passed: $Context" }
}

function Invoke-PureGateSelfTests {
    $root = Join-Path (Split-Path $PSScriptRoot -Parent) ('.broker-pure-tests-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $root | Out-Null
    try {
        $prefix = '<Task xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task"><Principals><Principal><LogonType>Password</LogonType>'
        $suffix = '</Principal></Principals></Task>'
        Assert-TaskLogonDefinition ([xml]($prefix + $suffix))
        Assert-TaskLogonDefinition ([xml]($prefix + '<RunLevel>LeastPrivilege</RunLevel>' + $suffix))
        Assert-ExpectedFailure { Assert-TaskLogonDefinition ([xml]($prefix + '<RunLevel>HighestAvailable</RunLevel>' + $suffix)) } 'elevated XML'
        Assert-ExpectedFailure { Assert-TaskLogonDefinition ([xml](($prefix + $suffix).Replace('Password', 'S4U'))) } 'S4U XML'
        $principal = [pscustomobject]@{ CimInstanceProperties = @{
            RunLevel = [pscustomobject]@{ Value = [uint32]0 }; LogonType = [pscustomobject]@{ Value = [uint32]1 }
        } }
        Assert-RegisteredPrincipal $principal
        $principal.CimInstanceProperties.RunLevel.Value = [uint32]1
        Assert-ExpectedFailure { Assert-RegisteredPrincipal $principal } 'elevated CIM'
        $principal.CimInstanceProperties.Remove('RunLevel')
        Assert-ExpectedFailure { Assert-RegisteredPrincipal $principal } 'missing CIM run level'
        $principal.CimInstanceProperties.RunLevel = [pscustomobject]@{ Value = [uint32]0 }
        $principal.CimInstanceProperties.LogonType.Value = [uint32]2
        Assert-ExpectedFailure { Assert-RegisteredPrincipal $principal } 'non-password CIM logon'

        $now = [DateTime]::UtcNow
        $started = [pscustomobject]@{ Nonce = 'run'; ProcessId = 123; ProcessStartUtc = $now }
        $result = [pscustomobject]@{ Nonce = 'run'; ProcessId = 123; ProcessStartUtc = $now }
        $info = [pscustomobject]@{ LastRunTime = $now; LastTaskResult = 0 }
        if (-not (Test-TaskCompletion $started $result 'run' $info 'Ready' $now)) { throw 'Completed task probe failed.' }
        if (Test-TaskCompletion $started $null 'run' $info 'Ready' $now) { throw 'A torn snapshot passed.' }
        if (Test-TaskCompletion $started $result 'run' $info 'Running' $now) { throw 'A running task passed.' }
        $info.LastTaskResult = 0x41301
        if (Test-TaskCompletion $started $result 'run' $info 'Ready' $now) { throw 'A pending result passed.' }
        $info.LastTaskResult = 0
        Assert-ExpectedFailure { Test-TaskCompletion $started $result 'other-run' $info 'Ready' $now } 'stale nonce'
        $result.ProcessId = 124
        Assert-ExpectedFailure { Test-TaskCompletion $started $result 'run' $info 'Ready' $now } 'different process generation'
        $result.ProcessId = 123
        $result.ProcessStartUtc = $now.AddSeconds(1)
        Assert-ExpectedFailure { Test-TaskCompletion $started $result 'run' $info 'Ready' $now } 'different process birth'
        $result.ProcessStartUtc = $now
        $info.LastTaskResult = 1
        Assert-ExpectedFailure { Test-TaskCompletion $started $result 'run' $info 'Ready' $now } 'failed task result'
        Assert-StoppedServiceSnapshot ([pscustomobject]@{ State = 'Stopped'; ProcessId = 999 })
        Assert-ExpectedFailure { Assert-StoppedServiceSnapshot ([pscustomobject]@{ State = 'Running' }) } 'SCM still running'

        $stage = Join-Path $root 'stage.log'
        $helper = Join-Path $root 'helper.log'
        $payload = Join-Path $root 'payload.log'
        $package = Join-Path $root 'package-positive\installer.exe'
        $directory = Join-Path $root 'Versions\2.1.1.2'
        $record = [pscustomobject]@{ AttemptId = 'positive'; StagedInstallerPath = $package }
        $warning = '[2026-01-01 00:00:00.0000 +00:00] DebugUpdateTestMode ' +
            (@{ Path = $package; Message = 'DEBUG UPDATE TEST MODE: unsigned fixture' } | ConvertTo-Json -Compress)
        [IO.File]::WriteAllText($stage, $warning)
        [IO.File]::WriteAllText($helper, $warning)
        $names = @('GVFS.exe', 'GVFS.Mount.exe', 'GVFS.Hooks.exe', 'GVFS.Service.exe',
            'GitHooksLoader.exe', 'GVFS.ReadObjectHook.exe', 'GVFS.PostIndexChangedHook.exe', 'GVFS.VirtualFileSystemHook.exe')
        $lines = @($names | ForEach-Object {
            '[2026-01-01 00:00:00.0000 +00:00] DebugUpdateTestMode ' +
                (@{ Path = (Join-Path $directory $_); Message = 'DEBUG UPDATE TEST MODE: unsigned fixture' } | ConvertTo-Json -Compress)
        })
        [IO.File]::WriteAllLines($payload, $lines)
        Assert-WarningEvidence $record @($stage) $helper @($payload) $directory | Out-Null
        [IO.File]::WriteAllLines($payload, $lines[0..6])
        Assert-ExpectedFailure { Assert-WarningEvidence $record @($stage) $helper @($payload) $directory } 'missing payload warning'
        [IO.File]::WriteAllLines($payload, $lines)
        [IO.File]::WriteAllText($stage, '')
        Assert-ExpectedFailure { Assert-WarningEvidence $record @($stage) $helper @($payload) $directory } 'missing stage warning'
        [IO.File]::WriteAllText($stage, $warning)
        [IO.File]::WriteAllText($helper, $warning.Replace('package-positive', 'package-negative'))
        Assert-ExpectedFailure { Assert-WarningEvidence $record @($stage) $helper @($payload) $directory } 'wrong package warning'

        $attempt = [guid]::NewGuid().ToString('N')
        $archive = @{
            AttemptId = $attempt; ExpectedVersion = '2.1.1.2'; State = 5; CleanupComplete = $true
            InstallerExitCode = 0; HelperProcessId = 123; HelperStartTimeUtc = $now.ToString('O')
        } | ConvertTo-Json -Compress
        $script:archiveReads = 0
        $reader = {
            param($Name)
            ++$script:archiveReads
            if ($script:archiveReads -eq 1) { throw [IO.FileNotFoundException]::new('Not published yet.') }
            if ($script:archiveReads -eq 2) { throw [IO.IOException]::new('Transient sharing.', -2147024864) }
            if ($script:archiveReads -eq 3) { throw [IO.IOException]::new('Transient lock.', -2147024863) }
            $archive
        }
        Wait-TerminalArchive 'fixture.json' $attempt '2.1.1.2' -RetryMilliseconds 1 -ReadFile $reader | Out-Null
        if ($script:archiveReads -ne 4) { throw 'The archive publication retries did not run.' }
        foreach ($invalidReader in @(
            { ++$script:archiveReads; '{' },
            { ++$script:archiveReads; $archive.Replace('2.1.1.2', '2.1.1.3') },
            { ++$script:archiveReads; throw [UnauthorizedAccessException]::new('Denied.') }
        )) {
            $script:archiveReads = 0
            Assert-ExpectedFailure {
                Wait-TerminalArchive 'fixture.json' $attempt '2.1.1.2' -TimeoutMilliseconds 20 -RetryMilliseconds 1 -ReadFile $invalidReader
            } 'nonretryable archive failure'
            if ($script:archiveReads -ne 1) { throw 'A nonretryable archive error received a retry.' }
        }
        Assert-ExpectedFailure {
            Wait-TerminalArchive 'fixture.json' $attempt '2.1.1.2' -TimeoutMilliseconds 20 -RetryMilliseconds 1 `
                -ReadFile { throw [IO.FileNotFoundException]::new('Absent.') }
        } 'archive deadline'

        $source = Join-Path $root 'broker'
        $target = Join-Path $root 'collected'
        New-Item -ItemType Directory -Path (Join-Path $source 'package-1') | Out-Null
        [IO.File]::WriteAllText((Join-Path $source 'attempt.json'), '{}')
        [IO.File]::WriteAllText((Join-Path $source 'active.log'), 'live diagnostic')
        [IO.File]::WriteAllText((Join-Path $source 'package-1\installer.exe'), 'not executable')
        $writer = [IO.File]::Open((Join-Path $source 'active.log'), [IO.FileMode]::Open,
            [IO.FileAccess]::ReadWrite, [IO.FileShare]::Read)
        try { Copy-Diagnostics $source $target @('.json', '.log') } finally { $writer.Dispose() }
        if (-not (Test-Path (Join-Path $target 'attempt.json')) -or
            (Test-Path (Join-Path $target 'package-1\installer.exe')) -or
            [IO.File]::ReadAllText((Join-Path $target 'active.log')) -ne 'live diagnostic') {
            throw 'The diagnostic artifact boundary or live-writer copy failed.'
        }
        & (Join-Path $PSScriptRoot 'Build-BrokerUpgradeTests.ps1') -SelfTest
        Write-Host 'PASS: task XML/CIM, nonce/finality, SCM stop, persisted warning paths, archive publication, and artifact gates.'
    } finally { Remove-Item -LiteralPath $root -Recurse -Force }
}

if ($SelfTest) {
    Invoke-PureGateSelfTests
    return
}

if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or
    [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64') {
    throw 'This destructive test requires a disposable GitHub-hosted x64 Windows runner.'
}
$administrator = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $administrator.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'The setup process requires an administrator token.'
}

$build = [IO.Path]::GetFullPath($BuildDirectory)
$installRoot = 'C:\Program Files\VFS for Git'
$brokerRoot = 'C:\Program Files\GVFS\ProgramData\UpdateBroker'
$serviceLogRoot = 'C:\ProgramData\GVFS\GVFS.Service\Logs'
if ($CollectLogsOnly) {
    $destination = [IO.Path]::GetFullPath($LogDirectory)
    New-Item -ItemType Directory -Force -Path $destination | Out-Null
    foreach ($entry in @(
        @{ Source = (Join-Path $TestRoot 'logs'); Name = 'test' },
        @{ Source = (Join-Path $TestRoot 'exchange'); Name = 'client' },
        @{ Source = $serviceLogRoot; Name = 'service' },
        @{ Source = (Join-Path $TestRoot 'repo\.gvfs\logs'); Name = 'mount' },
        @{ Source = (Join-Path $build 'unit-results'); Name = 'unit-results' }
    )) { Copy-Diagnostics $entry.Source (Join-Path $destination $entry.Name) }
    Copy-Diagnostics $brokerRoot (Join-Path $destination 'broker') @('.log', '.json')
    foreach ($file in @((Join-Path $build 'versions.json'), 'git\install.log')) {
        if (Test-Path $file) { Copy-Item $file $destination -Force }
    }
    return
}
$manifest = Get-Content (Join-Path $build 'versions.json') -Raw | ConvertFrom-Json
if ($manifest.Configuration -ne 'Debug' -or $manifest.Architecture -ne 'x64' -or
    [version]$manifest.OldVersion -le [version]$manifest.SecurityFloor -or
    [version]$manifest.NewVersion -le [version]$manifest.OldVersion) {
    throw 'The broker test requires two distinct Debug versions greater than the compiled security floor.'
}
$oldVersion = $manifest.OldVersion
$newVersion = $manifest.NewVersion
$gvfs = Join-Path $installRoot 'Current\GVFS.exe'
$git = 'C:\Program Files\Git\cmd\git.exe'
$repo = Join-Path $TestRoot 'repo'
$logs = Join-Path $TestRoot 'logs'
$exchange = Join-Path $TestRoot 'exchange'
$userName = 'GvfsBrokerCi'
$taskName = 'GVFS-BrokerUpgrade-CI'
$registry = $null
$testKey = $null
$mountProcess = $null
$ownsState = $false
$optInSet = $false
$scenarioSucceeded = $false
$script:ownedProcesses = [Collections.Generic.List[Diagnostics.Process]]::new()
$script:nativeOutput = [Collections.Generic.List[object]]::new()
$activeMount = $null

try {
    if ((Test-Path $TestRoot) -or (Test-Path $installRoot) -or (Test-Path $brokerRoot) -or
        (Get-Service 'GVFS.Service' -ErrorAction SilentlyContinue) -or
        (Get-LocalUser -Name $userName -ErrorAction SilentlyContinue) -or
        (Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue)) {
        throw 'The runner contains existing test or GVFS state. Refuse to change it.'
    }
    $ownsState = $true
    New-Item -ItemType Directory -Force -Path $logs, $exchange | Out-Null
    Copy-Item (Join-Path $build '*') $TestRoot -Recurse

    $registry = [Microsoft.Win32.RegistryKey]::OpenBaseKey(
        [Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryView]::Registry64)
    $testKey = $registry.CreateSubKey('SOFTWARE\GVFS')
    if ($null -ne $testKey.GetValue('UpdateTestMode', $null)) {
        throw 'UpdateTestMode already exists. Refuse to replace an existing machine opt-in.'
    }
    $testKey.SetValue('UpdateTestMode', 1, [Microsoft.Win32.RegistryValueKind]::DWord)
    $optInSet = $true
    $testKey.Flush()

    $feature = Get-WindowsOptionalFeature -Online -FeatureName Client-ProjFS
    if ($feature.State -ne 'Enabled') {
        $enabled = Enable-WindowsOptionalFeature -Online -FeatureName Client-ProjFS -NoRestart
        if ($enabled.RestartNeeded) { throw 'ProjFS requires a restart on this runner.' }
    }
    $oldInstaller = Join-Path $TestRoot "SetupGVFS.$oldVersion.exe"
    $newInstaller = Join-Path $TestRoot "SetupGVFS.$newVersion.exe"
    $installLog = Join-Path $logs 'install-old.log'
    Invoke-Checked $oldInstaller @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/LOG=$installLog") -TimeoutSeconds 300
    $oldService = Assert-ActiveInstallation $oldVersion
    $oldServiceLogs = @(Get-ChildItem $serviceLogRoot -File -Filter '*.log' | ForEach-Object FullName)

    if ($Scenario -eq 'mounted') {
        Invoke-Checked $gvfs @('clone', 'https://dev.azure.com/gvfs/ci/_git/ForTests', $repo) -TimeoutSeconds 300
        $mountProcess = Get-MountProcess $oldVersion
        $activeMount = $mountProcess
        $mountStart = $mountProcess.StartTime
        Assert-GitStatus
    }

    $password = 'Gvfs!9aA-' + [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(24))
    Write-Host "::add-mask::$password"
    $securePassword = ConvertTo-SecureString $password -AsPlainText -Force
    $user = New-LocalUser -Name $userName -Password $securePassword -AccountNeverExpires -PasswordNeverExpires
    $securePassword.Dispose()
    $userSid = $user.SID.Value
    $account = "$env:COMPUTERNAME\$userName"
    $usersGroup = Get-LocalGroup -SID 'S-1-5-32-545'
    if (-not (Get-LocalGroupMember $usersGroup | Where-Object { $_.SID.Value -eq $userSid })) {
        Add-LocalGroupMember -Group $usersGroup -Member $user
    }
    $adminGroup = Get-LocalGroup -SID 'S-1-5-32-544'
    if (Get-LocalGroupMember $adminGroup | Where-Object { $_.SID.Value -eq $userSid }) {
        throw 'The actual test account belongs to Administrators.'
    }
    Invoke-Checked 'icacls.exe' @($TestRoot, '/grant', "*${userSid}:(OI)(CI)RX")
    Invoke-Checked 'icacls.exe' @($exchange, '/grant', "*${userSid}:(OI)(CI)M")

    $client = Join-Path $TestRoot 'client\BrokerUpgradeClient.exe'
    $resultFile = Join-Path $exchange 'result.json'
    $startedFile = Join-Path $exchange 'started.json'
    $clientLog = Join-Path $exchange 'client.jsonl'
    $nonce = [guid]::NewGuid().ToString('N')
    $arguments = @(
        '--user-sid', $userSid, '--old-version', $oldVersion, '--new-version', $newVersion,
        '--old-installer', $oldInstaller, '--new-installer', $newInstaller,
        '--wrong-product', $client, '--result', $resultFile, '--log', $clientLog,
        '--nonce', $nonce, '--started', $startedFile
    )
    $argumentLine = ($arguments | ForEach-Object { '"' + $_ + '"' }) -join ' '
    $action = New-ScheduledTaskAction -Execute $client -Argument $argumentLine -WorkingDirectory (Split-Path $client)
    $principal = New-ScheduledTaskPrincipal -UserId $account -LogonType Password -RunLevel Limited
    $settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit (New-TimeSpan -Minutes 30) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
    $definition = New-ScheduledTask -Action $action -Principal $principal -Settings $settings
    Register-ScheduledTask -TaskName $taskName -InputObject $definition -User $account -Password $password | Out-Null
    $password = $null
    [xml]$taskXml = Export-ScheduledTask -TaskName $taskName
    $taskXml.Save((Join-Path $logs 'task.xml'))
    Assert-TaskLogonDefinition $taskXml
    Assert-RegisteredPrincipal (Get-ScheduledTask -TaskName $taskName).Principal
    $taskStartUtc = [DateTime]::UtcNow
    Start-ScheduledTask -TaskName $taskName
    $deadline = [DateTime]::UtcNow.AddMinutes(31)
    $startedRecord = $null
    $resultRecord = $null
    $clientProcess = $null
    $clientGenerationChecked = $false
    $completed = $false
    do {
        Start-Sleep -Seconds 2
        if (-not $startedRecord -and (Test-Path $startedFile)) {
            $startedRecord = Get-Content $startedFile -Raw | ConvertFrom-Json
            if ($startedRecord.Nonce -ne $nonce -or -not $startedRecord.Result.Started) {
                throw 'The client start marker does not match this run.'
            }
            $clientProcess = Capture-Process $startedRecord.ProcessId $client ([DateTimeOffset]$startedRecord.ProcessStartUtc).UtcDateTime
            $clientGenerationChecked = $true
        }
        if (-not $resultRecord -and (Test-Path $resultFile)) {
            $resultRecord = Get-Content $resultFile -Raw | ConvertFrom-Json
        }
        $taskInfo = Get-ScheduledTaskInfo -TaskName $taskName
        $task = Get-ScheduledTask -TaskName $taskName
        @{
            State = $task.State.ToString(); LastRunTime = $taskInfo.LastRunTime
            LastTaskResult = $taskInfo.LastTaskResult
        } | ConvertTo-Json | Set-Content (Join-Path $logs 'task-result.json')
        if ($clientGenerationChecked -and $resultRecord -and
            (-not $clientProcess -or $clientProcess.WaitForExit(0))) {
            if ($clientProcess -and $clientProcess.ExitCode -ne 0) {
                throw "The standard-user client exited with code $($clientProcess.ExitCode)."
            }
            $completed = Test-TaskCompletion $startedRecord $resultRecord $nonce $taskInfo $task.State.ToString() $taskStartUtc
            if ($completed) { break }
        }
        if ($taskInfo.LastRunTime.ToUniversalTime() -ge $taskStartUtc.AddSeconds(-1) -and
            $task.State -notin @('Running', 'Queued') -and $taskInfo.LastTaskResult -notin @(0, 0x41300, 0x41301, 0x41303, 0x41325)) {
            throw "The standard-user task failed with result $($taskInfo.LastTaskResult)."
        }
    } while ([DateTime]::UtcNow -lt $deadline)
    if (-not $completed) {
        throw 'The standard-user task did not finish within 31 minutes.'
    }
    $result = $resultRecord.Result
    if (-not $result.Success -or $result.UserSid -ne $userSid -or
        $result.FinalStatus.AttemptState -ne 'Succeeded' -or
        $result.FinalStatus.ExpectedVersion -ne $newVersion -or
        $result.FinalStatus.InstallerExitCode -ne 0 -or -not $result.FinalStatus.CleanupComplete) {
        throw "The broker did not complete successfully: $($result | ConvertTo-Json -Depth 10)."
    }
    $null = Assert-ActiveInstallation $newVersion
    if ($Scenario -eq 'mounted') {
        $survivingMount = Get-MountProcess $oldVersion
        if ($survivingMount.Id -ne $mountProcess.Id -or $survivingMount.StartTime -ne $mountStart) {
            throw 'The upgrade replaced the old mount process.'
        }
        Assert-GitStatus
        Invoke-Checked $gvfs @('unmount', $repo) -TimeoutSeconds 60
        Wait-ExactProcess $mountProcess
        Invoke-Checked $gvfs @('mount', $repo)
        $newMount = Get-MountProcess $newVersion
        $activeMount = $newMount
        if ($newMount.Id -eq $mountProcess.Id -and $newMount.StartTime -eq $mountStart) {
            throw 'The remount retained the old process.'
        }
        Assert-GitStatus
    } else {
        Invoke-Checked $gvfs @('clone', 'https://dev.azure.com/gvfs/ci/_git/ForTests', $repo) -TimeoutSeconds 300
        $activeMount = Get-MountProcess $newVersion
        Assert-GitStatus
    }

    $attemptId = ([guid]$result.FinalStatus.AttemptId).ToString('N')
    $record = Wait-TerminalArchive (Join-Path $brokerRoot "attempt-$attemptId.json") $attemptId $newVersion
    $helper = Capture-Process $record.HelperProcessId (Join-Path $installRoot "Versions\$oldVersion\GVFS.Service.exe") `
        ([DateTimeOffset]$record.HelperStartTimeUtc).UtcDateTime
    Wait-ExactProcess $helper
    Wait-ExactProcess $oldService
    Invoke-Checked $gvfs @('unmount', $repo) -TimeoutSeconds 60
    Wait-ExactProcess $activeMount
    $mountLogs = Join-Path $repo '.gvfs\logs'
    if (Test-Path $mountLogs) { Copy-Item $mountLogs (Join-Path $logs 'mount') -Recurse -Force }
    $stopWitness = Assert-ActiveInstallation $newVersion
    Invoke-Checked (Join-Path $env:SystemRoot 'System32\sc.exe') @('stop', 'GVFS.Service') -TimeoutSeconds 30
    Wait-ExactProcess $stopWitness
    $controller = [ServiceProcess.ServiceController]::new('GVFS.Service')
    try { $controller.WaitForStatus([ServiceProcess.ServiceControllerStatus]::Stopped, [TimeSpan]::FromSeconds(30)) }
    finally { $controller.Dispose() }
    $stoppedService = Get-CimInstance Win32_Service -Filter "Name='GVFS.Service'"
    Assert-StoppedServiceSnapshot $stoppedService
    @{
        ProcessId = $stopWitness.Id; ProcessStartUtc = $stopWitness.StartTime.ToUniversalTime().ToString('O')
        ProcessExited = $stopWitness.HasExited; ScmState = $stoppedService.State
    } | ConvertTo-Json | Set-Content (Join-Path $logs 'service-stop.json')

    $newServiceLogs = @(Get-ChildItem $serviceLogRoot -File -Filter '*.log' |
        Where-Object { $_.FullName -notin $oldServiceLogs } | ForEach-Object FullName)
    Assert-WarningEvidence $record $oldServiceLogs (Join-Path $brokerRoot "attempt-$attemptId.helper.log") `
        $newServiceLogs (Join-Path $installRoot "Versions\$newVersion") |
        ConvertTo-Json -Depth 5 | Set-Content (Join-Path $logs 'warning-evidence.json')

    Unregister-ScheduledTask -TaskName $taskName -Confirm:$false
    Remove-LocalUser -Name $userName
    Remove-Item $repo -Recurse -Force
    foreach ($process in $script:ownedProcesses) { Wait-ExactProcess $process -TimeoutSeconds 1 }
    Complete-NativeOutput -RequireComplete
    $testKey.DeleteValue('UpdateTestMode', $false)
    $scenarioSucceeded = $true
    Write-Host "PASS: The real standard user completed the $Scenario broker upgrade without elevation."
} catch {
    Write-Host "::error::$($_.Exception)"
    if ($ownsState -and (Test-Path $logs)) { $_ | Out-String | Set-Content (Join-Path $logs 'failure.txt') }
    if ($ownsState -and (Test-Path (Join-Path $exchange 'client.jsonl'))) {
        Get-Content (Join-Path $exchange 'client.jsonl') -Tail 30 | Out-Host
    }
    throw
} finally {
    if ($optInSet -and -not $scenarioSucceeded) {
        Write-Warning 'The scenario is unsuccessful or uncertain. Retain UpdateTestMode and remaining test state until disposable VM teardown.'
    }
    if ($testKey) { $testKey.Dispose() }
    if ($registry) { $registry.Dispose() }
    Complete-NativeOutput
    foreach ($process in $script:ownedProcesses) { $process.Dispose() }
}
