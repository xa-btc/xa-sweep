"""Authenticated, loopback-only XA Sweep analysis client. No deletion, uninstall, or process-kill controls."""
from __future__ import annotations

import argparse
from datetime import datetime, timezone
import http.client
import json
import os
from pathlib import Path
import re
import stat
import subprocess
import sys
import time
from typing import Any
from urllib.parse import urlencode, urlsplit
import uuid


def default_executable() -> Path:
    # Resolve only trusted install locations, independently of the API rendezvous.
    base = Path(__file__).resolve().parents[3]
    portable = base / "XA Sweep.exe"
    if portable.is_file():
        return portable
    checkout = base / "release" / "XA Sweep" / "XA Sweep.exe"
    if (base / "XASweep.sln").is_file():
        return checkout
    setting = Path(__file__).with_name("expected-executable.txt")
    if setting.is_file():
        configured = Path(setting.read_text(encoding="utf-8").strip())
        if configured.is_absolute():
            return configured
    return checkout


DEFAULT_EXECUTABLE = default_executable()
MAX_RESPONSE_BYTES = 16 * 1024 * 1024
TERMINAL_STATUSES = frozenset({"completed", "cancelled", "failed"})
UNFINISHED_VALIDATORS: list[subprocess.Popen] = []


class ControlError(RuntimeError):
    """A safe-to-display client or server failure."""


def reject_links(path: Path) -> None:
    """Reject a reparse point anywhere in an existing absolute path."""
    if not path.is_absolute():
        raise ControlError("Expected an absolute local path.")
    for current in (path, *path.parents):
        try:
            metadata = current.lstat()
        except OSError as exc:
            raise ControlError(f"Required local path is unavailable: {current}") from exc
        if stat.S_ISLNK(metadata.st_mode) or getattr(metadata, "st_file_attributes", 0) & 0x400:
            raise ControlError(f"Refusing a link or reparse point: {current}")


def parse_utc(value: Any) -> datetime:
    if not isinstance(value, str):
        raise ControlError("Expected a process timestamp string.")
    try:
        result = datetime.fromisoformat(value.replace("Z", "+00:00"))
    except ValueError as exc:
        raise ControlError("Invalid process timestamp.") from exc
    if result.tzinfo is None:
        raise ControlError("Process timestamp must include its UTC offset.")
    return result.astimezone(timezone.utc)


def validate_document(document: Any, expected_executable: Path) -> tuple[str, int]:
    if not isinstance(document, dict) or document.get("schemaVersion") != 1 or document.get("apiVersion") != "1":
        raise ControlError("Unsupported XA Sweep control rendezvous schema/API version.")
    origin = document.get("origin")
    if not isinstance(origin, str) or not re.fullmatch(r"http://127\.0\.0\.1:[0-9]{1,5}", origin):
        raise ControlError("Refusing a control origin that is not literal HTTP loopback.")
    try:
        port = urlsplit(origin).port
    except ValueError as exc:
        raise ControlError("Invalid control port.") from exc
    if not port or not 1 <= port <= 65535:
        raise ControlError("Invalid control port.")
    token = document.get("bearerToken")
    if not isinstance(token, str) or not re.fullmatch(r"[a-f0-9]{64}", token):
        raise ControlError("Invalid control token format.")
    process_id = document.get("processId")
    if isinstance(process_id, bool) or not isinstance(process_id, int) or process_id <= 0:
        raise ControlError("Invalid control process ID.")
    advertised = document.get("processPath")
    if not isinstance(advertised, str) or os.path.normcase(os.path.abspath(advertised)) != os.path.normcase(str(expected_executable.absolute())):
        raise ControlError("The rendezvous executable differs from the expected XA Sweep executable.")
    try:
        uuid.UUID(document["instanceId"])
    except (KeyError, TypeError, ValueError, AttributeError) as exc:
        raise ControlError("Invalid XA Sweep instance ID.") from exc
    parse_utc(document.get("processStartUtc"))
    parse_utc(document.get("createdUtc"))
    return "127.0.0.1", port


# No bearer token is passed to PowerShell, written to a command line, or returned.
# The same ACL contract is used by the host: current user, SYSTEM, Administrators.
WINDOWS_INSPECTION = r"""
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding $false
$identity = [System.Security.Principal.WindowsIdentity]::GetCurrent()
$trusted = @($identity.User.Value, 'S-1-5-18', 'S-1-5-32-544')
$items = @($env:XA_SWEEP_RENDEZVOUS, [System.IO.Path]::GetDirectoryName($env:XA_SWEEP_RENDEZVOUS))
foreach ($item in $items) {
    $acl = Get-Acl -LiteralPath $item
    $owner = $acl.GetOwner([System.Security.Principal.SecurityIdentifier]).Value
    if ($owner -notin $trusted) { throw 'Untrusted owner on XA Sweep control storage.' }
    $rules = @($acl.GetAccessRules($true, $true, [System.Security.Principal.SecurityIdentifier]))
    if ($rules.Count -eq 0) { throw 'Empty or unrestricted control storage ACL.' }
    foreach ($rule in $rules) {
        if ($rule.AccessControlType -eq [System.Security.AccessControl.AccessControlType]::Allow -and $rule.IdentityReference.Value -notin $trusted) {
            throw 'XA Sweep control storage grants access to another identity.'
        }
    }
}
$process = Get-Process -Id ([int]$env:XA_SWEEP_PROCESS_ID) -ErrorAction Stop
@{processId=$process.Id; processPath=$process.MainModule.FileName; processStartUtc=$process.StartTime.ToUniversalTime().ToString('o')} | ConvertTo-Json -Compress
"""


def verify_windows_identity(rendezvous: Path, document: dict[str, Any], expected_executable: Path) -> None:
    if os.name != "nt":
        raise ControlError("XA Sweep control is supported on Windows only.")
    reject_links(rendezvous)
    reject_links(expected_executable)
    environment = {key: value for key, value in os.environ.items() if key.casefold() != "psmodulepath"}
    environment["XA_SWEEP_RENDEZVOUS"] = str(rendezvous)
    environment["XA_SWEEP_PROCESS_ID"] = str(document["processId"])
    powershell = Path(os.environ.get("SystemRoot", r"C:\Windows")) / "System32/WindowsPowerShell/v1.0/powershell.exe"
    environment["PSModulePath"] = str(powershell.parent / "Modules")
    try:
        validator = subprocess.Popen(
            [str(powershell), "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", WINDOWS_INSPECTION],
            env=environment, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, encoding="utf-8", errors="replace",
            creationflags=subprocess.CREATE_NO_WINDOW,
        )
        try:
            output, _ = validator.communicate(timeout=15)
        except subprocess.TimeoutExpired as exc:
            UNFINISHED_VALIDATORS.append(validator)
            raise ControlError(f"Windows identity validation timed out. Validator PID {validator.pid} was left running; no request was sent to XA Sweep.") from exc
    except OSError as exc:
        raise ControlError("Could not validate XA Sweep's Windows process and control-file permissions.") from exc
    if validator.returncode != 0:
        # Avoid forwarding diagnostic text from any unexpected subprocess.
        raise ControlError("XA Sweep process or private control-file ACL validation failed. Restart the expected app and check its private control storage.")
    try:
        live = json.loads(output.lstrip("\ufeff"))
    except (ValueError, TypeError) as exc:
        raise ControlError("Windows process validation returned invalid metadata.") from exc
    if not isinstance(live, dict) or live.get("processId") != document["processId"]:
        raise ControlError("XA Sweep process identity changed.")
    if os.path.normcase(str(live.get("processPath", ""))) != os.path.normcase(str(expected_executable)):
        raise ControlError("The live process executable is not the expected XA Sweep application.")
    if parse_utc(live.get("processStartUtc")) != parse_utc(document["processStartUtc"]):
        raise ControlError("XA Sweep process start time changed; refusing a stale process ID.")


def read_rendezvous(rendezvous: Path, expected_executable: Path) -> dict[str, Any]:
    reject_links(rendezvous)
    try:
        with rendezvous.open("rb") as stream:
            payload = stream.read(16 * 1024 + 1)
        if len(payload) > 16 * 1024:
            raise ControlError("XA Sweep control rendezvous exceeds the size limit.")
        document = json.loads(payload.decode("utf-8-sig"))
    except (OSError, UnicodeError, ValueError) as exc:
        raise ControlError("Could not read XA Sweep control rendezvous. Open the expected XA Sweep application first.") from exc
    validate_document(document, expected_executable)
    verify_windows_identity(rendezvous, document, expected_executable)
    return document


class SweepClient:
    def __init__(self, document: dict[str, Any], expected_executable: Path, timeout: float = 10) -> None:
        self.host, self.port = validate_document(document, expected_executable)
        self.document = document
        self.timeout = timeout

    def redact(self, value: Any) -> Any:
        if isinstance(value, dict):
            return {key.replace(self.document["bearerToken"], "[redacted]"): ("[redacted]" if key.casefold() in {"bearertoken", "token", "authorization"} else self.redact(item)) for key, item in value.items()}
        if isinstance(value, list):
            return [self.redact(item) for item in value]
        if isinstance(value, str):
            return value.replace(self.document["bearerToken"], "[redacted]")
        return value

    def request(self, method: str, path: str, body: Any = None) -> Any:
        if method not in {"GET", "POST"} or not path.startswith("/") or path.startswith("//"):
            raise ControlError("Invalid control request.")
        payload = None if body is None else json.dumps(body, separators=(",", ":")).encode("utf-8")
        if payload is not None and len(payload) > 64 * 1024:
            raise ControlError("Control request exceeds the 64 KiB body limit.")
        headers = {"Authorization": f"Bearer {self.document['bearerToken']}", "Accept": "application/json"}
        if payload is not None:
            headers["Content-Type"] = "application/json"
        connection = http.client.HTTPConnection(self.host, self.port, timeout=self.timeout)
        try:
            # HTTPConnection does not use environment proxies or follow redirects.
            connection.request(method, path, body=payload, headers=headers)
            response = connection.getresponse()
            data = response.read(MAX_RESPONSE_BYTES + 1)
            if len(data) > MAX_RESPONSE_BYTES:
                raise ControlError("Control response exceeds the safety limit; use paginated findings.")
            if 300 <= response.status < 400:
                raise ControlError("Refusing a redirect from the local XA Sweep control service.")
            try:
                decoded = json.loads(data.decode("utf-8-sig"))
            except (UnicodeError, ValueError) as exc:
                raise ControlError(f"XA Sweep returned a non-JSON response (HTTP {response.status}).") from exc
            safe = self.redact(decoded)
            if not 200 <= response.status < 300:
                detail = safe.get("error") if isinstance(safe, dict) else None
                if isinstance(detail, dict):
                    message = f"{detail.get('code', 'request_failed')}: {detail.get('message', 'Request failed.')}"
                else:
                    message = "Request failed."
                raise ControlError(f"XA Sweep HTTP {response.status}: {message}")
            return safe
        except (OSError, http.client.HTTPException) as exc:
            qualifier = " The mutation outcome may be unknown; inspect state and the existing operation ID before taking another action. Do not automatically repeat this request." if method == "POST" else " Inspect the running app; do not start a replacement operation."
            raise ControlError("XA Sweep control connection failed or timed out." + qualifier) from exc
        finally:
            connection.close()

    def health(self) -> dict[str, Any]:
        result = self.request("GET", "/health")
        if not isinstance(result, dict) or result.get("status") != "ok" or result.get("apiVersion") != "1" or result.get("instanceId") != self.document["instanceId"] or result.get("processId") != self.document["processId"]:
            raise ControlError("XA Sweep health identity does not match the validated rendezvous.")
        return result

    def scan_status(self, operation_id: str) -> dict[str, Any]:
        return self._operation_status(operation_id, "/scan")

    def storage_status(self, operation_id: str) -> dict[str, Any]:
        return self._operation_status(operation_id, "/storage/scan")

    def _operation_status(self, operation_id: str, route: str) -> dict[str, Any]:
        result = self.request("GET", route + "?" + urlencode({"operationId": operation_id}))
        if not isinstance(result, dict) or result.get("operationId") != operation_id:
            raise ControlError("Scan response has a different operation ID; refusing to follow replacement work.")
        if result.get("status") not in TERMINAL_STATUSES | {"running"}:
            raise ControlError("Scan response has an unsupported status.")
        return result

    def wait(self, operation_id: str, seconds: float, interval: float, storage: bool = False) -> tuple[dict[str, Any], int]:
        deadline = time.monotonic() + seconds
        while True:
            result = self.storage_status(operation_id) if storage else self.scan_status(operation_id)
            if result["status"] in TERMINAL_STATUSES:
                return {"observationTimedOut": False, "operation": result}, 0
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                return {"observationTimedOut": True, "operation": result, "nextAction": "Poll this exact operationId again; the observation timeout did not cancel or restart it."}, 2
            time.sleep(min(interval, remaining))


def identifier(value: str) -> str:
    # IDs are opaque, but must remain one URL path/query component.
    if not re.fullmatch(r"[A-Za-z0-9_-]{1,128}", value):
        raise argparse.ArgumentTypeError("Use the exact returned identifier (letters, digits, hyphens, underscores).")
    return value


def project_identifier(value: str) -> str:
    if len(value) > 128 or not re.fullmatch(r"(?:devhub:[1-9][0-9]*|manual:[A-Fa-f0-9]{32})", value):
        raise argparse.ArgumentTypeError("Use the exact returned project ID: devhub:<positive integer> or manual:<32 hexadecimal characters>.")
    return value


def bounded_number(value: str) -> float:
    try:
        number = float(value)
    except ValueError as exc:
        raise argparse.ArgumentTypeError("Value must be a number of seconds.") from exc
    if not 0.1 <= number <= 30:
        raise argparse.ArgumentTypeError("Value must be between 0.1 and 30 seconds.")
    return number


def request_timeout(args: argparse.Namespace) -> float:
    if args.timeout is not None:
        return args.timeout
    return 30 if args.command == "desktop-refresh" else 10


def parser() -> argparse.ArgumentParser:
    result = argparse.ArgumentParser(description=__doc__)
    result.add_argument("--executable", type=Path, default=DEFAULT_EXECUTABLE, help="Exact expected XA Sweep executable path; defaults to the established release.")
    result.add_argument("--timeout", type=bounded_number, default=None, help="Per-request timeout, 0.1-30 seconds; defaults to 30 for desktop-refresh and 10 otherwise. No automatic retries.")
    commands = result.add_subparsers(dest="command", required=True)
    for command in ("health", "state", "projects", "import-devhub", "show", "shutdown", "drives"):
        commands.add_parser(command)
    add = commands.add_parser("add-project")
    add.add_argument("--name", required=True)
    add.add_argument("--path", required=True)
    for command in ("select", "scan"):
        commands.add_parser(command).add_argument("--project-id", type=project_identifier, required=True)
    commands.add_parser("storage-scan").add_argument("--path", required=True)
    commands.add_parser("page").add_argument("--name", choices=("overview", "storage", "projects", "desktop", "apps", "processes"), required=True)
    commands.add_parser("desktop-refresh").add_argument("--name", choices=("apps", "processes", "desktop"), required=True)
    for command in ("scan-status", "wait", "findings", "cancel", "export", "storage-status", "storage-wait", "storage-children", "storage-cancel"):
        child = commands.add_parser(command)
        child.add_argument("--operation-id", type=identifier, required=True)
        if command in {"wait", "storage-wait"}:
            child.add_argument("--seconds", type=bounded_number, default=30, help="Observation budget up to 30 seconds; does not cancel or restart the scan.")
            child.add_argument("--interval", type=bounded_number, default=1)
        elif command in {"findings", "storage-children"}:
            child.add_argument("--offset", type=int, default=0)
            child.add_argument("--limit", type=int, default=100)
            if command == "storage-children":
                child.add_argument("--path", help="Optional exact directory path within this storage operation.")
    return result


def execute(client: SweepClient, args: argparse.Namespace) -> tuple[Any, int]:
    command = args.command
    health = client.health()
    if command == "health":
        return health, 0
    if command in {"state", "projects"}:
        return client.request("GET", "/" + command), 0
    if command == "drives":
        return client.request("GET", "/storage/drives"), 0
    simple_posts = {"import-devhub": "/projects/import-devhub", "show": "/app/show", "shutdown": "/app/shutdown"}
    if command in simple_posts:
        return client.request("POST", simple_posts[command], {}), 0
    if command == "add-project":
        return client.request("POST", "/projects/manual", {"name": args.name, "path": args.path}), 0
    if command == "select":
        return client.request("POST", f"/projects/{args.project_id}/select", {}), 0
    if command == "scan":
        return client.request("POST", "/scan", {"projectId": args.project_id}), 0
    if command == "storage-scan":
        return client.request("POST", "/storage/scan", {"path": args.path}), 0
    if command in {"page", "desktop-refresh"}:
        return client.request("POST", "/app/page" if command == "page" else "/desktop/refresh", {"name": args.name}), 0
    if command == "scan-status":
        return client.scan_status(args.operation_id), 0
    if command == "storage-status":
        return client.storage_status(args.operation_id), 0
    if command in {"wait", "storage-wait"}:
        return client.wait(args.operation_id, args.seconds, args.interval, storage=command == "storage-wait")
    if command in {"findings", "storage-children"}:
        if args.offset < 0 or not 1 <= args.limit <= 500:
            raise ControlError("Pages require offset >= 0 and limit between 1 and 500.")
        query = {"operationId": args.operation_id, "offset": args.offset, "limit": args.limit}
        if command == "storage-children" and args.path is not None:
            query["path"] = args.path
        route = "/scan/findings" if command == "findings" else "/storage/children"
        response = client.request("GET", route + "?" + urlencode(query))
        if not isinstance(response, dict) or response.get("operationId") != args.operation_id:
            raise ControlError("Page response has a different operation ID.")
        return response, 0
    posts = {"cancel": "/scan/cancel", "export": "/report/export", "storage-cancel": "/storage/cancel"}
    if command in posts:
        return client.request("POST", posts[command], {"operationId": args.operation_id}), 0
    raise ControlError("Unsupported command.")


def main() -> int:
    args = parser().parse_args()
    try:
        if os.name != "nt" or not os.environ.get("LOCALAPPDATA"):
            raise ControlError("XA Sweep control requires Windows with LOCALAPPDATA available.")
        expected = args.executable.absolute()
        rendezvous = Path(os.environ["LOCALAPPDATA"]) / "XA Sweep" / "control.json"
        document = read_rendezvous(rendezvous, expected)
        client = SweepClient(document, expected, request_timeout(args))
        result, code = execute(client, args)
        print(json.dumps(client.redact(result), indent=2, ensure_ascii=True))
        return code
    except ControlError as exc:
        print(json.dumps({"error": str(exc)}, ensure_ascii=True), file=sys.stderr)
        return 1
    except KeyboardInterrupt:
        print(json.dumps({"error": "Observation interrupted. This did not cancel the app's operation; inspect its exact operation ID."}), file=sys.stderr)
        return 130


if __name__ == "__main__":
    raise SystemExit(main())
