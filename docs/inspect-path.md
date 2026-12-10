# Inspect a path

`gvfs inspect path` reports state for one file or directory.
It reports separate sources without repair or recovery operations.

```powershell
gvfs inspect path .\folder\file.txt
gvfs inspect path C:\repo\src\folder\file.txt --json
gvfs inspect path .\folder\file.txt --output "$env:LOCALAPPDATA\GVFS\diagnostics\file-state"
```

Relative paths start at the current directory.
The command discovers the enlistment from a physical ancestor.
The target does not need to exist on disk.
Directory inspection does not scan descendants.
Paths support at most 256 components and 262144 cumulative prefix characters.

## Capture evidence before recovery

1. Keep applications idle.
2. Run the command before checkout retries, repair, dehydration, remount, or `gvfs diagnose`.
3. If you need raw evidence, specify `--output` with a new directory outside the working tree.
4. Review the report before you share it.

The report contains local paths, file identities, and raw reparse data.
The output directory must use plain local directories, without reparse ancestors.
The command does not overwrite an existing output directory.
The output directory grants access to its owner and SYSTEM.
The command protects directory identities until the export is complete.

## Sources

| Source | Report |
| --- | --- |
| Filesystem | Physical entries and ancestors, native errors, attributes, file identities, and raw reparse data. |
| Git index | The matching index entries, SHA, file type, permission mode, merge stage, and skip-worktree bit. |
| Live projection | Matching entries and ancestors from the mount's current projection, with its generation and invalidation state. |
| Placeholder DB | Matching records and ancestor records, with the recorded type and SHA. |
| ModifiedPaths | Exact file ownership or recursive ownership from an ancestor folder. |

Filesystem capture precedes enlistment discovery and the other source queries.
The command does not request file contents, hydration, downloads, reconciliation, mount, or unmount.
It does not initialize or repair the databases.

The snapshot is best effort, not atomic.
Metadata queries can race with filesystem changes.
The command cannot guarantee an unchanged snapshot during concurrent activity.
An index metadata change during its read produces a partial result.

The mount request has a three-second deadline.
The mount accepts path inspection only from its own Windows user.
The client also verifies the server's Windows user.
Oversized replies retain the nearest records and report partial results.
A projection query waits at most 100 milliseconds for its read lock.
A busy projection returns a busy result without reconciliation.
Without a compatible mount, the live projection remains unavailable.
The command does not substitute an index-derived reconstruction for live projection state.
ModifiedPaths can fall back to replay of its on-disk add and delete records.

The index reader uses GVFS's existing version-4 parser.
A parser failure produces an explicit source failure.

## Interpret the results

`Complete` means that a source query completed.
It does not mean that the file is healthy.
An empty result means that the source contained no matching records at capture time.
A failed, unavailable, unsupported, or busy query does not establish absence.

Source differences do not alone establish corruption.
A projected file can lack a physical placeholder and a placeholder DB record.
ModifiedPaths membership indicates Git ownership, not necessarily changed content.

The ProjFS reparse decoder uses a private, versioned layout.
Its interpretation is provisional.
The raw bytes remain the primary evidence.
An unknown layout remains undecoded, rather than a corruption diagnosis.
The decoder distinguishes NUL content IDs from valid hexadecimal zero SHAs.

## Output

The default output shows each source and its matching records.
`--json` writes the structured report to standard output.
`--output` saves `filesystem.json`, `report.json`, and numbered `.reparse.bin` files.
The report maps each raw buffer to its entry through list order.
`filesystem.json` preserves the initial capture before the other queries.
Raw binary files are written once.
The report state is `Initial`, `Complete`, or `Failed`.

Exit code `0` means that the command produced a report.
Source failures remain visible in that report.
A command, path, enlistment, or output failure returns a nonzero exit code.
If the command fails after capture, standard output retains the collected evidence as JSON, even without `--json`.
Standard error contains the command failure.
An unavailable connection differs from a connected mount that exceeds the response deadline.
Structured error details retain exception stacks for diagnosis.

## Telemetry

If `gvfs.telemetry-pipe` configures a collector, the command sends one `PathInspection` completion event.
The event also covers unmounted enlistments and command failures after physical capture.
The event uses an independent inspection telemetry schema version.
It contains source outcomes, repository-relative paths and names, valid Git object IDs, and decoded placeholder facts.
It includes native error codes, not arbitrary error text.
It excludes raw reparse buffers, raw log tails, absolute paths, file identities, and exception stacks.
Without a discovered working tree, the event omits paths and per-entry records.

The inner payload has a 3000-character limit to leave room for the collector envelope.
Target records take priority over ancestor records.
`RecordCounts`, `TotalRecords`, and `OmittedRecords` disclose source populations and record omissions.
Paths retain at most their last 128 UTF-16 code units.
`PathLength` and `PathTruncated` disclose path truncation.
The local report retains the complete evidence.

Telemetry delivery remains best effort.
A collector write has a 500-millisecond deadline.
An unavailable collector does not change the inspection result or exit code.

`gvfs diagnose` retains its existing archive and mount behavior.
This command does not add a path mode to `diagnose`.
