import importlib.util
import io
import sys
import tempfile
import unittest
from contextlib import redirect_stdout
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "tools"))

import spec_status_inventory  # noqa: E402


def load_parity_module():
    path = ROOT / "tools" / "check-docs-parity.py"
    spec = importlib.util.spec_from_file_location("check_docs_parity", path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def write(root: Path, rel: str, text: str) -> Path:
    path = root / rel
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(text, encoding="utf-8")
    return path


def terminal_spec(slug="customize-hub"):
    return (
        f"# SPEC-20261104-{slug}\n\n"
        "| Status | `Done` |\n\n"
        "## Delivered\n\nDone.\n"
    )


class SpecInventoryTests(unittest.TestCase):
    def test_inventory_marks_archived_done_spec_terminal(self):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            write(root, ".specs/.keep", "")
            path = write(root, "docs/specs/SPEC-20261104-customize-hub.md", terminal_spec())

            inventory, problems = spec_status_inventory.build_inventory(root)

            self.assertEqual([], problems)
            record = inventory["SPEC-20261104-customize-hub"]
            self.assertEqual(path, record.path)
            self.assertEqual("archived", record.location)
            self.assertTrue(record.terminal)

    def test_inventory_reports_duplicate_active_and_archived_spec(self):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            write(root, ".specs/SPEC-20261104-customize-hub.md", terminal_spec())
            write(root, "docs/specs/SPEC-20261104-customize-hub.md", terminal_spec())

            _, problems = spec_status_inventory.build_inventory(root)

            self.assertTrue(any("duplicate" in p.lower() for p in problems))

    def test_status_parser_supports_table_colon_and_bold_formats(self):
        self.assertEqual(
            "Done",
            spec_status_inventory.read_status_text("| Status | `Done` |"),
        )
        self.assertEqual(
            "Completed",
            spec_status_inventory.read_status_text("Status: Completed"),
        )
        self.assertEqual(
            "Implemented",
            spec_status_inventory.read_status_text("**Status**: Implemented"),
        )
        self.assertIsNone(spec_status_inventory.read_status_text("# no status"))


class SpecStalenessScanTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.parity = load_parity_module()

    def make_root(self, td: str) -> Path:
        root = Path(td)
        write(root, ".specs/.keep", "")
        write(root, "docs/specs/SPEC-20261104-customize-hub.md", terminal_spec())
        write(
            root,
            "docs/sdd/specs/spec-01-unified-tool-runtime.md",
            "# SPEC-SDD-01 — Unified Tool Runtime\n\n| Status | `Draft` |\n",
        )
        return root

    def scan(self, root: Path, doc_text: str):
        doc = write(root, "docs/pt/features.md", doc_text)
        return self.parity.scan_spec_staleness(root, [doc])

    def test_terminal_spec_in_pending_section_is_strict_failure(self):
        with tempfile.TemporaryDirectory() as td:
            root = self.make_root(td)
            strict, warnings = self.scan(
                root,
                "# Features\n\n## Parcial / pendente (roadmap)\n\n"
                "- `SPEC-20261104-customize-hub` — customize hub\n",
            )

            self.assertEqual([], warnings)
            self.assertEqual(1, len(strict))
            self.assertIn("SPEC-20261104-customize-hub", strict[0])
            self.assertIn("Done", strict[0])
            self.assertIn("features.md:5", strict[0])

    def test_terminal_spec_marked_delivered_is_not_failure(self):
        with tempfile.TemporaryDirectory() as td:
            root = self.make_root(td)
            strict, warnings = self.scan(
                root,
                "# Features\n\n## Implementado\n\n"
                "- `SPEC-20261104-customize-hub` — entregue e implementado.\n",
            )

            self.assertEqual([], strict)
            self.assertEqual([], warnings)

    def test_neutral_link_to_terminal_spec_is_not_failure(self):
        with tempfile.TemporaryDirectory() as td:
            root = self.make_root(td)
            strict, warnings = self.scan(
                root,
                "# Features\n\nSee [SPEC-20261104-customize-hub](../specs/SPEC-20261104-customize-hub.md).\n",
            )

            self.assertEqual([], strict)
            self.assertEqual([], warnings)

    def test_historical_before_pending_now_delivered_is_not_failure(self):
        with tempfile.TemporaryDirectory() as td:
            root = self.make_root(td)
            strict, warnings = self.scan(
                root,
                "# Features\n\n## Parcial / pendente (roadmap)\n\n"
                "- `SPEC-20261104-customize-hub` antes era pendente; hoje está entregue.\n",
            )

            self.assertEqual([], strict)
            self.assertEqual([], warnings)

    def test_draft_sdd_blueprint_called_approved_executable_is_strict_failure(self):
        with tempfile.TemporaryDirectory() as td:
            root = self.make_root(td)
            strict, warnings = self.scan(
                root,
                "# Architecture\n\n`SPEC-SDD-01` is an approved executable SPEC.\n",
            )

            self.assertEqual(1, len(strict))
            self.assertIn("SPEC-SDD-01", strict[0])
            self.assertIn("Draft", strict[0])
            self.assertEqual([], warnings)

    def test_draft_sdd_blueprint_implementation_reference_is_warning(self):
        with tempfile.TemporaryDirectory() as td:
            root = self.make_root(td)
            strict, warnings = self.scan(
                root,
                "# Architecture\n\n`SPEC-SDD-01` should guide implementation.\n",
            )

            self.assertEqual([], strict)
            self.assertEqual(1, len(warnings))
            self.assertIn("SPEC-SDD-01", warnings[0])

    def test_draft_sdd_blueprint_explicitly_called_draft_is_allowed(self):
        with tempfile.TemporaryDirectory() as td:
            root = self.make_root(td)
            strict, warnings = self.scan(
                root,
                "# Architecture\n\n`SPEC-SDD-01` is a Draft blueprint, not an approved executable SPEC.\n",
            )

            self.assertEqual([], strict)
            self.assertEqual([], warnings)

    def test_terminal_spec_with_pending_keyword_on_same_line_is_strict_failure(self):
        with tempfile.TemporaryDirectory() as td:
            root = self.make_root(td)
            strict, warnings = self.scan(
                root,
                "# Features\n\n`SPEC-20261104-customize-hub` is pending.\n",
            )

            self.assertEqual(1, len(strict))
            self.assertEqual([], warnings)

    def test_negated_sdd_blueprint_approval_is_not_strict_failure(self):
        with tempfile.TemporaryDirectory() as td:
            root = self.make_root(td)
            strict, warnings = self.scan(
                root,
                "# Architecture\n\n`spec-01` is not an approved executable SPEC.\n",
            )

            self.assertEqual([], strict)
            self.assertEqual([], warnings)

    def test_excluded_zone_is_not_scanned_even_when_passed_explicitly(self):
        with tempfile.TemporaryDirectory() as td:
            root = self.make_root(td)
            doc = write(
                root,
                "docs/qa/historical.md",
                "# Historical\n\n## pending\n\n- `SPEC-20261104-customize-hub` was planned.\n",
            )

            strict, warnings = self.parity.scan_spec_staleness(root, [doc])

            self.assertEqual([], strict)
            self.assertEqual([], warnings)

    def test_lowercase_sdd_blueprint_alias_called_approved_is_strict_failure(self):
        with tempfile.TemporaryDirectory() as td:
            root = self.make_root(td)
            strict, warnings = self.scan(
                root,
                "# Architecture\n\n`spec-01` is an approved executable SPEC.\n",
            )

            self.assertEqual(1, len(strict))
            self.assertIn("SPEC-SDD-01", strict[0])
            self.assertEqual([], warnings)


class SpecStalenessCliTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.parity = load_parity_module()

    def run_main(self, strict, warnings, argv=None):
        with (
            mock.patch.object(self.parity, "validate_pairs", return_value=[]),
            mock.patch.object(
                self.parity, "validate_mermaid_pairs", return_value=0
            ),
            mock.patch.object(
                self.parity, "validate_internal_links", return_value=0
            ),
            mock.patch.object(
                self.parity, "validate_endpoint_inventory", return_value=0
            ),
            mock.patch.object(self.parity, "validate_stale_markers"),
            mock.patch.object(
                self.parity,
                "scan_spec_staleness",
                return_value=(strict, warnings),
            ),
            redirect_stdout(io.StringIO()) as stdout,
        ):
            code = self.parity.main(argv or [])
        return code, stdout.getvalue()

    def test_warn_only_preserves_strict_failure_exit(self):
        code, output = self.run_main(["strict finding"], [], ["--warn-only"])

        self.assertEqual(1, code)
        self.assertIn("FAIL strict finding", output)
        self.assertNotIn("WARN strict finding", output)

    def test_warn_only_controls_heuristic_warning_visibility(self):
        code, output = self.run_main([], ["heuristic warning"])

        self.assertEqual(0, code)
        self.assertNotIn("heuristic warning", output)
        self.assertIn("0 SPEC staleness warnings", output)

        code, output = self.run_main([], ["heuristic warning"], ["--warn-only"])

        self.assertEqual(0, code)
        self.assertIn("WARN heuristic warning", output)
        self.assertIn("1 SPEC staleness warnings", output)


if __name__ == "__main__":
    unittest.main()
