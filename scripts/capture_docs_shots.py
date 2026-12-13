"""Deterministic headless documentation screenshot exporter for SPAWN.

Zero third-party dependencies (Python 3.12+ standard library only).
Invokes Spawn.Architecture.GateTests' UiShotsGateTests with SPAWN_EXPORT_DOCS_SHOTS=1
under strict temp-dir isolation, silent low-priority process flags, and offline
network tripwire so curated docs/assets/*.png files are always reproducible from
100% synthetic fixtures (never touching real user Steam/GOG libraries).

Usage:
    python -B scripts/capture_docs_shots.py                  # Export to docs/assets/
    python -B scripts/capture_docs_shots.py --out-dir <dir>  # Export to custom dir
    python -B scripts/capture_docs_shots.py --check          # Verify export in temp dir without touching git tree
"""

from __future__ import annotations

import argparse
import os
from pathlib import Path
import struct
import subprocess
import sys
import tempfile


ROOT = Path(__file__).resolve().parents[1]
GATE_TEST_PROJECT = "tests/Spawn.Architecture.GateTests/Spawn.Architecture.GateTests.csproj"
EXPECTED_SHOTS = (
    "hero-library-light.png",
    "hero-library-dark.png",
    "save-branch-graph-light.png",
    "save-branch-graph-dark.png",
    "overlay-themes.png",
)
PNG_SIGNATURE = b"\x89PNG\r\n\x1a\n"
BELOW_NORMAL_PRIORITY_CLASS = 0x00004000
CREATE_NO_WINDOW = 0x08000000
CREATION_FLAGS = (BELOW_NORMAL_PRIORITY_CLASS | CREATE_NO_WINDOW) if sys.platform == "win32" else 0
NETWORK_TRIPWIRE_PROXY = "http://127.0.0.1:9"


def read_png_dimensions(path: Path) -> tuple[int, int]:
    """Read width and height from a PNG file's IHDR chunk."""
    header = path.read_bytes()[:24]
    if len(header) < 24 or not header.startswith(PNG_SIGNATURE) or header[12:16] != b"IHDR":
        raise ValueError(f"{path.name}: not a valid PNG file")
    width, height = struct.unpack(">II", header[16:24])
    if width <= 0 or height <= 0:
        raise ValueError(f"{path.name}: invalid dimensions {width}x{height}")
    return width, height


def build_capture_env(temp_root: Path, out_dir: Path) -> dict[str, str]:
    """Build strictly isolated, offline, headless environment for screenshot export."""
    data_dir = temp_root / "data"
    vault_dir = temp_root / "vault"
    data_dir.mkdir(parents=True, exist_ok=True)
    vault_dir.mkdir(parents=True, exist_ok=True)

    env = os.environ.copy()
    env.update(
        {
            "PYTHONDONTWRITEBYTECODE": "1",
            "PYTHONUTF8": "1",
            "DOTNET_CLI_UI_LANGUAGE": "en-US",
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
            "SPAWN_EXPORT_DOCS_SHOTS": "1",
            "SPAWN_DOCS_SHOTS_DIR": str(out_dir),
            "HTTP_PROXY": NETWORK_TRIPWIRE_PROXY,
            "HTTPS_PROXY": NETWORK_TRIPWIRE_PROXY,
            "ALL_PROXY": NETWORK_TRIPWIRE_PROXY,
            "http_proxy": NETWORK_TRIPWIRE_PROXY,
            "https_proxy": NETWORK_TRIPWIRE_PROXY,
            "all_proxy": NETWORK_TRIPWIRE_PROXY,
            "SPAWN_NETWORK_TRIPWIRE": NETWORK_TRIPWIRE_PROXY,
        }
    )
    env.pop("NO_PROXY", None)
    env.pop("no_proxy", None)
    return env


def verify_exported_shots(out_dir: Path) -> list[tuple[str, int, int, int]]:
    """Verify every expected curated screenshot exists, is non-empty, and has valid PNG headers."""
    summary: list[tuple[str, int, int, int]] = []
    for name in EXPECTED_SHOTS:
        shot_path = out_dir / name
        if not shot_path.is_file():
            raise FileNotFoundError(f"Expected exported screenshot not found: {shot_path}")
        size_bytes = shot_path.stat().st_size
        if size_bytes < 8192:
            raise ValueError(f"{name}: exported PNG unexpectedly small ({size_bytes} bytes)")
        width, height = read_png_dimensions(shot_path)
        summary.append((name, width, height, size_bytes))
    return summary


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--out-dir",
        type=Path,
        default=ROOT / "docs" / "assets",
        help="Target directory for curated PNG screenshots (default: docs/assets).",
    )
    parser.add_argument(
        "--check",
        action="store_true",
        help="Export into a temporary directory and verify all PNGs without modifying the working tree.",
    )
    parser.add_argument(
        "--configuration",
        default="Release",
        choices=("Debug", "Release"),
        help="dotnet test build configuration (default: Release).",
    )
    parser.add_argument(
        "--no-build",
        action="store_true",
        help="Pass --no-build to dotnet test.",
    )
    args = parser.parse_args(argv)

    with tempfile.TemporaryDirectory(prefix="spawn-docs-shots-") as tmp_str:
        tmp_root = Path(tmp_str)
        target_dir = (tmp_root / "shots") if args.check else args.out_dir.resolve()
        target_dir.mkdir(parents=True, exist_ok=True)
        env = build_capture_env(tmp_root, target_dir)

        cmd = [
            "dotnet",
            "test",
            GATE_TEST_PROJECT,
            "-c",
            args.configuration,
            "--filter",
            "FullyQualifiedName~UiShotsGateTests",
            "-nologo",
            "--verbosity",
            "minimal",
            "--results-directory",
            str(tmp_root / "results"),
            "--blame-hang-timeout",
            "90s",
            "--blame-hang-dump-type",
            "none",
        ]
        if args.no_build:
            cmd.append("--no-build")

        proc = subprocess.run(
            cmd,
            cwd=ROOT,
            env=env,
            stdin=subprocess.DEVNULL,
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            creationflags=CREATION_FLAGS,
            check=False,
        )
        if proc.stdout.strip():
            print(proc.stdout.strip())
        if proc.stderr.strip():
            print(proc.stderr.strip(), file=sys.stderr)
        if proc.returncode != 0:
            return proc.returncode

        verified = verify_exported_shots(target_dir)
        mode_label = "CHECK PASS" if args.check else f"EXPORTED to {target_dir}"
        print(f"[capture_docs_shots] {mode_label}:")
        for name, width, height, size_bytes in verified:
            print(f"  - {name}: {width}x{height} ({size_bytes / 1024:.1f} KiB)")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
