# XA Sweep

XA Sweep is a read-only Windows storage analyzer. Explore a drive by folder size, inspect project backups and duplicate findings, or review installed applications and running processes. Scans leave the selected files and processes untouched.

![XA Sweep showing storage usage in a fictional project](docs/screenshots/project.png)

## Build and run

From a Windows x64 checkout with the .NET 10 SDK installed, run the desktop app in PowerShell.

```powershell
dotnet run --project src/XASweep.App/XASweep.App.csproj -c Release
```

For a standalone Windows x64 package, install Python 3.12 or newer and Git, then run `python "1. build.py" --no-pause` from Windows PowerShell. Open `release\XA Sweep\XA Sweep.exe`. The release folder includes the runtime, operating notes, and licenses.

## Explore storage

- **Storage explorer** maps a selected folder or fixed drive. Select a folder to drill down and see its largest files.
- **AI projects** analyzes a project folder, shows backup and duplicate findings, and lets you inspect the comparison behind each finding. Manual folders work independently of the optional DevHub catalog.
- **Desktop review**, **Apps & uninstall**, and **Processes** show local inventories. Reported file sizes are logical bytes. A duplicate finding alone does not establish how much disk space could be recovered.

See the [testing guide](docs/testing.md) for a walkthrough and the [local control API](docs/control-api.md) for automation.

## License

XA Sweep is licensed under [AGPL-3.0-or-later](LICENSE).
