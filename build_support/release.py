"""Deterministic standalone release metadata and canonical shipping documents."""
from __future__ import annotations

import ctypes
from ctypes import wintypes
import hashlib
import json
import os
from pathlib import Path
import re
import struct

from build_support.backup import digest, reject_links, source_files


BINARY_SUFFIXES = {".exe", ".dll", ".pdb", ".so", ".dylib", ".o", ".obj", ".lib", ".a", ".class", ".jar", ".zip", ".7z", ".tar", ".gz", ".ico", ".png", ".jpg", ".jpeg", ".gif", ".bin", ".dat", ".db", ".sqlite", ".sqlite3"}
SHIPPING_FILES = (
    "README.md",
    "LICENSE",
    "docs/screenshots/project.png",
    "changelog.txt",
    "docs/control-api.md",
    "docs/desktop-inventory.md",
    "docs/development.md",
    "docs/devhub-import.md",
    "docs/verification.md",
    "docs/testing.md",
    "docs/space-review.md",
    "skills/xa-sweep/SKILL.md",
    "skills/xa-sweep/scripts/sweep_control.py",
    "skills/xa-sweep/agents/openai.yaml",
)


def file_versions(executable: Path) -> dict[str, str]:
    """Read the PE version resource used by Windows FileVersionInfo."""
    if os.name != "nt":
        raise RuntimeError("Release version inspection requires Windows.")
    native = ctypes.WinDLL("version", use_last_error=True)
    native.GetFileVersionInfoSizeW.argtypes = [wintypes.LPCWSTR, ctypes.POINTER(wintypes.DWORD)]
    native.GetFileVersionInfoSizeW.restype = wintypes.DWORD
    native.GetFileVersionInfoW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD, wintypes.LPVOID]
    native.GetFileVersionInfoW.restype = wintypes.BOOL
    native.VerQueryValueW.argtypes = [wintypes.LPCVOID, wintypes.LPCWSTR, ctypes.POINTER(wintypes.LPVOID), ctypes.POINTER(wintypes.UINT)]
    native.VerQueryValueW.restype = wintypes.BOOL
    ignored = wintypes.DWORD()
    size = native.GetFileVersionInfoSizeW(str(executable), ctypes.byref(ignored))
    if not size or size > 1024 * 1024:
        raise RuntimeError("Published executable has missing or oversized version metadata.")
    buffer = ctypes.create_string_buffer(size)
    if not native.GetFileVersionInfoW(str(executable), 0, size, buffer):
        raise OSError(ctypes.get_last_error(), "Could not read published executable version metadata.")
    value, length = wintypes.LPVOID(), wintypes.UINT()
    if not native.VerQueryValueW(buffer, r"\VarFileInfo\Translation", ctypes.byref(value), ctypes.byref(length)) or length.value < 4:
        raise RuntimeError("Published executable has no version translation table.")
    translation = ctypes.string_at(value, length.value)
    result = {}
    for language, codepage in struct.iter_unpack("<HH", translation[:len(translation) // 4 * 4]):
        for field in ("ProductVersion", "FileVersion"):
            query = f"\\StringFileInfo\\{language:04x}{codepage:04x}\\{field}"
            if native.VerQueryValueW(buffer, query, ctypes.byref(value), ctypes.byref(length)) and length.value:
                result[field] = ctypes.wstring_at(value, length.value).rstrip("\0")
        if all(result.get(field) for field in ("ProductVersion", "FileVersion")):
            return result
    raise RuntimeError("Published executable has no complete product/file version strings.")


def source_identity(inventory: dict[str, str]) -> dict:
    filtered = {path: checksum for path, checksum in inventory.items() if Path(path).suffix.casefold() not in BINARY_SUFFIXES}
    encoded = json.dumps(filtered, sort_keys=True, separators=(",", ":"), ensure_ascii=True).encode("utf-8")
    return {"sha256": hashlib.sha256(encoded).hexdigest(), "files": len(filtered), "description": "Sorted relative source/document paths and SHA-256 values; generated output and binary files excluded."}


def _write_if_changed(destination: Path, content: bytes) -> None:
    reject_links(destination)
    destination.parent.mkdir(parents=True, exist_ok=True)
    if destination.exists() and destination.read_bytes() == content:
        return
    with destination.open("wb") as output:
        output.write(content)
        output.flush()
        os.fsync(output.fileno())


def package_release(root: Path, destination: Path, snapshot_manifest: Path) -> dict:
    executable = destination / "XA Sweep.exe"
    reject_links(executable)
    versions = file_versions(executable)
    expected = json.loads(snapshot_manifest.read_text(encoding="utf-8"))["files"]
    current = {path.relative_to(root).as_posix(): digest(path) for path in source_files(root) if path.suffix.casefold() not in BINARY_SUFFIXES}
    if source_identity(expected) != source_identity(current):
        raise RuntimeError("Source or documents changed after the recovery snapshot. Review the changes and rebuild before accepting this release.")
    runtime_path = root / "src/XASweep.App/bin/Release/net10.0-windows/win-x64/XA Sweep.runtimeconfig.json"
    reject_links(runtime_path)
    options = json.loads(runtime_path.read_text(encoding="utf-8"))["runtimeOptions"]
    frameworks = sorted(options.get("includedFrameworks", []), key=lambda item: item["name"])
    allowed_frameworks = {"Microsoft.NETCore.App", "Microsoft.WindowsDesktop.App", "Microsoft.AspNetCore.App"}
    if not frameworks or len({item.get("name") for item in frameworks}) != len(frameworks) or any(item.get("name") not in allowed_frameworks or not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+(?:[-+][A-Za-z0-9.-]+)?", item.get("version", "")) for item in frameworks):
        raise RuntimeError("Published runtime metadata does not describe a self-contained application.")
    packaged = {}

    def copy_document(source: Path, relative: str, expected_hash: str | None = None) -> None:
        reject_links(source)
        payload = source.read_bytes()
        checksum = hashlib.sha256(payload).hexdigest()
        if expected_hash is not None and checksum != expected_hash:
            raise RuntimeError(f"Shipping input changed after the recovery snapshot: {relative}. Review the changes and rebuild.")
        _write_if_changed(destination / relative, payload)
        packaged[relative] = checksum

    # Explicit paths only: never recursively ship local evidence, tests, backups,
    # credentials, or private protection/recovery inputs alongside the helper.
    for name in SHIPPING_FILES:
        if name not in expected:
            raise RuntimeError(f"Shipping input is missing from the recovery snapshot: {name}.")
        copy_document(root / name, name, expected[name])
    packages = Path(os.environ.get("NUGET_PACKAGES", str(Path.home() / ".nuget/packages")))
    for framework in frameworks:
        package = packages / (framework["name"].lower() + ".runtime.win-x64") / framework["version"]
        reject_links(package)
        candidates = {path.name.casefold(): path for path in package.iterdir() if path.is_file()}
        license_path = candidates.get("license.txt") or candidates.get("license")
        if license_path is None:
            raise RuntimeError(f"Runtime license is unavailable for {framework['name']} {framework['version']}.")
        copy_document(license_path, f"licenses/{framework['name']}/LICENSE.txt")
        notice = candidates.get("third-party-notices.txt")
        if notice is not None:
            copy_document(notice, f"licenses/{framework['name']}/THIRD-PARTY-NOTICES.txt")
    current = {path.relative_to(root).as_posix(): digest(path) for path in source_files(root) if path.suffix.casefold() not in BINARY_SUFFIXES}
    if source_identity(expected) != source_identity(current):
        raise RuntimeError("Source or documents changed during release packaging. Review the changes and rebuild before accepting this release.")
    manifest = {
        "schemaVersion": 1,
        "version": versions["ProductVersion"],
        "fileVersion": versions["FileVersion"],
        "executable": {"path": executable.name, "sha256": digest(executable), "bytes": executable.stat().st_size},
        "runtime": {"rid": "win-x64", "selfContained": True, "targetFramework": options.get("tfm"), "frameworks": frameworks},
        "sourceIdentity": source_identity(expected),
        "documents": dict(sorted(packaged.items())),
    }
    encoded = (json.dumps(manifest, sort_keys=True, indent=2, ensure_ascii=True) + "\n").encode("utf-8")
    _write_if_changed(destination / "release-manifest.json", encoded)
    return manifest
