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
The Debug build job runs three fully qualified fixtures before machine opt-in.
NUnit XML must prove that each fixture executed and passed.
Every child test must pass without skips or ignored results.
The signature fixture must include `ExplicitMachineOptInAcceptsUnsignedFileWithWarning`.

The administrator creates a local account with a random password.
The account belongs to Users, not Administrators.
Task Scheduler stores the password and creates a real local password logon.
The task uses `Password` logon and `Limited` run level.
Task XML can omit the default `LeastPrivilege` element.
The registered CIM principal must still report `RunLevel=0` and `LogonType=1`.
It does not use an administrator account with a filtered token.
The script masks the password and keeps it out of task arguments, files, and logs.
The client atomically publishes a nonce-bound start marker and result.
The administrator checks the exact process generation and fresh task completion metadata.

The test-only client checks its expected account SID before and after each request.
It requires the Batch SID and rejects the Network SID.
It rejects every token that contains the Administrators SID, including deny-only membership.
It also requires no elevation, no split token, and an integrity level no greater than Medium.
It requires separate denials for value changes, subkey creation, ACL changes, ownership changes, and key deletion.
It does not change the key.

The client sends `StageUpdateRequest`, `RunUpdateRequest`, and `GetUpdateStatusRequest` through the service pipe.
It uses the same UTF-8, pipe-separated, ETX-terminated protocol as the functional tests.
It sends no bypass flag.
The client requires `Succeeded`, installer exit code zero, and complete cleanup.
It rejects a different product, the installed version, and the retained older version.
Pipe requests and status polls have explicit time limits.
Status failures include the response in the client log.
If the run response is lost, the client queries the known attempt without another run request.
The client does not retry `RunUpdateRequest`.

The administrator checks `Current`, the SCM image path, and the actual service process path and version.
The mounted scenario also requires the old mount PID and start time to survive.
`git status` must succeed before and after the upgrade.
A remount must use the new executable.
The unmounted scenario creates a new mount from the new version.
The administrator requires persisted warnings for the positive installer in both the old service log and the helper log.
It also requires warnings for all eight executable paths from the new version in the new service log.
Warnings from negative requests cannot satisfy these assertions.

Native commands use explicit deadlines and retained process handles.
Native output stays in per-command diagnostic files.
Diagnostic JSON records each command, process generation, deadline, and exit result.
Success and failure both receive one shared two-second output-drain budget.
Incomplete output capture creates an explicit diagnostic record.
Failure cleanup preserves the original scenario error.
The remount waits for the exact old mount process to exit.
No cleanup command kills a PID from a process snapshot.
Successful cleanup requires terminal `Succeeded`, `CleanupComplete=true`, installer exit zero, and proof that the helper exited.
It also requires service and mount shutdown before removal of the task, account, repository, and opt-in.
The script captures the current SCM generation immediately before stop.
That exact process must exit, and SCM must report `Stopped`.
The terminal archive can follow the active status record.
The script waits at most 30 seconds for its publication.
Only absence and transient sharing violations receive retries.
On any unsuccessful, incomplete, or uncertain run, the script retains the opt-in and remaining state until disposable VM teardown.
The workflow retains task, token, IPC, installer, service, and broker logs.
An independent collection step copies only diagnostic files into one workspace tree, even after a test failure.
Log artifacts exclude installers and staged package executables.

## Job budget

The broker job limit is 90 minutes.
The scenario allowances are 61m40s for mounted and 55m56s for unmounted.
Archive publication, fresh SCM checks, and output drain add at most 1m32s.
The measured pair of Debug builds takes 19 minutes.

| Scenario | Scenario and new checks | Builds | Combined allowance | Remaining job time |
|---|---:|---:|---:|---:|
| Mounted | 63m12s | 19m | 82m12s | 7m48s |
| Unmounted | 57m28s | 19m | 76m28s | 13m32s |

The remaining time covers setup and artifact collection.
Build duration is measured, not a hard bound.
The job limit remains the hard ceiling.
The broker job adds no build or functional-test dependency.

## Safe local checks

Do not run installer scenarios on a shared host.
The scripts reject non-hosted runners before machine changes.

Run these commands from the source directory:

```powershell
.\scripts\Test-BrokerUpgrade.ps1 -SelfTest
.\scripts\Build-BrokerUpgradeTests.ps1 -PlanOnly
dotnet build .\scripts\BrokerUpgradeClient\BrokerUpgradeClient.csproj -c Debug /p:VfsArch=x64
..\out\BrokerUpgradeClient\bin\Debug\net10.0-windows10.0.17763.0\win-x64\BrokerUpgradeClient.exe --self-test
```

The client self-test reads the current token and uses private pipes.
It checks UTF-8 framing, incorrect headers, deterministic EOF, malformed JSON, and a silent-server timeout.
It also checks lost run acknowledgements, explicit failures, status identity, cleanup finality, and status deadlines.
It does not contact the GVFS service.
The script self-test uses representative XML, CIM-shaped data, NUnit results, warning logs, and nonce records.
It also checks terminal archive publication and the artifact file boundary.
It runs before hosted-runner and administrator checks, without local machine changes.
The broker build job runs these gates before the installer builds.

## Separate cloud test machine

Use only a dedicated disposable cloud VM for manual installer scenarios.
CAUTION: With test mode enabled, a Debug service accepts unsigned installers from ANY local standard user.
Do not enable test mode on a shared machine.
Run the enable command in an elevated PowerShell process before the older Debug installer starts:

```powershell
reg.exe add HKLM\SOFTWARE\GVFS /v UpdateTestMode /t REG_DWORD /d 1 /f /reg:64
if ($LASTEXITCODE -ne 0) { throw 'Cannot enable UpdateTestMode.' }
```

Keep the opt-in until `GetUpdateStatus` returns a terminal state with `CleanupComplete=true`.
For success, require `Succeeded` and installer exit code zero.
Installer or helper exit does not prove that the new service completed verification.
Then prove that the helper exited.
Unmount the repositories.
Stop the Debug service.
Run the removal command in an elevated PowerShell process:

```powershell
Stop-Service GVFS.Service
reg.exe delete HKLM\SOFTWARE\GVFS /v UpdateTestMode /f /reg:64
if ($LASTEXITCODE -ne 0) { throw 'Cannot remove UpdateTestMode.' }
```

If finality or process shutdown cannot be proved, recover the attempt or destroy the VM.
Do not reuse a persistent cloud machine with an enabled opt-in or an installed Debug service.
Before reuse, uninstall Debug or replace the service with a signed Release build.

Only DWORD `1` enables the Debug bypass.
Other value types do not enable it.
Release builds exclude the opt-in reader and bypass.
These commands do not make unsigned Release packages acceptable.
