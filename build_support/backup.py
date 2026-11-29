"""Content-addressed source/document recovery; unchanged bytes are stored once."""
from __future__ import annotations

import hashlib
import json
import os
from pathlib import Path
import uuid

EXCLUDED = {".git", "backups", "bin", "obj", "build", "release", "__pycache__", ".venv", "node_modules", "results", "testresults", "errors", "current functions", "function history", ".pytest_cache"}
GENERATED_SUBTREES = {"docs/evidence", "tests/ui-fixture", "tests/desktop-fixtures", "tests/retained-fixtures"}


def reject_links(path: Path) -> None:
    for part in (path, *path.parents):
        if part.is_symlink() or part.is_junction():
            raise ValueError(f"Linked backup input/output refused: {part}")


def digest(path: Path) -> str:
    reject_links(path)
    with path.open("rb") as source:
        return hashlib.file_digest(source, "sha256").hexdigest()


def source_files(root: Path):
    reject_links(root)
    for directory, dirs, files in os.walk(root, followlinks=False, onerror=lambda error: (_ for _ in ()).throw(error)):
        relative = Path(directory).relative_to(root)
        recovery_inputs = bool(relative.parts) and relative.parts[0].casefold() == "xapr"
        dirs[:] = sorted(name for name in dirs if recovery_inputs or (name.casefold() not in EXCLUDED and (Path(directory) / name).relative_to(root).as_posix().casefold() not in GENERATED_SUBTREES))
        for name in dirs:
            reject_links(Path(directory) / name)
        for name in sorted(files):
            path = Path(directory) / name
            if not recovery_inputs and (name.startswith(("runtests_", "crash_log_")) or path.suffix.casefold() in {".pyc", ".log", ".trx"}):
                continue
            reject_links(path)
            yield path


def snapshot(root: Path) -> tuple[Path, int, bool]:
    root = root.absolute()
    reject_links(root)
    inputs = list(source_files(root))
    backup = root / "backups"
    reject_links(backup)
    objects = backup / "objects"
    manifests = backup / "snapshots"
    for path in (backup, objects, manifests):
        reject_links(path)
        path.mkdir(exist_ok=True)
    inventory = {}
    added = 0
    for source in inputs:
        checksum = digest(source)
        inventory[source.relative_to(root).as_posix()] = checksum
        destination = objects / checksum
        reject_links(destination)
        if destination.exists():
            if digest(destination) != checksum:
                raise ValueError(f"Recovery object hash mismatch: {destination}")
            continue
        temporary = objects / (".pending-" + uuid.uuid4().hex)
        with source.open("rb") as incoming, temporary.open("xb") as outgoing:
            while chunk := incoming.read(1024 * 1024):
                outgoing.write(chunk)
            outgoing.flush()
            os.fsync(outgoing.fileno())
        if digest(temporary) != checksum or digest(source) != checksum:
            raise ValueError(f"Backup input changed while copying: {source}; pending copy preserved at {temporary}")
        # Never overwrite an existing recovery object or discard a pending copy.
        # On Windows rename is exclusive; failed/concurrent copies remain inspectable.
        if destination.exists():
            if digest(destination) != checksum:
                raise ValueError(f"Recovery object collision; pending copy preserved at {temporary}")
        else:
            temporary.rename(destination)
            added += 1
    encoded = (json.dumps({"version": 1, "files": inventory}, sort_keys=True, indent=2) + "\n").encode("utf-8")
    identity = hashlib.sha256(encoded).hexdigest()
    manifest = manifests / (identity + ".json")
    reject_links(manifest)
    created = not manifest.exists()
    if created:
        temporary_manifest = manifests / (".pending-" + uuid.uuid4().hex)
        with temporary_manifest.open("xb") as output:
            output.write(encoded)
            output.flush()
            os.fsync(output.fileno())
        if temporary_manifest.read_bytes() != encoded:
            raise ValueError(f"Recovery manifest verification failed; pending copy preserved at {temporary_manifest}")
        if manifest.exists():
            if manifest.read_bytes() != encoded:
                raise ValueError(f"Recovery manifest collision; pending copy preserved at {temporary_manifest}")
            created = False
        else:
            temporary_manifest.rename(manifest)
    elif manifest.read_bytes() != encoded:
        raise ValueError("Recovery manifest hash mismatch")
    return manifest, added, created
