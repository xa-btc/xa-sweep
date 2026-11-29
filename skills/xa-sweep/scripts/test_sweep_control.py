"""Fixture verification for the XA Sweep control helper; never contacts the live app."""
from __future__ import annotations

import contextlib
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import io
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import threading
import unittest
from unittest.mock import MagicMock, patch
from urllib.parse import parse_qs, urlsplit
import uuid

import sweep_control as control


TOKEN = "a" * 64
EXPECTED = Path(__file__).absolute()


def document(port: int = 12345) -> dict:
    return {
        "schemaVersion": 1,
        "apiVersion": "1",
        "origin": f"http://127.0.0.1:{port}",
        "processId": 2468,
        "processPath": str(EXPECTED),
        "processStartUtc": "2026-10-25T20:00:00.1234567Z",
        "instanceId": str(uuid.uuid4()),
        "bearerToken": TOKEN,
        "createdUtc": "2026-10-25T20:00:01Z",
    }


class FixtureServer(ThreadingHTTPServer):
    requests: list
    reply_status: int
    reply: dict
    redirect: str | None


class Handler(BaseHTTPRequestHandler):
    def log_message(self, format, *args):
        pass

    def do_GET(self):
        self.handle_request()

    def do_POST(self):
        self.handle_request()

    def handle_request(self):
        body = self.rfile.read(int(self.headers.get("Content-Length", "0")))
        self.server.requests.append({"method": self.command, "path": self.path, "headers": dict(self.headers), "body": json.loads(body) if body else None})
        self.send_response(self.server.reply_status)
        self.send_header("Content-Type", "application/json")
        if self.server.redirect:
            self.send_header("Location", self.server.redirect)
        payload = json.dumps(self.server.reply).encode()
        self.send_header("Content-Length", str(len(payload)))
        self.end_headers()
        self.wfile.write(payload)


@contextlib.contextmanager
def fixture(reply: dict, status: int = 200, redirect: str | None = None):
    server = FixtureServer(("127.0.0.1", 0), Handler)
    server.requests = []
    server.reply_status = status
    server.reply = reply
    server.redirect = redirect
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    try:
        yield server, control.SweepClient(document(server.server_port), EXPECTED, 1)
    finally:
        server.shutdown()
        server.server_close()
        thread.join(timeout=2)


class ControlHelperTests(unittest.TestCase):
    def test_command_specific_default_timeout_and_explicit_override(self):
        examples = (
            (["desktop-refresh", "--name", "desktop"], 30),
            (["desktop-refresh", "--name", "apps"], 30),
            (["state"], 10),
            (["storage-scan", "--path", r"C:\Projects"], 10),
            (["--timeout", "4", "desktop-refresh", "--name", "processes"], 4),
            (["--timeout", "25", "state"], 25),
        )
        for arguments, expected in examples:
            with self.subTest(arguments=arguments):
                args = control.parser().parse_args(arguments)
                self.assertEqual(control.request_timeout(args), expected)

    def test_rejects_nonlocal_or_ambiguous_origins(self):
        for origin in ("https://127.0.0.1:10", "http://localhost:10", "http://127.0.0.1:10/", "http://127.0.0.1:0", "http://127.0.0.1:99999", "http://127.0.0.1:10@evil.example", "http://127.0.0.1:10#bad"):
            with self.subTest(origin=origin):
                details = document()
                details["origin"] = origin
                with self.assertRaises(control.ControlError):
                    control.validate_document(details, EXPECTED)

    def test_rejects_mismatched_executable_and_bad_identity(self):
        for field, value in (("processPath", str(EXPECTED.parent / "other.exe")), ("processId", True), ("bearerToken", "short"), ("instanceId", "invalid"), ("processStartUtc", "2026-10-25T00:00:00")):
            with self.subTest(field=field):
                details = document()
                details[field] = value
                with self.assertRaises(control.ControlError):
                    control.validate_document(details, EXPECTED)

    def test_http_auth_and_redaction_do_not_use_proxy(self):
        with fixture({"bearerToken": TOKEN, "message": "do not print " + TOKEN, TOKEN: "secret key"}) as (server, client):
            with patch.dict("os.environ", {"HTTP_PROXY": "http://invalid.invalid:1", "http_proxy": "http://invalid.invalid:1"}):
                response = client.request("GET", "/state")
            self.assertNotIn(TOKEN, json.dumps(response))
            self.assertEqual(server.requests[0]["headers"]["Authorization"], "Bearer " + TOKEN)
            self.assertEqual(server.requests[0]["headers"]["Host"], f"127.0.0.1:{server.server_port}")
            self.assertNotIn("Origin", server.requests[0]["headers"])

    def test_redirect_is_never_followed(self):
        with fixture({}, 302, "http://invalid.invalid/steal") as (server, client):
            with self.assertRaisesRegex(control.ControlError, "redirect"):
                client.request("GET", "/health")
            self.assertEqual(len(server.requests), 1)

    def test_error_token_is_redacted(self):
        with fixture({"error": {"code": "bad", "message": TOKEN}}, 409) as (_, client):
            with self.assertRaises(control.ControlError) as caught:
                client.request("POST", "/scan", {"projectId": "one"})
            self.assertNotIn(TOKEN, str(caught.exception))
            self.assertIn("HTTP 409", str(caught.exception))

    def test_health_requires_same_instance(self):
        with fixture({"status": "ok", "apiVersion": "1", "processId": 2468, "instanceId": str(uuid.uuid4())}) as (_, client):
            with self.assertRaisesRegex(control.ControlError, "identity"):
                client.health()

    def test_poll_requires_exact_operation(self):
        with fixture({"operationId": "replacement", "status": "completed"}) as (_, client):
            with self.assertRaisesRegex(control.ControlError, "different operation ID"):
                client.scan_status("original")

    def test_observation_timeout_only_polls_original_id(self):
        with fixture({"operationId": "original", "status": "running"}) as (server, client):
            result, code = client.wait("original", 0.02, 0.01)
            self.assertEqual(code, 2)
            self.assertTrue(result["observationTimedOut"])
            self.assertTrue(all(request["method"] == "GET" and request["path"] == "/scan?operationId=original" for request in server.requests))

    def test_terminal_failed_scan_is_preserved(self):
        with fixture({"operationId": "original", "status": "failed", "error": "scan failed"}) as (server, client):
            result, code = client.wait("original", 1, 0.1)
            self.assertEqual(code, 0)
            self.assertFalse(result["observationTimedOut"])
            self.assertEqual(result["operation"]["status"], "failed")
            self.assertEqual(len(server.requests), 1)

    def test_readonly_storage_and_desktop_commands_dispatch_to_expected_routes(self):
        commands = (
            (["drives"], "GET", "/storage/drives", None),
            (["storage-scan", "--path", r"C:\Projects"], "POST", "/storage/scan", {"path": r"C:\Projects"}),
            (["storage-status", "--operation-id", "storage_one"], "GET", "/storage/scan?operationId=storage_one", None),
            (["storage-cancel", "--operation-id", "storage_one"], "POST", "/storage/cancel", {"operationId": "storage_one"}),
            (["page", "--name", "storage"], "POST", "/app/page", {"name": "storage"}),
            (["desktop-refresh", "--name", "apps"], "POST", "/desktop/refresh", {"name": "apps"}),
        )
        with fixture({"operationId": "storage_one", "status": "completed"}) as (server, client):
            with patch.object(client, "health", return_value={}):
                for arguments, method, path, body in commands:
                    with self.subTest(command=arguments[0]):
                        control.execute(client, control.parser().parse_args(arguments))
                        self.assertEqual(server.requests[-1]["method"], method)
                        self.assertEqual(server.requests[-1]["path"], path)
                        self.assertEqual(server.requests[-1]["body"], body)

    def test_storage_child_paging_preserves_path_and_exact_handle(self):
        with fixture({"operationId": "storage_one", "items": []}) as (server, client):
            with patch.object(client, "health", return_value={}):
                args = control.parser().parse_args(["storage-children", "--operation-id", "storage_one", "--path", r"C:\Projects\A & B", "--offset", "15", "--limit", "25"])
                control.execute(client, args)
            parsed = urlsplit(server.requests[-1]["path"])
            self.assertEqual(parsed.path, "/storage/children")
            self.assertEqual(parse_qs(parsed.query), {"operationId": ["storage_one"], "path": [r"C:\Projects\A & B"], "offset": ["15"], "limit": ["25"]})
            server.reply = {"operationId": "replaced", "items": []}
            with patch.object(client, "health", return_value={}), self.assertRaisesRegex(control.ControlError, "different operation ID"):
                control.execute(client, args)

    def test_storage_wait_stays_in_storage_family_and_never_restarts(self):
        with fixture({"operationId": "storage_one", "status": "running"}) as (server, client):
            result, code = client.wait("storage_one", 0.02, 0.01, storage=True)
            self.assertEqual(code, 2)
            self.assertTrue(result["observationTimedOut"])
            self.assertTrue(all(request["method"] == "GET" and request["path"] == "/storage/scan?operationId=storage_one" for request in server.requests))
            server.reply = {"operationId": "project_replacement", "status": "completed"}
            with self.assertRaisesRegex(control.ControlError, "different operation ID"):
                client.storage_status("storage_one")

    def test_real_catalog_project_ids_are_preserved_for_select_and_scan(self):
        for project_id in ("devhub:2", "manual:6a5afeaeb2e64645a9521396e56b3395"):
            with self.subTest(project_id=project_id), fixture({"id": project_id}) as (server, client):
                with patch.object(client, "health", return_value={}):
                    for command in ("select", "scan"):
                        args = control.parser().parse_args([command, "--project-id", project_id])
                        control.execute(client, args)
                self.assertEqual(server.requests[0]["path"], f"/projects/{project_id}/select")
                self.assertEqual(server.requests[0]["body"], {})
                self.assertEqual(server.requests[1]["path"], "/scan")
                self.assertEqual(server.requests[1]["body"], {"projectId": project_id})

    def test_project_id_routes_remain_bounded_and_operation_ids_stay_strict(self):
        for project_id in ("devhub:0", "devhub:-1", "devhub:2/select", "devhub:2?other=1", "devhub:2%2fselect", "manual:bad", "devhub:" + "1" * 128):
            with self.subTest(project_id=project_id), self.assertRaises(control.argparse.ArgumentTypeError):
                control.project_identifier(project_id)
        with contextlib.redirect_stderr(io.StringIO()), self.assertRaises(SystemExit):
            control.parser().parse_args(["scan-status", "--operation-id", "devhub:2"])

    def test_no_cleanup_execute_command(self):
        for command in ("review", "delete", "recycle", "cleanup-execute", "purge", "uninstall", "kill"):
            with contextlib.redirect_stderr(io.StringIO()), self.assertRaises(SystemExit):
                control.parser().parse_args([command])

    def test_invalid_pages_and_destructive_desktop_actions_are_rejected(self):
        for arguments in (["page", "--name", "cleanup"], ["desktop-refresh", "--name", "kill"], ["desktop-refresh", "--name", "uninstall"]):
            with contextlib.redirect_stderr(io.StringIO()), self.assertRaises(SystemExit):
                control.parser().parse_args(arguments)
        client = control.SweepClient(document(), EXPECTED)
        with patch.object(client, "health", return_value={}), patch.object(client, "request") as request:
            for command in ("findings", "storage-children"):
                args = control.parser().parse_args([command, "--operation-id", "operation", "--limit", "501"])
                with self.assertRaises(control.ControlError):
                    control.execute(client, args)
            request.assert_not_called()

    def test_connection_failure_never_retries_mutation(self):
        client = control.SweepClient(document(), EXPECTED)
        with patch.object(control.http.client.HTTPConnection, "request", side_effect=ConnectionError("bad")) as request:
            with self.assertRaisesRegex(control.ControlError, "outcome may be unknown"):
                client.request("POST", "/scan", {"projectId": "one"})
            self.assertEqual(request.call_count, 1)

    def test_process_reuse_is_rejected(self):
        details = document()
        live = {"processId": details["processId"], "processPath": str(EXPECTED), "processStartUtc": "2026-10-25T20:00:02Z"}
        validator = MagicMock(returncode=0)
        validator.communicate.return_value = (json.dumps(live), "")
        with patch.object(control, "reject_links"), patch.object(control.subprocess, "Popen", return_value=validator):
            with self.assertRaisesRegex(control.ControlError, "start time changed"):
                control.verify_windows_identity(EXPECTED, details, EXPECTED)

    def test_windows_validation_timeout_does_not_terminate_its_child(self):
        validator = MagicMock(pid=12345)
        validator.communicate.side_effect = subprocess.TimeoutExpired("powershell", 15)
        with patch.object(control, "reject_links"), patch.object(control.subprocess, "Popen", return_value=validator), patch.object(control, "UNFINISHED_VALIDATORS", []), self.assertRaisesRegex(control.ControlError, "PID 12345 was left running"):
            control.verify_windows_identity(EXPECTED, document(), EXPECTED)
        validator.kill.assert_not_called()
        validator.terminate.assert_not_called()

    @unittest.skipUnless(os.name == "nt", "Windows process and DACL integration fixture")
    def test_live_windows_process_and_private_acl(self):
        with contextlib.nullcontext(tempfile.mkdtemp(prefix="xa-sweep-client-retained-")) as directory:
            fixture_directory = Path(directory) / "private"
            fixture_directory.mkdir()
            rendezvous = fixture_directory / "control.json"
            rendezvous.write_text("{}", encoding="utf-8")
            environment = {key: value for key, value in os.environ.items() if key.casefold() != "psmodulepath"}
            environment["XA_SWEEP_FIXTURE_DIR"] = str(fixture_directory)
            environment["XA_SWEEP_FIXTURE_FILE"] = str(rendezvous)
            environment["XA_SWEEP_FIXTURE_PID"] = str(os.getpid())
            setup = r"""
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding $false
$sid = [System.Security.Principal.WindowsIdentity]::GetCurrent().User
foreach ($item in @($env:XA_SWEEP_FIXTURE_DIR, $env:XA_SWEEP_FIXTURE_FILE)) {
    $acl = Get-Acl -LiteralPath $item
    $acl.SetAccessRuleProtection($true, $false)
    $rule = New-Object System.Security.AccessControl.FileSystemAccessRule($sid, 'FullControl', 'Allow')
    $acl.AddAccessRule($rule)
    Set-Acl -LiteralPath $item -AclObject $acl
}
(Get-Process -Id ([int]$env:XA_SWEEP_FIXTURE_PID)).StartTime.ToUniversalTime().ToString('o')
"""
            powershell = Path(os.environ["SystemRoot"]) / "System32/WindowsPowerShell/v1.0/powershell.exe"
            environment["PSModulePath"] = str(powershell.parent / "Modules")
            validator = subprocess.Popen([str(powershell), "-NoProfile", "-NonInteractive", "-Command", setup], env=environment, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
            output, error = validator.communicate(timeout=15)
            self.assertEqual(validator.returncode, 0, error)
            details = document()
            details.update(processId=os.getpid(), processPath=str(Path(sys.executable).absolute()), processStartUtc=output.strip())
            control.verify_windows_identity(rendezvous, details, Path(sys.executable).absolute())
            loosen = r"""
$ErrorActionPreference = 'Stop'
$acl = [System.IO.File]::GetAccessControl($env:XA_SWEEP_FIXTURE_FILE, [System.Security.AccessControl.AccessControlSections]::Access)
$sid = New-Object System.Security.Principal.SecurityIdentifier('S-1-1-0')
$rule = New-Object System.Security.AccessControl.FileSystemAccessRule($sid, 'Read', 'Allow')
$acl.AddAccessRule($rule)
[System.IO.File]::SetAccessControl($env:XA_SWEEP_FIXTURE_FILE, $acl)
"""
            validator = subprocess.Popen([str(powershell), "-NoProfile", "-NonInteractive", "-Command", loosen], env=environment, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
            output, error = validator.communicate(timeout=15)
            self.assertEqual(validator.returncode, 0, error)
            with self.assertRaisesRegex(control.ControlError, "ACL validation failed"):
                control.verify_windows_identity(rendezvous, details, Path(sys.executable).absolute())


if __name__ == "__main__":
    unittest.main()
