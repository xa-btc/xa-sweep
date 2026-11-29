############################################################################################################################
#
# XA Sweep build launcher
# Build the standalone Windows project storage analyzer.
#
# Stores source and document bytes once in content-addressed recovery objects.
# Runs regression tests before publishing one portable, self-contained application.
#
# Core Features:
# • Verified incremental source/document backups
# • Colored Backup -> Test -> Publish stages
# • Fixed publish directory without automatic ZIP or release backup duplication
# • Dry-run preview, bounded subprocess failures and crash logging
#
# Important Note: This script builds XA Sweep only; no scanned project is changed.
# Created by: XA
# Last Updated: 2026-10-25 12:00:00
#
# ## Release Notes ##
# v0.1 - Initial standalone build and deduplicated recovery workflow.
#
############################################################################################################################
from __future__ import annotations

import argparse
from contextlib import contextmanager
from datetime import datetime
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import traceback

from build_support.backup import reject_links, snapshot
from build_support.processes import process_identity, require_release_stopped, same_identity
from build_support.release import package_release

ROOT = Path(__file__).absolute().parent
UNFINISHED_TOOLS: list[subprocess.Popen] = []


def status(message: str, color: str = "blue") -> None:
    colors = {"blue": "94", "green": "92", "orange": "93", "red": "91"}
    print(f"\033[{colors[color]}m{message}\033[0m" if sys.stdout.isatty() else message, flush=True)


def run(arguments: list[str], timeout: int = 900) -> None:
    status("  " + subprocess.list2cmdline(arguments))
    ensure_no_recorded_tool()
    # A crash between launch and identity capture must also fail closed next time.
    write_tool_state({"schemaVersion": 1, "status": "launch_pending", "arguments": arguments})
    # Inherit output directly: no unbounded stdout/stderr capture in Python.
    # Popen.wait does not terminate a child when its observation times out.
    try:
        process = subprocess.Popen(arguments, cwd=ROOT)
    except OSError:
        write_tool_state({"schemaVersion": 1, "status": "completed", "launchFailed": True, "arguments": arguments})
        raise
    try:
        identity = process_identity(process.pid)
        if identity is None:
            code = process.wait(timeout=timeout)
            write_tool_state({"schemaVersion": 1, "status": "completed", "processId": process.pid, "exitCode": code, "arguments": arguments})
            if code != 0:
                raise subprocess.CalledProcessError(code, arguments)
            return
        record = {"schemaVersion": 1, "status": "running", **identity, "arguments": arguments}
        write_tool_state(record)
        try:
            code = process.wait(timeout=timeout)
        except (subprocess.TimeoutExpired, KeyboardInterrupt):
            record["status"] = "observation_stopped"
            write_tool_state(record)
            UNFINISHED_TOOLS.append(process)
            raise RuntimeError(f"Build observation stopped. Tool PID {process.pid} is left running: {identity['processPath']} (start FILETIME {identity['processStartFileTime']}). Do not restart the build while it remains active.")
        record.update(status="completed", exitCode=code)
        write_tool_state(record)
        if code != 0:
            raise subprocess.CalledProcessError(code, arguments)
    except BaseException:
        if process.poll() is None and process not in UNFINISHED_TOOLS:
            UNFINISHED_TOOLS.append(process)
        raise


def tool_state_path() -> Path:
    folder = ROOT / "build"
    reject_links(folder)
    folder.mkdir(exist_ok=True)
    path = folder / "active-build-tool.json"
    reject_links(path)
    return path


def write_tool_state(record: dict) -> None:
    with tool_state_path().open("w", encoding="utf-8") as output:
        json.dump(record, output, indent=2)
        output.write("\n")
        output.flush()
        os.fsync(output.fileno())


def ensure_no_recorded_tool() -> None:
    path = ROOT / "build" / "active-build-tool.json"
    reject_links(path)
    if not path.exists():
        return
    if path.stat().st_size > 64 * 1024:
        raise RuntimeError("Build process metadata exceeds its limit; inspect build/active-build-tool.json.")
    record = json.loads(path.read_text(encoding="utf-8"))
    if not isinstance(record, dict) or record.get("schemaVersion") != 1 or record.get("status") not in {"launch_pending", "running", "observation_stopped", "completed"}:
        raise RuntimeError("Build process metadata is invalid; inspect build/active-build-tool.json.")
    if record["status"] == "launch_pending":
        raise RuntimeError("A previous build stopped before tool identity was recorded. Inspect build/active-build-tool.json and running tools before starting another build.")
    if record["status"] == "completed":
        return
    if type(record.get("processId")) is not int or record["processId"] <= 0 or type(record.get("processStartFileTime")) is not int or record["processStartFileTime"] <= 0 or not isinstance(record.get("processPath"), str) or not Path(record["processPath"]).is_absolute():
        raise RuntimeError("Recorded build process identity is invalid; build refused.")
    current = process_identity(record["processId"])
    if current is not None and same_identity(current, record):
        raise RuntimeError(f"Recorded build tool PID {record['processId']} is still running: {record['processPath']}. It has not been terminated; wait for it to exit before rebuilding.")


@contextmanager
def exclusive_build():
    import msvcrt
    path = ROOT / "build" / "build.lock"
    reject_links(path)
    path.parent.mkdir(exist_ok=True)
    with path.open("a+b") as lock:
        if lock.tell() == 0:
            lock.write(b"\0")
            lock.flush()
        lock.seek(0)
        try:
            msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
        except OSError as error:
            raise RuntimeError("Another XA Sweep build launcher holds the build lock.") from error
        try:
            yield
        finally:
            lock.seek(0)
            msvcrt.locking(lock.fileno(), msvcrt.LK_UNLCK, 1)


def reject_publish_links(destination: Path) -> None:
    reject_links(destination)
    if destination.exists():
        for directory, folders, files in os.walk(destination, followlinks=False, onerror=lambda error: (_ for _ in ()).throw(error)):
            for name in folders + files:
                reject_links(Path(directory) / name)


def main() -> int:
    parser = argparse.ArgumentParser(description="Backup -> Test -> Build XA Sweep")
    parser.add_argument("--no-pause", action="store_true")
    parser.add_argument("--dry-run", action="store_true")
    args = parser.parse_args()
    try:
        reject_links(ROOT)
        if args.dry_run:
            status("[PREVIEW] Read-only: content-addressed backup -> regression tests -> single-file publish")
            status(f"[PREVIEW] Output: {ROOT / 'release' / 'XA Sweep'}")
            return 0
        if shutil.which("dotnet") is None:
            raise RuntimeError("Install the .NET 10 SDK, then rerun this build.")
        destination = ROOT / "release" / "XA Sweep"
        reject_publish_links(destination)
        ensure_no_recorded_tool()
        require_release_stopped(destination / "XA Sweep.exe")
        with exclusive_build():
            return build_release(destination)
    except KeyboardInterrupt:
        status("Build cancelled.", "orange")
        return 130
    except Exception:
        details = traceback.format_exc()
        status(details, "red")
        log = ROOT / f"crash_log_{datetime.now():%Y-%m-%d_%H-%M-%S_%f}.log"
        try:
            with log.open("x", encoding="utf-8") as output:
                output.write(details)
            status(f"Crash log: {log}", "orange")
        except OSError as error:
            status(f"Could not write crash log: {error}", "orange")
        return 1
    finally:
        if not args.no_pause and sys.stdin.isatty() and sys.stdout.isatty():
            try:
                input("\nPress Enter to close...")
            except (EOFError, KeyboardInterrupt):
                pass


def build_release(destination: Path) -> int:
    # Recheck inside the launcher lock before generating backup/build output.
    ensure_no_recorded_tool()
    require_release_stopped(destination / "XA Sweep.exe")
    status("[1/4] Backup source and docs (unchanged bytes reused)")
    manifest, objects, created = snapshot(ROOT)
    status(f"  {objects} new objects; {'new' if created else 'reused'} snapshot: {manifest.name}", "green")
    status("[2/4] Generate XS application icon")
    run(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(ROOT / "tools" / "make_icon.ps1")])
    status("[3/4] Regression tests")
    run([sys.executable, "-B", "-m", "unittest", "discover", "-s", "tests", "-p", "test_*.py", "-v"])
    run([sys.executable, "-B", "-m", "unittest", "discover", "-s", "skills/xa-sweep/scripts", "-p", "test_*.py", "-v"])
    run(["dotnet", "test", "tests/XASweep.Tests.csproj", "-c", "Release", "--nologo", "--logger", "trx;LogFileName=core-tests.trx", "--results-directory", "tests/results"])
    run(["dotnet", "test", "tests-control/XASweep.Control.Tests.csproj", "-c", "Release", "--nologo", "--logger", "trx;LogFileName=control-tests.trx", "--results-directory", "tests/results"])
    run(["dotnet", "test", "tests-desktop/XASweep.Desktop.Tests.csproj", "-c", "Release", "--nologo", "--logger", "trx;LogFileName=desktop-tests.trx", "--results-directory", "tests/results"])
    status("[4/4] Publish standalone Windows x64 application")
    reject_publish_links(destination)
    destination.mkdir(parents=True, exist_ok=True)
    require_release_stopped(destination / "XA Sweep.exe")
    run(["dotnet", "publish", "src/XASweep.App/XASweep.App.csproj", "-c", "Release", "-r", "win-x64", "--self-contained", "true", "-p:PublishSingleFile=true", "-p:IncludeNativeLibrariesForSelfExtract=true", "-p:DebugType=none", "--nologo", "-o", str(destination)])
    executable = destination / "XA Sweep.exe"
    if not executable.is_file() or executable.stat().st_size < 1024 * 1024:
        raise RuntimeError("Expected standalone executable is missing.")
    release = package_release(ROOT, destination, manifest)
    status(f"BUILD SUCCESS: {executable} ({release['version']}, SHA-256 {release['executable']['sha256']})", "green")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
