# Contributing to VFS for Git

Thank you for taking the time to contribute!

## Guidelines

* [Code of Conduct](#code-of-conduct)
* [Design Reviews](#design-reviews)
* [Platform Specific Code](#platform-specific-code)
* [Tracing and Logging](#tracing-and-logging)
* [Error Handling](#error-handling)
* [Background Threads](#background-threads)
* [Coding Conventions](#coding-conventions)
* [Testing](#testing)
* [Reviewing coverage](#reviewing-coverage)

## Code of Conduct

This project has adopted the [Microsoft Open Source Code of
Conduct](https://opensource.microsoft.com/codeofconduct/).
For more information see the [Code of Conduct
FAQ](https://opensource.microsoft.com/codeofconduct/faq/) or
contact [opencode@microsoft.com](mailto:opencode@microsoft.com)
with any additional questions or comments.

## Design Reviews

Architectural changes and new features should start with a design review.  It's easier and wastes less time to incorporate feedback at this stage.

The design review process is as follows:

1. Create a pull request that contains a design document in Markdown (.md) format for the proposed change.  Assign the `design-doc` label to the pull request.
2. Use the pull request for design feedback and for iterating on the design.
3. Once the design is approved, create a new issue with a description that includes the final design document.  Include a link to the pull request that was used for discussion.
4. Close (without merging!) the pull request used for the design discussion.

## Platform Specific Code

- *Prefer cross-platform code to platform-specific code*

  Cross-platform code is more easily reused.  Reusing code reduces the amount of code that must be written, tested, and maintained.

- *Platform specific code, and only platform specific code, should go in `GVFSPlatform`*

  When platform specific code is required, it should be placed in `GVFSPlatform` or one of the platforms it contains (e.g. `IKernelDriver`)

## Tracing and Logging

### Tracepoint identity

Each instrumentation callsite requires a positive `int` tracepoint ID.
The valid range is 1 through 2147483647.
The ID identifies the source, not an individual event occurrence.
Message edits and line changes do not change the ID.
The initial IDs start at 10000, with each file's sites together in source order.
The allocation script suggests IDs after the highest active or retired value.
CI rejects duplicate IDs in the source tree under test.
Open-PR reservations depend on the coordination rules, not on independent CI runs.
Activity start and stop events share the ID from `StartActivity` or the root `JsonTracer` constructor.
`Stop` and `WriteStartEvent` use that captured ID.

To add an instrumentation callsite:

1. Build the managed projects. Then run `scripts\Export-Tracepoints.ps1`.
2. Inspect IDs on both `master` and `vnext`, including retired IDs.
3. Coordinate a disjoint range with open PRs, as described in [AGENTS.md](AGENTS.md#tracepoint-coordination).
4. Run `scripts\New-Tracepoint.ps1 -Count 3 -MinimumId 11000` for the agreed range.
5. Pass the suggested literals as the first arguments to the tracing APIs.

The script reads the generated catalog and the retired-ID ledger. It does not reserve IDs or edit source files.
Use `-CatalogPath` for a different build configuration or architecture.
Local suggestions do not include IDs on another branch or in open PRs.
Use one suggested range for the change. Repeated calls against the same catalog can return the same IDs.

Never reuse a retired ID.
Do not renumber existing IDs.
When you remove an instrumentation site, append its ID to `RetiredTracepointIds.txt`.
The ledger contains only retired IDs, one per line. Active IDs need no separate checked-in entry.
Source file moves require no inventory update.
For a wrapper, require a `[TracepointId] int` parameter.
Forward that parameter unchanged.
For deferred events, capture it in a read-only `[TracepointId]` class member.
Assign each capture directly from a marked constructor parameter on every normal constructor path.
Do not pass a marked value by reference or declare a marked lambda parameter.
Use explicit call arguments for marked parameters.
Do not mark extension receivers, operators, conversions, or attribute/interpolated-string-handler parameters.
Do not use marked parameters in `Add` or `Slice` methods.
Overrides and implementations must preserve the marker on every base or interface dispatch parameter.

The Roslyn compiler checker resolves constants, overloads, and marked parameters.
It rejects retired IDs, duplicate callsites, mutable forwarders, and tracing method groups.
CI merges the generated manifests to detect duplicate IDs across projects.
Repeated builds of linked source do not define new callsites.
Generated source receives the same checks.
Source generators must forward IDs from compiler input so that each callsite also has a manifest entry.
Compiler checks use the Roslyn assemblies from the pinned .NET SDK.

After all managed producers compile, `scripts\Export-Tracepoints.ps1` checks their compiled manifests for duplicate IDs.
CI exports the manifest as a separate artifact.
CI also compares manifests across architectures.
Each manifest entry contains the ID, repository-relative path, line, column, and symbol.
The manifest contains no build-user paths.
Generated module initializers register each assembly's source IDs before its code runs.
The runtime accepts only IDs from those generated registrations.

The pipe envelope carries a numeric Int32 `tracepointId`.
Samples and summaries retain `TelemetrySchemaVersion = 3`.
Only summaries add numeric `OriginalTracepointId` to their JSON payload.
Samples carry the source ID in the envelope, not in an additional payload field.
Each summary retains the original source ID, not a generic summary-emitter ID.
Detailed summaries also add numeric `OriginalEventLevel` and `OriginalEventOpcode`.
Detailed counters separate source IDs, event names, severity, opcode, and aggregation dimensions.
After 64 detailed counters, overflow retains one counter per registered ID.
This bound depends on the finite compiled inventory, not on event frequency or dimension cardinality.
Overflow summaries have `SampleCount = 0` and `ObservedCount = SuppressedCount = OverflowCount`.
Overflow summaries set `Operation`, `FailureCategory`, and `AggregationResult` to `Overflow`.
Every overflow summary retains the legacy `OriginalEventName = Overflow` marker.
Overflow summaries omit `OriginalEventLevel` or `OriginalEventOpcode` when that dimension has mixed values.
Counts remain exact per source. Overflow rows do not identify individual aggregation dimensions.
Several summary rows can share the same legacy dimensions.
Decoded observation weights, rather than summary-row counts, determine totals.
These additive fields preserve the schema-3 sample, summary, and overflow contracts.

### Event content and severity

- *The "Error" logging level is reserved for non-retryable errors that result in I/O failures or the VFS4G process shutting down*

  The expectation from our customers is that when VFS4G logs an "Error" level message in its log file either:
    * VFS4G had to shut down unexpectedly
    * VFS4G encountered an issue severe enough that user-initiated I/O would fail.

- *Log full exception stacks*

  Full exception stacks (i.e. `Exception.ToString`) provide more details than the exception message alone (`Exception.Message`). Full exception stacks make root-causing issues easier.
  
- *Do not display full exception stacks to users*

  Exception call stacks are not usually actionable for the user.  Users frequently (sometimes incorrectly) assume that VFS4G has crashed when shown a full stack.  The full stack *should* be included in VFS4G logs, but *should not* be displayed as part of the error message provided to the user.

- *Include relevant details when logging exceptions*

  Sometimes an exception call stack alone is not enough to root cause failures in VFS4G.  When catching (or throwing) exceptions, log relevant details that will help diagnose the issue.  As a general rule, the closer an exception is caught to where it's thrown, the more relevant details there will be to log.

  Example:
  ```
  catch (Exception e)
  {
    EventMetadata metadata = new EventMetadata();
    metadata.Add("Area", "Mount");
    metadata.Add(nameof(enlistmentHookPath), enlistmentHookPath);
    metadata.Add(nameof(installedHookPath), installedHookPath);
    metadata.Add("Exception", e.ToString());
    context.Tracer.RelatedError(metadata, $"Failed to compare {hook.Name} version");
  }
  ```

## Error Handling

- *Fail fast: An error or exception that risks data loss or corruption should shut down VFS4G immediately*

  Preventing data loss and repository corruption is critical.  If an error or exception occurs that could lead to data loss, it's better to shut down VFS4G than keep the repository mounted and risk corruption.

- *Do not catch exceptions that are indicative of a programmer error (e.g. `ArgumentNullException`)*

  Any exceptions that result from programmer error (e.g. `ArgumentNullException`) should be discovered as early in the development process as possible.  Avoid `catch` statements that would hide these errors (e.g. `catch(Exception)`).

  The only exception to this rule is for [unhandled exceptions in background threads](#bgexceptions)

- *Do not use exceptions for normal control flow*

  Prefer writing code that does not throw exceptions.  The `TryXXX` pattern, for example, avoids the performance costs that come with using exceptions.  Additionally, VFS4G typically needs to know exactly where errors occur and handle the errors there.  The `TryXXX` pattern helps ensure errors are handled in that fashion.

  Example: Handle errors where they occur (good):

  ```
  bool TryDoWorkOnDisk(string fileContents, out string error)
  {
    if (!TryCreateReadConfig())
    {
      error = "Failed to read config file";
      return false;
    }
    
    if (!TryCreateTempFile(fileContents))
    {
      error = "Failed to create temp file";
      return false;
    }
  
    if (!TryRenameTempFile())
    {
      error = "Failed to rename temp file";
      if (!TryDeleteTempFile())
      {
        error += ", and failed to cleanup temp file";
      }
    
      return false;
    }
    
    error = null;
    return true;
  }
  ```

  Example: Handle errors in `catch` without knowing where they came from (bad):

  ```
  bool TryDoWorkOnDisk(string fileContents, out string error)
  {
    try
    {
      CreateReadConfig();
      CreateTempFile(fileContents);
      RenameTempFile();
    }
    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
    {
      error = "Something went wrong doing work on disk";
      
      try
      {
        if (TempFileExists())
        {
          DeleteTempFile();
        }
      }
      catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
      {
        error += ", and failed to cleanup temp file";
      }
    
      return false;
    }
  
    error = null;
    return true;
  }
  ```

- *Provide the user with user-actionable messages whenever possible*

  Don't tell a user what went wrong.  Help the user fix the problem.

  Example:
  > `"You can only specify --hydrate if the repository is mounted. Run 'gvfs mount' and try again."`

## Background Threads

- *Avoid using the thread pool (and avoid using async)*

  `HttpRequestor.SendRequest` makes a [blocking call](https://github.com/Microsoft/VFSForGit/blob/4baa37df6bde2c9a9e1917fc7ce5debd653777c0/GVFS/GVFS.Common/Http/HttpRequestor.cs#L135) to `HttpClient.SendAsync`.  That blocking call consumes a thread from the managed thread pool.  Until that design changes, the rest of VFS4G must avoid using the thread pool unless absolutely necessary.  If the thread pool is required, any long running tasks should be moved to a separate thread managed by VFS4G itself (see [GitMaintenanceQueue](https://github.com/Microsoft/VFSForGit/blob/4baa37df6bde2c9a9e1917fc7ce5debd653777c0/GVFS/GVFS.Common/Maintenance/GitMaintenanceQueue.cs#L19) for an example).

  Long-running or blocking work scheduled on the managed thread pool can prevent the normal operation of VFS4G.  For example, it could prevent downloading file sizes, loose objects, or file contents in a timely fashion.

- <a id="bgexceptions"></a>*Catch all exceptions on long-running tasks and background threads*

  Wrap all code that runs in the background thread in a top-level `try/catch(Exception)`.  Any exceptions caught by this handler should be logged, and then VFS4G should be forced to terminate with `Environment.Exit`.  It's not safe to allow VFS4G to continue to run after an unhandled exception stops a background thread or long-running task.  Testing has shown that `Environment.Exit` consistently terminates the VFS4G mount process regardless of how background threads are started (e.g. native thread, `new Thread()`, `Task.Factory.StartNew()`).

  An example of this pattern can be seen in [`BackgroundFileSystemTaskRunner.ProcessBackgroundTasks`](https://github.com/Microsoft/VFSForGit/blob/4baa37df6bde2c9a9e1917fc7ce5debd653777c0/GVFS/GVFS.Virtualization/Background/BackgroundFileSystemTaskRunner.cs#L233).

## Coding Conventions

- *Most C# coding style guidelines are covered by StyleCop*

  Fix any StyleCop issues reported in changed code. When adding new projects to VFS4G, be sure that StyleCop is analyzing them as part of the build.

- *Prefer explicit types to interfaces and implicitly typed variables*

  Avoid the use of `var` (C#), `dynamic` (C#), and `auto` (C++).  Prefer concrete/explicit types to interfaces (e.g. prefer `List` to `IList`).

  The VFS4G codebase uses this approach because:

    * Interfaces can hide the performance characteristics of their underlying type.  For example, an `IDictionary` could be a `SortedList` or a `Dictionary` (or several other data types).
    * Interfaces can hide the thread safety (or lack thereof) of their underlying type.  For example, an `IDictionary` could be a `Dictionary` or a `ConcurrentDictionary`.
    * Explicit types make these performance and thread safety characteristics explicit when reviewing code.
    * VFS4G is not a public API and its components are always shipped together.  Develoepers are free to make API changes to VFS4G's public methods.

- *Method names start with a verb (e.g. "GetProjectedFolderEntryData" rather than "ProjectedFolderEntryData")*

  Starting with a verb in the name improves readability and helps ensure consistency with the rest of the VFS4G codebase.

- *Use `System.Threading.Lock` for dedicated synchronization gates*

  Declare private gates as `private readonly Lock gate = new Lock();`, with `using System.Threading;`.
  Keep the gate typed as `Lock`. Do not cast it to `object` or use `Monitor` operations on it.

- *Aim to write self-commenting code.  When necessary, comments should give background needed to understand the code.*

  Helpful (good) comment:

  ```
  // Order the folders in descending order so that we walk the tree from bottom up.
  // Traversing the folders in this order:
  //  1. Ensures child folders are deleted before their parents
  //  2. Ensures that folders that have been deleted by git 
  //     (but are still in the projection) are found before their
  //     parent folder is re-expanded (only applies on platforms 
  //     where EnumerationExpandsDirectories is true)
  foreach (PlaceholderListDatabase.PlaceholderData folderPlaceholder in   placeholderFoldersListCopy.OrderByDescending(x => x.Path))
  ```

  Obvious (bad) comment:

  ```
  // Check if enumeration expands directories on the current platform
  if (GVFSPlatform.Instance.KernelDriver.EnumerationExpandsDirectories)
  ```

- *Add new interfaces when it makes sense for the product, not simply for unit testing*

  When a class needs to be mocked (or have a subset of its behavior mocked), prefer using virtual methods instead of adding a new interface.  VFS4G uses interfaces when multiple implementations of the interface exist in the product code.

- *Check for `null` using the equality (`==`) and inequality (`!=`) operators rather than `is`*

  A corollary to this guideline is that equality/inequality operators that break `null` checks should not be added (see [this post](https://stackoverflow.com/questions/40676426/what-is-the-difference-between-x-is-null-and-x-null) for an example).

- *Use `nameof(...)` rather than hardcoded strings*

  Using `nameof` ensures that when methods/variables are renamed the logging of those method/variable names will also be updated.  However, hard coded strings are still appropriate when they are used for generating reports and changing the strings would break the reports.

### C/C++

- *Do not use C-style casts.  Use C++-style casts.*

  C++ style casts (e.g. `static_cast<T>`) more clearly express the intent of the programmer, allow for better validation by the compiler, and are easier to search for in the codebase.

- *Declare static functions at the top of source files*
  
  This ensures that the functions can be called from anywhere inside the file.

- *Do not use namespace `using` statements in header files*

  `using` statements inside header files are picked up by all source files that include the headers and can cause unexpected errors if there are name collisions.

- *Prefer `using` to full namespaces in source files*

  Example:
  ```
  // Inside MyFavSourceFile.cpp

  using std::string;

  // Do not use `std::` namespace with `string`
  static string s_myString;
  ```

- *Use a meaningful prefix for "public" free functions, and use the same prefix for all functions in a given header file*

   Example:
   ```
   // Functions declared in VirtualizationRoots.h have "VirtualizationRoot_" prefix
   bool VirtualizationRoot_IsOnline(VirtualizationRootHandle rootHandle);

   // Static helper function in VirtualizationRoots.cpp has no prefix
   static VirtualizationRootHandle FindOrDetectRootAtVnode(vnode_t vnode, const FsidInode& vnodeFsidInode);
   ```

## Testing

- *Add new unit and functional tests when making changes*

  Comprehensive tests are essential for maintaining the health and quality of the product.  For more details on writing tests see [Authoring Tests](https://github.com/Microsoft/VFSForGit/blob/master/AuthoringTests.md).

- *Keep end-to-end functional tests black-box*

  Keeping the code separate helps ensure that bugs in the product code do not compromise the integrity of the functional tests.

  Local component tests in `GVFS.FunctionalTests.Tests.LocalComponents` can call product APIs to verify real Git, process, HTTP, and named-pipe behavior.
  These tests run with the other functional tests through the standard discovery and CI slices.
  They use the existing functional runner and service lifecycle, but do not require a mounted enlistment or a remote repository.
  The `LocalComponents` folder groups the fixtures by their dependencies. It does not define a separate test suite or CI step.
  Keep their dependencies local and isolate temporary files, configuration, and environment changes.
  Configure child Git processes through per-process environment overrides, not changes to the functional runner's environment.
  Run scenarios that require process-global environment or native-library state in isolated child test processes.

  Unit tests must not start external programs or use real network or named-pipe connections.
  Native hook executable tests are an exception.
  Unit tests can use isolated temporary files and the repository-built libgit2 library.
  Keep pure policy, parsing, and controlled-stream tests in the unit suite.

### C# Unit Tests

- *Add `ExceptionExpected` to unit tests that are expected to have exceptions*

  Example:
  ```
  [TestCase]
  [Category(CategoryConstants.ExceptionExpected)]
  public void ParseFromLsTreeLine_NullRepoRoot()
  ```
  
  Unit tests should be tagged with `ExceptionExpected` when either the test code or the product code will throw an exception.  `ExceptionExpected` tests are not executed when the debugger is attached, and this prevents developers from having to keep continuing the tests each time exceptions are caught by the debugger.

- *Use a `mock` prefix for absolute file system paths and URLs*

  Use `mock:\\` and `mock://` when a test does not require real files.
  This convention prevents unexpected file access or network requests when product code is not fully mocked.
  Filesystem-only tests must use an isolated temporary directory and remove their files after each test.

### Reviewing coverage

PR validation collects managed-source coverage during the existing unit, functional, and upgrade tests.
Push and manual builds run the tests without instrumentation or coverage reports.
The release pipeline also leaves instrumentation off.

1. Open the PR's **Managed Code Coverage** check.
2. Open the workflow run's **Summary** page.
3. Read **Combined changed-line coverage** before the whole-project measurements.
4. Verify the tested revision and run attempt beside the download link.
5. Download the artifact through that link.
6. Extract the archive.

The download link identifies the artifact from that run attempt.
Earlier attempts can retain incomplete artifacts with the same `ManagedCoverage` name.
An expired artifact requires another validation run.

| Report | Purpose |
| --- | --- |
| `ChangedLines.md` | Per-file totals and per-line evidence, with links to the tested source. |
| `Summary.md` | Worker completeness, test counts, and whole-project measurements. |
| `unit-x64\index.html`, `unit-arm64\index.html` | Full unit reports by architecture. |
| `functional-x64\index.html`, `functional-arm64\index.html` | Full functional reports by architecture. |
| `component-x64\index.html`, `component-arm64\index.html` | Product source execution inside functional-test processes, including local component tests. |
| `upgrade-x64\index.html` | Full upgrade report. |
| `changed-lines.json`, `summary.json` | Detailed measurements and source, module, and worker attribution. |

Open an `index.html` file in a browser to explore a full report.
The HTML totals retain assembly attribution.
The combined summary counts each source line once, so its totals can differ from assembly-based totals.

| Changed-line evidence | Meaning |
| --- | --- |
| `product-and-tests` | Product processes and unit or component test processes execute the line. |
| `product-only` | Product tests execute the line. |
| `test-only` | Unit or component test processes execute the line, without recorded execution in the deployed product. |
| `uncovered` | The report measures the line but records no execution. |
| `no-entry/unmeasured-or-non-executable` | The line has no coverage entry. It can be unmeasured or non-executable. |

Percentages include measured changed lines only.
The separate UNIT and COMPONENT measurements distinguish unit-test execution from execution inside the functional-test process.
The same functional run supplies both product and component reports, without additional workers or test runs.
A missing entry does not establish coverage.
N/A means that no changed lines have coverage entries, not that coverage is 100%.
PowerShell, YAML, and native C++ changes do not produce managed C# coverage measurements.

A successful coverage job reports valid collection from all 32 workers.
It does not prove assertion quality or complete branch coverage.
There is no coverage percentage threshold.
