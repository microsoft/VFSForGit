[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$BuildDirectory,
    [Parameter(Mandatory)]
    [ValidateSet('unmounted', 'mounted')]
    [string]$Scenario,
    [string]$TestRoot = 'C:\BrokerUpgradeTest'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or
    [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64') {
    throw 'This destructive test requires a disposable GitHub-hosted x64 Windows runner.'
}
$administrator = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $administrator.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'The setup process requires an administrator token.'
}

$build = [IO.Path]::GetFullPath($BuildDirectory)
$manifest = Get-Content (Join-Path $build 'versions.json') -Raw | ConvertFrom-Json
if ($manifest.Configuration -ne 'Debug' -or $manifest.Architecture -ne 'x64' -or
    [version]$manifest.OldVersion -le [version]$manifest.SecurityFloor -or
    [version]$manifest.NewVersion -le [version]$manifest.OldVersion) {
    throw 'The broker test requires two distinct Debug versions greater than the compiled security floor.'
}
$oldVersion = $manifest.OldVersion
$newVersion = $manifest.NewVersion
$installRoot = 'C:\Program Files\VFS for Git'
$brokerRoot = 'C:\Program Files\GVFS\ProgramData\UpdateBroker'
$gvfs = Join-Path $installRoot 'Current\GVFS.exe'
$git = 'C:\Program Files\Git\cmd\git.exe'
$repo = Join-Path $TestRoot 'repo'
$logs = Join-Path $TestRoot 'logs'
$exchange = Join-Path $TestRoot 'exchange'
$userName = 'GvfsBrokerCi'
$taskName = 'GVFS-BrokerUpgrade-CI'
$userCreated = $false
$taskCreated = $false
$registry = $null
$testKey = $null
$mountProcess = $null
$ownsState = $false
$optInSet = $false

function Invoke-Checked([string]$File, [string[]]$Arguments) {
    & $File @Arguments 2>&1 | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "'$File' failed with exit code $LASTEXITCODE." }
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
    $process = Get-Process -Id $service.ProcessId
    if ($process.Path -ne $expectedService -or $process.MainModule.FileVersionInfo.FileVersionRaw -ne [version]$Version) {
        throw "The service process does not run version $Version from '$expectedService'."
    }
    Write-Host "SCM and process $($process.Id) use $expectedService."
}

function Get-MountProcess([string]$Version) {
    $processes = @(Get-CimInstance Win32_Process -Filter "Name='GVFS.Mount.exe'" |
        Where-Object { $_.CommandLine -like "*$repo*" })
    if ($processes.Count -ne 1) { throw "Expected one mount process for '$repo', found $($processes.Count)." }
    $process = Get-Process -Id $processes[0].ProcessId
    $expected = Join-Path $installRoot "Versions\$Version\GVFS.Mount.exe"
    if ($process.Path -ne $expected -or $process.MainModule.FileVersionInfo.FileVersionRaw -ne [version]$Version) {
        throw "The mount process does not use '$expected'."
    }
    return $process
}

function Assert-GitStatus {
    Invoke-Checked $git @('-C', (Join-Path $repo 'src'), 'status', '--porcelain')
}

function Get-TestUpgradeProcesses {
    Get-CimInstance Win32_Process |
        Where-Object {
            ($_.Name -eq 'GVFS.Service.exe' -and $_.ExecutablePath -like "$installRoot\Versions\*") -or
            ($_.ExecutablePath -like "$brokerRoot\*") -or
            ($_.ExecutablePath -like "$TestRoot\SetupGVFS*")
        }
}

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
    $installerProcess = Start-Process $oldInstaller -ArgumentList @(
        '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/LOG=$installLog") -PassThru
    if (-not $installerProcess.WaitForExit(300000)) {
        & taskkill.exe /PID $installerProcess.Id /T /F 2>&1 | Out-Host
        throw 'The older installer did not finish within five minutes.'
    }
    if ($installerProcess.ExitCode -ne 0) { throw "The older installer exited with code $($installerProcess.ExitCode)." }
    Assert-ActiveInstallation $oldVersion

    if ($Scenario -eq 'mounted') {
        Invoke-Checked $gvfs @('clone', 'https://dev.azure.com/gvfs/ci/_git/ForTests', $repo)
        $mountProcess = Get-MountProcess $oldVersion
        $mountStart = $mountProcess.StartTime
        Assert-GitStatus
    }

    $password = 'Gvfs!9aA-' + [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(24))
    Write-Host "::add-mask::$password"
    $securePassword = ConvertTo-SecureString $password -AsPlainText -Force
    $user = New-LocalUser -Name $userName -Password $securePassword -AccountNeverExpires -PasswordNeverExpires
    $userCreated = $true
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
    $clientLog = Join-Path $exchange 'client.jsonl'
    $arguments = @(
        '--user-sid', $userSid, '--old-version', $oldVersion, '--new-version', $newVersion,
        '--old-installer', $oldInstaller, '--new-installer', $newInstaller,
        '--wrong-product', $client, '--result', $resultFile, '--log', $clientLog
    )
    $argumentLine = ($arguments | ForEach-Object { '"' + $_ + '"' }) -join ' '
    $action = New-ScheduledTaskAction -Execute $client -Argument $argumentLine -WorkingDirectory (Split-Path $client)
    $principal = New-ScheduledTaskPrincipal -UserId $account -LogonType Password -RunLevel Limited
    $settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit (New-TimeSpan -Minutes 30) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
    $definition = New-ScheduledTask -Action $action -Principal $principal -Settings $settings
    Register-ScheduledTask -TaskName $taskName -InputObject $definition -User $account -Password $password | Out-Null
    $taskCreated = $true
    $password = $null
    [xml]$taskXml = Export-ScheduledTask -TaskName $taskName
    if ($taskXml.Task.Principals.Principal.LogonType -ne 'Password' -or
        $taskXml.Task.Principals.Principal.RunLevel -ne 'LeastPrivilege') {
        throw 'The task does not use a real password logon with a limited token.'
    }
    $taskXml.Save((Join-Path $logs 'task.xml'))
    Start-ScheduledTask -TaskName $taskName
    $deadline = [DateTime]::UtcNow.AddMinutes(31)
    do {
        Start-Sleep -Seconds 2
        $task = Get-ScheduledTask -TaskName $taskName
        $taskInfo = Get-ScheduledTaskInfo -TaskName $taskName
        if ($taskInfo.LastRunTime.Year -gt 2000 -and $task.State -ne 'Running' -and $task.State -ne 'Queued') { break }
    } while ([DateTime]::UtcNow -lt $deadline)
    $taskInfo | Format-List | Out-String | Set-Content (Join-Path $logs 'task-result.txt')
    if ($task.State -eq 'Running' -or $task.State -eq 'Queued' -or $taskInfo.LastRunTime.Year -le 2000) {
        throw 'The standard-user task did not finish within 31 minutes.'
    }
    if ($taskInfo.LastTaskResult -ne 0 -or -not (Test-Path $resultFile)) {
        throw "The standard-user task failed: $($taskInfo.LastTaskResult). Read the client and service logs."
    }
    $result = Get-Content $resultFile -Raw | ConvertFrom-Json
    if (-not $result.Success -or $result.UserSid -ne $userSid -or
        $result.FinalStatus.AttemptState -ne 'Succeeded' -or
        $result.FinalStatus.ExpectedVersion -ne $newVersion -or
        $result.FinalStatus.InstallerExitCode -ne 0 -or -not $result.FinalStatus.CleanupComplete) {
        throw "The broker did not complete successfully: $($result | ConvertTo-Json -Depth 10)."
    }
    Assert-ActiveInstallation $newVersion
    if ($Scenario -eq 'mounted') {
        $survivingMount = Get-MountProcess $oldVersion
        if ($survivingMount.Id -ne $mountProcess.Id -or $survivingMount.StartTime -ne $mountStart) {
            throw 'The upgrade replaced the old mount process.'
        }
        Assert-GitStatus
        Invoke-Checked $gvfs @('unmount', $repo)
        Invoke-Checked $gvfs @('mount', $repo)
        $newMount = Get-MountProcess $newVersion
        if ($newMount.Id -eq $mountProcess.Id -and $newMount.StartTime -eq $mountStart) {
            throw 'The remount retained the old process.'
        }
        Assert-GitStatus
    } else {
        Invoke-Checked $gvfs @('clone', 'https://dev.azure.com/gvfs/ci/_git/ForTests', $repo)
        $null = Get-MountProcess $newVersion
        Assert-GitStatus
    }
    Write-Host "PASS: The real standard user completed the $Scenario broker upgrade without elevation."
} catch {
    Write-Host "::error::$($_.Exception)"
    if ($ownsState -and (Test-Path $logs)) { $_ | Out-String | Set-Content (Join-Path $logs 'failure.txt') }
    if ($ownsState -and (Test-Path (Join-Path $exchange 'client.jsonl'))) {
        Get-Content (Join-Path $exchange 'client.jsonl') -Tail 30 | Out-Host
    }
    throw
} finally {
    # Keep the opt-in until the task, installer, helper, and service finish.
    if ($taskCreated) {
        Stop-ScheduledTask -TaskName $taskName -ErrorAction Continue
        Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction Continue
    }
    if ($ownsState -and (Test-Path $repo)) {
        $mountLogs = Join-Path $repo '.gvfs\logs'
        if (Test-Path $mountLogs) { Copy-Item $mountLogs (Join-Path $logs 'mount') -Recurse -Force -ErrorAction Continue }
        if (Test-Path $gvfs) { & $gvfs unmount $repo 2>&1 | Out-Host }
        Remove-Item $repo -Recurse -Force -ErrorAction Continue
    }
    if ($userCreated) { Remove-LocalUser -Name $userName -ErrorAction Continue }
    if ($optInSet) {
        $service = Get-Service 'GVFS.Service' -ErrorAction SilentlyContinue
        if ($service) { Stop-Service 'GVFS.Service' -Force -NoWait -ErrorAction Continue }
        # A failed task can leave a privileged helper or installer behind.
        $deadline = [DateTime]::UtcNow.AddMinutes(2)
        do {
            $remaining = @(Get-TestUpgradeProcesses)
            if ($remaining.Count -eq 0) { break }
            Start-Sleep -Seconds 2
        } while ([DateTime]::UtcNow -lt $deadline)
        foreach ($process in $remaining) {
            # Include Inno Setup's extracted child processes in failure cleanup.
            & taskkill.exe /PID $process.ProcessId /T /F 2>&1 | Out-Host
        }
        $service = Get-Service 'GVFS.Service' -ErrorAction SilentlyContinue
        if ($service) { Stop-Service 'GVFS.Service' -Force -NoWait -ErrorAction Continue }
        $deadline = [DateTime]::UtcNow.AddSeconds(10)
        do {
            $remaining = @(Get-TestUpgradeProcesses)
            if ($remaining.Count -eq 0) { break }
            Start-Sleep -Seconds 1
        } while ([DateTime]::UtcNow -lt $deadline)
        if ($remaining.Count -ne 0) {
            throw 'Cannot remove UpdateTestMode while an owned installer, helper, or service process still runs.'
        }
        $testKey.DeleteValue('UpdateTestMode', $false)
    }
    if ($ownsState -and (Test-Path $logs)) {
        $serviceLogs = 'C:\ProgramData\GVFS\GVFS.Service\Logs'
        if (Test-Path $serviceLogs) { Copy-Item $serviceLogs (Join-Path $logs 'service') -Recurse -Force -ErrorAction Continue }
        if (Test-Path $brokerRoot) {
            Get-ChildItem $brokerRoot -Recurse -File -Include '*.log', '*.json' -ErrorAction Continue |
                ForEach-Object {
                    $relative = [IO.Path]::GetRelativePath($brokerRoot, $_.FullName)
                    $destination = Join-Path $logs "updates\$relative"
                    New-Item -ItemType Directory -Force -Path (Split-Path $destination) -ErrorAction Continue | Out-Null
                    Copy-Item $_.FullName $destination -Force -ErrorAction Continue
                }
        }
    }
    if ($testKey) { $testKey.Dispose() }
    if ($registry) { $registry.Dispose() }
    if (($taskCreated -and (Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue)) -or
        ($userCreated -and (Get-LocalUser -Name $userName -ErrorAction SilentlyContinue)) -or
        ($ownsState -and (Test-Path $repo))) {
        throw 'CI cleanup did not remove the test task, user, or repository.'
    }
}
