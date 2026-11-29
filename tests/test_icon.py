from contextlib import nullcontext
from pathlib import Path
import shutil
import struct
import subprocess
import tempfile
import unittest


class IconTests(unittest.TestCase):
    def test_generator_produces_seven_deterministic_png_icon_sizes(self):
        root = Path(__file__).absolute().parents[1]
        with nullcontext(tempfile.mkdtemp(prefix="xa-sweep-icon-retained-")) as temp:
            fixture = Path(temp)
            (fixture / "tools").mkdir()
            (fixture / "assets").mkdir()
            script = fixture / "tools/make_icon.ps1"
            shutil.copy2(root / "tools/make_icon.ps1", script)
            command = ["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(script)]
            process = subprocess.Popen(command, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
            output, error = process.communicate(timeout=30)
            self.assertEqual(process.returncode, 0, error)
            icon = fixture / "assets/xa-sweep.ico"
            original = icon.read_bytes()
            self.assertEqual(struct.unpack_from("<HHH", original), (0, 1, 7))
            for index, size in enumerate((256, 128, 64, 48, 32, 24, 16)):
                width, height, _, _, planes, depth, length, offset = struct.unpack_from("<BBBBHHII", original, 6 + 16 * index)
                self.assertEqual((width or 256, height or 256, planes, depth), (size, size, 1, 32))
                self.assertEqual(original[offset:offset + 8], b"\x89PNG\r\n\x1a\n")
                self.assertLessEqual(offset + length, len(original))
            process = subprocess.Popen(command, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
            output, error = process.communicate(timeout=30)
            self.assertEqual(process.returncode, 0, error)
            self.assertEqual(icon.read_bytes(), original)
