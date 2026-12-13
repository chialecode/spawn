"""Everyday silent low-priority quick gate for SPAWN (Level 1 Gate).

Requires Python 3.12+ standard library only.
Executes in strict sequence with BELOW_NORMAL_PRIORITY_CLASS | CREATE_NO_WINDOW on Windows
and isolated temporary data directories (SPAWN_DATA_DIR / SPAWN_VAULT_DIR):
1. python -B scripts/check_docs.py
2. python -B scripts/test_release.py [--fast]
3. python -B scripts/test_package.py [--fast]
4. dotnet build Spawn.sln -c Release -nologo -v quiet
5. dotnet test Spawn.sln -c Release --no-build -nologo --verbosity minimal [--filter ...]
   (offline network tripwire: HTTP(S)_PROXY -> dead local port)
6. git diff --check (and --cached --check)

Modes:
- Default (auto, used by .githooks/pre-push): Tier 1 fast gate (skips Category=Installer
  and uses --fast Python subsets) unless packaging/asset/host-csproj/release paths changed
  vs merge-base origin/main HEAD (or git detection fails, which fails safe to full).
- --fast: explicit Tier 1 fast gate (Category!=Installer, --fast Python subsets).
- --inner: inner-loop dev gate (Category!=Installer&Category!=SlowIntegration, --fast Python subsets).
- --full: full Stage Gate (all tests including Category=Installer + full Python suites).

P0 guards (CleanHostArchitectureGateTests, MainWindow headless STA init, static Pack URI,
TypeScale, PlayerLanguage, ReleaseWorkflowGateTests) run unconditionally in every mode.
"""

from __future__ import annotations

import argparse
import ctypes
from dataclasses import dataclass
import json
import locale
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import time


ROOT = Path(__file__).resolve().parents[1]
BUDGET_SECONDS = 300.0

BELOW_NORMAL_PRIORITY_CLASS = 0x00004000
CREATE_NO_WINDOW = 0x08000000
SEM_FAILCRITICALERRORS = 0x0001
SEM_NOGPFAULTERRORBOX = 0x0002
SEM_NOOPENFILEERRORBOX = 0x8000

CREATION_FLAGS = (BELOW_NORMAL_PRIORITY_CLASS | CREATE_NO_WINDOW) if sys.platform == "win32" else 0

PACKAGING_EXACT_TRIGGERS = frozenset(
    {
        "Directory.Build.props",
        "Directory.Packages.props",
        "global.json",
        "LICENSE",
        "THIRD-PARTY-NOTICES.txt",
        "scripts/package.py",
        "scripts/generate_icons.py",
        "scripts/test_package.py",
        "src/Spawn.Host/Spawn.Host.csproj",
        "src/Spawn.OverlayHost/Spawn.OverlayHost.csproj",
        "src/Spawn.TrainerWorker/Spawn.TrainerWorker.csproj",
        ".github/workflows/ci.yml",
        ".github/workflows/release.yml",
    }
)
PACKAGING_PREFIX_TRIGGERS = (
    "installer/",
    "assets/icon",
)

RELEASE_EXACT_TRIGGERS = frozenset(
    {
        "global.json",
        "scripts/release.py",
        "scripts/sign_update.cs",
        "scripts/test_release.py",
        ".github/workflows/release.yml",
    }
)
RELEASE_PREFIX_TRIGGERS = (
    "release-keys/",
)


@dataclass(frozen=True)
class GatePlan:
    mode: str
    run_full_release: bool
    run_full_package: bool
    dotnet_filter: str | None
    auto_escalated: tuple[str, ...]
    changed_paths_detected: int | None
    skipped_by_tier: tuple[str, ...]


def _clean_git_env(base_env: dict[str, str] | None = None) -> dict[str, str]:
    """Scrub inherited GIT_* variables so git commands never read hook-injected repo state."""
    source = base_env if base_env is not None else os.environ
    return {k: v for k, v in source.items() if not k.upper().startswith("GIT_")}


def _normalize_repo_path(raw: str) -> str:
    rel = raw.strip().replace("\\", "/")
    while rel.startswith("./"):
        rel = rel[2:]
    return rel


def collect_changed_paths(repo_root: Path, env: dict[str, str] | None = None) -> list[str] | None:
    """Return normalized paths changed vs merge-base (origin/main or main) plus working-tree changes.

    Returns None when git state cannot be determined (shallow clone, missing main ref, git error)
    so callers fail safe by escalating to full checks.
    """
    git_env = _clean_git_env(env)

    def run_git(*git_args: str) -> subprocess.CompletedProcess[bytes]:
        return subprocess.run(
            ["git", *git_args],
            cwd=repo_root,
            env=git_env,
            stdin=subprocess.DEVNULL,
            capture_output=True,
            creationflags=CREATION_FLAGS,
            check=False,
        )

    merge_base: str | None = None
    for base_ref in ("origin/main", "main"):
        proc = run_git("merge-base", base_ref, "HEAD")
        if proc.returncode == 0:
            candidate = decode_child_output(proc.stdout).strip()
            if candidate:
                merge_base = candidate
                break

    if not merge_base:
        return None

    changed: set[str] = set()
    queries = (
        ("diff", "--name-only", f"{merge_base}...HEAD"),
        ("diff", "--name-only"),
        ("diff", "--cached", "--name-only"),
        ("ls-files", "--others", "--exclude-standard"),
    )
    for query in queries:
        proc = run_git(*query)
        if proc.returncode != 0:
            return None
        for line in decode_child_output(proc.stdout).splitlines():
            norm = _normalize_repo_path(line)
            if norm:
                changed.add(norm)

    return sorted(changed)


def classify_changed_paths(paths: list[str] | None) -> tuple[bool, bool]:
    """Classify whether changed paths require full packaging/installer or release/signing checks."""
    if paths is None:
        return True, True

    packaging_touched = False
    release_touched = False
    for raw in paths:
        rel = _normalize_repo_path(raw)
        if not rel:
            continue
        if rel in PACKAGING_EXACT_TRIGGERS or any(rel.startswith(prefix) for prefix in PACKAGING_PREFIX_TRIGGERS):
            packaging_touched = True
        if rel in RELEASE_EXACT_TRIGGERS or any(rel.startswith(prefix) for prefix in RELEASE_PREFIX_TRIGGERS):
            release_touched = True
    return packaging_touched, release_touched


def resolve_gate_plan(mode: str, changed_paths: list[str] | None = None) -> GatePlan:
    """Build an explicit execution plan for auto, fast, inner, or full mode."""
    if mode == "full":
        return GatePlan(
            mode="full",
            run_full_release=True,
            run_full_package=True,
            dotnet_filter=None,
            auto_escalated=(),
            changed_paths_detected=len(changed_paths) if changed_paths is not None else None,
            skipped_by_tier=(),
        )
    if mode == "fast":
        return GatePlan(
            mode="fast",
            run_full_release=False,
            run_full_package=False,
            dotnet_filter="Category!=Installer",
            auto_escalated=(),
            changed_paths_detected=len(changed_paths) if changed_paths is not None else None,
            skipped_by_tier=("test_release:sign_update_e2e", "test_package:nsis_and_icons", "dotnet_test:Category=Installer"),
        )
    if mode == "inner":
        return GatePlan(
            mode="inner",
            run_full_release=False,
            run_full_package=False,
            dotnet_filter="Category!=Installer&Category!=SlowIntegration",
            auto_escalated=(),
            changed_paths_detected=len(changed_paths) if changed_paths is not None else None,
            skipped_by_tier=(
                "test_release:sign_update_e2e",
                "test_package:nsis_and_icons",
                "dotnet_test:Category=Installer",
                "dotnet_test:Category=SlowIntegration",
            ),
        )

    # Default auto mode: Tier 1 fast unless packaging/release triggers changed (or git failed -> fail-safe full).
    packaging_touched, release_touched = classify_changed_paths(changed_paths)
    escalated: list[str] = []
    skipped: list[str] = []
    if changed_paths is None:
        escalated.append("git-base-unavailable:full-fallback")
    if release_touched:
        escalated.append("test_release:full")
    else:
        skipped.append("test_release:sign_update_e2e")
    if packaging_touched:
        escalated.append("test_package:full")
        escalated.append("dotnet_test:Category=Installer")
    else:
        skipped.append("test_package:nsis_and_icons")
        skipped.append("dotnet_test:Category=Installer")

    return GatePlan(
        mode="auto",
        run_full_release=release_touched,
        run_full_package=packaging_touched,
        dotnet_filter=None if packaging_touched else "Category!=Installer",
        auto_escalated=tuple(escalated),
        changed_paths_detected=len(changed_paths) if changed_paths is not None else None,
        skipped_by_tier=tuple(skipped),
    )


def configure_silent_process_host() -> None:
    """Suppress Windows crash/error popups and lower current runner priority."""
    if sys.platform != "win32":
        return
    try:
        kernel32 = ctypes.windll.kernel32
        kernel32.SetErrorMode(
            SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX | SEM_NOOPENFILEERRORBOX
        )
        current_process = kernel32.GetCurrentProcess()
        kernel32.SetPriorityClass(current_process, BELOW_NORMAL_PRIORITY_CLASS)
    except OSError:
        pass


def configure_console_streams() -> None:
    """Never crash on legacy console code pages (e.g. GBK/cp936): replace unencodable characters."""
    for stream in (sys.stdout, sys.stderr):
        reconfigure = getattr(stream, "reconfigure", None)
        if reconfigure is not None:
            try:
                reconfigure(errors="replace")
            except (OSError, ValueError):
                pass


def decode_child_output(raw: bytes | None) -> str:
    """Decode child output as UTF-8 first, then fall back to the active ANSI/OEM code page (e.g. GBK)."""
    if not raw:
        return ""
    try:
        return raw.decode("utf-8")
    except UnicodeDecodeError:
        fallback = locale.getpreferredencoding(False) or "mbcs"
        return raw.decode(fallback, errors="replace")


def build_isolated_env(temp_root: Path) -> dict[str, str]:
    """Build child process environment with strict temp data isolation and quiet flags."""
    data_dir = temp_root / "data"
    vault_dir = temp_root / "vault"
    data_dir.mkdir(parents=True, exist_ok=True)
    vault_dir.mkdir(parents=True, exist_ok=True)

    env = os.environ.copy()
    env.update(
        {
            "PYTHONDONTWRITEBYTECODE": "1",
            "PYTHONUTF8": "1",
            "PYTHONIOENCODING": "utf-8",
            "DOTNET_CLI_UI_LANGUAGE": "en-US",
            "VSLANG": "1033",
            "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
            "DOTNET_NOLOGO": "1",
            "DOTNET_SKIP_FIRST_TIME_EXPERIENCE": "1",
            "MSBUILDDISABLENODEREUSE": "1",
            "SPAWN_CHANNEL": "test",
            "SPAWN_DATA_DIR": str(data_dir),
            "SPAWN_VAULT_DIR": str(vault_dir),
            "SPAWN_TEST_HEADLESS": "1",
            "SPAWN_HEADLESS_TEST": "1",
            "SPAWN_MUTE_AUDIO": "1",
        }
    )
    return env


NETWORK_TRIPWIRE_PROXY = "http://127.0.0.1:9"


def build_network_tripwire_env(base_env: dict[str, str]) -> dict[str, str]:
    """Route every proxy-aware HTTP client in the test run to a dead local port so accidental real-network
    access fails loudly instead of silently depending on the Internet (tests must be 100% offline)."""
    env = dict(base_env)
    for key in ("HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy"):
        env[key] = NETWORK_TRIPWIRE_PROXY
    for key in ("NO_PROXY", "no_proxy"):
        env.pop(key, None)
    env["SPAWN_NETWORK_TRIPWIRE"] = NETWORK_TRIPWIRE_PROXY
    return env


def parse_dotnet_test_counts(output: str) -> dict[str, int]:
    """Extract aggregated passed/failed/skipped/total/suites counts from dotnet test output."""
    passed = 0
    failed = 0
    skipped = 0
    total = 0
    suites = 0

    # Matches English and Chinese vstest/dotnet test minimal summary lines.
    en_pattern = re.compile(
        r"Passed!\s*-\s*Failed:\s*(\d+),\s*Passed:\s*(\d+),\s*Skipped:\s*(\d+),\s*Total:\s*(\d+)",
        re.I,
    )
    en_fail_pattern = re.compile(
        r"Failed!\s*-\s*Failed:\s*(\d+),\s*Passed:\s*(\d+),\s*Skipped:\s*(\d+),\s*Total:\s*(\d+)",
        re.I,
    )
    zh_pattern = re.compile(
        r"(?:已通过|通过|失败)!\s*-\s*失败:\s*(\d+)[，,]\s*(?:已)?通过:\s*(\d+)[，,]\s*已跳过:\s*(\d+)[，,]\s*总计:\s*(\d+)"
    )

    for line in output.splitlines():
        m = en_pattern.search(line) or en_fail_pattern.search(line) or zh_pattern.search(line)
        if m:
            suites += 1
            failed += int(m.group(1))
            passed += int(m.group(2))
            skipped += int(m.group(3))
            total += int(m.group(4))

    if suites == 0:
        return {}
    return {
        "suites": suites,
        "passed": passed,
        "failed": failed,
        "skipped": skipped,
        "total": total,
    }


def sanitize_output(text: str) -> str:
    """Strip audible bell characters so terminal output stays 100% silent."""
    return text.replace("\x07", "")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--root",
        type=Path,
        default=ROOT,
        help="Repository root directory.",
    )
    mode_group = parser.add_mutually_exclusive_group()
    mode_group.add_argument(
        "--full",
        action="store_true",
        help="Run the full Stage Gate (all tests including Category=Installer + full Python suites).",
    )
    mode_group.add_argument(
        "--fast",
        action="store_true",
        help="Force Tier 1 fast mode (skip Category=Installer + --fast Python subsets) regardless of changed paths.",
    )
    mode_group.add_argument(
        "--inner",
        action="store_true",
        help="Run inner-loop dev gate (skip Category=Installer & Category=SlowIntegration + --fast Python subsets).",
    )
    args = parser.parse_args(argv)
    repo_root = args.root.resolve()

    configure_silent_process_host()
    configure_console_streams()
    started = time.perf_counter()
    steps: list[dict[str, object]] = []
    test_summary: dict[str, int] = {}

    requested_mode = "full" if args.full else ("fast" if args.fast else ("inner" if args.inner else "auto"))

    with tempfile.TemporaryDirectory(prefix="spawn-gate-") as tmp_dir_str:
        tmp_dir = Path(tmp_dir_str)
        env = build_isolated_env(tmp_dir)
        changed_paths = collect_changed_paths(repo_root, env) if requested_mode == "auto" else None
        plan = resolve_gate_plan(requested_mode, changed_paths)

        print(
            f"[quick-gate] mode={plan.mode} dotnetFilter={plan.dotnet_filter or '<all>'} "
            f"autoEscalated={list(plan.auto_escalated)} skippedByTier={list(plan.skipped_by_tier)}",
            flush=True,
        )

        release_cmd = [sys.executable, "-B", "scripts/test_release.py"]
        if not plan.run_full_release:
            release_cmd.append("--fast")

        package_cmd = [sys.executable, "-B", "scripts/test_package.py"]
        if not plan.run_full_package:
            package_cmd.append("--fast")

        results_dir = tmp_dir / "test-results"
        hang_timeout = "120s" if plan.dotnet_filter is None else "60s"
        dotnet_test_cmd = [
            "dotnet",
            "test",
            "Spawn.sln",
            "-c",
            "Release",
            "--no-build",
            "-nologo",
            "--verbosity",
            "minimal",
            "--results-directory",
            str(results_dir),
            "--blame-hang-timeout",
            hang_timeout,
            "--blame-hang-dump-type",
            "none",
        ]
        if plan.dotnet_filter:
            dotnet_test_cmd.extend(["--filter", plan.dotnet_filter])

        commands: tuple[tuple[str, list[str]], ...] = (
            ("check_docs", [sys.executable, "-B", "scripts/check_docs.py"]),
            ("test_check_docs", [sys.executable, "-B", "scripts/test_check_docs.py"]),
            ("test_workflows", [sys.executable, "-B", "scripts/test_workflows.py"]),
            ("test_release", release_cmd),
            ("test_package", package_cmd),
            ("dotnet_build", ["dotnet", "build", "Spawn.sln", "-c", "Release", "-nologo", "-v", "quiet"]),
            ("dotnet_test", dotnet_test_cmd),
            ("git_diff_check", ["git", "diff", "--check"]),
        )

        def build_summary(status: str) -> dict[str, object]:
            total_elapsed = round(time.perf_counter() - started, 2)
            return {
                "status": status,
                "gate": "quick-gate",
                "mode": plan.mode,
                "autoEscalated": list(plan.auto_escalated),
                "dotnetTestFilter": plan.dotnet_filter,
                "skippedByTier": list(plan.skipped_by_tier),
                "seconds": total_elapsed,
                "budgetSeconds": BUDGET_SECONDS,
                "overBudget": total_elapsed > BUDGET_SECONDS,
                "tests": test_summary,
                "steps": steps,
            }

        for step_name, cmd in commands:
            step_start = time.perf_counter()
            shown_cmd = " ".join(cmd if cmd[0] != sys.executable else ["python", *cmd[1:]])
            print(f"[quick-gate] -> {step_name}: {shown_cmd}", flush=True)

            if step_name in {"dotnet_test", "test_release", "test_package", "test_check_docs", "test_workflows"}:
                step_env = build_network_tripwire_env(env)
            elif step_name == "git_diff_check":
                step_env = _clean_git_env(env)
            else:
                step_env = env

            proc = subprocess.run(
                cmd,
                cwd=repo_root,
                env=step_env,
                stdin=subprocess.DEVNULL,
                capture_output=True,
                creationflags=CREATION_FLAGS,
                check=False,
            )
            proc_stdout = decode_child_output(proc.stdout)
            proc_stderr = decode_child_output(proc.stderr)

            # Also verify staged diff hygiene during git_diff_check.
            extra_code = 0
            extra_out = ""
            if step_name == "git_diff_check" and proc.returncode == 0:
                staged = subprocess.run(
                    ["git", "diff", "--cached", "--check"],
                    cwd=repo_root,
                    env=_clean_git_env(env),
                    stdin=subprocess.DEVNULL,
                    capture_output=True,
                    creationflags=CREATION_FLAGS,
                    check=False,
                )
                extra_code = staged.returncode
                extra_out = decode_child_output(staged.stdout) + decode_child_output(staged.stderr)

            elapsed = round(time.perf_counter() - step_start, 2)
            combined_stdout = sanitize_output(proc_stdout + extra_out).strip()
            combined_stderr = sanitize_output(proc_stderr).strip()
            exit_code = proc.returncode if proc.returncode != 0 else extra_code
            ok = exit_code == 0

            if combined_stdout:
                print(combined_stdout, flush=True)
            if combined_stderr:
                print(combined_stderr, file=sys.stderr, flush=True)

            step_record: dict[str, object] = {
                "name": step_name,
                "ok": ok,
                "exitCode": exit_code,
                "seconds": elapsed,
            }
            if step_name == "dotnet_test":
                counts = parse_dotnet_test_counts(f"{combined_stdout}\n{combined_stderr}")
                if counts:
                    test_summary = counts
                    step_record["tests"] = counts

            steps.append(step_record)
            status_word = "PASS" if ok else f"FAIL (exit {exit_code})"
            print(f"[quick-gate] <- {step_name}: {status_word} ({elapsed:.2f}s)", flush=True)

            if not ok:
                print(json.dumps(build_summary("failed"), ensure_ascii=False), flush=True)
                return exit_code or 1

    print(json.dumps(build_summary("passed"), ensure_ascii=False), flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
