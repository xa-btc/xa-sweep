import contextlib
import importlib.util
import io
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import MagicMock, patch

from build_support import processes

ROOT = Path(__file__).absolute().parents[1]
spec = importlib.util.spec_from_file_location("sweep_build", ROOT / "1. build.py")
build = importlib.util.module_from_spec(spec)
spec.loader.exec_module(build)


class BuildTests(unittest.TestCase):
    def test_dry_run_does_not_write_or_start_build_tools(self):
        with patch.object(sys, "argv", ["1. build.py", "--dry-run", "--no-pause"]), patch.object(build, "snapshot") as snapshot, patch.object(build, "run") as run, contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(build.main(), 0)
            snapshot.assert_not_called()
            run.assert_not_called()

    def test_status_plain_when_redirected(self):
        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            build.status("test status", "green")
        self.assertEqual(output.getvalue(), "test status\n")

    def test_subprocess_failure_propagates_without_shell(self):
        child = MagicMock(pid=12345)
        child.wait.return_value = child.poll.return_value = 9
        identity = {"processId": 12345, "processPath": r"C:\Tools\fixture.exe", "processStartFileTime": 1}
        with patch.object(build, "ensure_no_recorded_tool"), patch.object(build, "write_tool_state"), patch.object(build, "process_identity", return_value=identity), patch.object(build.subprocess, "Popen", return_value=child) as popen, contextlib.redirect_stdout(io.StringIO()):
            with self.assertRaises(subprocess.CalledProcessError):
                build.run(["fixture", "argument with spaces"], timeout=5)
        self.assertEqual(popen.call_args.kwargs, {"cwd": ROOT})
        child.wait.assert_called_once_with(timeout=5)
        child.kill.assert_not_called()
        child.terminate.assert_not_called()

    def test_timeout_records_live_identity_and_never_terminates_child(self):
        child = MagicMock(pid=12345)
        child.wait.side_effect = subprocess.TimeoutExpired("fixture", 5)
        child.poll.return_value = None
        identity = {"processId": 12345, "processPath": r"C:\Tools\fixture.exe", "processStartFileTime": 123456}
        records = []
        with patch.object(build, "ensure_no_recorded_tool"), patch.object(build, "write_tool_state", side_effect=lambda record: records.append(dict(record))), patch.object(build, "process_identity", return_value=identity), patch.object(build.subprocess, "Popen", return_value=child), patch.object(build, "UNFINISHED_TOOLS", []), contextlib.redirect_stdout(io.StringIO()):
            with self.assertRaisesRegex(RuntimeError, "PID 12345 is left running"):
                build.run(["fixture"], timeout=5)
        self.assertEqual(records[-1]["status"], "observation_stopped")
        self.assertEqual(records[-1]["processStartFileTime"], 123456)
        self.assertEqual(records[-1]["processPath"], identity["processPath"])
        child.kill.assert_not_called()
        child.terminate.assert_not_called()

    def test_recorded_live_tool_blocks_rebuild_but_reused_pid_does_not(self):
        root = Path(tempfile.mkdtemp(prefix="xa-sweep-build-state-retained-"))
        record = {"schemaVersion": 1, "status": "observation_stopped", "processId": 12345, "processPath": r"C:\Tools\fixture.exe", "processStartFileTime": 123456}
        with patch.object(build, "ROOT", root):
            build.write_tool_state(record)
            with patch.object(build, "process_identity", return_value=record), self.assertRaisesRegex(RuntimeError, "still running"):
                build.ensure_no_recorded_tool()
            with patch.object(build, "process_identity", return_value={**record, "processStartFileTime": 999999}):
                build.ensure_no_recorded_tool()
            self.assertEqual(json.loads((root / "build/active-build-tool.json").read_text())["status"], "observation_stopped")

    def test_running_release_guard_is_exact_and_probe_errors_fail_closed(self):
        executable = ROOT / "release/XA Sweep/XA Sweep.exe"
        with patch.object(processes, "named_processes", return_value=[{"processId": 1, "processPath": str(executable), "processStartFileTime": 1}]), self.assertRaisesRegex(RuntimeError, "exact XA Sweep release"):
            processes.require_release_stopped(executable)
        with patch.object(processes, "named_processes", return_value=[{"processId": 1, "processPath": r"C:\Other\XA Sweep.exe", "processStartFileTime": 1}]):
            processes.require_release_stopped(executable)
        with patch.object(processes, "named_processes", side_effect=PermissionError("unknown process identity")), self.assertRaises(PermissionError):
            processes.require_release_stopped(executable)

    def test_preflight_stops_before_backup_or_generation(self):
        root = Path(tempfile.mkdtemp(prefix="xa-sweep-preflight-retained-"))
        with patch.object(build, "ROOT", root), patch.object(sys, "argv", ["1. build.py", "--no-pause"]), patch.object(build.shutil, "which", return_value="dotnet"), patch.object(build, "require_release_stopped", side_effect=RuntimeError("release is running")), patch.object(build, "snapshot") as snapshot, patch.object(build, "build_release") as publish, contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(build.main(), 1)
            snapshot.assert_not_called()
            publish.assert_not_called()

    @unittest.skipUnless(os.name == "nt", "Windows process identity")
    def test_native_process_probe_identifies_current_process_without_mutation(self):
        identity = processes.process_identity(os.getpid())
        self.assertIsNotNone(identity)
        self.assertEqual(identity["processId"], os.getpid())
        self.assertEqual(os.path.normcase(identity["processPath"]), os.path.normcase(sys.executable))
        self.assertGreater(identity["processStartFileTime"], 0)
        self.assertIn(os.getpid(), [item["processId"] for item in processes.named_processes(Path(sys.executable).name)])

    @unittest.skipUnless(os.name == "nt", "Windows process lifetime")
    def test_real_timeout_blocks_overlap_until_child_exits_naturally(self):
        root = Path(tempfile.mkdtemp(prefix="xa-sweep-lifetime-retained-"))
        with patch.object(build, "ROOT", root), patch.object(build, "UNFINISHED_TOOLS", []), contextlib.redirect_stdout(io.StringIO()):
            with self.assertRaisesRegex(RuntimeError, "left running"):
                build.run([sys.executable, "-B", "-c", "import time; time.sleep(1.5)"], timeout=0.01)
            child = build.UNFINISHED_TOOLS[-1]
            with self.assertRaisesRegex(RuntimeError, "still running"):
                build.ensure_no_recorded_tool()
            self.assertEqual(child.wait(timeout=5), 0)
            build.ensure_no_recorded_tool()
            record = json.loads((root / "build/active-build-tool.json").read_text())
            self.assertEqual(record["processId"], child.pid)
            self.assertGreater(record["processStartFileTime"], 0)
            self.assertEqual(record["processPath"].casefold(), sys.executable.casefold())

    @unittest.skipUnless(os.name == "nt", "Windows build lock")
    def test_build_lock_blocks_overlap_and_reuses_one_lock_file(self):
        root = Path(tempfile.mkdtemp(prefix="xa-sweep-lock-retained-"))
        with patch.object(build, "ROOT", root):
            with build.exclusive_build():
                with self.assertRaisesRegex(RuntimeError, "Another XA Sweep build"):
                    with build.exclusive_build():
                        self.fail("Concurrent launcher acquired the lock.")
            with build.exclusive_build():
                self.assertEqual((root / "build/build.lock").stat().st_size, 1)
