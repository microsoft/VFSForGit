Troubleshooting
===============

Experimental blocked process policy
-----------------------------------

The `gvfs.blocked-processes` configuration can deny enumeration, placeholder creation, and hydration for selected executable names.
The default list is empty.
If a configured scanner reports access denied or an incomplete result, inspect the mount log for `BlockedProcess` events.
See [Blocked processes](blocked-processes.md) for configuration, observed scanner behavior, and limitations.

Hydration status
----------------

[Hydration status diagnostics](hydration-status-diagnostics.md) describes the structured results from `gvfs health --status` and the mount cache.

Deleting a VFS for Git repo
---------------------------

You must follow these steps to delete a VFS for Git repository.

If you have attempted deletion before un-mounting jump to 
[Recovering from an attempt to delete without un-mounting](#Recovering-from-an-attempt-to-delete-without-un-mounting).


1. Un-mount the repo.

    Since a VFS for Git clone has a running `GVFS.Mount` process to track the
    Git index and watch updates from the ProjFS filesystem driver, you must
    first run `gvfs unmount` before deleting your repository. This will also
    remove the repository from the auto-mount feature of `GVFS.Service`.

    Make sure the current working directory of your shell is not in the VFS for Git 
    repo and that no other processes are using files in it. For example:

    ```
    C:\Users\you\big_repo\src\> cd ..\..
    C:\Users\you\> gvfs unmount big_repo
    ```

1. Clean up the remaining folder. (Do not try to delete the repo before it is un mounted.)

    Once un-mounted you can fully clean up the old repo by deleteing it. 
    Following the example from above:

    ```
    C:\Users\you\> rmdir /S /Q big_repo
    ```

### Recovering from an attempt to delete without un-mounting

  If you have attempted to delete the repo or its `.gvfs` folder, then you will
  likely see alerts saying "Failed to auto-mount at path `X`".
  
  1. Manually remove this repo from the auto-mount feature, remove the appropriate line
  from the `C:\ProgramData\GVFS\GVFS.Service\repo-registry` file.

  1. Ensure there is no currently running mount process for the repo.
      1. Open Task Manager.
      1. Go the `Details` tab.
      1. Right click in the header row (on `Name` for instance) to choose `Select Columns`.
      1. Check the `Command line` column which will show the full command line for each process.
      1. Look for a `GVFS.Mount.exe` process that has your repo in question in the command line arguments.
      1. If you find said process, right click and choose `End Task` to end it.

  1. Proceed with removing the directory as described above to clean up the folder 
     with `rmdir /S /Q REPO`.

Upgrade
-------

The `GVFS.Service` process checks for new versions of VFS for Git daily and
will prompt you for upgrade using a notification. To check manually, run
`gvfs upgrade` to see if an upgrade is available. Run `gvfs upgrade --confirm`
to actually perform the upgrade, if you wish.

### Upgrade fails with

**Symptom:** `gvfs upgrade` fails with the following error:

> ERROR: Could not launch upgrade tool. File copy error - The specified path, file name, or both are too long"

**Fix:** There is a known issue with VFS for Git v1.0.20112.1 where the
`gvfs upgrade` command fails with a long-path error. The root cause is a
[recursive directory copy](https://github.com/microsoft/VFSForGit/pull/1672)
that loops the contents of that directory into the copy and it never ends.
The only fix is to [manually upgrade to version v1.0.20154.3](https://github.com/microsoft/VFSForGit/releases/tag/v1.0.20154.3).

Common Issues
-------------

We are constantly improving VFS for Git to prevent known issues from
reoccurring. Please make sure you are on the latest version using `gvfs upgrade`
before raising an issue. Please also keep your version of Windows updated
as that is the only way to get updates to the ProjFS filesystem driver.

### Slow or stalled cache downloads

If no data arrives for 60 seconds, VFS for Git stops the pending response-body read.
The existing retry policy controls further attempts.
The deadline applies to each pending read, not to the total download.
A large download can continue for hours while bytes arrive.
Time spent on disk writes or pack processing does not count against the read deadline.

The `gvfs.read-timeout-seconds` setting controls this deadline independently of
the request-header timeout. It accepts whole seconds from 0 through 2147483.
Zero disables the response-body read deadline. Caller cancellation still applies.
If the server requires longer pauses between bytes, increase the deadline:

```powershell
git config --global gvfs.read-timeout-seconds 120
```

Do not use this setting to limit the total download time.
Mounted enlistments refresh all three retry values every 10 seconds.
One enlistment-owned provider reads the registered configuration in one batch.
Each options type retains its own accepted value and change notifications.
A shared read error keeps all types unchanged.
An invalid value blocks only its own options type.
New HTTP retry sequences use the refreshed values.
Active retry sequences and response bodies retain their original values.
No remount is necessary.
New clone, cache-server, repair-authentication, and FastFetch operations load the
configuration during initialization. Non-offloaded prefetch also loads it in its CLI process.
If prefetch offload is enabled, prefetch uses the mount's current configuration and mount log.
At startup, invalid or unreadable values use their individual defaults and produce warnings.
After startup, an invalid or unreadable value prevents publication of the entire replacement policy.
The mount retains its last valid policy after a read error.
Background reads retain the existing retry budget without repeated lower-level retry diagnostics.
The mount coalesces repeated reload errors until the configuration recovers.
Reload diagnostics send only the policy type and failure category to telemetry.
The local mount log contains bounded error details and the accepted retry values.
Reader, change-observer, and diagnostic exceptions do not terminate the mount.
Shutdown cancels the reader before the mount disposes its context and tracer.
After cancellation, shutdown waits up to two seconds for a reader that does not respond.
If you delete a key, the next refresh uses a lower-precedence value or its default.
Commands retain their explicit retry and header-timeout overrides.

| Setting | Default | Configured values |
| --- | --- | --- |
| `gvfs.max-retries` | 6 | 0 through 2147483644 |
| `gvfs.timeout-seconds` | 30 seconds | 1 through 2147483 seconds |
| `gvfs.read-timeout-seconds` | 60 seconds | 0 through 2147483 seconds |

Only the body-read setting uses zero to disable its deadline.

The retry configuration also applies to the network steps within `gvfs clone`.
Each request uses the existing retry policy. Clone does not add a second retry loop.

If clone completes but synchronous prefetch fails, `gvfs clone` returns exit code 13.
The enlistment remains available. A requested mount failure takes precedence and returns its own failure code.

From the enlistment directory, run `gvfs prefetch --commits` to retry only prefetch.
This command retains completed packs. Do not delete the enlistment or repeat clone for this result.

The background-prefetch path still returns success after it starts prefetch.
That result does not mean that background prefetch completed.

Local GVFS logs contain `NetworkBodyProgress` reports that start 30 seconds after
the first body read. They stop at end-of-stream, timeout, cancellation, a read
failure, or response closure. These reports also reach the configured telemetry pipe.
Exact-length pack transfers do not always require an EOF read. Reports can
continue during pack finalization, with `ReadPending=false`.
Fast transfers emit no additional progress reports. A slow transfer or a read
failure also emits a final outcome, with `NetworkBodyReadTimeout` for an idle timeout.

Use `ResponseId` to match progress reports with final outcomes and
`Receiving Pack/Index` events. `RequestId`, `RequestAuthority`, and `CacheName`
identify the request and server without credentials or URL query parameters.
Sort reports for one response by `SampleSequence`. Diagnostic writes can delay
delivery after the client captures a sample.
Prefetch pack events also reach the telemetry pipe.
The `TryDownloadPrefetchPacks` summary contains `RequestId`, the attempt
count, and the final success result.

| Field | Meaning |
| --- | --- |
| `BytesRead`, `BytesSinceLastProgress` | Total bytes and bytes since the previous report |
| `ElapsedMs` | Total time with the response open, including consumer work |
| `ReadTimeMs`, `MaxReadWaitMs` | Total time in body reads and the longest read wait |
| `ReadPending`, `CurrentReadWaitMs` | Whether a read is pending and its current wait |
| `MillisecondsSinceLastByte` | Time since the last nonempty read, or response-stream creation before any bytes arrive |
| `ReadTimeoutMs` | Configured read deadline in milliseconds, or -1 if disabled |
| `HeaderWaitMs`, `ContentLength` | Header wait and expected body bytes, or -1 for an unknown length |
| `ResponseId`, `RequestId` | Response identity and the request identity shared across retries |
| `SampleSequence` | Increasing sample number within one response |
| `Exception` | Full diagnostic exception for a failed or canceled read |
| `Outcome` | Progress, completion, timeout, cancellation, read error, or response closure |

If `BytesRead` increases between reports, data still arrives.
If `ReadPending` is true and bytes do not increase, a transport read remains outstanding.
This wait also includes managed scheduling delay. It does not prove that the cache server or network caused the delay.
When `ReadPending` is false, a pause occurs in the consumer rather than in a network read.
Response closure alone does not prove that the client consumed the complete body.

Response-body diagnostics are best-effort. An unexpected diagnostic failure disables further reports for that response, but does not stop the transfer.
The client attempts one warning through the tracer.
If the tracer fails, the client attempts a fixed warning through standard error.
The read deadline, cancellation, and response cleanup remain active.

### TRY THIS FIRST: `gvfs repair`

Some known issues can get your enlistment into a bad state. Running

`gvfs repair` will detect known issues and the output will mention if the
issue is actionable or not. Then, `gvfs repair --confirm` will actually
make the changes it thinks are necessary.

If `gvfs repair` detects a problem but says it cannot fix the problem,
then that's an excellent message to include when creating an issue.

### TRY THIS NEXT: `gvfs unmount`, `gvfs mount`, or restart

Sometimes the `GVFS.Mount` process gets in a bad state and simply needs to
restart to auto-heal. Since VFS for Git also interacts directly with the
ProjFS filesystem driver, sometimes a system restart can help.

### Mismatched Git version

**Symptom:** Enlistment fails to mount with an error such as

```
Warning: Installed git version <X> does not match supported version of <Y>
```

**Fix:** VFS for Git is tightly coupled to
[a custom version of Git](https://github.com/microsoft/git). This error
happens when the installed version of Git does not match the one that was
included in the VFS for Git installer. Please download and install the
matching version of Git from
[the VFS for Git releases page](https://github.com/microsoft/vfsforgit/releases).

### 404 Errors, or "The Git repository with name or identifier X does not exist..."

If your `gvfs clone <url>` command fails with this error, then check if you
can access `<url>` in a web browser. If you cannot see the repository in the
web, then you do not have permissions to read that repository. These issues
cannot be resolved by the VFS for Git team and must be done by your repository
administrators.

If you _can_ see the repository in the web, then likely you have a stale
credential in your credential manager that needs updating. VFS for Git
_should_ attempt to renew your credential. If it does not, then go to
Windows Credential Manager and delete the Git credential for that URL.

### ProjFS Installation Issue

**Symptoms:**

- VFS for Git will not mount
- The mount logs (or mount CLI) have a ProjFS related error.
Examples:
   - "Service prjflt was not found on computer".
    - "Could not load file or assembly 'ProjectedFSLib.Managed.dll' or one
      of its dependencies. The specified module could not be found."
    - "Attaching the filter resulted in: 2149515283"
    - "StartVirtualizationInstance failed: 80070057(InvalidArg)"

**Fix:**

The easiest way to fix ProjFS issues is to completely remove ProjFS, and 
then rely on `GVFS.Service` to re-install (or re-enable) ProjFS.

1. If `C:\Program Files\GVFS\ProjectedFSLib.dll` is present, delete it
2. Determine if inbox ProjFS is currently enabled:

*In an Administrator Command Prompt*

```powershell -NonInteractive -NoProfile -Command "&{Get-WindowsOptionalFeature -Online -FeatureName Client-ProjFS}"```

Check the value of `State:` in the output to see if inbox ProjFS is enabled.

3. If ProjFS **is enabled**
   - Restart machine
   - Attempt to mount
   - If mount fails, manually disable ProjFS:
       - Control Panel->Programs->Turn Windows features on or off
       - Uncheck "Windows Projected File System"
      - Click OK
      - Restart machine
      - (When `GVFS.Service` starts, it will automatically re-enable the optional feature)
    - `gvfs mount` repo
    - If the mount still fails, restart one more time and try `gvfs mount` again

4. If ProjFS **is not enabled**
    - Manually remove ProjFS and GvFlt
    From an Administrator command prompt:
        - `sc stop GVFS.Service`
       -  `sc stop gvflt`
       -  `sc delete gvflt`
       - `sc stop prjflt`
      - `sc delete prjflt`
      - `del c:\Windows\System32\drivers\prjflt.sys`
      - `sc start GVFS.Service`
    - `gvfs mount` repo

If the above steps do not resolve the issue, and the user is on Windows
Server, ensure they have
[the latest version of GVFS installed](https://github.com/microsoft/vfsforgit/releases).

### Unable to Move/Rename directories inside GVFS repository.

**Symptom:**
User is not able to rename or move a partial directory inside their
VFS for Git enlistment. If rename or move is done using Windows Explorer,
the user might see an error alert with message ```Error 0x80070032: The request is not supported.```

**Fix:**
Partial directories are directories that originate from the virtual projection.
They exist on disk and still contain ProjFS reparse data. When an application
enumerates a partial directory ProjFS calls VFS for Git's enumeration callbacks.

VFS for Git does not support rename or move of partial directories inside an
enlistment. However it supports rename/move of a regular directory. User can
copy the partial directory and paste it inside the enlistment. The newly pasted
directory is a regular directory and can be renamed or moved around inside the
enlistment. The original partial directory can now be deleted.

Optional log rotation
---------------------

Log rotation is off by default. The Boolean `gvfs.log-rotation` Git
configuration controls rotation for mount-process logs only.
An active mount uses the shared configuration refresh, which normally
checks for changes every ten seconds.
Service logs and one-shot command logs keep their existing append behavior.

For an existing repository, enable rotation from its `src` directory:

```powershell
git config gvfs.log-rotation true
```

To enable mount-process rotation in your global configuration, run:

```powershell
git config --global gvfs.log-rotation true
```

Mount processes use the effective repository configuration.
Invalid values and configuration access failures produce a warning.
During a mount, invalid values and read failures retain the last accepted
value. Key removal restores the false default.

The first file keeps its timestamped name. Later segments use
`<basename>_part000001.log`, then larger part numbers in the same directory.
The basename retains any collision GUID. GVFS never truncates or overwrites
an existing segment.

The provisional segment limit is 64 MiB (67,108,864 bytes).
The limit includes UTF-8 bytes, startup context, and newlines.
GVFS starts a new segment before the next complete event exceeds the limit.
A complete event and its context can exceed the limit.
That segment records the size exception instead of splitting the event.
If a replacement file fails to open, GVFS reports the failure and continues
with the previous writer where possible. This fallback can exceed the limit.
GVFS records one local warning per rollover failure episode.
It limits each filename search to 128 attempts and waits five seconds before
another rollover attempt. It deletes only newly created parts whose
initialization fails. Existing segments remain unchanged.

Each new rotation segment starts with a `LogSegmentContext` record.
This bounded context contains the original process identity, version,
startup times, original filename, and segment links. GVFS does not replay
ordinary events. The `gvfs log` command selects the latest segment.
The `gvfs diagnose` command collects all available segments.
Discovery ignores incomplete or header-only replacement parts.

Rotation does not delete retained history or limit the total directory size.
The separate retention feature owns deletion. Rotation does not enable
retention, and rotation alone can accumulate closed segments.

To disable rotation, run:

```powershell
git config gvfs.log-rotation false
```

An active mount stops rollover after the shared provider accepts the change.
It continues to append to its current segment.
Enabling rotation again resumes rollover without a remount or event replay.
If the current file already contains legacy records, activation preserves them
and adds context to subsequent segments.
For global configuration, use the same command with `--global`.
Existing segments remain unchanged.

Diagnosing Issues
-----------------

The `gvfs diagnose` command collects logs and config details for the current
repository. The resulting zip file helps root-cause issues.

When run inside your repository, creates a zip file containing several important
files for that repository. This includes:

* All log files from `gvfs` commands run in the enlistment, including
  maintenance steps.

* Log files from the `GVFS.Service`.

* Configuration files from your `.git` folder, such as the `config` file,
  `index`, `hooks`, and `refs`.

* A summary of your Git object database, including the number of loose objects
  and the names and sizes of pack-files.

As the `diagnose` command completes, it provides the path of the resulting
zip file. This zip can be sent to the support team for investigation.

Modifying Configuration Values
------------------------------

### Cache Server URL

Cache servers are a feature of the GVFS protocol to provide low-latency
access to the on-demand object requests. This modifies the `gvfs.cache-server`
setting in your local Git config file.

Run `gvfs cache-server --get` to see the current cache server.

Run `gvfs cache-server --list` to see the available cache server URLs.

Run `gvfs cache-server --set=<url>` to set your cache server to `<url>`.

Individual GVFS protocol endpoints can prefer dedicated cache servers through
these local Git configuration values:

| Configuration | Requests |
| --- | --- |
| `gvfs.prefetch.cache-server` | `/gvfs/prefetch` |
| `gvfs.get.cache-server` | Loose-object GET requests under `/gvfs/objects` |
| `gvfs.post.cache-server` | Batched-object POST requests to `/gvfs/objects` |
| `gvfs.sizes.cache-server` | `/gvfs/sizes` |

Each value must be an absolute URL. A dedicated endpoint server is attempted
before `gvfs.cache-server`; if that request fails, VFS for Git falls back to
the global cache server. Sizes requests also fall back from the global cache
to the origin server when `/gvfs/sizes` is not supported.

`gvfs cache-server --get` and `--set` operate on the global
`gvfs.cache-server` value. Setting the global server does not clear the four
endpoint-specific values. Inspect or change those values with `git config
--local <name> [<url>]`.

### System-wide Config

The `gvfs config` command allows customizing some behavior.

1. Set system-wide config settings using `gvfs config <key> <value>`.
2. View existing settings with `gvfs config --list`.
3. Remove an existing setting with `gvfs config --delete <key>`.

The `usn.updateDirectories` config option, when `true`, will update the
[USN journal entries](https://docs.microsoft.com/en-us/windows-server/administration/windows-commands/fsutil-usn)
of directories when the names of subdirectories or files are modified,
even if the directory is still only in a "projected" state. This can be
particularly important when using incremental build systems such as
microsoft/BuildXL. However, there is a 10-15% performance penalty on some
Git commands when this option is enabled.

The `gvfs config` command is also used for customizing the feed used for
VFS for Git upgrades. This is so large teams can bundle a custom installer
or other tools along with VFS for Git upgrades.
