# XA Sweep verification

The current testing build is **1.0.0-rc.2**. Follow [testing.md](testing.md) for the hands-on workflow. Current build, rendered UI, live-control, preservation, and version/hash results are retained in the source checkout under `docs/evidence/operational/readiness.json` and `readiness.md`. A missing record does not establish a passed check. The remaining sections describe the RC1 baseline and the evidence boundaries retained for RC2.

## RC1 baseline

The prior release candidate was **1.0.0-rc.1**, a standalone Windows x64 application at `release/XA Sweep/XA Sweep.exe`. The product remains read-only: no file removal, recycling, uninstall, process termination, or system-setting changes are available. Review findings are investigation evidence, never removal approval. Only XA Sweep is built; imported projects and their build/release scripts remain untouched.

The current verification record in the source checkout is `docs/evidence/rc-release-evidence.json`; local evidence and fixtures are not bundled with the portable application. It records exact executable and manifest hashes, version, build outcomes, suite totals, screenshots, live operations, retained-fixture comparisons, and outstanding manual acceptance. A missing or incomplete record is not a passed release gate. Evidence is excluded from source recovery so results can be recorded after packaging without changing the packaged source/document identity. The release manifest identifies the source/document set used by the build and hashes the shipping documents and bundled runtime notices.

| Requirement | Release gate and evidence |
| --- | --- |
| Correctness and read-only enforcement | Main C#/WPF, HTTP, desktop, project Python, and helper Python suites pass; the retired native recycle test stays skipped. Core, UI, and authenticated host each refuse cleanup. Legacy traceability entry points stop before I/O. |
| Organized review | Actual release renders cover the saved catalog, project tree, optional flat/search view, numeric sizes, folder map, drill-down, and file details. Automated tests cover aggregation, pagination, selection, keyboard navigation, and stale-project invalidation. |
| Storage coverage | A known fixture has exact file/byte totals and navigable folders. A live fixed-drive scan demonstrates progress, responsiveness, cancellation, and explicitly partial results. Fixtures cover inaccessible paths, links, placeholders, budgets, and bounded warnings. A cancelled drive scan is not a completed drive census. |
| Desktop tools | Live installed-app, process, and desktop snapshots report identity, timestamps, completeness, and unavailable fields. Fixtures cover cancelled/replaced refreshes, fair budgets, inaccessible roots, and genuine empty roots. |
| Duplicate and script evidence | Tests cover document/recovery preservation, changed-file rejection, duplicate hashes, bounded ZIP metadata inspection, hash/script/archive limits, and comment/string examples that must not become call findings. Metadata matches and Git state never establish safe removal. |
| Authenticated controls | Real HTTP tests cover authentication, browser/Host rejection, route limits, request deadlines, serialization, exact handles, and read-only refusal. Installed and bundled helpers must match and pass validation. Live checks reconnect after every restart. |
| Repeatable standalone build | Two unchanged full builds must produce the same executable and release-manifest hashes. The second backup stage must add zero objects and reuse its manifest. Package version/runtime/license metadata and canonical document hashes must verify. |
| UI and preservation | Release renders at common sizes and simulated 100/125/150/200 percent density are inspected separately from native monitor-DPI behavior. Retained fixture contents, sizes, and modification times and the saved user catalog must match their pre-check inventories. |
| Handoff | Shipping README/changelog, control and development contracts, limitations, exact artifact identity, and final acceptance steps are available; the final release is left open for user acceptance. No publication is performed. |

The full build command is `python -B "1. build.py" --no-pause`. Logs are `tests/results/rc-build.log` and `tests/results/rc-repeat-build.log`; TRX records are in `tests/results`. Each full build runs all five current suites before publishing. The repeat build updates fixed generated test results, while the evidence record retains each build's counts and artifact identity. Fixture data is retained after tests, so repeated builds can add temporary test-fixture storage even when recovery objects/manifests and published output are reused. Complete per-function coverage is not claimed.

Release-render profiles live under `docs/evidence/rc-profiles`; `rc-release-*.png` images and their adjacent JSON record viewport dimensions, raster density, native DPI, and visible control geometry. The app's explicit smoke mode uses an isolated catalog, runs real scanners/inventories, renders its WPF controls, and closes normally. Scaling the logical viewport and raster density does not exercise Windows moving the window between monitors. It must not be reported as native multi-monitor DPI acceptance.

Live checks use the installed authenticated `xa-sweep` helper. Project and storage operation IDs remain separate and exact; timeouts require inspecting existing state instead of automatic action retries. Live scan and inventory counts are time-sensitive observations. `rc-live-*.json` records retain the responses, with credential material excluded. The historical RC1 final state identifies version 1.0.0-rc.1 and its expected executable.

## Manual final acceptance

- Open **Select AI Project Folder**, choose a familiar folder, and verify the native picker, saved selection, project tree/list filters, detail panel, and keyboard focus feel correct. Scans are observational.
- Try the Windows export/save dialog with a new report filename and inspect the report. Existing reports must not be overwritten silently.
- Resize the window and move it between your normal monitors at their existing scaling. Confirm readable text, reachable controls, scrolling, and map/tree navigation; automated renders do not certify native monitor transitions.
- Review a familiar drive/project and the installed-app/process/desktop snapshots for useful grouping and understandable partial/unavailable values. No deletion, uninstall, or process-control acceptance is part of this release.

## Limits and historical evidence

The release is unsigned. It includes the .NET runtime and the applicable runtime license/third-party notice files; no installer or publication has been performed. Logical file lengths can differ from allocated disk use due to hard links, sparse files, compression, unreadable content, and concurrent changes. Linked/cloud/offline paths are skipped, and all inventories have coverage limits. Uninstall registrations are not a comprehensive installed-app census, and publisher sizes are estimates. Process CPU is a brief sample. Operating-system metadata calls may outlive a cooperative cancellation request; ownership remains busy until the call returns.

The prior verification document is preserved at `docs/evidence/rc-prior-verification.md`. Earlier `toolkit-*` records and RunTests reports describe their own historical builds; their counts, cleanup-flow notes, and timestamps are not current acceptance. See [project space review](space-review.md) for guidance on interpreting findings. No scanned project was rebuilt or edited to perform these checks. No DevHub records are modified as part of this release-candidate goal.
