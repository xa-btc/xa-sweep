"""Historical evidence generators must fail before reads, subprocesses, or writes."""
from contextlib import ExitStack
from pathlib import Path
import subprocess
import unittest
from unittest.mock import patch


class LegacyEntrypointTests(unittest.TestCase):
    def test_historical_scripts_stop_before_side_effects_even_when_imported(self):
        directory = Path(__file__).absolute().parent
        for name in ("configure_traceability.py", "measure_execution.py", "finalize_reports.py"):
            script = directory / name
            code = compile(script.read_text(encoding="utf-8-sig"), str(script), "exec")
            for module_name in ("__main__", "historical_import"):
                with self.subTest(script=name, module=module_name), ExitStack() as stack:
                    calls = []
                    for target, method in ((Path, "read_text"), (Path, "write_text"), (Path, "write_bytes"), (Path, "mkdir"), (subprocess, "run"), (subprocess, "Popen")):
                        calls.append(stack.enter_context(patch.object(target, method, side_effect=AssertionError("Historical script attempted a side effect"))))
                    calls.append(stack.enter_context(patch("builtins.open", side_effect=AssertionError("Historical script attempted file access"))))
                    with self.assertRaisesRegex(SystemExit, "DISABLED historical"):
                        exec(code, {"__name__": module_name, "__file__": str(script)})
                    for call in calls:
                        call.assert_not_called()
