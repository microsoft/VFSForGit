# Blocked processes: experimental prototype

The `gvfs.blocked-processes` configuration prevents selected executables from starting work that requires virtual filesystem callbacks.
The default list is empty.
An empty list preserves normal callback behavior.

A blocked process must not expand the projected namespace.
This includes directory placeholders, not only file placeholders or file contents.
A recursive metadata scan must not materialize the enlistment's directory tree.

The policy returns `E_ACCESSDENIED` (`0x80070005`).
It does not return an empty directory or pretend that a projected file does not exist.

## Configure the list

Use a build that includes this prototype.
An older build ignores the key.

From the repository's `src` directory, add executable names with `--add`:

```powershell
git config --global --add gvfs.blocked-processes windirstat.exe
git config --local --add gvfs.blocked-processes rg.exe
```

The effective list contains both names.
Local entries add to global entries instead of replacing them.
Repeated entries accumulate in Git configuration order, from lower to higher priority.
Includes retain their position within that order.
Semicolon-separated names in a single entry are also supported.

The mount's shared configuration provider refreshes the list every ten seconds.
No remount is necessary.
Accepted changes apply to future callbacks.
They do not cancel work that an allowed callback already started.

For a local file without later includes, disable the policy with an empty entry:

```powershell
git config --local --replace-all gvfs.blocked-processes ""
```

An empty entry clears all names from earlier entries, including inherited names.
Later entries add names to the cleared list.
Only entries after the last reset contribute names or need value validation.
An invalid inherited entry before that reset does not invalidate the policy.
For a local file without later includes, these commands replace the inherited list with `rg.exe`:

```powershell
git config --local --replace-all gvfs.blocked-processes ""
git config --local --add gvfs.blocked-processes rg.exe
```

To restore the inherited list, remove all local entries:

```powershell
git config --local --unset-all gvfs.blocked-processes
```

To inspect the entries and their sources, run:

```powershell
git config --show-origin --get-all gvfs.blocked-processes
```

This command shows the raw entries, including reset entries.
It does not calculate the final list.
Git edits existing keys in place.
A later include or higher-priority scope can add names after the reset.
To disable the effective policy, make sure that its last applicable entry is empty.
If necessary, edit the local configuration to put the reset after its final include:

```powershell
git config --local --edit
```

Internal callback restarts during folder dehydrate reuse the same provider and live monitor.

Names match without case sensitivity.
For example, `rg.exe` matches both `RG.EXE` and `C:\tools\rg.exe` in callback metadata.
It does not match `my-rg.exe`, `rg`, or `rg.exe.backup`.
Duplicate names do not change the policy.
The parser trims whitespace around names.
An entry with only whitespace or semicolon separators also clears earlier names.

Paths and wildcard patterns are invalid configuration.
An invalid value in the effective list causes a warning.
A key without a value is invalid unless a later reset discards it.
An explicit empty value is a reset.
If the initial list is invalid or unreadable, the mount starts with blocking disabled.
If a later refresh fails or contains an invalid list, the monitor retains the last accepted policy.
Other configuration types can accept valid updates from the same refresh.
Correct the configuration to apply a valid policy on a later refresh.

## Callback behavior

`BlockedProcessConfig` uses the shared `GitConfigOptionsProvider` and a typed `IOptionsMonitor`.
The shared snapshot preserves ordered multivalue entries for this policy.
Scalar consumers still use the last effective value.
The shared reader uses Git when environment overrides or include semantics differ from libgit2.
Each callback captures one accepted policy with an in-memory name set.
They do not start Git or query the process table.
`WindowsFileSystemVirtualizer` consults that policy at these entry points:

| Callback | Denial prevents |
| --- | --- |
| `StartDirectoryEnumerationCallback` | Projection enumeration, size lookup, and enumeration state allocation |
| `GetPlaceholderInfoCallback` | File and directory placeholder creation |
| `GetFileDataCallback` | Content lookup, download, and hydration |

The checks run before projection access or asynchronous work registration.
They also apply to the in-memory enumeration path and special files such as `.gitignore`.
Enumeration continuation and cleanup retain their normal behavior.

The mount log records the first denial for each executable name and callback type within each accepted policy.
Each event includes the process ID, path, operation, and configuration key.
This bound prevents recursive scans from producing one log entry per path.
Equivalent policy updates retain their diagnostic state.
Obsolete policies do not remain in the diagnostic cache.
The next heartbeat reports the denied callback count since the previous heartbeat.
The field is absent when that interval contains no denials.

## Observed experience

The experiments used a small test directory, not a complete repository scan.
The directory contained 18 projected files.
Ripgrep's default hidden-file filter selected 13 of them.

| Program and operation | Blocked result | Allowed result |
| --- | --- | --- |
| ripgrep 15.2.0 content search | Exit 2, `Access is denied. (os error 5)`, no new placeholders or hydrations | Exit 0, 13 new file placeholders and 13 hydrations |
| WinDirStat 2.9.3 `/SaveTo` report | Exit 0, no console error, CSV root row with zero files | Exit 0, 18 files, 407 logical bytes, zero physical bytes, no new placeholders or hydrations |
| `cmd.exe` with `dir /s /b` | Nonzero exit, no new placeholders | An allowed caller can still enumerate and read |
| `powershell.exe` with recursive `Get-ChildItem -ErrorAction Stop` | Nonzero exit, no new placeholders | An allowed caller can still enumerate and read |

The WinDirStat result is not an empty-directory response from GVFS.
WinDirStat receives an enumeration error but reports an empty result with a successful exit code.
This behavior can mislead users and report consumers.
The experiment covers report mode, not the interactive GUI, duplicate detection, or older WinDirStat versions.

The blocked direct-file ripgrep search also returned exit 2 for an absent file.
After an allowed search hydrated the file, the blocked direct-file search returned exit 0.

The allowed WinDirStat metadata scan did not trigger runaway hydration.
A blanket process block can therefore deny an operation that is safe in this test.
Other versions, scan modes, and nested trees need separate measurements.

### Whole-enlistment directory expansion

A blocked WinDirStat 2.9.3 report scan covered the entire disposable enlistment, not only a selected projected subdirectory.
It created zero directory placeholders and zero file placeholders.
The test repeated the scan after an allowed process created one directory placeholder.
The blocked scan left that directory's state unchanged and created no additional placeholders.

The automatic regression test also runs recursive CMD scans and direct probes for a projected child directory.
Those blocked operations create no placeholders.
An allowed caller can still create the requested directory placeholders afterward.

The tests compare directory paths and placeholder types, not only the total row count.
They read the placeholder database without enumerating the projection from an allowed observer.
Existing local entries can still appear in the scanner's report.
The policy does not remove existing placeholders.

### Antivirus experiment

The explicit antivirus fixture ran bounded Defender custom scans against fresh projected data on December 3, 2026.
It compared no block, a block for `MsSense.exe`, and a block for both `MsSense.exe` and `MsMpEng.exe`.
Each case used a fresh disposable enlistment.
The experiment did not change Defender configuration or exclusions.

`MsSense.exe` is the Defender for Endpoint sensor.
`MsMpEng.exe` is the Defender Antivirus engine.
The observed antivirus callbacks came from `MsMpEng.exe`.

| Blocked names | Direct-file scan result | Engine hydrations |
| --- | --- | --- |
| None | The placeholder became hydrated | 1 |
| `MsSense.exe` | The placeholder became hydrated | 1 |
| `MsSense.exe;MsMpEng.exe` | The placeholder remained unhydrated | 0 |

The directory-only scans did not create additional placeholders in this experiment.
The explicit scan of an existing unhydrated file triggered the engine hydration in the control cases.
With the engine blocked, the mount log recorded denied enumeration and hydration callbacks from its actual process.
Normal user reads still returned bytes with the correct Git blob hash in all three cases.

All six scan commands returned success and reported no threats.
The user observed a Defender notification that it skipped some files during the experiment.
The command result alone therefore does not describe the full user-visible experience.
The blocked direct-file scan left the denied file unhydrated.
An unchanged placeholder count alone cannot show this difference because hydration does not add a placeholder row.
The test also records the on-disk hydration state and the process-attributed heartbeat counters.

CAUTION: A successful scan command can omit denied content.
This policy can reduce security visibility.
Obtain security approval before use with antivirus processes.
This experiment does not establish equivalence to approved antivirus exclusions.

The test observed no callbacks from `MsSense.exe`.
It does not prove that the policy prevents sensor-triggered hydration.
The sensor has no equivalent custom-scan command in this experiment.
Deferred activity, other security components, and kernel-attributed requests need separate investigation.
The policy still permits requests without a process image name.

### Concurrent readers

The concurrency tests use two processes and a private object cache for each disposable enlistment.
Each attempt starts with a verified unhydrated placeholder.
The tests compare the allowed reader's bytes with the Git blob and require completion within a timeout.

An exclusive oplock on the cached blob holds an allowed hydration before GVFS can read its content.
The oplock break signal proves that a reader reached the blob barrier.
The test then starts a blocked read against the same placeholder.
Five attempts also start with an explicit denied read before the allowed hydration.

All 10 held-hydration attempts completed successfully for the allowed reader.
The blocked readers waited until the allowed hydration completed.
Then they received the same correct bytes.
This result shows that ProjFS can share an allowed hydration with a blocked reader without another denial callback.

Another 20 attempts start both readers from readiness gates on fresh placeholders.
The tests alternate the gate-release order.
The operating system still determines the callback order.
All 20 allowed reads succeeded with correct bytes.
All 20 blocked reads returned access denied in this run.

These results came from Windows build 26731 on December 3, 2026.
They verify the tested overlap and race cases, not every possible kernel interleaving.
No production delay hook is necessary.

## Limits

This policy is a resource control, not a security boundary.
Blocked callbacks can deny cold absent-name probes.
The policy does not query the projection to distinguish them from projected paths.
An existing ProjFS negative-cache entry can answer an absent-name probe without another callback.
ProjFS does not call GVFS for every access to local data.
A blocked process can read a file that another process already hydrated.
It can also share an in-progress hydration that an allowed process started.
It can also access ordinary local files.
Existing on-disk entries and already populated directories can bypass some callbacks.

The policy permits requests without a process image name.
Process names are not authenticated identities.
A renamed executable or a helper process can bypass a name-based rule.
The policy does not inspect raw-volume access or requests that bypass these callbacks.

ProjFS supplies an executable name, not a shell command.
A rule for `cmd.exe` cannot distinguish `dir /s` from other CMD operations.
A PowerShell rule also affects other commands in that host.
Neither rule prevents an unlisted child executable from accessing the repository.
A rule for Git or GVFS executables can disrupt repository operations.

## Experience improvements to explore

| Approach | Benefit | Constraint |
| --- | --- | --- |
| Separate enumeration, placeholder, and hydration permissions | Metadata tools can work without content downloads | Deep traversal can still need directory placeholders and size lookups |
| A visible notification with a bounded rate | Explains the policy even when an application hides filesystem errors | A filesystem error cannot carry a custom application message |
| Explicit, scope-limited opt-in | Permits an intentional search without unrestricted repository access | Needs limits for files, bytes, time, and concurrent requests |
| A labelled local-only scan | Supports inspection of data already on disk | Must exclude unhydrated placeholders and state that results are incomplete |
| Index-based path discovery | Lists tracked paths without recursive filesystem traversal | Content search still requires explicit, bounded data access |
| Shell integration for recursive commands | Can warn or enforce scope before a built-in command starts | Requires shell cooperation rather than callback command detection |
| Tool-specific integration | Lets scanners report denied scopes and distinguish logical size from local size | Requires cooperation from the tool |

A successful response with no projected entries is another possible experiment.
It risks silent incomplete results and still permits entries that ProjFS merges from disk.
A file-not-found response also needs separate analysis of ProjFS negative-cache behavior.
The current prototype uses an explicit error and verifies that allowed callers can access the same paths after denial.

## Reproduce the tests

Build the unit tests and the non-AOT functional-test payload with the commands in [AGENTS.md](../AGENTS.md).

Run these unit-test fixtures:

```powershell
out\GVFS.UnitTests\bin\Debug\net10.0-windows10.0.17763.0\win-x64\GVFS.UnitTests.exe --test=GVFS.UnitTests.Windows.Virtualization.WindowsFileSystemVirtualizerTests,GVFS.UnitTests.Virtualization.FileSystemCallbacksTests
```

Run the filesystem tests:

```powershell
src\scripts\RunFunctionalTests-Dev.ps1 -Configuration Debug -Arch x64 --ci --test=GVFS.FunctionalTests.Tests.EnlistmentPerTestCase.BlockedProcessTests
```

Run the native configuration tests:

```powershell
src\scripts\RunFunctionalTests-Dev.ps1 -Configuration Debug -Arch x64 --test=GVFS.FunctionalTests.Tests.LocalComponents.LibGit2ConfigTests
```

These tests use isolated system and global configuration backends.
They verify entry order, includes, reset entries, missing keys, and non-ASCII values without changes to user configuration.

Run the concurrent-reader tests:

```powershell
src\scripts\RunFunctionalTests-Dev.ps1 -Configuration Debug -Arch x64 --test=GVFS.FunctionalTests.Tests.EnlistmentPerTestCase.ConcurrentBlockedProcessTests
```

These tests require local filesystem support for exclusive file oplocks.
The unit-test fixture also holds an allowed request at a write-buffer barrier while it rejects blocked callbacks.

To verify blocked WinDirStat scans across the entire enlistment, select its portable executable:

```powershell
$env:GVFS_TEST_SCANNER_EXE = "C:\tools\WinDirStat.exe"
src\scripts\RunFunctionalTests-Dev.ps1 -Configuration Debug -Arch x64 --test=GVFS.FunctionalTests.Tests.EnlistmentPerTestCase.BlockedProcessTests.BlockedWinDirStatDoesNotCreateFolderPlaceholdersAcrossEnlistment
```

To repeat the bounded antivirus experiment, select the supported Defender command-line scanner:

```powershell
$env:GVFS_TEST_DEFENDER_EXE = "C:\Program Files\Windows Defender\MpCmdRun.exe"
src\scripts\RunFunctionalTests-Dev.ps1 -Configuration Debug -Arch x64 --test=GVFS.FunctionalTests.Tests.EnlistmentPerTestCase.AntivirusProcessTests.RecordDefenderHydrationWithBlockedProcesses
```

The antivirus fixture is explicit and does not run with the normal test suite.
The manual scanner experiments also use `SkipInCI`, because CI slice files select tests by name.
Its successful completion verifies scan command execution and normal user reads, not security coverage.
To assess hydration prevention, compare the actual engine callbacks and the direct file's before-and-after state.
The control case must show engine-triggered hydration.

The scanner experiment is explicit and does not run with the fixture by default.
To run it, select a portable scanner:

```powershell
$env:GVFS_TEST_SCANNER_EXE = "C:\tools\rg.exe"
src\scripts\RunFunctionalTests-Dev.ps1 -Configuration Debug -Arch x64 --test=GVFS.FunctionalTests.Tests.EnlistmentPerTestCase.BlockedProcessTests.RecordScannerExperience
```

Use the same command with a path to `WinDirStat.exe` for its report experiment.
The test runs each scanner first with the policy enabled, then with an empty list.
It records exit codes, output, reports, placeholder deltas, and mount heartbeat counters.
The ripgrep experiment also compares direct access to an absent file and a hydrated file.
Each test uses a disposable enlistment and removes it after unmount.
