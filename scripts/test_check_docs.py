"""Offline regression fixtures for scripts/check_docs.py (zero third-party dependencies).

Run from any directory:
    python -B scripts/test_check_docs.py

Every fixture lives in its own temporary directory; the working tree is never written.
Fixture names are synthetic and must never be real sibling or reference project names.
"""

from __future__ import annotations

import contextlib
import io
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import time
import unittest
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parent))
sys.dont_write_bytecode = True

import check_docs  # noqa: E402

REPO_ROOT = Path(__file__).resolve().parents[1]
GOOD_README = "# Fixture\n\nSee [guide](docs/guide.md#usage).\n"
GOOD_GUIDE = "# Guide\n\n## Usage\n\nText.\n"
CREATE_NO_WINDOW = 0x08000000 if sys.platform == "win32" else 0


def _clean_git_env() -> dict[str, str]:
    return {k: v for k, v in os.environ.items() if not k.upper().startswith("GIT_")}


class FixtureCase(unittest.TestCase):
    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory(prefix="spawn-check-docs-")
        self.workspace = Path(self._tmp.name)
        self.root = self.workspace / "fixture-repo"
        self.root.mkdir()
        self.write("README.md", GOOD_README)
        self.write("docs/guide.md", GOOD_GUIDE)
        env = {k: v for k, v in os.environ.items() if k != "SPAWN_REFERENCE_DIR"}
        self._env = mock.patch.dict(os.environ, env, clear=True)
        self._env.start()

    def tearDown(self) -> None:
        self._env.stop()
        self._tmp.cleanup()

    def write(self, rel: str, text: str, *, raw: bytes | None = None) -> None:
        target = self.root / rel
        target.parent.mkdir(parents=True, exist_ok=True)
        if raw is not None:
            target.write_bytes(raw)
        else:
            target.write_text(text, encoding="utf-8", newline="\n")

    def run_check(
        self,
        *,
        root: Path | None = None,
        ref_dir: str | None = None,
        check_registry: bool = False,
    ) -> list[str]:
        errors, _ = check_docs.check_repository(
            root or self.root,
            ref_dir_override=ref_dir,
            check_registry=check_registry,
        )
        return errors

    def assertFlags(self, fragment: str, errors: list[str]) -> None:
        self.assertTrue(
            any(fragment in err for err in errors),
            f"expected an error containing {fragment!r}, got {errors!r}",
        )


class PositiveTests(FixtureCase):
    def test_clean_fixture_passes(self) -> None:
        self.assertEqual(self.run_check(), [])

    def test_code_spans_and_fences_are_not_checked_as_links(self) -> None:
        self.write("docs/guide.md", GOOD_GUIDE + "\n`[x](missing.md)`\n\n```text\n[y](gone.md)\n```\n")
        self.assertEqual(self.run_check(), [])

    def test_html_anchor_is_accepted(self) -> None:
        self.write("README.md", "# Fixture\n\n[a](docs/guide.md#custom)\n")
        self.write("docs/guide.md", '# Guide\n\n<a id="custom"></a>\n## Other\n')
        self.assertEqual(self.run_check(), [])

    def test_repository_working_tree_passes(self) -> None:
        errors, stats = check_docs.check_repository(REPO_ROOT)
        self.assertEqual(errors, [])
        self.assertGreater(stats["markdown"], 0)
        self.assertGreater(stats["scanned_files"], 0)

    def test_allowed_docs_subdirs_include_guides_reference_and_assets(self) -> None:
        self.assertIn("guides", check_docs.ALLOWED_DOCS_SUBDIRS)
        self.assertIn("reference", check_docs.ALLOWED_DOCS_SUBDIRS)
        self.assertIn("assets", check_docs.ALLOWED_DOCS_SUBDIRS)
        self.assertIn("README.en.md", check_docs.REQUIRED_ROOT_FILES)


class LinkAndRegistryTests(FixtureCase):
    def test_broken_link(self) -> None:
        self.write("README.md", "# Fixture\n\n[x](docs/missing.md)\n")
        self.assertFlags("broken relative link", self.run_check())

    def test_missing_anchor(self) -> None:
        self.write("README.md", "# Fixture\n\n[x](docs/guide.md#nowhere)\n")
        self.assertFlags("missing anchor #nowhere", self.run_check())

    def test_reference_style_link(self) -> None:
        self.write("README.md", "# Fixture\n\n[x][id]\n\n[id]: docs/guide.md\n")
        self.assertFlags("reference-style link definitions are disallowed", self.run_check())

    def test_non_portable_link_paths(self) -> None:
        self.write("README.md", "# Fixture\n\n[x](docs\\guide.md)\n")
        self.assertFlags("non-portable link path", self.run_check())
        self.write("README.md", "# Fixture\n\n[x](/docs/guide.md)\n")
        self.assertFlags("non-portable link path", self.run_check())

    def test_claude_md_contract(self) -> None:
        self.write("CLAUDE.md", "@AGENTS.md\nextra\n")
        self.assertFlags("CLAUDE.md: must contain only '@AGENTS.md'", self.run_check())

    def test_gen2_governance_enforces_required_files_subdirs_and_retired_registry(self) -> None:
        for req in check_docs.REQUIRED_FILES:
            if req == "CLAUDE.md":
                self.write(req, "@AGENTS.md\n")
            elif req == "README.md":
                self.write(req, "# SPAWN\n\n[English](README.en.md)\n\n## Overview\n\nText.\n")
            elif req == "README.en.md":
                self.write(req, "# SPAWN\n\n[简体中文](README.md)\n\n## Overview\n\nText.\n")
            elif req == "docs/delivery/traceability.json":
                self.write(
                    req,
                    json.dumps(
                        {
                            "schemaVersion": 1,
                            "requirements": [{"id": "REQ-SPW-01", "stage": "M2", "acceptance": ["AC-01"]}],
                        }
                    )
                    + "\n",
                )
            elif req == "docs/requirements/product-requirements.md":
                self.write(req, "# Reqs\n\n| ID |\n| --- |\n| REQ-SPW-01 |\n")
            elif req == "docs/engineering/delivery-plan.md":
                self.write(req, "# Plan\n\nAC-01\n")
            else:
                self.write(req, f"# {req}\n")

        self.assertEqual(self.run_check(check_registry=True), [])

        # Disallowed docs subdirectory must fail.
        self.write("docs/unknown-bucket/note.md", "# Note\n")
        self.assertFlags("disallowed docs/ subdirectory", self.run_check(check_registry=True))
        shutil.rmtree(self.root / "docs" / "unknown-bucket")

        # Re-introducing retired manual document-registry.json must fail.
        self.write("docs/governance/document-registry.json", '{"schemaVersion": 1}\n')
        self.assertFlags("retired manual registry", self.run_check(check_registry=True))
        (self.root / "docs" / "governance" / "document-registry.json").unlink()

        # Missing required root file must fail.
        (self.root / "CHANGELOG.md").unlink()
        self.assertFlags("missing file: CHANGELOG.md", self.run_check(check_registry=True))


class FreshnessGuardTests(FixtureCase):
    def test_toolchain_lockfile_parity_guard(self) -> None:
        self.write("global.json", json.dumps({"sdk": {"version": "11.0.100"}}) + "\n")
        self.write("README.md", "# SPAWN\n\n.NET 11 [English](README.en.md)\n\n## 概览\n\nText.\n")
        self.write("README.en.md", "# SPAWN\n\n.NET 11 [简体中文](README.md)\n\n## Overview\n\nText.\n")
        self.assertEqual(self.run_check(), [])

        self.write("README.md", "# SPAWN\n\n.NET 10 [English](README.en.md)\n\n## 概览\n\nText.\n")
        errors = self.run_check()
        self.assertFlags(".NET toolchain major version mismatch (.NET 10 != .NET 11", errors)
        self.assertFlags("missing locked .NET 11", errors)

    def test_schema_version_guard_across_readmes_and_data_model(self) -> None:
        self.write("src/Spawn.Core/SpawnDatabase.cs", "public sealed class SpawnDatabase { public const int CurrentSchemaVersion = 6; }\n")
        # User-facing READMEs need not mention raw internal Schema vN tokens.
        self.write("README.md", "# SPAWN\n\n[English](README.en.md)\n\n## 概览\n\nText.\n")
        self.write("README.en.md", "# SPAWN\n\n[简体中文](README.md)\n\n## Overview\n\nText.\n")
        self.write(
            "docs/design/data-model.md",
            "# Data Model\n\nM3 Schema v4 迁移；当前 CurrentSchemaVersion = 6（Schema v6）。\n",
        )
        self.write("docs/design/system-architecture.md", "# Architecture\n\nUses Schema v6.\n")
        self.assertEqual(self.run_check(), [])

        # Stale README schema version still fails closed.
        self.write("README.md", "# SPAWN\n\nSQLite WAL Schema v4 [English](README.en.md)\n\n## 概览\n\nText.\n")
        self.assertFlags("README.md: SQLite Schema version mismatch (v4 != live CurrentSchemaVersion=6)", self.run_check())
        self.write("README.md", "# SPAWN\n\n[English](README.en.md)\n\n## 概览\n\nText.\n")

        # Stale non-historical reference/design doc schema version fails closed.
        self.write("docs/design/system-architecture.md", "# Architecture\n\nUses Schema v5.\n")
        self.assertFlags(
            "docs/design/system-architecture.md:3: SQLite Schema version mismatch (v5 != live CurrentSchemaVersion=6)",
            self.run_check(),
        )
        self.write("docs/design/system-architecture.md", "# Architecture\n\nUses Schema v6.\n")

        # Stale data-model CurrentSchemaVersion or non-historical Schema v5 fails.
        self.write("docs/design/data-model.md", "# Data Model\n\nCurrentSchemaVersion = 5, SQLite v5.\n")
        errors = self.run_check()
        self.assertFlags("docs/design/data-model.md: CurrentSchemaVersion mismatch (5 != live 6)", errors)
        self.assertFlags("SQLite Schema version mismatch (v5 != live CurrentSchemaVersion=6)", errors)

    def test_anti_ghost_dependency_guard_against_directory_packages_props(self) -> None:
        self.write(
            "Directory.Packages.props",
            '<Project><ItemGroup><PackageVersion Include="SkiaSharp" Version="4.158.0" /></ItemGroup></Project>\n',
        )
        # Explicit negation and planned context are allowed.
        self.write(
            "README.md",
            "# SPAWN\n\n[English](README.en.md)\n\n## 架构\n\n当前未安装 WPF-UI、Nodify 或 H.NotifyIcon。\n",
        )
        self.write(
            "README.en.md",
            "# SPAWN\n\n[简体中文](README.md)\n\n## Architecture\n\nDoes not install WPF-UI, Nodify, or H.NotifyIcon.\n",
        )
        self.assertEqual(self.run_check(), [])

        # Affirmative ghost claims fail.
        for line, expected in (
            ("Built with WPF-UI Fluent controls.", "WPF-UI"),
            ("Graph editor powered by Nodify today.", "Nodify"),
            ("Tray icon uses H.NotifyIcon.Wpf.", "H.NotifyIcon"),
        ):
            with self.subTest(expected=expected):
                self.write(
                    "README.en.md",
                    f"# SPAWN\n\n[简体中文](README.md)\n\n## Architecture\n\n{line}\n",
                )
                self.assertFlags(f"ghost/uninstalled dependency '{expected}'", self.run_check())

    def test_bilingual_readme_parity_and_ce_compliance_guard(self) -> None:
        self.write("docs/assets/hero.png", "", raw=b"\x89PNG\r\n\x1a\n")
        self.write("docs/guides/save.md", "# 存档指南\n\n中文内容。\n")
        self.write(
            "README.md",
            "# SPAWN\n\n[English](README.en.md)\n\n![hero](docs/assets/hero.png)\n\n## 概览\n\n[指南](docs/guides/save.md)\n",
        )
        self.write(
            "README.en.md",
            "# SPAWN\n\n[简体中文](README.md)\n\n![hero](docs/assets/hero.png)\n\n## Overview\n\n[Guide (zh-CN)](docs/guides/save.md)\n",
        )
        self.assertEqual(self.run_check(), [])

        # 1. H2 count mismatch
        self.write(
            "README.en.md",
            "# SPAWN\n\n[简体中文](README.md)\n\n![hero](docs/assets/hero.png)\n\n## One\n\n## Two\n",
        )
        self.assertFlags("bilingual README H2 count mismatch", self.run_check())

        # 2. Missing mutual switcher
        self.write("README.en.md", "# SPAWN\n\n![hero](docs/assets/hero.png)\n\n## Overview\n\nText.\n")
        self.assertFlags("missing language switcher link to README.md", self.run_check())

        # 3. Asset mismatch
        self.write("docs/assets/other.png", "", raw=b"\x89PNG\r\n\x1a\n")
        self.write(
            "README.en.md",
            "# SPAWN\n\n[简体中文](README.md)\n\n![hero](docs/assets/other.png)\n\n## Overview\n\nText.\n",
        )
        self.assertFlags("bilingual README docs/assets image mismatch", self.run_check())

        # 4. Missing (zh-CN) marker on Chinese-only docs/ link
        self.write(
            "README.en.md",
            "# SPAWN\n\n[简体中文](README.md)\n\n![hero](docs/assets/hero.png)\n\n## Overview\n\n[Guide](docs/guides/save.md)\n",
        )
        self.assertFlags("missing '(zh-CN)' marker", self.run_check())

        # 5. External Cheat Engine download URL blocked
        self.write(
            "README.en.md",
            "# SPAWN\n\n[简体中文](README.md)\n\n![hero](docs/assets/hero.png)\n\n## Overview\n\nhttps://www.cheatengine.org/\n",
        )
        self.assertFlags("forbidden external Cheat Engine download/homepage URL", self.run_check())

    def test_third_party_notices_covers_all_directory_packages_props(self) -> None:
        self.write(
            "Directory.Packages.props",
            (
                "<Project><ItemGroup>\n"
                "  <!-- <PackageVersion Include=\"CommentedOutPkg\" Version=\"1.0.0\" /> -->\n"
                "  <PackageVersion Include=\"SkiaSharp\" Version=\"4.158.0\" />\n"
                "  <PackageVersion Include=\"Blake3\" Version=\"3.0.2\" />\n"
                "</ItemGroup></Project>\n"
            ),
        )
        self.write("THIRD-PARTY-NOTICES.txt", "Notices:\n- SkiaSharp (MIT)\n- Blake3 (BSD-2-Clause)\n")
        self.assertEqual(self.run_check(), [])

        # Removing one attribution must fail the coverage guard.
        self.write("THIRD-PARTY-NOTICES.txt", "Notices:\n- SkiaSharp (MIT)\n")
        self.assertFlags("THIRD-PARTY-NOTICES.txt: missing attribution for NuGet package 'Blake3'", self.run_check())

        # Banned copyleft/hook prefix in Directory.Packages.props must also fail.
        self.write(
            "Directory.Packages.props",
            '<Project><ItemGroup><PackageVersion Include="Reloaded.Memory" Version="9.0.0" /></ItemGroup></Project>\n',
        )
        self.write("THIRD-PARTY-NOTICES.txt", "Notices:\n- Reloaded.Memory\n")
        self.assertFlags("banned copyleft/memory-hook NuGet package 'Reloaded.Memory'", self.run_check())


class GitIndexDualSnapshotTests(FixtureCase):
    def test_staged_only_leak_caught_via_batched_cat_file_without_git_show(self) -> None:
        if not shutil.which("git"):
            self.skipTest("git executable not available")

        git_env = _clean_git_env()

        def run_git(*args: str) -> None:
            proc = subprocess.run(
                ["git", *args],
                cwd=self.root,
                env=git_env,
                stdin=subprocess.DEVNULL,
                capture_output=True,
                text=True,
                encoding="utf-8",
                errors="replace",
                creationflags=CREATE_NO_WINDOW,
                check=False,
            )
            self.assertEqual(proc.returncode, 0, f"git {args} failed: {proc.stderr}")

        run_git("init", "-b", "main")
        run_git("config", "user.name", "Fixture User")
        run_git("config", "user.email", "fixture@example.invalid")

        # Stage a file containing a forbidden Windows user path and a staged forbidden .db path,
        # then clean the working tree so the leak exists ONLY inside the Git Index.
        leaked_path = "C:" + "\\Users\\demo\\staged-only.txt"
        self.write("docs/guide.md", GOOD_GUIDE + f"\nStaged only path: {leaked_path}\n")
        self.write("README.md", GOOD_README)
        self.write("scratch/cached.db", "", raw=b"SQLite format 3\x00")
        run_git("add", "README.md", "docs/guide.md", "scratch/cached.db")

        # Overwrite working tree to be completely clean and remove cached.db from working tree.
        self.write("docs/guide.md", GOOD_GUIDE)
        (self.root / "scratch" / "cached.db").unlink()

        invoked_git_cmds: list[list[str]] = []
        real_run = check_docs.subprocess.run

        def spy_run(cmd, *args, **kwargs):
            if isinstance(cmd, (list, tuple)) and cmd and cmd[0] == "git":
                invoked_git_cmds.append([str(part) for part in cmd])
            return real_run(cmd, *args, **kwargs)

        with mock.patch.object(check_docs.subprocess, "run", side_effect=spy_run):
            errors, stats = check_docs.check_repository(self.root, check_registry=False)

        self.assertGreaterEqual(stats["staged_files"], 2)
        self.assertFlags("[staged] docs/guide.md:", errors)
        self.assertFlags("Windows user profile absolute path", errors)
        self.assertFlags("[staged] scratch/cached.db: forbidden sensitive, certificate, or database file", errors)

        # Verify batched cat-file --batch was used once and per-file `git show` was NEVER invoked.
        self.assertFalse(
            any(len(cmd) >= 2 and cmd[1] == "show" for cmd in invoked_git_cmds),
            f"per-file git show must never be called, got {invoked_git_cmds!r}",
        )
        cat_file_calls = [cmd for cmd in invoked_git_cmds if cmd[:3] == ["git", "cat-file", "--batch"]]
        self.assertEqual(len(cat_file_calls), 1, f"expected single batched cat-file call, got {invoked_git_cmds!r}")


class HygieneTests(FixtureCase):
    def test_windows_user_profile_path(self) -> None:
        sample = "C:" + "\\Users\\demo\\notes.txt"
        self.write("docs/guide.md", GOOD_GUIDE + f"\nSee {sample}\n")
        self.assertFlags("Windows user profile absolute path", self.run_check())

    def test_personal_workspace_path(self) -> None:
        sample = "D:" + "\\Code\\workspace\\notes.txt"
        self.write("docs/guide.md", GOOD_GUIDE + f"\nSee {sample}\n")
        self.assertFlags("personal workspace absolute path", self.run_check())

    def test_unix_home_path(self) -> None:
        sample = "/" + "home/someone/notes.txt"
        self.write("docs/guide.md", GOOD_GUIDE + f"\nSee {sample}\n")
        self.assertFlags("Unix user home path", self.run_check())

    def test_secret_tokens_and_private_key_block(self) -> None:
        cases = (
            ("sk-" + "A1b2C3d4E5f6G7h8I9j0K1l2", "OpenAI-style secret key"),
            ("ghp_" + "Z" * 36, "GitHub personal/app token"),
            ("AKIA" + "ABCDEFGHIJKLMNOP", "AWS access key ID"),
            ("-----BEGIN " + "PRIVATE KEY-----", "private key PEM block"),
            ("https://" + "alice" + ":" + "notreal" + "@example.invalid/repo", "credential-embedded URL"),
        )
        for sample, label in cases:
            with self.subTest(label=label):
                self.write("docs/guide.md", GOOD_GUIDE + f"\n{sample}\n")
                errors = self.run_check()
                self.assertFlags(label, errors)
                self.assertFalse(any(sample in err for err in errors), "must never echo matched secret")

    def test_forbidden_database_and_env_files(self) -> None:
        self.write("data/local.db", "", raw=b"SQLite format 3\x00")
        self.assertFlags("forbidden sensitive, certificate, or database file", self.run_check())
        (self.root / "data" / "local.db").unlink()

        self.write(".env.example", "KEY=\n")
        self.assertEqual(self.run_check(), [])
        self.write(".env.local", "KEY=\n")
        self.assertFlags("forbidden sensitive, certificate, or database file", self.run_check())


class DynamicSiblingDiscoveryTests(FixtureCase):
    def test_distinctive_sibling_git_repo_detected(self) -> None:
        ((self.workspace / "zeta-quill") / ".git").mkdir(parents=True)
        self.write("docs/guide.md", GOOD_GUIDE + "\nBorrowed from zeta-quill.\n")
        self.assertFlags("forbidden reference or sibling repository name (zeta-quill)", self.run_check())

    def test_sibling_name_inside_external_url_is_ignored(self) -> None:
        for name in ("zeta-quill", "offset"):
            ((self.workspace / name) / ".git").mkdir(parents=True)
        self.write(
            "docs/guide.md",
            GOOD_GUIDE + "\n[a](https://example.org/zeta-quill/docs)\n[b](https://example.org/other/offset)\n",
        )
        self.assertEqual(self.run_check(), [])

    def test_owner_github_url_is_not_stripped(self) -> None:
        for name in ("zeta-quill", "offset"):
            ((self.workspace / name) / ".git").mkdir(parents=True)
        self.write("docs/guide.md", GOOD_GUIDE + "\n[a](https://github.com/example-owner/offset)\n")
        self.assertFlags("forbidden reference or sibling repository name (offset)", self.run_check())
        self.write("docs/guide.md", GOOD_GUIDE + "\n[b](https://github.com/example-owner/zeta-quill)\n")
        self.assertFlags("forbidden reference or sibling repository name (zeta-quill)", self.run_check())

    def test_single_word_sibling_allows_ordinary_prose_and_code(self) -> None:
        for name in ("offset", "cipher"):
            ((self.workspace / name) / ".git").mkdir(parents=True)
        self.write(
            "src/sample.cs",
            "public static class Helper { public static int Offset(int x) => x + 1; /* cipher nonce */ }\n",
        )
        self.write("docs/guide.md", GOOD_GUIDE + "\nApplies pointer offset and cipher verification.\n")
        self.assertEqual(self.run_check(), [])

    def test_single_word_sibling_flags_repo_path_channel_and_env_mentions(self) -> None:
        for name in ("offset", "cipher"):
            ((self.workspace / name) / ".git").mkdir(parents=True)
        cases = (
            ("docs/guide.md", "See example-owner/offset for details.", "offset"),
            ("docs/guide.md", "Located at ../offset directory.", "offset"),
            ("docs/guide.md", "Use offset-dev channel.", "offset"),
            ("docs/guide.md", "Set OFFSET_DATA_DIR to override.", "offset"),
            ("docs/guide.md", "参考项目：cipher。", "cipher"),
            ("docs/guide.md", "同级仓库 offset。", "offset"),
            ("docs/guide.md", "参见《cipher》。", "cipher"),
            ("docs/guide.md", "See sibling repo cipher.", "cipher"),
            ("src/sample.cs", "// 参考 offset 项目\n", "offset"),
        )
        for rel, line, expected in cases:
            with self.subTest(rel=rel, line=line, expected=expected):
                self.write("docs/guide.md", GOOD_GUIDE)
                sample_cs = self.root / "src" / "sample.cs"
                if sample_cs.exists():
                    sample_cs.unlink()
                body = (GOOD_GUIDE + "\n" + line + "\n") if rel.endswith(".md") else line
                self.write(rel, body)
                self.assertFlags(
                    f"forbidden reference or sibling repository name ({expected})",
                    self.run_check(),
                )

    def test_linked_worktree_resolves_git_common_dir_parent_siblings(self) -> None:
        if not shutil.which("git"):
            self.skipTest("git executable not available")
        main_parent = self.workspace / "main-ws"
        main_repo = main_parent / "alpha-app"
        sibling_repo = main_parent / "zeta-quill"
        (sibling_repo / ".git").mkdir(parents=True)
        main_repo.mkdir(parents=True)

        git_env = _clean_git_env()

        def run_git(cwd: Path, *args: str) -> None:
            proc = subprocess.run(
                ["git", *args],
                cwd=cwd,
                env=git_env,
                stdin=subprocess.DEVNULL,
                capture_output=True,
                text=True,
                encoding="utf-8",
                errors="replace",
                creationflags=CREATE_NO_WINDOW,
                check=False,
            )
            self.assertEqual(proc.returncode, 0, f"git {args} failed: {proc.stderr}")

        run_git(main_repo, "init", "-b", "main")
        run_git(main_repo, "config", "user.name", "Fixture User")
        run_git(main_repo, "config", "user.email", "fixture@example.invalid")
        (main_repo / "README.md").write_text("# Main\n", encoding="utf-8", newline="\n")
        run_git(main_repo, "add", "README.md")
        run_git(main_repo, "commit", "-m", "chore: init")

        wt_root = self.workspace / "isolated-slot" / "wt-alpha"
        wt_root.parent.mkdir(parents=True)
        run_git(main_repo, "worktree", "add", "-b", "docs/test", str(wt_root), "main")
        try:
            self.assertEqual(check_docs._resolve_effective_repo_root(wt_root), main_repo.resolve())
            (wt_root / "README.md").write_text("# Main\n\nBorrowed from zeta-quill.\n", encoding="utf-8", newline="\n")
            errors = self.run_check(root=wt_root)
            self.assertFlags("forbidden reference or sibling repository name (zeta-quill)", errors)
        finally:
            subprocess.run(
                ["git", "worktree", "remove", "--force", str(wt_root)],
                cwd=main_repo,
                env=git_env,
                stdin=subprocess.DEVNULL,
                capture_output=True,
                creationflags=CREATE_NO_WINDOW,
                check=False,
            )

    def test_reference_index_names_and_linear_regex(self) -> None:
        ref_dir = self.workspace / "ref-index"
        ref_dir.mkdir()
        (ref_dir / "README.md").write_text("# Index\n\n### someorg/alphalib\n", encoding="utf-8", newline="\n")
        self.write("docs/guide.md", GOOD_GUIDE + "\nInspired by alphalib.\n")
        self.assertFlags("(alphalib)", self.run_check(ref_dir=str(ref_dir)))

        pat = check_docs._build_sibling_context_pattern("offset")
        spaces = " " * 50_000
        t0 = time.perf_counter()
        for payload in (f"参考{spaces}nomatch", f"offset{spaces}nomatch", f"sibling repo{spaces}nomatch"):
            self.assertIsNone(pat.search(payload))
        self.assertLess(time.perf_counter() - t0, 1.0)


class CliTests(FixtureCase):
    def test_cli_exit_codes_without_echoing_matched_pattern(self) -> None:
        args = ["--root", str(self.root), "--no-registry-check"]
        out_buf = io.StringIO()
        err_buf = io.StringIO()
        with contextlib.redirect_stdout(out_buf), contextlib.redirect_stderr(err_buf):
            self.assertEqual(check_docs.main(args), 0)

        sample = "sk-" + "A1b2C3d4E5f6G7h8I9j0K1l2"
        self.write("docs/guide.md", GOOD_GUIDE + f"\nvalue {sample}\n")
        out_buf = io.StringIO()
        err_buf = io.StringIO()
        with contextlib.redirect_stdout(out_buf), contextlib.redirect_stderr(err_buf):
            code = check_docs.main(args)
        self.assertEqual(code, 1)
        self.assertIn("OpenAI-style secret key", err_buf.getvalue())
        self.assertNotIn(sample, err_buf.getvalue())
        self.assertNotIn(sample, out_buf.getvalue())


if __name__ == "__main__":
    unittest.main(verbosity=1)
