from pathlib import Path
import hashlib
import json
import os
import tempfile
import unittest
from unittest.mock import patch

from build_support.backup import snapshot
from build_support import release
from build_support.release import file_versions, package_release, source_identity


SHIPPING_FIXTURES = {
    "LICENSE": "Project license",
    "docs/screenshots/project.png": "Screenshot fixture",
    "README.md": "Operating instructions",
    "changelog.txt": "Release changes",
    "docs/control-api.md": "Control contract",
    "docs/desktop-inventory.md": "Desktop inventory limits",
    "docs/development.md": "Development and recovery instructions",
    "docs/devhub-import.md": "Project catalog import instructions",
    "docs/verification.md": "Verification boundaries",
    "docs/testing.md": "Hands-on testing instructions",
    "docs/space-review.md": "Storage review findings",
    "skills/xa-sweep/SKILL.md": "Skill operating instructions",
    "skills/xa-sweep/scripts/sweep_control.py": "# Synthetic helper fixture\n",
    "skills/xa-sweep/agents/openai.yaml": "interface:\n  display_name: Fixture\n",
}


class ReleaseTests(unittest.TestCase):
    def fixture(self):
        root = Path(tempfile.mkdtemp(prefix="xa-sweep-release-retained-"))
        private_files = {
            "docs/evidence/local-evidence.json": "synthetic local evidence",
            "skills/xa-sweep/scripts/test_sweep_control.py": "synthetic test source",
            "skills/xa-sweep/scripts/backups/old.py": "synthetic historical helper",
            "xapr/private.json": "synthetic private protection input",
            "control.json": "synthetic credential sentinel",
        }
        for name, content in {**SHIPPING_FIXTURES, **private_files}.items():
            path = root / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(content.encode("utf-8"))
        (root / "source.cs").write_text("source", encoding="utf-8")
        manifest, _, _ = snapshot(root)
        destination = root / "release/XA Sweep"
        destination.mkdir(parents=True)
        (destination / "XA Sweep.exe").write_bytes(b"synthetic executable bytes")
        runtime = root / "src/XASweep.App/bin/Release/net10.0-windows/win-x64/XA Sweep.runtimeconfig.json"
        runtime.parent.mkdir(parents=True)
        runtime.write_text(json.dumps({"runtimeOptions": {"tfm": "net10.0", "includedFrameworks": [{"name": "Microsoft.NETCore.App", "version": "10.0.13"}]}}), encoding="utf-8")
        packages = root / "build/nuget"
        package = packages / "microsoft.netcore.app.runtime.win-x64/10.0.13"
        package.mkdir(parents=True)
        (package / "LICENSE.TXT").write_text("runtime license", encoding="utf-8")
        (package / "THIRD-PARTY-NOTICES.TXT").write_text("runtime notices", encoding="utf-8")
        return root, destination, manifest, packages

    def test_package_is_deterministic_and_records_actual_bytes_and_documents(self):
        root, destination, manifest, packages = self.fixture()
        with patch("build_support.release.file_versions", return_value={"ProductVersion": "1.0.0-rc.1", "FileVersion": "1.0.0.0"}), patch.dict(os.environ, {"NUGET_PACKAGES": str(packages)}):
            first = package_release(root, destination, manifest)
            contents = (destination / "release-manifest.json").read_bytes()
            timestamp = (destination / "release-manifest.json").stat().st_mtime_ns
            document_timestamps = {name: (destination / name).stat().st_mtime_ns for name in first["documents"]}
            second = package_release(root, destination, manifest)
        self.assertEqual(first, second)
        self.assertEqual((destination / "release-manifest.json").read_bytes(), contents)
        self.assertEqual((destination / "release-manifest.json").stat().st_mtime_ns, timestamp)
        self.assertEqual(first["executable"]["sha256"], hashlib.sha256(b"synthetic executable bytes").hexdigest())
        expected_documents = set(SHIPPING_FIXTURES) | {"licenses/Microsoft.NETCore.App/LICENSE.txt", "licenses/Microsoft.NETCore.App/THIRD-PARTY-NOTICES.txt"}
        self.assertEqual(set(first["documents"]), expected_documents)
        self.assertEqual({path.relative_to(destination).as_posix() for path in destination.rglob("*") if path.is_file()}, expected_documents | {"XA Sweep.exe", "release-manifest.json"})
        for name, content in SHIPPING_FIXTURES.items():
            payload = (destination / name).read_bytes()
            self.assertEqual(payload, content.encode("utf-8"))
            self.assertEqual(first["documents"][name], hashlib.sha256(payload).hexdigest())
        self.assertEqual(document_timestamps, {name: (destination / name).stat().st_mtime_ns for name in first["documents"]})
        self.assertEqual(first["runtime"]["frameworks"][0]["version"], "10.0.13")
        self.assertIn("licenses/Microsoft.NETCore.App/THIRD-PARTY-NOTICES.txt", first["documents"])
        self.assertFalse(list(root.rglob("*.zip")))

    def test_changed_source_refuses_to_label_old_snapshot_as_current(self):
        root, destination, manifest, packages = self.fixture()
        (root / "source.cs").write_text("changed after backup", encoding="utf-8")
        with patch("build_support.release.file_versions", return_value={"ProductVersion": "1.0.0-rc.1", "FileVersion": "1.0.0.0"}), patch.dict(os.environ, {"NUGET_PACKAGES": str(packages)}), self.assertRaisesRegex(RuntimeError, "changed after the recovery snapshot"):
            package_release(root, destination, manifest)
        self.assertFalse((destination / "release-manifest.json").exists())

    def test_shipping_helper_changed_during_packaging_refuses_manifest(self):
        root, destination, manifest, packages = self.fixture()
        write_if_changed = release._write_if_changed

        def change_pending_helper(path, content):
            write_if_changed(path, content)
            if path == destination / "README.md":
                (root / "skills/xa-sweep/scripts/sweep_control.py").write_text("changed after input validation", encoding="utf-8")

        with patch("build_support.release.file_versions", return_value={"ProductVersion": "1.0.0-rc.1", "FileVersion": "1.0.0.0"}), patch.dict(os.environ, {"NUGET_PACKAGES": str(packages)}), patch("build_support.release._write_if_changed", side_effect=change_pending_helper), self.assertRaisesRegex(RuntimeError, "Shipping input changed after the recovery snapshot"):
            package_release(root, destination, manifest)
        self.assertFalse((destination / "release-manifest.json").exists())

    def test_source_changed_after_document_copy_refuses_manifest(self):
        root, destination, manifest, packages = self.fixture()
        write_if_changed = release._write_if_changed

        def change_source(path, content):
            write_if_changed(path, content)
            if path == destination / "licenses/Microsoft.NETCore.App/LICENSE.txt":
                (root / "source.cs").write_text("changed during packaging", encoding="utf-8")

        with patch("build_support.release.file_versions", return_value={"ProductVersion": "1.0.0-rc.1", "FileVersion": "1.0.0.0"}), patch.dict(os.environ, {"NUGET_PACKAGES": str(packages)}), patch("build_support.release._write_if_changed", side_effect=change_source), self.assertRaisesRegex(RuntimeError, "changed during release packaging"):
            package_release(root, destination, manifest)
        self.assertFalse((destination / "release-manifest.json").exists())

    def test_source_identity_ignores_order_and_binary_payloads(self):
        first = source_identity({"b.cs": "b", "a.md": "a", "input.dll": "old"})
        second = source_identity({"input.dll": "changed", "a.md": "a", "b.cs": "b"})
        self.assertEqual(first, second)
        self.assertEqual(first["files"], 2)

    @unittest.skipUnless(os.name == "nt", "Windows PE version resource")
    def test_version_reader_uses_real_executable_metadata(self):
        import sys
        result = file_versions(Path(sys.executable))
        self.assertTrue(result["ProductVersion"].startswith("3."))
        self.assertTrue(result["FileVersion"].startswith("3."))
