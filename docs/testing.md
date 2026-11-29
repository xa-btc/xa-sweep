# XA Sweep hands-on testing

Open `XA Sweep.exe` in the portable release folder. In the source checkout it is at `release\XA Sweep\XA Sweep.exe`. The title/footer should show **1.0.0-rc.2**. The desktop app includes its runtime and needs neither Python nor administrator access. Keep its documentation, helper, manifest, and runtime notices beside it.

All tools are read-only. Catalog additions and explicit JSON exports are saved by XA Sweep; scanned documents, backups, applications, and processes are preserved. There are no deletion, uninstall, process-ending, or Recycle Bin actions to test.

| Test | Action | Expected behavior |
| --- | --- | --- |
| Project selection | Open AI projects, select a saved project, then Analyze project. Use Choose project / add folder in a narrow window. | Progress and Cancel are visible; results belong to that project. An unavailable project explains its path problem. |
| Native folder picker | Use Select AI Project Folder and choose a small familiar project. | The folder is saved in XA Sweep and scanned without running its scripts. Cancelling the picker leaves the catalog alone. |
| Organized findings | Expand folders in Cleanup review, inspect a file, switch to Flat list, and try search/group/finding filters. | Sizes and findings are grouped per project; details show evidence and preserved copies. Filtered totals reflect matching files. Nothing is selected for deletion. |
| Space map | Open Space by folder. Click a folder block or double-click/press Enter on a folder row. Use Up and Scan root. | Map areas and numeric sizes agree; small entries remain available in the table. Partial and unobserved folders are identified. |
| Build review | Open Build & release and select a finding, then inspect Scan notes. | Script path, line, evidence, and limits are visible. Findings do not prove repeated execution, publication, or safe removal. |
| Folder and drive storage | In Storage explorer, choose a folder first; then start a drive scan and press Cancel. | Windows capacity is separate from logical file totals. Cancellation retains explicitly partial results, with warnings and navigable observed folders. |
| Desktop tools | Open Apps & uninstall, Processes, and Desktop review. Search, select a row, and try Refresh inventory. | First navigation loads data when idle. Each view explains missing/partial data. Analyze selected location is available only for an accessible supported local folder. No uninstall/process-control action exists. |
| Export | Export a completed project report using a new JSON filename. Try the same filename again. | Saving stays responsive; the first report is retained and the second attempt refuses overwrite. |
| Window usability | Resize, use keyboard Tab/Enter, and move between monitors at your existing display scaling. | Primary controls remain reachable; compact layouts scroll. Native picker/save dialogs and monitor transitions need this manual check. |
| Restart | Close the app while idle and reopen the same executable. | Saved project registrations remain. Scan and inventory results are session snapshots and need a new scan/refresh after restart. |

Start with a small folder to learn the views. Whole-drive scans can take longer and may stop at traversal limits. Logical sizes differ from allocated disk use because of hard links, sparse files, compression, unreadable paths, and concurrent changes. Matching backups, ZIP metadata, Git tracking, and old file dates are review evidence, not a promise of reclaimable capacity.

For a problem report, include the app version, tool/page, selected project or folder, exact action, expected and observed behavior, and any visible error or Scan coverage notes. Keep private paths and report contents local unless you choose to share them. Application crash logs, if produced, are in `%LOCALAPPDATA%\XA Sweep`.

The installed `xa-sweep` helper can inspect the running application. For a moved portable folder, run the bundled helper with `--executable` pointing to that exact `XA Sweep.exe`; see [control-api.md](control-api.md). The current machine-readable verification record is kept separately in the source checkout at `docs/evidence/operational/readiness.json`; generated fixtures and local scan reports are not shipped.
