[CmdletBinding(DefaultParameterSetName = 'Scenario')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Scenario')]
    [string]$BuildDirectory,
    [Parameter(Mandatory, ParameterSetName = 'Scenario')]
    [ValidateSet('unmounted', 'mounted')]
    [string]$Scenario,
    [string]$TestRoot = 'C:\Program Files\GVFS Broker Upgrade Test',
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

function New-TestAcl([string]$FixtureSid, [bool]$Directory, [bool]$Mutable = $false) {
    $acl = if ($Directory) { [Security.AccessControl.DirectorySecurity]::new() } else { [Security.AccessControl.FileSecurity]::new() }
    $acl.SetAccessRuleProtection($true, $false)
    $acl.SetOwner([Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))
    $inherit = if ($Directory) {
        [Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit'
    } else { [Security.AccessControl.InheritanceFlags]::None }
    foreach ($sid in @('S-1-5-18', 'S-1-5-32-544')) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            [Security.Principal.SecurityIdentifier]::new($sid), [Security.AccessControl.FileSystemRights]::FullControl,
            $inherit, [Security.AccessControl.PropagationFlags]::None, [Security.AccessControl.AccessControlType]::Allow))
    }
    if ($FixtureSid) {
        if ($FixtureSid -notmatch '^S-1-5-21-\d+-\d+-\d+-\d+$' -or [uint32]$FixtureSid.Split('-')[-1] -lt 1000) {
            throw 'The test ACL requires a non-built-in account SID.'
        }
        $rights = if ($Mutable) { [Security.AccessControl.FileSystemRights]::Modify } else { [Security.AccessControl.FileSystemRights]::ReadAndExecute }
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            [Security.Principal.SecurityIdentifier]::new($FixtureSid), $rights,
            $inherit, [Security.AccessControl.PropagationFlags]::None, [Security.AccessControl.AccessControlType]::Allow))
    }
    return $acl
}

function Assert-TestAcl($Actual, $Expected) {
    $sidType = [Security.Principal.SecurityIdentifier]
    if (-not $Actual.AreAccessRulesProtected -or
        $Actual.GetOwner($sidType).Value -ne $Expected.GetOwner($sidType).Value) {
        throw 'The test object has inherited access or an unexpected owner.'
    }
    $actualRules = @($Actual.GetAccessRules($true, $true, $sidType))
    $expectedRules = @($Expected.GetAccessRules($true, $true, $sidType))
    if ($actualRules.Count -ne $expectedRules.Count) { throw 'The test object contains unexpected ACL entries.' }
    foreach ($expectedRule in $expectedRules) {
        $matches = @($actualRules | Where-Object { $_.IdentityReference.Value -eq $expectedRule.IdentityReference.Value })
        if ($matches.Count -ne 1 -or $matches[0].IsInherited -or
            $matches[0].AccessControlType -ne $expectedRule.AccessControlType -or
            $matches[0].FileSystemRights -ne $expectedRule.FileSystemRights -or
            $matches[0].InheritanceFlags -ne $expectedRule.InheritanceFlags -or
            $matches[0].PropagationFlags -ne $expectedRule.PropagationFlags) {
            throw 'The test object does not have the exact protected ACL.'
        }
    }
}

function Set-TestTreeAcl([string]$Path, [string]$FixtureSid) {
    $items = @((Get-Item -LiteralPath $Path -Force)) + @(Get-ChildItem -LiteralPath $Path -Recurse -Force)
    foreach ($item in $items) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "A test payload object is a reparse point: $($item.FullName)" }
        $expected = New-TestAcl $FixtureSid $item.PSIsContainer
        Set-Acl -LiteralPath $item.FullName -AclObject $expected
        Assert-TestAcl (Get-Acl -LiteralPath $item.FullName) $expected
    }
}

function Copy-ProtectedTree([string]$Source, [string]$Destination) {
    if (Test-Path -LiteralPath $Destination) { throw "The protected copy target already exists: $Destination" }
    if ((Get-Item -LiteralPath $Source -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw 'The protected payload source is a reparse point.'
    }
    $directoryAcl = New-TestAcl $null $true
    $fileAcl = New-TestAcl $null $false
    $null = [IO.FileSystemAclExtensions]::CreateDirectory($directoryAcl, $Destination)
    foreach ($item in Get-ChildItem -LiteralPath $Source -Force) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "A source payload object is a reparse point: $($item.FullName)" }
        $target = Join-Path $Destination $item.Name
        if ($item.PSIsContainer) {
            Copy-ProtectedTree $item.FullName $target
        } else {
            $inputStream = [IO.File]::OpenRead($item.FullName)
            try {
                $outputStream = [IO.FileSystemAclExtensions]::Create([IO.FileInfo]::new($target), [IO.FileMode]::CreateNew,
                    [Security.AccessControl.FileSystemRights]::FullControl, [IO.FileShare]::None, 81920,
                    [IO.FileOptions]::SequentialScan, $fileAcl)
                try { $inputStream.CopyTo($outputStream) } finally { $outputStream.Dispose() }
            } finally { $inputStream.Dispose() }
        }
    }
    Set-TestTreeAcl $Destination $null
}

function Assert-ProtectedParent($Acl) {
    $trusted = @('S-1-5-18', 'S-1-5-32-544',
        'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464')
    if ($Acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -notin $trusted) {
        throw 'The protected test parent has an untrusted owner.'
    }
    $writes = [Security.AccessControl.FileSystemRights]'Write, Delete, DeleteSubdirectoriesAndFiles, ChangePermissions, TakeOwnership'
    foreach ($rule in $Acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])) {
        if ($rule.AccessControlType -eq 'Allow' -and
            -not ($rule.PropagationFlags -band [Security.AccessControl.PropagationFlags]::InheritOnly) -and
            $rule.IdentityReference.Value -notin $trusted -and ($rule.FileSystemRights -band $writes)) {
            throw 'A non-administrator can change the protected test parent.'
        }
    }
}

function Get-ClientHashes([string]$Directory) {
    $hashes = @{}
    foreach ($file in Get-ChildItem -LiteralPath $Directory -Recurse -File -Force) {
        if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'The client contains a reparse point.' }
        $hashes[[IO.Path]::GetRelativePath($Directory, $file.FullName)] = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
    }
    if (-not $hashes.ContainsKey('BrokerUpgradeClient.exe') -or -not $hashes.ContainsKey('BrokerUpgradeClient.dll')) {
        throw 'The protected client executable or managed assembly is absent.'
    }
    return $hashes
}

function Assert-ClientHashManifest([Collections.IDictionary]$Expected, [Collections.IDictionary]$Actual) {
    if ($Expected.Count -ne $Actual.Count) { throw 'The protected client file set changed.' }
    foreach ($name in $Expected.Keys) {
        if (-not $Actual.Contains($name) -or $Actual[$name] -ne $Expected[$name]) {
            throw "A protected client file changed: $name"
        }
    }
}

function Assert-ProtectedClient {
    Assert-TestAcl (Get-Acl -LiteralPath $TestRoot) (New-TestAcl $userSid $true)
    Assert-TestAcl (Get-Acl -LiteralPath $logs) (New-TestAcl $null $true)
    $clientDirectory = Split-Path $client
    foreach ($item in @((Get-Item -LiteralPath $clientDirectory)) + @(Get-ChildItem -LiteralPath $clientDirectory -Recurse -Force)) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'The client contains a reparse point.' }
        Assert-TestAcl (Get-Acl -LiteralPath $item.FullName) (New-TestAcl $userSid $item.PSIsContainer)
    }
    $actual = Get-ClientHashes $clientDirectory
    Assert-ClientHashManifest $clientHashes $actual
    return $actual
}

function Invoke-AdminBatchRight([string]$Operation, [string]$Evidence, [string]$GrantEvidence) {
    $actual = Assert-ProtectedClient
    @{ Operation = $Operation; Utc = [DateTime]::UtcNow; Hashes = $actual; ProtectedAcl = $true } |
        ConvertTo-Json -Depth 4 | Set-Content (Join-Path $logs "client-integrity-$Operation.json")
    $arguments = @('--batch-logon-right', $Operation, '--user-sid', $userSid, '--evidence', $Evidence)
    if ($GrantEvidence) { $arguments += @('--grant-evidence', $GrantEvidence) }
    Invoke-Checked $client $arguments -TimeoutSeconds 30 -WorkingDirectory (Split-Path $client)
    $expected = New-TestAcl $null $false
    Set-Acl -LiteralPath $Evidence -AclObject $expected
    Assert-TestAcl (Get-Acl -LiteralPath $Evidence) $expected
}

function Invoke-Checked([string]$File, [string[]]$Arguments, [int]$TimeoutSeconds = 120, [string]$WorkingDirectory) {
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $File
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    if ($WorkingDirectory) { $start.WorkingDirectory = $WorkingDirectory }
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
        WorkingDirectory = $start.WorkingDirectory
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

function Start-TaskInstance($RegisteredTask) {
    if (-not $RegisteredTask.Enabled -or -not $RegisteredTask.Definition.Settings.AllowDemandStart) {
        throw 'The registered task does not permit an on-demand start.'
    }
    $instance = $RegisteredTask.Run($null)
    $instanceId = [guid]::Empty
    if (-not $instance -or -not [guid]::TryParse([string]$instance.InstanceGuid, [ref]$instanceId) -or
        $instanceId -eq [guid]::Empty) {
        throw 'Task Scheduler did not acknowledge a new task instance.'
    }
    return $instance
}

function Assert-TaskStartupProgress([bool]$HasStarted, $Info, [string]$State, [TimeSpan]$Elapsed) {
    if ($HasStarted) { return }
    $result = [long]$Info.LastTaskResult
    if ($State -eq 'Disabled' -or
        ($State -notin @('Running', 'Queued') -and $result -notin @(0, 0x41300, 0x41301, 0x41303, 0x41325))) {
        throw ('Task Scheduler rejected client startup: state={0}, result=0x{1:X8}, lastRun={2:O}.' -f
            $State, $result, $Info.LastRunTime)
    }
    if ($Elapsed -ge [TimeSpan]::FromSeconds(60)) {
        throw ('The client did not publish its startup marker within 60 seconds: state={0}, result=0x{1:X8}, lastRun={2:O}.' -f
            $State, $result, $Info.LastRunTime)
    }
}

function Save-TaskLaunchDiagnostics($RegisteredTask, $Instance,
    [ValidateSet('task-launch.json', 'task-launch-failure.json')][string]$FileName = 'task-launch.json') {
    $evidence = @{ TaskName = $taskName; RequestedUtc = $taskStartUtc }
    try {
        if ($RegisteredTask) {
            $evidence.Enabled = $RegisteredTask.Enabled
            $evidence.AllowDemandStart = $RegisteredTask.Definition.Settings.AllowDemandStart
            $evidence.State = [int]$RegisteredTask.State
            $evidence.LastRunTime = $RegisteredTask.LastRunTime
            $evidence.LastTaskResult = $RegisteredTask.LastTaskResult
        }
    } catch { $evidence.TaskQueryError = $_.Exception.ToString() }
    try {
        if ($Instance) {
            $evidence.InstanceGuid = $Instance.InstanceGuid
            $Instance.Refresh()
            $evidence.InstanceState = [int]$Instance.State
            $evidence.EnginePID = $Instance.EnginePID
            $evidence.CurrentAction = $Instance.CurrentAction
        }
    } catch { $evidence.InstanceQueryError = $_.Exception.ToString() }
    try {
        $evidence | ConvertTo-Json -Depth 4 | Set-Content (Join-Path $logs $FileName)
    } catch { Write-Warning "Task launch snapshot is incomplete: $($_.Exception)" -WarningAction Continue }
    try {
        $query = "*[EventData[Data[@Name='TaskName']='\$taskName']]"
        Invoke-Checked (Join-Path $env:SystemRoot 'System32\wevtutil.exe') @(
            'qe', 'Microsoft-Windows-TaskScheduler/Operational', "/q:$query", '/f:xml', '/c:40', '/rd:true') -TimeoutSeconds 15
    } catch { Write-Warning "Task launch diagnostics are incomplete: $($_.Exception)" -WarningAction Continue }
}

function Read-BatchRightEvidence([string]$Path, [string]$Sid, [string]$Operation) {
    $evidence = Get-Content $Path -Raw | ConvertFrom-Json
    if (-not $evidence.Completed -or $evidence.Error -or $evidence.AccountSid -ne $Sid -or
        $evidence.Operation -ne $Operation -or $evidence.Right -ne 'SeBatchLogonRight' -or
        $null -eq $evidence.BeforeRights -or $null -eq $evidence.AfterRights) {
        throw 'The batch-logon setup evidence does not match the exact test account and operation.'
    }
    if ($Operation -eq 'grant' -and $evidence.AfterRights -notcontains 'SeBatchLogonRight') {
        throw 'The explicit batch-logon right did not pass verification.'
    }
    return $evidence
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

function Remove-WorkflowComment([string]$Line) {
    $single = $false
    $double = $false
    for ($index = 0; $index -lt $Line.Length; ++$index) {
        $character = $Line[$index]
        if ($double -and $character -eq '\') { ++$index; continue }
        if (-not $double -and $character -eq "'") {
            if ($single -and $index + 1 -lt $Line.Length -and $Line[$index + 1] -eq "'") { ++$index; continue }
            $single = -not $single
        } elseif (-not $single -and $character -eq '"') {
            $double = -not $double
        } elseif (-not $single -and -not $double -and $character -eq '#' -and
            ($index -eq 0 -or [char]::IsWhiteSpace($Line[$index - 1]))) {
            return $Line.Substring(0, $index).TrimEnd()
        }
    }
    if ($single -or $double) { throw 'Unsupported multiline or unterminated workflow scalar.' }
    return $Line.TrimEnd()
}

function Read-RepositoryWorkflowJob([string]$Yaml, [string]$Name, [bool]$ParseSteps = $false) {
    $pattern = '(?ms)^  ' + [regex]::Escape($Name) + ':[ \t]*(?:#[^\r\n]*)?\r?\n(?<body>.*?)(?=^  [A-Za-z0-9_-]+:|\z)'
    $jobs = [regex]::Matches($Yaml, $pattern)
    if ($jobs.Count -ne 1) { throw "Missing, duplicate, or unsupported workflow job: $Name" }
    $job = @{ Properties = @{}; With = @{}; Steps = [Collections.Generic.List[object]]::new() }
    $section = $null
    $step = $null
    $nested = $false
    $literalIndent = -1
    foreach ($raw in ($jobs[0].Groups['body'].Value -split '\r?\n')) {
        $indent = $raw.Length - $raw.TrimStart(' ').Length
        if ($literalIndent -ge 0 -and ($indent -gt $literalIndent -or -not $raw.Trim())) {
            if ($ParseSteps -and $step -and $step.ContainsKey('run') -and $step.run -eq '|' -and
                $raw -match '(Build-BrokerUpgradeTests|Test-BrokerUpgrade)\.ps1') {
                throw 'Required broker commands must use the supported single-line run form.'
            }
            continue
        }
        $literalIndent = -1
        $line = Remove-WorkflowComment $raw
        if (-not $line.Trim()) { continue }
        if ($line.Contains("`t")) { throw 'Tabs are unsupported in workflow mappings.' }
        if ($line -match '^    (?<key>[A-Za-z][A-Za-z0-9_-]*):[ ]*(?<value>.*)$') {
            if ($section -eq 'steps') { throw 'Job fields after steps are unsupported.' }
            $key = $Matches.key
            $value = $Matches.value.Trim()
            if ($job.Properties.ContainsKey($key)) { throw "Duplicate job property: $key" }
            $job.Properties[$key] = $value
            $section = $key
            if ($key -eq 'steps' -and $value) { throw 'Inline workflow step collections are unsupported.' }
        } elseif ($section -eq 'steps') {
            if (-not $ParseSteps) { continue }
            if ($line -match '^    - (?<key>[A-Za-z][A-Za-z0-9_-]*):[ ]*(?<value>.*)$') {
                $step = @{}
                $job.Steps.Add($step)
            } elseif ($line -notmatch '^      (?<key>[A-Za-z][A-Za-z0-9_-]*):[ ]*(?<value>.*)$') {
                if ($nested -and $line -match '^        [A-Za-z][A-Za-z0-9_-]*:[ ]*[^|>&*].*$') { continue }
                throw 'Unsupported broker step mapping or indentation.'
            }
            if (-not $step) { throw 'A broker step property has no step.' }
            $key = $Matches.key
            $value = $Matches.value.Trim()
            if ($step.ContainsKey($key)) { throw "Duplicate step property: $key" }
            if ($value -match '^[>&*]') { throw 'Folded, tagged, or aliased step values are unsupported.' }
            $step[$key] = $value
            $nested = $key -in @('with', 'env') -and -not $value
            if ($value -eq '|') { $literalIndent = 6 }
        } elseif ($section -eq 'with' -and $line -match '^      (?<key>[A-Za-z][A-Za-z0-9_-]*):[ ]*(?<value>.*)$') {
            if ($job.With.ContainsKey($Matches.key)) { throw 'Duplicate reusable workflow input.' }
            $job.With[$Matches.key] = $Matches.value.Trim()
        } elseif ($line -notmatch '^      [ A-Za-z0-9_-]+:[ ]*.*$') {
            throw 'Unsupported job mapping or indentation.'
        }
    }
    return $job
}

function Assert-BrokerWorkflowContract([string]$CallerYaml, [string]$ReusableYaml) {
    $caller = Read-RepositoryWorkflowJob $CallerYaml 'broker_upgrade_tests'
    $broker = Read-RepositoryWorkflowJob $ReusableYaml 'broker_upgrade_test' $true
    $result = Read-RepositoryWorkflowJob $CallerYaml 'result'
    if ($caller.Properties.needs -ne 'validate' -or $caller.With.broker_only -ne 'true' -or
        $caller.Properties.uses -ne './.github/workflows/upgrade-tests.yaml' -or
        $caller.With.ContainsKey('skip') -or $caller.Properties.ContainsKey('if') -or
        $caller.Properties.ContainsKey('continue-on-error')) {
        throw 'The broker caller must select an unconditional, independent broker execution.'
    }
    if ($broker.Properties.if -ne 'inputs.broker_only' -or $broker.Properties.ContainsKey('continue-on-error')) {
        throw 'The only broker job selector must be the caller-proven broker_only input.'
    }
    if ($result.Properties.needs -notmatch '^\[[A-Za-z0-9_, ]+\]$' -or
        'broker_upgrade_tests' -notin @($result.Properties.needs.Trim('[', ']') -split ',' | ForEach-Object Trim)) {
        throw 'The final result job must require broker execution.'
    }
    $build = [Collections.Generic.List[object]]::new()
    $selfTest = [Collections.Generic.List[object]]::new()
    $scenario = [Collections.Generic.List[object]]::new()
    foreach ($step in $broker.Steps) {
        if (-not $step.ContainsKey('run')) { continue }
        $command = $step.run
        $required = $null
        if ($command -eq 'src\scripts\Build-BrokerUpgradeTests.ps1') {
            $required = $build
        } elseif ($command -eq 'src\scripts\Test-BrokerUpgrade.ps1 -SelfTest') {
            $required = $selfTest
        } elseif ($command -match '^src\\scripts\\Test-BrokerUpgrade\.ps1(?: |$)' -and
            $command -notmatch '(?i)(?:^| )-(CollectLogsOnly|SelfTest)(?:[: ]|$)') {
            if ($command -ne 'src\scripts\Test-BrokerUpgrade.ps1 -BuildDirectory out\BrokerUpgrade -Scenario ${{ matrix.scenario }}') {
                throw 'Unsupported broker scenario command.'
            }
            $required = $scenario
        }
        if ($null -ne $required) {
            if ($step.ContainsKey('if') -or $step.ContainsKey('continue-on-error')) {
                throw 'A required broker step is conditional or allows failure.'
            }
            $required.Add($step)
        }
    }
    if ($build.Count -ne 1 -or $selfTest.Count -ne 1 -or $scenario.Count -ne 1) {
        throw 'Require exactly one installer build, one self-test, and one real scenario step.'
    }
}

function Invoke-PureGateSelfTests {
    $root = Join-Path (Split-Path $PSScriptRoot -Parent) ('.broker-pure-tests-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $root | Out-Null
    try {
        $sourceRoot = Split-Path $PSScriptRoot -Parent
        $callerYaml = [IO.File]::ReadAllText((Join-Path $sourceRoot '.github\workflows\build.yaml'))
        $reusableYaml = [IO.File]::ReadAllText((Join-Path $sourceRoot '.github\workflows\upgrade-tests.yaml'))
        Assert-BrokerWorkflowContract $callerYaml $reusableYaml
        Assert-ExpectedFailure {
            Assert-BrokerWorkflowContract ($callerYaml.Replace('      broker_only: true',
                "      skip: stale-release-result`n      broker_only: true")) $reusableYaml
        } 'Release cache forwarded to broker'
        Assert-ExpectedFailure {
            Assert-BrokerWorkflowContract $callerYaml ($reusableYaml.Replace(
                '    if: inputs.broker_only', "    if: inputs.broker_only && inputs.skip == ''"))
        } 'prior-run broker reuse'
        Assert-ExpectedFailure {
            Assert-BrokerWorkflowContract $callerYaml ($reusableYaml.Replace(
                '      run: src\scripts\Build-BrokerUpgradeTests.ps1',
                "      if: false`n      run: src\scripts\Build-BrokerUpgradeTests.ps1"))
        } 'conditionally skipped broker installer build'
        $scenarioCommand = 'src\scripts\Test-BrokerUpgrade.ps1 -BuildDirectory out\BrokerUpgrade -Scenario ${{ matrix.scenario }}'
        $scenarioLine = '      run: ' + $scenarioCommand
        $scenarioName = '    - name: Run real standard-user broker upgrade'
        $scenarioPattern = '(?ms)^    - name: Run real standard-user broker upgrade\r?\n.*?(?=^    - |\z)'
        $withoutScenario = [regex]::Replace($reusableYaml, $scenarioPattern, '')
        if ($withoutScenario -eq $reusableYaml) { throw 'The scenario regression fixture did not match.' }
        Assert-ExpectedFailure { Assert-BrokerWorkflowContract $callerYaml $withoutScenario } 'removed scenario with collection intact'
        Assert-ExpectedFailure {
            Assert-BrokerWorkflowContract $callerYaml ($reusableYaml.Replace($scenarioLine, "$scenarioLine -CollectLogsOnly"))
        } 'collection-only scenario'
        Assert-ExpectedFailure {
            Assert-BrokerWorkflowContract $callerYaml ($reusableYaml.Replace($scenarioLine, "      # run: $scenarioCommand"))
        } 'commented scenario run'
        Assert-ExpectedFailure {
            Assert-BrokerWorkflowContract $callerYaml ($reusableYaml.Replace($scenarioName,
                "    - if: false # a real inline step gate`n      name: Run real standard-user broker upgrade"))
        } 'inline if before required scenario'
        Assert-ExpectedFailure {
            Assert-BrokerWorkflowContract $callerYaml ($reusableYaml.Replace($scenarioName,
                "    - continue-on-error: true`n      name: Run real standard-user broker upgrade"))
        } 'required scenario allows failure'
        Assert-ExpectedFailure {
            Assert-BrokerWorkflowContract ($callerYaml.Replace(', broker_upgrade_tests]', ']')) $reusableYaml
        } 'result drops broker dependency'
        Assert-ExpectedFailure {
            Assert-BrokerWorkflowContract $callerYaml ([regex]::Replace($reusableYaml,
                '(?ms)^    - name: Run safe broker script gate tests\r?\n.*?(?=^    - |\z)', ''))
        } 'required self-test removed'
        Assert-ExpectedFailure {
            Assert-BrokerWorkflowContract $callerYaml ($reusableYaml.Replace(
                '      run: src\scripts\Build-BrokerUpgradeTests.ps1', '      # run: src\scripts\Build-BrokerUpgradeTests.ps1'))
        } 'commented installer build'
        Assert-ExpectedFailure {
            Assert-BrokerWorkflowContract ($callerYaml.Replace('  broker_upgrade_tests:',
                "  broker_upgrade_tests:`n    if: false")) $reusableYaml
        } 'conditional broker caller job'
        Assert-ExpectedFailure {
            Assert-BrokerWorkflowContract $callerYaml ($reusableYaml.Replace('    if: inputs.broker_only',
                "    if: inputs.broker_only`n    continue-on-error: true"))
        } 'broker job allows failure'
        Assert-BrokerWorkflowContract $callerYaml ([regex]::Replace($reusableYaml,
            '(?m)^' + [regex]::Escape($scenarioLine) + '\r?$', "$scenarioLine # legitimate trailing comment"))

        $fixtureSid = 'S-1-5-21-1-2-3-1003'
        $protected = New-TestAcl $fixtureSid $true
        Assert-TestAcl $protected (New-TestAcl $fixtureSid $true)
        Assert-ProtectedParent (New-TestAcl $null $true)
        $weak = New-TestAcl $fixtureSid $true
        $weak.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            [Security.Principal.SecurityIdentifier]::new('S-1-5-11'), [Security.AccessControl.FileSystemRights]::Modify,
            [Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit',
            [Security.AccessControl.PropagationFlags]::None, [Security.AccessControl.AccessControlType]::Allow))
        Assert-ExpectedFailure { Assert-TestAcl $weak $protected } 'Authenticated Users inherited-write equivalent'
        Assert-ExpectedFailure { Assert-ProtectedParent $weak } 'writable Program Files parent'
        $weak = New-TestAcl $fixtureSid $true
        $weak.SetAccessRuleProtection($false, $false)
        Assert-ExpectedFailure { Assert-TestAcl $weak $protected } 'enabled inheritance on privileged code'
        $weak = New-TestAcl $fixtureSid $true
        $weak.SetOwner([Security.Principal.SecurityIdentifier]::new($fixtureSid))
        Assert-ExpectedFailure { Assert-TestAcl $weak $protected } 'fixture-owned privileged code'
        Assert-TestAcl (New-TestAcl $fixtureSid $false) (New-TestAcl $fixtureSid $false)
        Assert-ExpectedFailure {
            Assert-TestAcl (New-TestAcl $fixtureSid $false $true) (New-TestAcl $fixtureSid $false)
        } 'writable managed DLL'
        Assert-TestAcl (New-TestAcl $fixtureSid $true $true) (New-TestAcl $fixtureSid $true $true)
        $hashes = @{ 'BrokerUpgradeClient.exe' = 'exe'; 'BrokerUpgradeClient.dll' = 'dll'; 'runtime.dll' = 'runtime' }
        Assert-ClientHashManifest $hashes $hashes.Clone()
        $changed = $hashes.Clone()
        $changed['BrokerUpgradeClient.dll'] = 'replaced'
        Assert-ExpectedFailure { Assert-ClientHashManifest $hashes $changed } 'replaced elevated-helper managed assembly'
        $changed = $hashes.Clone()
        $changed['extra.dll'] = 'injected'
        Assert-ExpectedFailure { Assert-ClientHashManifest $hashes $changed } 'extra helper dependency'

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

        $instanceId = [guid]::NewGuid().ToString('B')
        $registered = [pscustomobject]@{
            Enabled = $true; Definition = [pscustomobject]@{ Settings = [pscustomobject]@{ AllowDemandStart = $true } }
            InstanceId = $instanceId; RunRequests = 0
        }
        $registered | Add-Member -MemberType ScriptMethod -Name Run -Value {
            param($Parameters)
            ++$this.RunRequests
            if ($this.InstanceId) { return [pscustomobject]@{ InstanceGuid = $this.InstanceId } }
            return $null
        }
        $acknowledgement = Start-TaskInstance $registered
        if ($acknowledgement.InstanceGuid -ne $instanceId -or $registered.RunRequests -ne 1) {
            throw 'The task start did not retain exactly one instance acknowledgement.'
        }
        $registered.InstanceId = $null
        Assert-ExpectedFailure { Start-TaskInstance $registered } 'missing task start acknowledgement'
        $registered.InstanceId = 'not-a-guid'
        Assert-ExpectedFailure { Start-TaskInstance $registered } 'malformed task start acknowledgement'
        $registered.InstanceId = [guid]::Empty.ToString('B')
        Assert-ExpectedFailure { Start-TaskInstance $registered } 'empty task start acknowledgement'
        $registered.Definition.Settings.AllowDemandStart = $false
        $requests = $registered.RunRequests
        Assert-ExpectedFailure { Start-TaskInstance $registered } 'on-demand start disabled'
        if ($registered.RunRequests -ne $requests) { throw 'A task without on-demand permission received a start request.' }
        $registered.Definition.Settings.AllowDemandStart = $true
        $registered.Enabled = $false
        Assert-ExpectedFailure { Start-TaskInstance $registered } 'task disabled before run'
        if ($registered.RunRequests -ne $requests) { throw 'A disabled task received a start request.' }
        $registered.Enabled = $true
        $registered | Add-Member -MemberType ScriptMethod -Name Run -Force -Value { throw 'Synthetic COM Run failure.' }
        $runError = $null
        $unexpectedInstance = $null
        try { $unexpectedInstance = Start-TaskInstance $registered } catch { $runError = $_.Exception.ToString() }
        if ($unexpectedInstance -or $runError -notlike '*Synthetic COM Run failure.*') {
            throw 'The original COM Run failure did not propagate.'
        }
        $neverRun = [pscustomobject]@{ LastRunTime = [datetime]'1999-11-30T00:00:00Z'; LastTaskResult = 267011 }
        Assert-TaskStartupProgress $false $neverRun 'Ready' ([TimeSpan]::FromSeconds(2))
        Assert-TaskStartupProgress $false $neverRun 'Running' ([TimeSpan]::FromSeconds(59))
        Assert-ExpectedFailure {
            Assert-TaskStartupProgress $false $neverRun 'Running' ([TimeSpan]::FromSeconds(60))
        } 'running without a marker at the exact startup boundary'
        Assert-ExpectedFailure {
            Assert-TaskStartupProgress $false $neverRun 'Disabled' ([TimeSpan]::Zero)
        } 'task disabled during startup'
        Assert-ExpectedFailure {
            Assert-TaskStartupProgress $false $neverRun 'Ready' ([TimeSpan]::FromMinutes(31))
        } 'actual never-run timeout snapshot'
        $logonFailure = [pscustomobject]@{ LastRunTime = $neverRun.LastRunTime; LastTaskResult = 2147943785 }
        Assert-ExpectedFailure {
            Assert-TaskStartupProgress $false $logonFailure 'Ready' ([TimeSpan]::Zero)
        } 'logon failure before LastRunTime changes'
        Assert-TaskStartupProgress $true $neverRun 'Ready' ([TimeSpan]::FromMinutes(31))

        $rightsFile = Join-Path $root 'batch-right.json'
        $rightsEvidence = @{
            Completed = $true; Error = $null; AccountSid = 'fixture-sid'; Operation = 'grant'
            Right = 'SeBatchLogonRight'; BeforeRights = @(); AfterRights = @('SeBatchLogonRight')
        }
        $rightsEvidence | ConvertTo-Json | Set-Content $rightsFile
        $null = Read-BatchRightEvidence $rightsFile 'fixture-sid' 'grant'
        Assert-ExpectedFailure { Read-BatchRightEvidence $rightsFile 'other-sid' 'grant' } 'foreign batch-right evidence'
        $rightsEvidence.AfterRights = @()
        $rightsEvidence | ConvertTo-Json | Set-Content $rightsFile
        Assert-ExpectedFailure { Read-BatchRightEvidence $rightsFile 'fixture-sid' 'grant' } 'unverified batch-right grant'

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
        Write-Host 'PASS: broker execution graph, protected ACLs/owners/inheritance, client hashes, task/nonce gates, SCM stop, warnings, archives, and artifacts.'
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
$scheduler = $null
$schedulerFolder = $null
$registeredTask = $null
$taskInstance = $null
$taskStartUtc = $null
$taskEvidenceEnabled = $false

try {
    $programFiles = [Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFiles).TrimEnd('\')
    $TestRoot = [IO.Path]::GetFullPath($TestRoot).TrimEnd('\')
    if ([IO.Path]::GetDirectoryName($TestRoot) -ne $programFiles -or
        ((Get-Item -LiteralPath $programFiles).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'The test root must be a direct child of the protected Program Files directory.'
    }
    Assert-ProtectedParent (Get-Acl -LiteralPath $programFiles)
    if ((Test-Path $TestRoot) -or (Test-Path $installRoot) -or (Test-Path $brokerRoot) -or
        (Get-Service 'GVFS.Service' -ErrorAction SilentlyContinue) -or
        (Get-LocalUser -Name $userName -ErrorAction SilentlyContinue) -or
        (Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue)) {
        throw 'The runner contains existing test or GVFS state. Refuse to change it.'
    }
    $ownsState = $true
    Copy-ProtectedTree $build $TestRoot
    $adminDirectoryAcl = New-TestAcl $null $true
    $null = [IO.FileSystemAclExtensions]::CreateDirectory($adminDirectoryAcl, $logs)
    $null = [IO.FileSystemAclExtensions]::CreateDirectory($adminDirectoryAcl, $exchange)
    Assert-TestAcl (Get-Acl -LiteralPath $TestRoot) $adminDirectoryAcl
    $client = Join-Path $TestRoot 'client\BrokerUpgradeClient.exe'
    $clientHashes = Get-ClientHashes (Split-Path $client)
    $clientHashes | ConvertTo-Json | Set-Content (Join-Path $logs 'client-hashes.json')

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

    Invoke-Checked (Join-Path $env:SystemRoot 'System32\wevtutil.exe') @(
        'sl', 'Microsoft-Windows-TaskScheduler/Operational', '/e:true') -TimeoutSeconds 30
    $taskEvidenceEnabled = $true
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
    $rootAcl = New-TestAcl $userSid $true
    Set-Acl -LiteralPath $TestRoot -AclObject $rootAcl
    Assert-TestAcl (Get-Acl -LiteralPath $TestRoot) $rootAcl
    Set-TestTreeAcl (Split-Path $client) $userSid
    foreach ($installer in @($oldInstaller, $newInstaller)) {
        $installerAcl = New-TestAcl $userSid $false
        Set-Acl -LiteralPath $installer -AclObject $installerAcl
        Assert-TestAcl (Get-Acl -LiteralPath $installer) $installerAcl
    }
    $exchangeAcl = New-TestAcl $userSid $true $true
    Set-Acl -LiteralPath $exchange -AclObject $exchangeAcl
    Assert-TestAcl (Get-Acl -LiteralPath $exchange) $exchangeAcl

    $createdRights = Join-Path $logs 'batch-right-created.json'
    Invoke-AdminBatchRight 'inspect' $createdRights
    $null = Read-BatchRightEvidence $createdRights $userSid 'inspect'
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
    Register-ScheduledTask -TaskName $taskName -TaskPath '\' -InputObject $definition -User $account -Password $password | Out-Null
    $password = $null
    [xml]$taskXml = Export-ScheduledTask -TaskName $taskName
    $taskXml.Save((Join-Path $logs 'task.xml'))
    Assert-TaskLogonDefinition $taskXml
    Assert-RegisteredPrincipal (Get-ScheduledTask -TaskName $taskName).Principal
    $grantEvidence = Join-Path $logs 'batch-right-grant.json'
    Invoke-AdminBatchRight 'grant' $grantEvidence
    $null = Read-BatchRightEvidence $grantEvidence $userSid 'grant'
    $taskStartUtc = [DateTime]::UtcNow
    $scheduler = New-Object -ComObject 'Schedule.Service'
    $scheduler.Connect()
    $schedulerFolder = $scheduler.GetFolder('\')
    $registeredTask = $schedulerFolder.GetTask($taskName)
    $startupTimer = [Diagnostics.Stopwatch]::StartNew()
    $taskInstance = Start-TaskInstance $registeredTask
    Save-TaskLaunchDiagnostics $registeredTask $taskInstance
    $deadline = $taskStartUtc.AddMinutes(31)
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
        Assert-TaskStartupProgress ([bool]$startedRecord) $taskInfo $task.State.ToString() $startupTimer.Elapsed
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
    $removeEvidence = Join-Path $logs 'batch-right-remove.json'
    Invoke-AdminBatchRight 'remove' $removeEvidence $grantEvidence
    $null = Read-BatchRightEvidence $removeEvidence $userSid 'remove'
    Remove-LocalUser -Name $userName
    Remove-Item $repo -Recurse -Force
    foreach ($process in $script:ownedProcesses) { Wait-ExactProcess $process -TimeoutSeconds 1 }
    Complete-NativeOutput -RequireComplete
    $testKey.DeleteValue('UpdateTestMode', $false)
    $scenarioSucceeded = $true
    Write-Host "PASS: The real standard user completed the $Scenario broker upgrade without elevation."
} catch {
    if ($ownsState -and $taskEvidenceEnabled) {
        Save-TaskLaunchDiagnostics $registeredTask $taskInstance -FileName 'task-launch-failure.json'
    }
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
    foreach ($object in @($taskInstance, $registeredTask, $schedulerFolder, $scheduler)) {
        if ($object -and [Runtime.InteropServices.Marshal]::IsComObject($object)) {
            try { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($object) }
            catch { Write-Warning "Task Scheduler interface cleanup failed: $($_.Exception)" -WarningAction Continue }
        }
    }
}
