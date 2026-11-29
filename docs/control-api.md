# XA Sweep local control API

XA Sweep 1.0.0-rc.2 exposes an authenticated HTTP API while its desktop application is running. The wire API remains version `1`. It supports catalog import, project selection, project scans, paged findings, report export, drive and folder storage analysis, desktop inventories, page navigation, showing the app, and requesting shutdown. The application reports `readOnly: true`: recycling, deletion, uninstall, process-control, and cleanup confirmation actions are disabled. Local catalog persistence and explicit report export remain available. No route runs arbitrary commands or accepts an arbitrary report output destination.

## Connect to the running application

Read `%LOCALAPPDATA%\XA Sweep\control.json`. The file is published after the listener starts and is protected by a current-user-only Windows directory ACL. Its shape is:

```json
{
  "schemaVersion": 1,
  "apiVersion": "1",
  "origin": "http://127.0.0.1:49152",
  "processId": 12345,
  "processPath": "C:\\Projects\\XA Sweep\\release\\XA Sweep\\XA Sweep.exe",
  "processStartUtc": "2026-10-25T12:00:00.0000000Z",
  "instanceId": "00000000-0000-0000-0000-000000000000",
  "bearerToken": "<64 lowercase hexadecimal characters; never print this value>",
  "createdUtc": "2026-10-25T12:00:00.0000000Z"
}
```

The port and bearer token change each run. Before sending the token, validate the rendezvous owner and ACL, reject reparse points, require the literal `http://127.0.0.1:<port>` origin, and verify that the live process ID, executable path, and process start time match the expected XA Sweep executable. Disable proxies and redirects. Treat the bearer as a credential; do not put it in a URL, command line, report, log, or copied diagnostic. The bundled `xa-sweep` skill helper performs these checks.

Send `Authorization: Bearer <bearerToken>` with every request, including `/health`. Send `Content-Type: application/json` for JSON request bodies. The request Host must match the rendezvous origin exactly. Any `Origin` header or `Sec-Fetch-*` header is rejected, including same-origin browser requests. Nonloopback clients are rejected, and the listener binds only to IPv4 `127.0.0.1` on an ephemeral port.

After connecting, compare `/health`'s `instanceId` and `processId` with the rendezvous. Its response is `{ "status": "ok", "apiVersion": "1", "instanceId": "...", "processId": 12345 }`. A private `control.lock` prevents two application instances from publishing control information in the same data directory. Shutdown removes only the exact rendezvous belonging to that host; replacement or modified rendezvous files are retained.

## Routes

JSON field names and route paths are case sensitive. Unknown fields, duplicate JSON fields, unknown query parameters, and repeated query parameters are rejected. Use an empty object for POST routes that take no fields.

| Method | Route | Request | Result |
| --- | --- | --- | --- |
| GET | `/health` | None | Listener identity and health. |
| GET | `/state` | None | Read-only mode, page, main operation busy state, native-dialog state, selected project, project/storage scans, and desktop refresh status. |
| GET | `/projects` | None | `{ count, projects }` from the saved project catalog. |
| POST | `/projects/import-devhub` | `{}` | Import the complete DevHub catalog and return `{ count, projects }`. |
| POST | `/projects/manual` | `{ "name": "Example", "path": "C:\\Projects\\Example" }` | Add or merge a manual project and return its catalog entry. |
| POST | `/projects/{id}/select` | `{}` | Select a catalog project and return its entry. |
| POST | `/scan` | `{ "projectId": "catalog-id" }` | Start a scan and promptly return its exact operation ID and current state. |
| GET | `/scan` | `?operationId=<id>` | State and available summary of that exact current scan. |
| GET | `/scan/findings` | `?operationId=<id>&offset=0&limit=100` | A bounded page of completed scan findings. |
| POST | `/scan/cancel` | `{ "operationId": "scan-id" }` | Request cancellation of that running scan. |
| POST | `/report/export` | `{ "operationId": "scan-id" }` | Export the completed report under application data and return its path. |
| GET | `/storage/drives` | None | Array of drive capacity and availability records. |
| POST | `/storage/scan` | `{ "path": "C:\\Projects" }` | Start a metadata-only storage scan and return its operation state. |
| GET | `/storage/scan` | `?operationId=<storage-id>` | Progress and available summary of that exact storage scan. |
| GET | `/storage/children` | `?operationId=<storage-id>&path=<encoded-folder>&offset=0&limit=100` | Paged direct child directories and the requested directory's metadata. |
| POST | `/storage/cancel` | `{ "operationId": "storage-id" }` | Request cancellation; partial results can remain available. |
| POST | `/app/page` | `{ "name": "storage" }` | Navigate to a supported page and return `{ page }`. |
| POST | `/desktop/refresh` | `{ "name": "apps" }` | Refresh the requested read-only inventory and return its snapshot. |
| POST | `/cleanup/review-open` | `{ "operationId": "scan-id", "findingIndexes": [1, 3] }` | Disabled: a well-formed request returns `403 read_only`; it opens no cleanup dialog. |
| POST | `/app/show` | `{}` | Show and activate XA Sweep. |
| POST | `/app/shutdown` | `{}` | Request orderly shutdown when no scan, inventory refresh, or dialog blocks it. |

A project entry contains `id`, `name`, `rootPath`, `source`, `devHubId`, `archived`, and `availability`. Missing, archived, and unavailable DevHub projects remain represented in the catalog; a saved entry does not imply that its folder can currently be scanned. Network paths retain `UnsupportedPath` availability without a network existence probe. Manual projects remain represented after imports. Invalid or duplicate-property catalog/import JSON is rejected without replacing the existing catalog. No API route edits DevHub projects or runs project build/release scripts.

## State and page navigation

`GET /state` returns `app`, `version`, `readOnly`, `page`, `busy`, `nativeDialogOpen`, `selectedProjectId`, `operationId`, `status`, `catalogError`, `desktop`, `storage`, and `scan`. `version` is the running application's product version. `operationId` is the current project operation; the storage operation ID is under `storage.operationId`. A missing operation is `null`. `busy` includes a main application operation or an active desktop inventory refresh. `desktop` includes `mode`, `refreshing`, `refreshId`, nullable `count`, `status`, `error`, `snapshotCapturedUtc`, and `hasSnapshot` so a client can inspect the exact refresh outcome and identify an older retained snapshot after a timeout. Inventory status is `idle`, `running`, `completed`, `cancelled`, `replaced`, or `failed`. A missing snapshot reports `count: null`. Clients must handle `409 busy` rather than treating a prior state response as permission to start work.

`POST /app/page` accepts `overview`, `storage`, `projects`, `desktop`, `apps`, or `processes` in `name`. It changes the visible page without starting a scan or inventory refresh. Selecting a project also navigates to `projects`; starting a storage scan navigates to `storage`. Changing the desktop inventory mode cancels the prior view's refresh, clears its displayed snapshot, and prevents stale results from replacing the new view; active ownership remains until old work exits. `POST /app/show` shows and activates the window without changing the selected page.

## Project scan handles and results

Read `/state` to discover the current project operation ID, or use the `operationId` returned by `POST /scan`. Poll `GET /scan?operationId=<that-exact-id>` until the returned status becomes terminal. A newly selected project or a newer scan can replace the current operation; an ID that is not current returns `404 operation_not_found`. The UI can restore an in-memory cached report when its project is reselected, but there is no persistent historical operation queue. Catalog reconciliation invalidates a changed project's report and summary even if a search filter hides its row. Read the returned ID and timestamps again after selection rather than assuming cached data is a fresh scan.

The scan state contains `operationId`, `projectId`, `root`, `status`, `startedUtc`, `finishedUtc`, `progress`, `error`, and `summary`. Status is `running`, `completed`, `cancelled`, or `failed`. Progress contains scanned file and byte counts, stage, and path. A completed summary contains `complete`, `fileCount`, `totalBytes`, `reviewBytes`, `eligibleBytes`, `findingCount`, `scriptFindingCount`, and `warnings`. `reviewBytes` sums the logical sizes of distinct inventoried paths with findings; it is not reclaimable capacity. Always inspect `complete` and warnings; a terminal operation alone does not establish that every file or inspection step was covered. Cancelled project scans have no completed summary or report.

Findings are available after completion and are pinned to the requested operation ID. The page response is `{ operationId, offset, limit, total, items }`; each item includes its original `index`, `path`, `bytes`, `kind`, `reason`, `canRecycle`, `survivor`, `hash`, and `lastWriteUtc`. `offset` must be nonnegative and `limit` must be between 1 and 500. The default page size is 100. Every newly generated finding has `canRecycle: false`, and its report has `eligibleBytes: 0`; these compatibility fields never authorize removal. A comparison path or hash is evidence for review. Git tracking does not establish publication, and a matching ZIP inventory does not establish identical payloads or safe removal.

Project defaults bound inventory to 500,000 files and 100,000 directories, retained warnings to 200 including any suppression summary, attempted hashing to 20 GiB, Python inspection to 500 scripts and 20 MiB total input with a 2,000,000-byte per-file cap, script findings to 5,000, and ZIP review to 200 archives. Each ZIP is limited to 20,000 entries and 16 MiB of central-directory metadata; ZIP64, multi-volume and trailing-data archives are skipped. Excluded links/placeholders, inaccessible or changed files, and exhausted budgets make the analysis partial. Python comments, quoted examples, and docstrings are filtered from executable-call signals, but the remaining findings are static heuristics. These limits are not caller-configurable through this API.

Report export accepts only the project operation ID. It writes `%LOCALAPPDATA%\XA Sweep\Reports\scan-<operationId>.json` using exclusive creation and refuses to overwrite an existing report. It cannot write to a caller-supplied path. The retained `/cleanup/review-open` route still validates its request shape, authentication, and required operation ID, then rejects the action with `403 read_only`. There is no cleanup execution route, and the current UI has no recycling action.

## Drive and folder storage analysis

`GET /storage/drives` returns an array of records containing `rootPath`, `name`, `driveType`, `totalBytes`, `freeBytes`, `availableFreeBytes`, `usedBytes`, `isReady`, and `error`. Unavailable or network drives can remain listed with nullable capacities and an explanatory error. Windows capacity totals include content that the scanner may not be able to enumerate; scanned logical bytes need not equal drive used space.

`POST /storage/scan` accepts a local directory path, including a whole fixed-drive root. Network/device paths, linked paths, offline/cloud placeholders, and whole-drive roots on nonfixed media are excluded. Scan validation failures appear in the returned or polled operation's `failed` status and `error`. Keep the exact returned operation ID; it is independent of the project scan ID, and a newer storage scan replaces it. Poll `/storage/scan?operationId=<id>` and use `/storage/cancel` with that same ID if cancellation is required.

Storage operation state contains `operationId`, `root`, `status`, `startedUtc`, `finishedUtc`, `progress`, `error`, and `summary`. Status is `running`, `completed`, `cancelled`, or `failed`. Progress contains `files`, `directories`, `bytes`, and `path`. An available summary contains `logicalBytes`, `fileCount`, `directoryCount`, `complete`, `cancelled`, `limitReached`, `skippedFiles`, `skippedDirectories`, `warnings`, and `drive`. A completed scan can be partial, and cancellation can preserve an incomplete report. Inspect summary completeness, limits, and warnings before interpreting totals.

`GET /storage/children` requires the exact current storage operation ID and an available report. Omit `path` to inspect the root, or URL-encode an exact directory path returned by that report. The response is `{ operationId, path, total, items, directory }`: `items` contains paged direct child directory records; `directory` describes the selected directory itself. `offset` defaults to 0, `limit` defaults to 100, and the same nonnegative offset and 1–500 limit bounds apply. This endpoint does not enumerate new paths outside the saved scan and does not return a complete flat file inventory.

A directory record contains `path`, `parentPath`, `name`, `bytes`, `fileCount`, `directoryCount`, `directFileBytes`, `directFileCount`, `largestFiles`, `otherFileBytes`, `otherFileCount`, and `complete`. A largest-file record contains `path`, `name`, `bytes`, and `lastWriteUtc`. Largest-file details are bounded; directory totals include counted files whose individual details were not retained. Storage scans inspect metadata without hashing file content or running Git/build tools. Their default limits are 2,000,000 files, 100,000 directories, 200 retained warnings, 20 file details per directory, 100 globally largest files, and 50,000 retained file details; these options are not caller-configurable through this API.

## Read-only desktop inventories

`POST /desktop/refresh` accepts `apps`, `processes`, or `desktop` in `name`, navigates to that page, and awaits its bounded metadata refresh. A successful response is `{ page, refreshId, count, status: "completed", snapshot }` and refers only to that completed refresh. A snapshot contains `capturedUtc`, `items`, `warnings`, and `complete`. Allow up to 30 seconds for the synchronous refresh request; the desktop helper uses that default while other helper requests default to 10 seconds. Request cancellation reaches the inventory; an operating-system call that has not returned retains active ownership until it exits. After a timeout, inspect `/state` and its `desktop` fields instead of automatically repeating a refresh. Inventory refresh IDs cannot be polled through `/scan` or `/storage/scan`. A cancelled or failed refresh can leave its previous snapshot visible, but that older snapshot is never returned as a successful new refresh. View replacement returns `409 view_changed`; cancellation or failure returns `409 inventory_cancelled` or `409 inventory_failed` when the request is still connected. Inspect snapshot completeness and warnings even after a completed refresh.

For `apps`, items contain `id`, `name`, `publisher`, `version`, `installLocation`, `estimatedBytes`, `source`, `uninstallAvailable`, `systemComponent`, and `notes`. Coverage is current-user and machine uninstall registrations in both registry views; Microsoft Store/MSIX packages, other users, and portable apps are not comprehensively enumerated. Size is a publisher estimate rather than measured storage. Uninstall availability is informational, and no uninstall command is exposed or invoked.

For `processes`, items contain `processId`, `name`, `executablePath`, `workingSetBytes`, `cpuPercent`, `startedUtc`, and `status`. CPU is sampled over a short interval and normalized across logical processors. Protected or exited processes can have unavailable fields; CPU is withheld when start identity cannot be verified across samples. There are no launch, termination, or priority controls.

For `desktop`, items contain `name`, `path`, `files`, `bytes`, `olderThan30Days`, `protectedFiles`, `complete`, `classification`, and `recommendation`. The review covers local Temp, Desktop, Downloads, Windows Temp, and Windows shell Recycle Bin totals where available. Counts are metadata-only and can be partial. Unvisited, inaccessible or fully excluded locations use nullable counts rather than a confirmed zero. Preserve/Review classifications and file age are advisory; no deletion, restoration, or bin-emptying action exists. See [desktop-inventory.md](desktop-inventory.md) for per-inventory bounds, exclusions, and operating-system call limitations.

## Limits, errors, and lifecycle

Requests have a 30-second deadline. Request bodies are limited to 64 KiB, headers to 8 KiB and 32 entries, and concurrent connections to 16. Header timeout is 5 seconds and idle keep-alive timeout is 15 seconds. Slow uploads are bounded by the server's minimum body data rate. Oversized chunked uploads can be rejected by closing their connection before a JSON response can be sent. Project and storage scans run outside their start request; use their respective cancellation route or application controls. A request timeout does not prove that the underlying operation stopped, and clients must inspect existing state before deciding whether to retry.

Read operations may run concurrently. Actions that change catalog, selection, navigation, or operation state are serialized, and a controller that has not yet exited retains that serialization lock even when its request is cancelled. Request cancellation is passed to the application controller; individual inventories and operating-system metadata calls use their documented cooperative limits. Main operation busy state, desktop refreshes, and native or owned dialogs can reject otherwise valid actions with `409 busy`. Shutdown is scheduled after its acknowledgement; a new operation or dialog can prevent the scheduled close. Confirm process exit rather than assuming the acknowledgement proves it closed.

Errors use `{ "error": { "code": "...", "message": "..." } }`. Common HTTP statuses are `400` for invalid input or missing handles, `401` for missing or invalid bearer credentials, `403` for foreign-host/browser requests or disabled cleanup (`read_only`), `404` for unknown routes, stale handles, or folders absent from a scan, `405` for unsupported HTTP methods, `408` for the request deadline, `409` for busy/incomplete operations or changed inventory views, `413` for oversized bodies, `415` for incorrect content type, `500` for an unexpected controller failure, and `503` during shutdown. Unexpected failures return a generic message without stack traces. There is no cleanup execution endpoint.

## Development validation

The host lives in `src/XASweep.Control` and uses Kestrel through `Microsoft.AspNetCore.App`; the self-contained Windows application publish includes the required runtime. The app implements `ISweepControl` on its UI dispatcher. Host construction is `await SweepControlHost.StartAsync(controller, dataDirectory, cancellationToken)` and shutdown is `await host.DisposeAsync()`.

Run `dotnet test tests-control/XASweep.Control.Tests.csproj` from the project root for the real HTTP integration suite. It checks bearer authentication, browser and Host rejection, route dispatch, storage/desktop route contracts, exact operation handle validation, paging and body bounds, absence of execution routes, cancellation, serialized mutations with concurrent reads, credential rotation, private ACLs, process identity, competing-host exclusion, and exact rendezvous cleanup. The main tests cover controller state, read-only refusal, storage exploration, and UI integration; `tests-desktop/XASweep.Desktop.Tests.csproj` covers desktop metadata and preservation fixtures. These commands describe available checks, not a claim about their latest results. See [verification.md](verification.md) for the current evidence; automated checks, successful local publish, rendered UI checks, live behavior, and manual acceptance remain separate.
