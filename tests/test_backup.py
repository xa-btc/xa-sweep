from contextlib import nullcontext
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

from build_support.backup import digest, snapshot, source_files


class BackupTests(unittest.TestCase):
    def test_unchanged_build_creates_no_new_objects_or_snapshot(self):
        with nullcontext(tempfile.mkdtemp(prefix="xa-sweep-backup-retained-")) as temp:
            root = Path(temp)
            (root / "docs").mkdir()
            (root / "docs" / "history.md").write_text("document revision one", encoding="utf-8")
            (root / "main.cs").write_text("source", encoding="utf-8")
            first, added, created = snapshot(root)
            self.assertEqual(added, 2)
            self.assertTrue(created)
            second, added, created = snapshot(root)
            self.assertEqual(first, second)
            self.assertEqual(added, 0)
            self.assertFalse(created)

    def test_changed_document_retains_both_revisions(self):
        with nullcontext(tempfile.mkdtemp(prefix="xa-sweep-backup-retained-")) as temp:
            root = Path(temp)
            doc = root / "history.md"
            doc.write_text("old document", encoding="utf-8")
            old_hash = digest(doc)
            first, _, _ = snapshot(root)
            doc.write_text("new document", encoding="utf-8")
            second, added, _ = snapshot(root)
            self.assertNotEqual(first, second)
            self.assertEqual(added, 1)
            self.assertEqual((root / "backups" / "objects" / old_hash).read_text(encoding="utf-8"), "old document")

    def test_outputs_backups_and_reports_are_not_rebacked_up(self):
        with nullcontext(tempfile.mkdtemp(prefix="xa-sweep-backup-retained-")) as temp:
            root = Path(temp)
            for name in ("release", "obj", "backups", "tests/results", "docs/evidence", "tests/ui-fixture", "xapr"):
                folder = root / name
                folder.mkdir(parents=True)
                (folder / "input.txt").write_text("content", encoding="utf-8")
            (root / "runtests_10_25_26-12-00-00.md").write_text("generated report")
            self.assertEqual([p.relative_to(root).as_posix() for p in source_files(root)], ["xapr/input.txt"])

    def test_corrupt_existing_object_fails_closed(self):
        with nullcontext(tempfile.mkdtemp(prefix="xa-sweep-backup-retained-")) as temp:
            root = Path(temp)
            file = root / "source.cs"
            file.write_text("source", encoding="utf-8")
            snapshot(root)
            (root / "backups" / "objects" / digest(file)).write_text("corrupt", encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "hash mismatch"):
                snapshot(root)

    def test_xapr_preserves_exact_inputs_even_with_generated_looking_names(self):
        root = Path(tempfile.mkdtemp(prefix="xa-sweep-xapr-retained-"))
        names = ("xapr/bin/required.dll", "xapr/obj/protection.xml", "xapr/backups/source.cs", "xapr/logs/input.log", "xapr/crash_log_required.json")
        for name in names:
            path = root / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(name, encoding="utf-8")
        manifest, added, created = snapshot(root)
        self.assertTrue(created)
        self.assertEqual(added, len(names))
        self.assertEqual({path.relative_to(root).as_posix() for path in source_files(root)}, set(names))
        again, added, created = snapshot(root)
        self.assertEqual(again, manifest)
        self.assertEqual(added, 0)
        self.assertFalse(created)

    def test_failed_copy_is_preserved_and_no_manifest_is_committed(self):
        root = Path(tempfile.mkdtemp(prefix="xa-sweep-pending-retained-"))
        source = root / "source.cs"
        source.write_text("preserve this input", encoding="utf-8")
        original = digest(source)
        source_reads = 0
        def changing_digest(path):
            nonlocal source_reads
            if path == source:
                source_reads += 1
                return original if source_reads == 1 else "0" * 64
            return digest(path)
        with patch("build_support.backup.digest", side_effect=changing_digest), self.assertRaisesRegex(ValueError, "pending copy preserved"):
            snapshot(root)
        pending = list((root / "backups/objects").glob(".pending-*"))
        self.assertEqual(len(pending), 1)
        self.assertEqual(pending[0].read_text(encoding="utf-8"), "preserve this input")
        self.assertEqual(list((root / "backups/snapshots").iterdir()), [])
        self.assertEqual(source.read_text(encoding="utf-8"), "preserve this input")


if __name__ == "__main__":
    unittest.main()
