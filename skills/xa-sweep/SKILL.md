---
name: xa-sweep
description: Operate and maintain the local XA Sweep read-only storage toolkit, synchronize its DevHub catalog, inspect project folders and drives, and review desktop, installed-app and process inventories through authenticated local controls.
---

# XA Sweep

Use this skill for `the XA Sweep checkout`, its running Windows app, and read-only project, drive and desktop storage investigations. The app analyzes selected folders without running their build/release scripts. Prefer its authenticated API through [scripts/sweep_control.py](scripts/sweep_control.py) to GUI automation. Read the owning API contract at `.\docs\control-api.md` when changing controls or interpreting response details; do not maintain a second schema in the skill.

## Read-only scope

Preserve existing session authorization. Importing DevHub projects changes XA Sweep's local catalog and reads DevHub; it does not authorize editing DevHub records. Starting a scan reads the selected project. XA Sweep maintenance authorization applies only to XA Sweep: never build, reload, close, or change a scanned project as a side effect. XA Slave must never be built or reloaded by an agent; DevHub native builds remain user-owned.

The current product instruction is **NO DELETING ANYTHING**. Storage/project analysis, desktop review, installed-app inventory and process inventory remain read-only. Never delete or recycle files, empty Recycle Bin, uninstall applications, terminate processes, or automate another tool to perform those actions. The legacy cleanup-review route is denied with `403 read_only`; the helper no longer exposes a review command. Do not restore or bypass that route. Documents, notes, data, credentials, `xapr/`, managed backup sets, tracked content and unique history stay intact. A report finding, ZIP inventory match, or presumed Git upload is evidence for investigation, not removal authorization.

## Project controls

From the XA Sweep checkout, set a convenient script path, then inspect the running instance. The helper validates `%LOCALAPPDATA%\XA Sweep\control.json`, its owner and ACL, loopback origin, executable path, process ID/start time, and API instance identity. It keeps the bearer token private and refuses redirects. Do not print the rendezvous file or reproduce its token in tools, logs, documentation, or messages.

```powershell
$sweepControl = '.\skills\xa-sweep\scripts\sweep_control.py'
python -B $sweepControl health
python -B $sweepControl state
python -B $sweepControl projects
python -B $sweepControl import-devhub
```

Use returned project IDs and operation IDs verbatim. Project IDs include `devhub:<number>` and `manual:<32 hexadecimal characters>`; their colons are intentional. Review import results, including inaccessible/missing paths and deduplicated paths; a successful import is not a scan. Selecting a project displays it; starting a scan is a separate action. Use `add-project --name 'Name' --path 'C:\Project'` for an explicitly requested manual project.

```powershell
python -B $sweepControl select --project-id '<returned-project-id>'
python -B $sweepControl scan --project-id '<returned-project-id>'
python -B $sweepControl wait --operation-id '<returned-operation-id>' --seconds 30
python -B $sweepControl scan-status --operation-id '<returned-operation-id>'
python -B $sweepControl findings --operation-id '<returned-operation-id>' --offset 0 --limit 100
python -B $sweepControl export --operation-id '<returned-operation-id>'
python -B $sweepControl cancel --operation-id '<returned-operation-id>'
python -B $sweepControl page --name projects
```

The project view defaults to an expandable folder tree with an optional flat list, search/group/finding filters, aggregate sizes and counts, and file details showing reasons, comparison copies and hashes. It includes protected documents and recovery inputs. Folder totals include all matching descendants; large child lists are paged and explicitly report undisplayed entries. Distinguish inventory totals from the visible page and from finding counts; multiple findings for one file do not multiply its bytes.

## Storage and desktop controls

Use the storage explorer for a drive or arbitrary selected folder. Its operation handle is separate from a project scan handle. Inspect `complete`, scan warnings and skipped entries before describing totals as exhaustive. Sizes are logical file sizes; they need not equal allocated disk use or reclaimed capacity. Directory results page immediate folders and may show only the largest direct files plus an aggregate for other files; consult their counts and remainder fields instead of treating the visible list as a complete listing.

```powershell
python -B $sweepControl drives
python -B $sweepControl storage-scan --path 'C:\Projects'
python -B $sweepControl storage-wait --operation-id '<returned-storage-operation-id>' --seconds 30
python -B $sweepControl storage-status --operation-id '<returned-storage-operation-id>'
python -B $sweepControl storage-children --operation-id '<returned-storage-operation-id>' --offset 0 --limit 100
python -B $sweepControl storage-children --operation-id '<returned-storage-operation-id>' --path 'C:\Projects\Example' --offset 0 --limit 100
python -B $sweepControl storage-cancel --operation-id '<returned-storage-operation-id>'
python -B $sweepControl page --name storage
python -B $sweepControl page --name desktop
python -B $sweepControl desktop-refresh --name desktop
python -B $sweepControl page --name apps
python -B $sweepControl desktop-refresh --name apps
python -B $sweepControl page --name processes
python -B $sweepControl desktop-refresh --name processes
python -B $sweepControl show
```

Use `page --name overview` for the overview. App and process inventories are observational; estimated application sizes, process memory, or executable locations do not establish safe removal or termination targets.

`desktop-refresh` uses a 30-second request timeout to allow the bounded desktop inventory to finish; other commands default to 10 seconds. An explicit `--timeout` before the command overrides either default, up to 30 seconds. If a desktop refresh request times out, inspect `state` for the desktop refresh state and current snapshot outcome before taking another action; never automatically repeat the refresh.

Both `wait` and `storage-wait` exit with code 2 when their observation budget ends; the scan keeps running. Poll the same operation ID with the same project/storage command family again. Code 1 means a request/identity failure and code 130 means observation was interrupted. `completed`, `cancelled`, and `failed` are terminal statuses; inspect the returned status and summary because completion can include an incomplete scan. Cancellation or failure is not successful scan acceptance. Consume the current results before starting another scan of that family. If another operation replaced the handle, refresh state and report the replacement instead of quietly switching IDs. On an HTTP timeout after an action, inspect state and its existing operation before deciding what happened; never automatically repeat the action or restart work.

## Source maintenance and authorized rebuilds

Read current project instructions and inspect dirty files before source changes. Preserve the build's content-addressed source/document recovery and fixed publish output; do not introduce automatic repeated ZIPs or build/release snapshots. Protection source inputs belong in Git-ignored `xapr/` and the private recovery workflow. Keep Markdown prose paragraphs and list-item paragraphs on one physical line.

When the user has authorized closing/rebuilding/reopening XA Sweep, inspect state and resolve running scans, native dialogs or inventory refreshes first. Use `shutdown` for a graceful app exit and verify that the exact validated process has exited before building. Do not force-kill by process name or use stale PID evidence. The build refuses to replace its running release and records any unfinished build tool in `build/active-build-tool.json`; a timeout leaves the child running and blocks another build while that exact process remains active. Do not run native recycle fixtures: validation must honor the current prohibition on deleting anything. Fixtures preserve their generated files, attributes and links instead of deleting them during teardown.

```powershell
python -B $sweepControl shutdown
python -B '.\1. build.py' --no-pause
Start-Process -FilePath '.\release\XA Sweep\XA Sweep.exe' -WorkingDirectory '.\release\XA Sweep' -WindowStyle Hidden
python -B $sweepControl health
```

Read `docs/development.md` and `docs/verification.md` for current implementation and checks. Separate source checks, automated tests, successful publish and live API/UI verification in results; never claim cleanup or recovered disk space from analysis. Reconnect through the newly generated rendezvous after every restart; do not retain a prior instance token. For an intentionally different XA Sweep executable, pass its verified absolute path with `--executable` before the command; never take the expected executable from an untrusted rendezvous.

If Windows process/ACL validation times out, the helper reports the validator PID and leaves it running without sending an API request. Authentication checks must complete before controls are used; do not skip identity validation to work around the timeout.

This installed skill is mirrored at `.\skills\xa-sweep`. Before future edits, make and hash-verify complete backups of both existing copies, update both, compare their file hashes, and run the skill-creator validator against each copy. Preserve this helper's authentication, exact-operation polling and read-only analysis boundaries when extending it.
