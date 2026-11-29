# XA Sweep tests

The current release gate contains five automated suites. They verify the read-only application, authenticated controls, desktop inventories, source/document recovery, build behavior, and the installed/distributed helper contract. Passing suites do not establish complete function coverage or manual interaction acceptance. The supported build entry point, `python -B "1. build.py" --no-pause`, runs these suites before publishing XA Sweep; use it only after the exact release process has exited gracefully.

## Current suite commands

Run these from the project root. The manifest records the same five commands for reference; it does not certify historical coverage artifacts. Commands build and test XA Sweep only, and must never build or alter an imported project.

```powershell
dotnet test tests/XASweep.Tests.csproj -c Release --nologo --logger 'trx;LogFileName=core-tests.trx' --results-directory tests/results
dotnet test tests-control/XASweep.Control.Tests.csproj -c Release --nologo --logger 'trx;LogFileName=control-tests.trx' --results-directory tests/results
dotnet test tests-desktop/XASweep.Desktop.Tests.csproj -c Release --nologo --logger 'trx;LogFileName=desktop-tests.trx' --results-directory tests/results
python -B -m unittest discover -s tests -p 'test_*.py' -v
python -B -m unittest discover -s skills/xa-sweep/scripts -p 'test_*.py' -v
```

| Suite | Evidence scope |
| --- | --- |
| Main C#/WPF | Project and storage scanning, preserved documents/recovery, duplicate evidence, catalogs, trees/maps, controller state, cancellation, and explicit refusal of cleanup. |
| HTTP controls | Authentication, local-only hosting, browser/Host refusal, route/input limits, deadlines, concurrency, credential lifecycle, and read-only route refusal. |
| Desktop C#/WPF | Application metadata, process samples, bounded desktop traversal, missing/unvisited values, preserved fixture content, and refresh identity/cancellation. |
| Python project | Incremental recovery objects, unchanged snapshot reuse, build preflight and child-process observation, icon generation, and disabled historical entry points. |
| Python helper | Rendezvous/process identity, ACLs, authentication, exact handles, bounded polling, timeout behavior, redaction, and current command routes. |

Tests use generated fixtures and preserve their contents after completion. They do not recycle or delete project files, empty Recycle Bin, uninstall applications, terminate processes, or change system settings. Read-only process/registry probes can observe the current machine; temporary fixture files, test outputs, and XA Sweep's own transient authenticated-control lifecycle are separate from scanned data. The build records tools that outlive observation instead of killing them; do not start an overlapping build while a recorded child remains active.

## Historical traceability is unavailable as current evidence

`configure_traceability.py`, `measure_execution.py`, and `finalize_reports.py` are retained historical implementations with an unconditional stop before imports, reads, commands, or writes. They are disabled both as command-line entry points and when imported. Do not remove their guards or invoke their old collectors: they reference removed tests and earlier recycling behavior, can use process-terminating timeout mechanisms, and can rewrite historical reports. There is no current per-function measurement collector or complete-function verification claim.

The files under `current functions/`, `function history/`, `errors/`, prior per-case coverage, and `docs/runtests_*.md` remain historical records. Their folder names do not establish freshness. Preserve their original counts, source hashes, wording, and timestamps; do not promote them to current evidence or rewrite them to match today's suites. The current `test-manifest.json` removes stale manual function line ranges and marks full-function execution evidence unavailable. A future traceability workflow needs separately reviewed current inventory, exact test mappings, measured execution, and safe process handling before use.

## Manual acceptance and retained results

Native folder selection, the Windows save/export dialog, error dialogs, keyboard interaction, display scaling, and common-window-size usability are separate manual acceptance checks. Use retained generated fixtures and confirm that no mutation controls are offered. There is no final cleanup acceptance sequence in this release because deletion, recycling, uninstall, and process termination remain disabled. Rendered screenshots, automated WPF checks, live API checks, and the user's acceptance each cover different evidence.

The latest suite outputs use fixed `tests/results/core-tests.trx`, `control-tests.trx`, and `desktop-tests.trx` paths to avoid adding dated copies on every run. Current release evidence and limitations belong in `docs/verification.md` and `docs/evidence`; historical RunTests reports remain untouched. Tests, retained fixtures, and evidence are local-only under the project's existing ignore and backup rules.
