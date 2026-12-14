# VFS for Git

## What is VFS for Git?

VFS stands for Virtual File System. VFS for Git virtualizes the file system
beneath your Git repository so that Git and all tools see what appears to be a
regular working directory, but VFS for Git only downloads objects as they
are needed. VFS for Git also manages the files that Git will consider, to
ensure that Git operations such as `status`, `checkout`, etc., can be as quick
as possible because they will only consider the files that the user has
accessed, not all files in the repository.

Note: for new deployments, we strongly recommend you consider
[Scalar](https://github.com/microsoft/scalar) instead of VFS for Git. By
combining the lessons from operating VFS for Git at scale with new developments
in Git, Scalar offers a clearer path forward for all large monorepos.

## Installing VFS for Git

VFS for Git requires Windows 10 Anniversary Update (Windows 10 version 1607) or later.

To install, use [`winget`](https://github.com/microsoft/winget-cli) to install the
[`microsoft/git` fork of Git](https://github.com/microsoft/git) and VFS for Git
using:

```
winget install --id Microsoft.Git
winget install --id Microsoft.VFSforGit
```

You will need to continue using the `microsoft/git` version of Git, and it
will notify you when new versions are available.


## Building VFS for Git

If you'd like to build your own VFS for Git Windows installer:
* Install Visual Studio 2022 Community Edition or higher (https://www.visualstudio.com/downloads/).
  * Include the following workloads:
    * .NET desktop development
    * Desktop development with C++
  * Include the following additional components:
    * Windows 10 or 11 SDK (10.0+)
* Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
* Install [`vcpkg`](https://learn.microsoft.com/vcpkg/get-started/get-started) (or use the copy bundled with Visual Studio's C++ workload)
* Create a folder to clone into, e.g. `C:\Repos\VFSForGit`
* Clone this repo into the `src` subfolder, e.g. `C:\Repos\VFSForGit\src`
* Run `src\scripts\Build.bat` (defaults to a Debug build)
* You can also build in Visual Studio by opening `src\GVFS.sln` (do not upgrade any projects) and building. However, the very first
build will fail, and the second and subsequent builds will succeed. This is because the build requires a prebuild code generation step.
For details, see the build script in the previous step.

Visual Studio 2022 will [automatically prompt you to install these dependencies](https://devblogs.microsoft.com/setup/configure-visual-studio-across-your-organization-with-vsconfig/) when you open the solution. The .vsconfig file that is present in the root of the repository specifies all required components.

The installer can now be found at `C:\Repos\VFSForGit\out\GVFS.Installers\bin\[Debug|Release]\win-x64\SetupGVFS.<version>.exe`

AI coding assistants working in this repo: see [AGENTS.md](AGENTS.md) for project-specific build/test guidance.

## Trying out VFS for Git

* VFS for Git requires a Git service that supports the
  [GVFS protocol](Protocol.md). For example, you can create a repo in
  [Azure DevOps](https://azure.microsoft.com/services/devops/), and push
  some contents to it. There are two constraints:
  * Your repo must not enable any clean/smudge filters
  * Your repo must have a `.gitattributes` file in the root that includes the line `* -text`
* `gvfs clone <URL of repo you just created>`
  * Please choose the **Clone with HTTPS** option in the `Clone Repository` dialog in Azure Repos, not **Clone with SSH**.
* `cd <root>\src`
* Run Git commands as you normally would
* `gvfs unmount` when done

## Note on naming

This project was formerly known as GVFS (Git Virtual File System). You may occasionally
see collateral, including code and protocol names, which refer to the previous name.

## Optional log retention

`gvfs.log-max-bytes` sets a byte budget for recognized GVFS logs in one enlistment.
It is not a Boolean switch or a duration.
An unset or non-positive value disables cleanup.
There is no enabled default quota.

To set a 1-GiB log budget for an enlistment, run this command from its `src` directory:

```powershell
git config --local gvfs.log-max-bytes 1g
```

The value accepts [Git integers](https://git-scm.com/docs/git-config#Documentation/git-config.txt-integer) with optional `k`, `m`, or `g` suffixes.
Each suffix uses powers of 1024. For example, `1g` is 1,073,741,824 bytes.
Invalid values include Boolean values and values outside the signed 64-bit integer range.
This quota covers managed log files, not repository files or the entire enlistment.
It counts logical file lengths, not allocated disk blocks.

Repository commands use effective Git configuration, so a local value overrides a global default.
A global value supplies a separate budget for each enlistment, not one shared machine budget.
Service log directories are outside this policy.

Running mounts use the shared Git configuration provider to refresh the quota.
The provider normally refreshes configuration every 10 seconds.
An accepted positive change reevaluates the directory budget without a remount.
Invalid values and read failures preserve the last accepted mount value.
The mount process is the only cleanup owner.
It starts cleanup after it acquires the existing enlistment mount lock.
It stops cleanup before it releases that lock.
Cleanup creates no separate coordination file.

Cleanup inspects only recognized GVFS text logs in that enlistment's log directory.
It does not recurse or follow directory junctions or file reparse points.
If the log directory or an ancestor is a reparse point, cleanup skips the directory and records a local warning.
It excludes Git reflogs, ETL files, diagnostic archives, and unrelated files.
The maintenance worker runs cleanup at activation, after accepted quota changes, and hourly.
Mount startup and configuration notifications do not perform directory scans.
Logs from other enlistment commands still count toward the quota.
While the enlistment is unmounted, no cleanup runs.
Its next mount applies the configured quota.

Cleanup deletes eligible files only when managed bytes exceed the configured budget.
It applies no age limit or file-count limit.
It preserves history within the budget, regardless of age or file count.
Cleanup deletes older-session history before closed segments from the current mount.
Within each group, it deletes the oldest files first, based on UTC last-write time.

Cleanup preserves active writers and the newest usable segment of each distinct log type.
An incomplete prepared part cannot replace protection for the newest usable segment.
Mount-process logs and mount-command logs have separate protection.
The budget includes managed active and protected files.
Locked files, inaccessible files, reparse points, and protected files can keep usage above the budget.
Retention retries eligible failures on a later pass.
This best-effort budget is not an absolute disk quota.
Retention alone cannot limit a file that an active writer never closes.

Enabled retention emits one aggregate summary for each completed cleanup pass.
An interrupted pass can report deleted bytes without a retained-byte estimate.
These summaries include file counts, byte counts, the largest file, deleted bytes, protected bytes, and budget excess.
They contain no file contents, paths, or usernames.
If file metadata is inaccessible, the summary marks the byte totals as incomplete.
Byte totals larger than a signed 64-bit integer remain exact for cleanup decisions.
Their reported values stop at the signed 64-bit maximum, with an explicit overflow indicator.

To disable retention for a repository, run:

```powershell
git config --local gvfs.log-max-bytes 0
```

Mounts that start with a non-positive quota do not scan or delete logs, schedule cleanup, or emit cleanup summaries.
After a mount accepts a non-positive value, cleanup cancels between file operations and pauses its worker.
An in-flight file operation can finish.
The interrupted pass can emit a final canceled summary.
Permanent unmount joins the worker before it releases the enlistment mount lock.
The shared configuration provider continues its normal refresh work.
Disabled retention does not restore deleted files.

# Licenses

The VFS for Git source code in this repo is available under the MIT license.
See [License.md](License.md).

VFS for Git relies on the PrjFlt filter driver, formerly known as the GvFlt
filter driver, available as a prerelease NuGet package.

VFS for Git also includes or links to third-party native libraries at build
time. See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) for details on
these dependencies and their licenses.
