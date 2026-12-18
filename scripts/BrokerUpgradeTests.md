# Broker upgrade CI

The `Broker Upgrade Tests` caller depends only on validation.
It does not use installers or test artifacts from the Release build.
The existing Release upgrade scenarios remain separate.
The release pipeline still builds Release only.

Each broker scenario uses its own disposable `windows-2025` VM.
`Build-BrokerUpgradeTests.ps1` builds two unsigned Debug installers from the same source.
It selects consecutive versions greater than the default version and the compiled security floor.
It checks the installer and all eight executable version resources after each build.
The client uses a separate product identity for the negative package scenario.
The client has no product-project or vcpkg dependency.

## Real standard-user logon

The administrator sets Registry64 `HKLM\SOFTWARE\GVFS\UpdateTestMode` to DWORD `1` before the older service starts.
This machine opt-in stays present through the installer, helper, and new service lifetime.
The Debug bypass affects signature checks only.
Product identity, versions, security floors, ACLs, receipts, and activation checks remain active.
The existing full Release unit runner includes `GVFS.UnitTests.Service.UpdateSignatureVerifierTests`.

The administrator creates a local account with a random password.
The account belongs to Users, not Administrators.
Task Scheduler stores the password and creates a real local password logon.
The task uses `Password` logon and `Limited` run level.
It does not use an administrator account with a filtered token.
The script masks the password and keeps it out of task arguments, files, and logs.

The test-only client checks its expected account SID before and after each request.
It requires the Batch SID and rejects the Network SID.
It rejects every token that contains the Administrators SID, including deny-only membership.
It also requires no elevation, no split token, and an integrity level no greater than Medium.
It requires separate write-access denials for value changes and subkey creation in the Registry64 opt-in key.
It does not change the key.

The client sends `StageUpdateRequest`, `RunUpdateRequest`, and `GetUpdateStatusRequest` through the service pipe.
It uses the same UTF-8, pipe-separated, ETX-terminated protocol as the functional tests.
It sends no bypass flag.
The client requires `Succeeded`, installer exit code zero, and complete cleanup.
It rejects a different product, the installed version, and the retained older version.
Pipe requests and status polls have explicit time limits.
Status failures include the response in the client log.

The administrator checks `Current`, the SCM image path, and the actual service process path and version.
The mounted scenario also requires the old mount PID and start time to survive.
`git status` must succeed before and after the upgrade.
A remount must use the new executable.
The unmounted scenario creates a new mount from the new version.
Cleanup removes the task, account, repository, and machine opt-in on the disposable CI VM.
If an owned privileged process remains active, cleanup fails and retains the opt-in until VM teardown.
The workflow retains task, token, IPC, installer, service, and broker logs.

## Safe local checks

Do not run installer scenarios on a shared host.
The scripts reject non-hosted runners before machine changes.

Run these commands from the source directory:

```powershell
.\scripts\Build-BrokerUpgradeTests.ps1 -PlanOnly
dotnet build .\scripts\BrokerUpgradeClient\BrokerUpgradeClient.csproj -c Debug /p:VfsArch=x64
..\out\BrokerUpgradeClient\bin\Debug\net10.0-windows10.0.17763.0\win-x64\BrokerUpgradeClient.exe --self-test
```

The client self-test reads the current token and uses private pipes.
It checks UTF-8 framing, incorrect headers, incomplete responses, and a silent-server timeout.
It does not contact the GVFS service.

## Separate cloud test machine

Use only a dedicated disposable cloud VM for manual installer scenarios.
Run the enable command in an elevated PowerShell process before the older Debug installer starts:

```powershell
reg.exe add HKLM\SOFTWARE\GVFS /v UpdateTestMode /t REG_DWORD /d 1 /f /reg:64
if ($LASTEXITCODE -ne 0) { throw 'Cannot enable UpdateTestMode.' }
```

Keep the value until the installer and helper exit.
Stop the Debug service before cleanup.
Run the removal command in an elevated PowerShell process:

```powershell
Stop-Service GVFS.Service
reg.exe delete HKLM\SOFTWARE\GVFS /v UpdateTestMode /f /reg:64
if ($LASTEXITCODE -ne 0) { throw 'Cannot remove UpdateTestMode.' }
```

Only DWORD `1` enables the Debug bypass.
Other value types do not enable it.
Release builds exclude the opt-in reader and bypass.
These commands do not make unsigned Release packages acceptable.
