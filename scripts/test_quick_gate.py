"""Offline stdlib-only unit tests for scripts/quick_gate.py (P0-3, P1-1, P2-3).

Run from any directory:
    python -B scripts/test_quick_gate.py
"""

from __future__ import annotations

import contextlib
import io
from pathlib import Path
import sys
import tempfile
import unittest
from unittest import mock

SCRIPTS_DIR = Path(__file__).resolve().parent
REPO_ROOT = SCRIPTS_DIR.parent
if str(SCRIPTS_DIR) not in sys.path:
    sys.path.insert(0, str(SCRIPTS_DIR))
sys.dont_write_bytecode = True

import quick_gate as qg  # noqa: E402


class CiScopeClassifierTests(unittest.TestCase):
    def test_is_docs_only_path_accepts_docs_and_rejects_code_or_policy_files(self) -> None:
        for path in (
            "README.md",
            "README.en.md",
            "CHANGELOG.md",
            "docs/README.md",
            "docs/guides/save-time-machine.md",
            "docs/assets/hero-library-dark.png",
            "docs/assets/diagram.svg",
            "docs/delivery/traceability.json",
            ".github/ISSUE_TEMPLATE/bug.yml",
            "./docs/guides/trainer-safety.md",
            "docs\\guides\\trainer-safety.md",
        ):
            with self.subTest(docs_only=path):
                self.assertTrue(qg.is_docs_only_path(path))

        for path in (
            "",
            "LICENSE",
            "THIRD-PARTY-NOTICES.txt",
            "Directory.Packages.props",
            "global.json",
            ".github/workflows/ci.yml",
            ".github/workflows/release.yml",
            "scripts/quick_gate.py",
            "scripts/check_docs.py",
            "src/Spawn.Core/SpawnPaths.cs",
            "tests/Spawn.Core.UnitTests/UpdateServiceTests.cs",
            "installer/spawn.nsi",
            "assets/icon.png",
            "docs/assets/malicious.exe",
        ):
            with self.subTest(non_docs=path):
                self.assertFalse(qg.is_docs_only_path(path))

    def test_classify_ci_scope_respects_event_and_fails_open(self) -> None:
        self.assertTrue(qg.classify_ci_scope(["README.md", "docs/README.md"], event_name="pull_request")[0])
        self.assertFalse(qg.classify_ci_scope(["README.md", "LICENSE"], event_name="pull_request")[0])
        self.assertFalse(qg.classify_ci_scope(["README.md"], event_name="push")[0])
        self.assertFalse(qg.classify_ci_scope(["README.md"], event_name="workflow_dispatch")[0])
        self.assertFalse(qg.classify_ci_scope([], event_name="pull_request")[0])
        self.assertFalse(qg.classify_ci_scope(None, event_name="pull_request")[0])

    def test_ci_scope_cli_writes_github_output(self) -> None:
        with tempfile.TemporaryDirectory(prefix="spawn-ci-scope-") as td:
            gh_out = Path(td) / "github_output.txt"
            out_buf = io.StringIO()
            with (
                mock.patch.object(qg, "collect_git_diff_range", return_value=["README.md", "docs/README.md"]),
                contextlib.redirect_stdout(out_buf),
            ):
                rc = qg.main(
                    [
                        "--ci-scope",
                        "--event-name",
                        "pull_request",
                        "--base-sha",
                        "a" * 40,
                        "--head-sha",
                        "b" * 40,
                        "--github-output",
                        str(gh_out),
                    ]
                )
            self.assertEqual(rc, 0)
            self.assertIn("scope: docs_only=true", out_buf.getvalue())
            self.assertEqual(gh_out.read_text(encoding="utf-8"), "docs_only=true\n")

            gh_out.unlink()
            out_buf = io.StringIO()
            with (
                mock.patch.object(qg, "collect_git_diff_range", return_value=["README.md", "src/Spawn.Core/SpawnPaths.cs"]),
                contextlib.redirect_stdout(out_buf),
            ):
                rc = qg.main(
                    [
                        "--ci-scope",
                        "--event-name",
                        "pull_request",
                        "--base-sha",
                        "a" * 40,
                        "--head-sha",
                        "b" * 40,
                        "--github-output",
                        str(gh_out),
                    ]
                )
            self.assertEqual(rc, 0)
            self.assertIn("scope: docs_only=false", out_buf.getvalue())
            self.assertEqual(gh_out.read_text(encoding="utf-8"), "docs_only=false\n")


class ReverseDependencyPruningTests(unittest.TestCase):
    def test_build_project_dependency_graph_discovers_solution_projects(self) -> None:
        proj_paths, fwd, rev = qg.build_project_dependency_graph(REPO_ROOT)
        self.assertIn("Spawn.Contracts", proj_paths)
        self.assertIn("Spawn.Core", proj_paths)
        self.assertIn("Spawn.TrainerWorker", proj_paths)
        self.assertIn("Spawn.TrainerWorker.UnitTests", proj_paths)
        self.assertIn("Spawn.Architecture.GateTests", proj_paths)
        self.assertIn("Spawn.Core", rev["Spawn.Contracts"])
        self.assertIn("Spawn.TrainerWorker.UnitTests", rev["Spawn.TrainerWorker"])
        self.assertIn("Spawn.Contracts", fwd["Spawn.Core"])

    def test_prunes_isolated_worker_or_module_changes_and_escalates_shared_core(self) -> None:
        # Changing Spawn.TrainerWorker affects TrainerWorker.UnitTests + P0 Architecture.GateTests only.
        worker_targets = qg.resolve_dotnet_test_targets(
            REPO_ROOT,
            ["src/Spawn.TrainerWorker/TrainerSandboxJob.cs"],
            "auto",
        )
        self.assertEqual(
            worker_targets,
            (
                "tests/Spawn.Architecture.GateTests/Spawn.Architecture.GateTests.csproj",
                "tests/Spawn.TrainerWorker.UnitTests/Spawn.TrainerWorker.UnitTests.csproj",
            ),
        )

        # Changing Spawn.Modules.Progress affects Progress.UnitTests + Architecture.GateTests (not TrainerWorker.UnitTests).
        progress_targets = qg.resolve_dotnet_test_targets(
            REPO_ROOT,
            ["src/Spawn.Modules.Progress/Catalog/FlingHtmlParser.cs"],
            "fast",
        )
        self.assertIn("tests/Spawn.Modules.Progress.UnitTests/Spawn.Modules.Progress.UnitTests.csproj", progress_targets)
        self.assertIn("tests/Spawn.Architecture.GateTests/Spawn.Architecture.GateTests.csproj", progress_targets)
        self.assertNotIn("tests/Spawn.TrainerWorker.UnitTests/Spawn.TrainerWorker.UnitTests.csproj", progress_targets)

        # Changing shared Spawn.Core or Spawn.Contracts or Directory.Packages.props escalates to full Spawn.sln.
        for global_or_shared in (
            ["src/Spawn.Core/SpawnPaths.cs"],
            ["src/Spawn.Contracts/GameModels.cs"],
            ["Directory.Packages.props"],
            ["global.json"],
            ["LICENSE"],
            ["THIRD-PARTY-NOTICES.txt"],
        ):
            with self.subTest(paths=global_or_shared):
                self.assertEqual(
                    qg.resolve_dotnet_test_targets(REPO_ROOT, global_or_shared, "auto"),
                    ("Spawn.sln",),
                )

        # --full always targets Spawn.sln.
        self.assertEqual(
            qg.resolve_dotnet_test_targets(REPO_ROOT, ["src/Spawn.TrainerWorker/Program.cs"], "full"),
            ("Spawn.sln",),
        )


class GatePlanAndSanitizerTests(unittest.TestCase):
    def test_resolve_gate_plan_escalation_and_modes(self) -> None:
        plan_auto = qg.resolve_gate_plan("auto", ["src/Spawn.TrainerWorker/Program.cs"], repo_root=REPO_ROOT)
        self.assertFalse(plan_auto.run_full_package)
        self.assertFalse(plan_auto.run_full_release)
        self.assertEqual(plan_auto.dotnet_filter, "Category!=Installer")
        self.assertEqual(
            plan_auto.dotnet_test_targets,
            (
                "tests/Spawn.Architecture.GateTests/Spawn.Architecture.GateTests.csproj",
                "tests/Spawn.TrainerWorker.UnitTests/Spawn.TrainerWorker.UnitTests.csproj",
            ),
        )

        plan_nsis = qg.resolve_gate_plan("auto", ["scripts/fetch_nsis.py"], repo_root=REPO_ROOT)
        self.assertTrue(plan_nsis.run_full_package)
        self.assertIsNone(plan_nsis.dotnet_filter)
        self.assertEqual(plan_nsis.dotnet_test_targets, ("Spawn.sln",))

        plan_unknown = qg.resolve_gate_plan("auto", None, repo_root=REPO_ROOT)
        self.assertTrue(plan_unknown.run_full_package and plan_unknown.run_full_release)
        self.assertEqual(plan_unknown.dotnet_test_targets, ("Spawn.sln",))

    def test_terminal_control_character_sanitizer_escapes_c0_del_and_c1(self) -> None:
        payload = "ok\tline\n\x07BEL\x1b[31mRED\x1b]0;pwn\x07\x7fDEL\u009b2J中文"
        cleaned = qg.sanitize_output(payload)
        self.assertNotIn("\x07", cleaned)
        self.assertNotIn("\x1b", cleaned)
        self.assertNotIn("\x7f", cleaned)
        self.assertNotIn("\u009b", cleaned)
        self.assertIn("\\u0007", cleaned)
        self.assertIn("\\u001b", cleaned)
        self.assertIn("\\u007f", cleaned)
        self.assertIn("\\u009b", cleaned)
        self.assertIn("ok\tline\n", cleaned)
        self.assertIn("中文", cleaned)

        nested = qg.sanitize_json_value({"msg": "a\x1b[2Jb", "items": ["\x07", 42]})
        self.assertEqual(nested, {"msg": "a\\u001b[2Jb", "items": ["\\u0007", 42]})

    def test_parse_dotnet_test_counts_and_network_tripwire(self) -> None:
        sample = (
            "Passed!  - Failed:     0, Passed:    70, Skipped:     1, Total:    71, Duration: 3 s\n"
            "已通过! - 失败: 0，通过: 12，已跳过: 0，总计: 12\n"
        )
        counts = qg.parse_dotnet_test_counts(sample)
        self.assertEqual(counts, {"suites": 2, "passed": 82, "failed": 0, "skipped": 1, "total": 83})

        trip = qg.build_network_tripwire_env({"NO_PROXY": "*", "PATH": "x"})
        self.assertEqual(trip["HTTP_PROXY"], qg.NETWORK_TRIPWIRE_PROXY)
        self.assertEqual(trip["HTTPS_PROXY"], qg.NETWORK_TRIPWIRE_PROXY)
        self.assertNotIn("NO_PROXY", trip)

        cleaned_git = qg._clean_git_env({"GIT_DIR": "/x", "GIT_INDEX_FILE": "/y", "KEEP": "1"})
        self.assertEqual(cleaned_git, {"KEEP": "1"})


if __name__ == "__main__":
    unittest.main(verbosity=1)
