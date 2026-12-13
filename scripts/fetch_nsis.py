"""Zero-dependency SHA-256 verified NSIS 3.13 bootstrapper for SPAWN.

Requires Python 3.12+ standard library only.
Downloads the pinned official NSIS 3.13 zip archive on first use, verifies its exact
SHA-256 digest, validates every zip member against Zip-Slip / path-traversal / drive
escapes, and atomically extracts it into `.tools/nsis-3.13/`.

Usage:
    python -B scripts/fetch_nsis.py
    python -B scripts/fetch_nsis.py --cache-dir .tools/nsis-3.13
    python -B scripts/fetch_nsis.py --no-fetch
"""

from __future__ import annotations

import argparse
from collections.abc import Callable
import hashlib
import io
import os
from pathlib import Path, PurePosixPath
import shutil
import sys
import urllib.request
import uuid
import zipfile

REPO_ROOT = Path(__file__).resolve().parents[1]
NSIS_VERSION = "3.13"
NSIS_ZIP_URL = "https://downloads.sourceforge.net/project/nsis/NSIS%203/3.13/nsis-3.13.zip"
NSIS_ZIP_SHA256 = "ba63dffc4410ee89193e1cb5a41989991bd77c61068da17e3156d136b7b0b3d8"
NSIS_CACHE_DIR = REPO_ROOT / ".tools" / f"nsis-{NSIS_VERSION}"
NSIS_DOWNLOAD_TIMEOUT_SECONDS = 120.0


def _download_bytes(url: str) -> bytes:
    request = urllib.request.Request(url, headers={"User-Agent": "spawn-fetch-nsis-script"})
    with urllib.request.urlopen(request, timeout=NSIS_DOWNLOAD_TIMEOUT_SECONDS) as response:
        return response.read()


def validate_archive_entry(filename: str, root_prefix: str) -> PurePosixPath | None:
    """Validate an NSIS zip member against wrong-root, absolute, traversal, and drive escapes.

    Returns the relative PurePosixPath under `root_prefix`, or None for the root directory entry itself.
    Raises RuntimeError on any unsafe or unexpected entry.
    """
    normalized = filename.replace("\\", "/")
    if not normalized.startswith(root_prefix):
        raise RuntimeError(f"Unexpected entry in NSIS archive: {filename!r}")
    remainder = normalized[len(root_prefix) :]
    if not remainder:
        return None
    if remainder.startswith("/"):
        raise RuntimeError(f"Unsafe path in NSIS archive: {filename!r}")
    raw_parts = remainder.rstrip("/").split("/")
    if any(part in ("", ".", "..") or ":" in part for part in raw_parts):
        raise RuntimeError(f"Unsafe path in NSIS archive: {filename!r}")
    rel = PurePosixPath(*raw_parts)
    if rel.is_absolute():
        raise RuntimeError(f"Unsafe path in NSIS archive: {filename!r}")
    return rel


def fetch_pinned_nsis(
    target: Path,
    *,
    download: Callable[[str], bytes] | None = None,
    expected_sha256: str | None = None,
    url: str | None = None,
) -> None:
    """Download the pinned NSIS zip, check its SHA-256, and unpack it into `target` atomically."""
    effective_url = NSIS_ZIP_URL if url is None else url
    effective_sha256 = NSIS_ZIP_SHA256 if expected_sha256 is None else expected_sha256

    print(f"[fetch-nsis] fetching NSIS {NSIS_VERSION} (pinned SHA-256) into .tools/{target.name}...")
    try:
        data = (download or _download_bytes)(effective_url)
    except OSError as exc:
        raise RuntimeError(
            f"Could not download NSIS {NSIS_VERSION} from {effective_url}: {exc}. "
            "Download it by hand and set SPAWN_MAKENSIS_PATH, or retry when online."
        ) from exc

    digest = hashlib.sha256(data).hexdigest()
    if digest != effective_sha256:
        raise RuntimeError(
            f"NSIS {NSIS_VERSION} archive SHA-256 mismatch: expected {effective_sha256}, got {digest}; not using it"
        )

    root_prefix = f"nsis-{NSIS_VERSION}/"
    target.parent.mkdir(parents=True, exist_ok=True)
    staging = target.parent / f".{target.name}.staging-{uuid.uuid4().hex}"
    try:
        with zipfile.ZipFile(io.BytesIO(data)) as archive:
            for info in archive.infolist():
                rel = validate_archive_entry(info.filename, root_prefix)
                if rel is None:
                    continue
                dest = staging.joinpath(*rel.parts)
                if info.is_dir():
                    dest.mkdir(parents=True, exist_ok=True)
                    continue
                dest.parent.mkdir(parents=True, exist_ok=True)
                with archive.open(info) as src, open(dest, "wb") as dst:
                    shutil.copyfileobj(src, dst)
        if target.exists():
            shutil.rmtree(target)
        os.replace(staging, target)
    finally:
        if staging.exists():
            shutil.rmtree(staging, ignore_errors=True)


def find_makensis(
    env: dict[str, str] | None = None,
    *,
    cache_dir: Path | None = None,
    fetch: bool = True,
    download: Callable[[str], bytes] | None = None,
    expected_sha256: str | None = None,
) -> Path:
    """Return makensis.exe of the pinned NSIS build, fetching the verified archive once if missing.

    SPAWN_MAKENSIS_PATH overrides the location; installer/spawn.nsi itself rejects any version
    other than NSIS_VERSION.
    """
    effective_env = env if env is not None else os.environ
    override = effective_env.get("SPAWN_MAKENSIS_PATH", "").strip()
    if override:
        candidate = Path(override)
        if not candidate.is_file():
            raise FileNotFoundError(f"SPAWN_MAKENSIS_PATH does not name a file: {override}")
        return candidate

    target = cache_dir if cache_dir is not None else NSIS_CACHE_DIR
    makensis = target / "makensis.exe"
    if makensis.is_file():
        return makensis
    if not fetch:
        raise FileNotFoundError(
            f"NSIS {NSIS_VERSION} not found at .tools/{target.name}/makensis.exe; "
            "run scripts/fetch_nsis.py once to fetch it, or set SPAWN_MAKENSIS_PATH"
        )
    fetch_pinned_nsis(target, download=download, expected_sha256=expected_sha256)
    if not makensis.is_file():
        raise RuntimeError(f"NSIS {NSIS_VERSION} archive did not contain makensis.exe")
    return makensis


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--cache-dir",
        type=Path,
        default=NSIS_CACHE_DIR,
        help="Target cache directory for pinned NSIS extraction.",
    )
    parser.add_argument(
        "--no-fetch",
        action="store_true",
        help="Fail instead of downloading if makensis.exe is not already cached.",
    )
    parser.add_argument(
        "--print-version",
        action="store_true",
        help="Print the pinned NSIS version and exit.",
    )
    args = parser.parse_args(argv)
    if args.print_version:
        print(NSIS_VERSION)
        return 0
    try:
        makensis = find_makensis(cache_dir=args.cache_dir, fetch=not args.no_fetch)
    except Exception as exc:
        print(f"[fetch-nsis] FAIL: {exc}", file=sys.stderr)
        return 1
    print(makensis)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
