"""Offline static contract tests for .github/ workflows, policies, ruleset mirrors, and NSIS invariants.

Run from any directory:
    python -B scripts/test_workflows.py
"""

from __future__ import annotations

import fnmatch
import json
from pathlib import Path
import re
import sys
import unittest

sys.dont_write_bytecode = True

REPO_ROOT = Path(__file__).resolve().parents[1]
WORKFLOWS_DIR = REPO_ROOT / ".github" / "workflows"
CI_WORKFLOW = WORKFLOWS_DIR / "ci.yml"
RELEASE_WORKFLOW = WORKFLOWS_DIR / "release.yml"
ACTIONS_POLICY = REPO_ROOT / ".github" / "actions-policy.json"
REPO_SETTINGS = REPO_ROOT / ".github" / "repository-settings.json"
MAIN_RULESET = REPO_ROOT / ".github" / "rulesets" / "main.json"
DEPENDABOT_CONFIG = REPO_ROOT / ".github" / "dependabot.yml"
PR_TEMPLATE = REPO_ROOT / ".github" / "PULL_REQUEST_TEMPLATE.md"
NSI_SCRIPT = REPO_ROOT / "installer" / "spawn.nsi"

SHA40_RE = re.compile(r"^[0-9a-f]{40}$")
USES_RE = re.compile(r"^\s*-?\s*uses:\s*([^\s#]+)(?:\s*#\s*(.*))?$")


def _strip_comment(line: str) -> str:
    in_single = False
    in_double = False
    for idx, ch in enumerate(line):
        if ch == "'" and not in_double:
            in_single = not in_single
        elif ch == '"' and not in_single:
            in_double = not in_double
        elif ch == "#" and not in_single and not in_double:
            return line[:idx]
    return line


def _extract_top_level_blocks(lines: list[str]) -> dict[str, list[str]]:
    blocks: dict[str, list[str]] = {}
    current_key: str | None = None
    for raw in lines:
        cleaned = _strip_comment(raw).rstrip()
        if not cleaned.strip():
            continue
        indent = len(cleaned) - len(cleaned.lstrip(" "))
        if indent == 0 and ":" in cleaned:
            key, _, rest = cleaned.partition(":")
            current_key = key.strip()
            blocks[current_key] = [rest.strip()]
        elif current_key is not None:
            blocks[current_key].append(cleaned)
    return blocks


def _extract_inline_is_docs_only_path(ci_text: str):
    """Compile the inline is_docs_only_path() helper from ci.yml to test path classification directly."""
    lines = ci_text.splitlines()
    start_idx = next(
        (idx for idx, line in enumerate(lines) if "def is_docs_only_path(path: str) -> bool:" in line),
        None,
    )
    if start_idx is None:
        raise AssertionError("Could not locate inline is_docs_only_path() in .github/workflows/ci.yml")
    base_indent = len(lines[start_idx]) - len(lines[start_idx].lstrip(" "))
    collected = [lines[start_idx][base_indent:]]
    for line in lines[start_idx + 1 :]:
        if not line.strip():
            collected.append("")
            continue
        indent = len(line) - len(line.lstrip(" "))
        if indent <= base_indent:
            break
        collected.append(line[base_indent:])
    src = "\n".join(collected) + "\n"
    namespace: dict[str, object] = {}
    exec(compile(src, str(CI_WORKFLOW), "exec"), namespace)
    return namespace["is_docs_only_path"]


class WorkflowAndPolicyContractTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.ci_bytes = CI_WORKFLOW.read_bytes()
        cls.ci_text = cls.ci_bytes.decode("utf-8")
        cls.ci_lines = cls.ci_text.splitlines()
        cls.ci_blocks = _extract_top_level_blocks(cls.ci_lines)

        cls.rel_bytes = RELEASE_WORKFLOW.read_bytes()
        cls.rel_text = cls.rel_bytes.decode("utf-8")
        cls.rel_lines = cls.rel_text.splitlines()
        cls.rel_blocks = _extract_top_level_blocks(cls.rel_lines)

        cls.policy = json.loads(ACTIONS_POLICY.read_text(encoding="utf-8"))
        cls.settings = json.loads(REPO_SETTINGS.read_text(encoding="utf-8"))
        cls.ruleset = json.loads(MAIN_RULESET.read_text(encoding="utf-8"))

    def test_workflows_use_utf8_no_bom_and_lf(self) -> None:
        for path in sorted(WORKFLOWS_DIR.glob("*.yml")):
            raw = path.read_bytes()
            with self.subTest(workflow=path.name):
                self.assertFalse(raw.startswith(b"\xef\xbb\xbf"), "UTF-8 BOM is forbidden")
                self.assertNotIn(b"\r\n", raw, "CRLF line endings are forbidden")
                self.assertNotIn(b"\t", raw, "Tabs are forbidden in YAML")

    def test_all_workflow_actions_are_40_char_sha_and_allowlisted(self) -> None:
        self.assertEqual(self.policy["permissions"]["allowed_actions"], "selected")
        self.assertTrue(self.policy["permissions"]["sha_pinning_required"])
        self.assertFalse(self.policy["selectedActions"]["github_owned_allowed"])
        self.assertFalse(self.policy["selectedActions"]["verified_allowed"])
        self.assertEqual(self.policy["workflowPermissions"]["default_workflow_permissions"], "read")
        self.assertEqual(
            self.policy["forkPullRequestApproval"]["approval_policy"],
            "all_external_contributors",
        )
        allowed_patterns = list(self.policy["selectedActions"]["patterns_allowed"])
        self.assertTrue(allowed_patterns)

        for wf in sorted(WORKFLOWS_DIR.glob("*.yml")):
            rel_wf = wf.relative_to(REPO_ROOT).as_posix()
            found = 0
            for lineno, line in enumerate(wf.read_text(encoding="utf-8").splitlines(), start=1):
                m = USES_RE.match(line)
                if not m:
                    continue
                ref = m.group(1).strip("\"'")
                if ref.startswith("./"):
                    continue
                found += 1
                with self.subTest(workflow=rel_wf, line=lineno, ref=ref):
                    action, sep, sha = ref.partition("@")
                    self.assertEqual(sep, "@", f"{ref} must pin a commit SHA")
                    self.assertRegex(sha, SHA40_RE, f"{ref} must pin a 40-char lowercase hex SHA")
                    self.assertTrue(
                        any(fnmatch.fnmatch(ref, pat) for pat in allowed_patterns),
                        f"{ref} is not allowlisted by .github/actions-policy.json",
                    )
            self.assertGreater(found, 0, f"{rel_wf} must reference at least one action")

    def test_ci_workflow_matches_ruleset_enforces_dco_and_classifies_docs_assets(self) -> None:
        self.assertEqual(self.ruleset["name"], "main-protection")
        self.assertEqual(self.ruleset["enforcement"], "active")
        self.assertEqual(self.ruleset["bypass_actors"], [])
        self.assertEqual(self.ruleset["conditions"]["ref_name"]["include"], ["refs/heads/main"])

        status_rule = next(r for r in self.ruleset["rules"] if r["type"] == "required_status_checks")
        self.assertEqual(
            status_rule["parameters"]["required_status_checks"],
            [{"context": "repository-quality", "integration_id": 15368}],
        )
        pr_rule = next(r for r in self.ruleset["rules"] if r["type"] == "pull_request")
        self.assertEqual(pr_rule["parameters"]["allowed_merge_methods"], ["squash"])

        on_text = "\n".join(self.ci_blocks["on"][1:])
        self.assertNotRegex(on_text, r"\bpaths(?:-ignore)?\s*:")
        self.assertIn("pull_request:", on_text)

        perm_lines = [line.strip() for line in self.ci_blocks["permissions"][1:]]
        self.assertEqual(perm_lines, ["contents: read"])

        self.assertIn("Signed-off-by:", self.ci_text)
        self.assertIn("python -B scripts/check_docs.py", self.ci_text)
        self.assertIn("python -B scripts/test_check_docs.py", self.ci_text)
        self.assertIn("python -B scripts/test_workflows.py", self.ci_text)
        self.assertIn("persist-credentials: false", self.ci_text)
        self.assertIn("fetch-depth: 0", self.ci_text)

        is_docs_only = _extract_inline_is_docs_only_path(self.ci_text)
        for doc_path in (
            "README.md",
            "README.en.md",
            "CHANGELOG.md",
            "docs/README.md",
            "docs/assets/hero-dark.png",
            "docs/assets/architecture-light.svg",
            "docs/delivery/traceability.json",
            ".github/ISSUE_TEMPLATE/bug.yml",
        ):
            with self.subTest(docs_only=doc_path):
                self.assertTrue(is_docs_only(doc_path))

        for non_doc_path in (
            "src/Spawn.Host/MainWindow.xaml.cs",
            "scripts/check_docs.py",
            "installer/spawn.nsi",
            "LICENSE",
            "THIRD-PARTY-NOTICES.txt",
            ".github/workflows/ci.yml",
            "docs/assets/not-an-image.exe",
            "assets/icon.png",
        ):
            with self.subTest(non_docs=non_doc_path):
                self.assertFalse(is_docs_only(non_doc_path))

    def test_release_workflow_is_read_only_main_guarded_and_option_a(self) -> None:
        self.assertEqual(self.rel_blocks["name"], ["Release Build Check"])
        self.assertEqual(self.rel_blocks["permissions"], ["{}"])
        on_text = "\n".join(self.rel_blocks["on"][1:])
        self.assertIn('cron: "0 0 * * 1"', on_text)
        self.assertIn("workflow_dispatch:", on_text)
        self.assertNotIn("inputs:", on_text)
        self.assertNotIn("push:", on_text)
        self.assertNotIn("pull_request:", on_text)

        non_comment = "\n".join(_strip_comment(line) for line in self.rel_lines)
        self.assertNotRegex(non_comment, r"\b(?:contents|actions)\s*:\s*write\b")
        self.assertNotIn("gh release", non_comment)
        self.assertNotIn("actions/download-artifact", non_comment)
        for job_name in ("plan:", "audit:", "check:", "build:"):
            self.assertIn(f"  {job_name}", non_comment)
        self.assertIn("needs.plan.outputs.run_heavy", non_comment)

    def test_repository_settings_dependabot_and_pr_template(self) -> None:
        self.assertEqual(self.settings["default_branch"], "main")
        self.assertTrue(self.settings["allow_squash_merge"])
        self.assertFalse(self.settings["allow_merge_commit"])
        self.assertFalse(self.settings["allow_rebase_merge"])
        self.assertEqual(self.settings["issue_creation_policy"], "collaborators_only")
        self.assertEqual(self.settings["pull_request_creation_policy"], "collaborators_only")
        self.assertTrue(self.settings["web_commit_signoff_required"])
        self.assertTrue(self.settings["private_vulnerability_reporting"])

        dep_text = DEPENDABOT_CONFIG.read_text(encoding="utf-8")
        self.assertIn("package-ecosystem: github-actions", dep_text)
        self.assertIn("package-ecosystem: nuget", dep_text)
        self.assertEqual(dep_text.count("interval: daily"), 2)
        self.assertNotIn("default-days:", dep_text)

        pr_raw = PR_TEMPLATE.read_bytes()
        self.assertFalse(pr_raw.startswith(b"\xef\xbb\xbf"))
        self.assertNotIn(b"\r\n", pr_raw)
        pr_text = pr_raw.decode("utf-8")
        self.assertNotRegex(pr_text, r"(?m)^\s*-\s*\[[ xX]\]")

    def test_nsis_installer_version_exit_codes_and_fileread_clearerrors_contract(self) -> None:
        nsi_text = NSI_SCRIPT.read_text(encoding="utf-8")
        self.assertIn('!if "${NSIS_VERSION}" != "v3.13"', nsi_text)
        self.assertIn("RequestExecutionLevel user", nsi_text)
        self.assertIn("!define SPAWN_EXIT_FOLDER_TAKEN 7", nsi_text)
        self.assertIn("!define SPAWN_EXIT_FILES_NOT_WRITTEN 8", nsi_text)

        # If any Function ever introduces a FileRead loop, it MUST ClearErrors before FunctionEnd
        # so the sticky EOF error flag cannot falsely trigger downstream exit code 8 checks.
        for func_match in re.finditer(r"(?is)^\s*Function\b.*?^\s*FunctionEnd\b", nsi_text, re.M):
            body = func_match.group(0)
            if re.search(r"\bFileRead\b", body, re.I):
                last_read = list(re.finditer(r"\bFileRead\b", body, re.I))[-1].end()
                self.assertRegex(
                    body[last_read:],
                    r"\bClearErrors\b",
                    "NSIS function using FileRead must call ClearErrors after EOF before returning",
                )


if __name__ == "__main__":
    unittest.main(verbosity=1)
