"""Offline stdlib-only unit tests for scripts/fetch_nsis.py.

Run from any directory:
    python -B scripts/test_fetch_nsis.py
"""

from __future__ import annotations

import contextlib
import hashlib
import io
from pathlib import Path
import sys
import tempfile
import unittest
from unittest import mock
import zipfile

SCRIPTS_DIR = Path(__file__).resolve().parent
if str(SCRIPTS_DIR) not in sys.path:
    sys.path.insert(0, str(SCRIPTS_DIR))
sys.dont_write_bytecode = True

import fetch_nsis  # noqa: E402


def _build_zip(entries: dict[str, bytes]) -> bytes:
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w") as zf:
        for name, payload in entries.items():
            zf.writestr(name, payload)
    return buf.getvalue()


class FetchNsisTests(unittest.TestCase):
    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory(prefix="spawn-fetch-nsis-test-")
        self.tmp = Path(self._tmp.name)
        self.target = self.tmp / ".tools" / "nsis-3.13"

    def tearDown(self) -> None:
        self._tmp.cleanup()

    def test_constants_pin_official_nsis_3_13(self) -> None:
        self.assertEqual(fetch_nsis.NSIS_VERSION, "3.13")
        self.assertEqual(
            fetch_nsis.NSIS_ZIP_URL,
            "https://downloads.sourceforge.net/project/nsis/NSIS%203/3.13/nsis-3.13.zip",
        )
        self.assertRegex(fetch_nsis.NSIS_ZIP_SHA256, r"^[0-9a-f]{64}$")

    def test_validate_archive_entry_accepts_safe_and_rejects_escapes(self) -> None:
        root_prefix = "nsis-3.13/"
        self.assertIsNone(fetch_nsis.validate_archive_entry("nsis-3.13/", root_prefix))
        self.assertEqual(
            fetch_nsis.validate_archive_entry("nsis-3.13/Stubs/zlib-x86-unicode", root_prefix).parts,
            ("Stubs", "zlib-x86-unicode"),
        )
        for bad in (
            "other-dir/makensis.exe",
            "nsis-3.13/../escape.exe",
            "nsis-3.13/Stubs/../../escape.exe",
            "nsis-3.13/C:evil.exe",
            "nsis-3.13//absolute.exe",
            "nsis-3.13/sub/./dot.exe",
        ):
            with self.subTest(bad=bad):
                with self.assertRaises(RuntimeError):
                    fetch_nsis.validate_archive_entry(bad, root_prefix)

    def test_fetch_verifies_sha256_extracts_atomically_and_reuses_cache(self) -> None:
        archive_bytes = _build_zip(
            {
                "nsis-3.13/": b"",
                "nsis-3.13/makensis.exe": b"MZ-nsis",
                "nsis-3.13/Stubs/zlib-x86-unicode": b"stub",
            }
        )
        expected_hash = hashlib.sha256(archive_bytes).hexdigest()

        calls = 0

        def fake_download(url: str) -> bytes:
            nonlocal calls
            calls += 1
            self.assertEqual(url, fetch_nsis.NSIS_ZIP_URL)
            return archive_bytes

        found = fetch_nsis.find_makensis(
            {},
            cache_dir=self.target,
            download=fake_download,
            expected_sha256=expected_hash,
        )
        self.assertEqual(calls, 1)
        self.assertEqual(found, self.target / "makensis.exe")
        self.assertEqual(found.read_bytes(), b"MZ-nsis")
        self.assertTrue((self.target / "Stubs" / "zlib-x86-unicode").is_file())
        self.assertEqual(list(self.target.parent.glob(".*staging*")), [])

        def fail_if_called(_url: str) -> bytes:
            raise AssertionError("cached NSIS must not trigger another download")

        cached = fetch_nsis.find_makensis(
            {},
            cache_dir=self.target,
            download=fail_if_called,
            expected_sha256=expected_hash,
        )
        self.assertEqual(cached, found)

    def test_sha256_mismatch_rejected_without_touching_target(self) -> None:
        archive_bytes = _build_zip({"nsis-3.13/makensis.exe": b"tampered"})
        with self.assertRaisesRegex(RuntimeError, "SHA-256 mismatch"):
            fetch_nsis.fetch_pinned_nsis(self.target, download=lambda _url: archive_bytes)
        self.assertFalse(self.target.exists())
        self.assertEqual(list(self.target.parent.glob(".*staging*")), [])

    def test_zip_slip_archive_cleans_up_staging_directory(self) -> None:
        bad_zip = _build_zip({"nsis-3.13/makensis.exe": b"MZ", "nsis-3.13/../pwned.exe": b"bad"})
        digest = hashlib.sha256(bad_zip).hexdigest()
        with self.assertRaisesRegex(RuntimeError, "Unsafe path"):
            fetch_nsis.fetch_pinned_nsis(
                self.target,
                download=lambda _url: bad_zip,
                expected_sha256=digest,
            )
        self.assertFalse(self.target.exists())
        self.assertFalse((self.target.parent / "pwned.exe").exists())
        self.assertEqual(list(self.target.parent.glob(".*staging*")), [])

    def test_missing_makensis_inside_archive_raises(self) -> None:
        no_exe = _build_zip({"nsis-3.13/README.txt": b"hi"})
        digest = hashlib.sha256(no_exe).hexdigest()
        with self.assertRaisesRegex(RuntimeError, "did not contain makensis.exe"):
            fetch_nsis.find_makensis(
                {},
                cache_dir=self.target,
                download=lambda _url: no_exe,
                expected_sha256=digest,
            )

    def test_offline_override_and_no_fetch_cli(self) -> None:
        def offline(_url: str) -> bytes:
            raise OSError("network unreachable")

        with self.assertRaisesRegex(RuntimeError, "SPAWN_MAKENSIS_PATH"):
            fetch_nsis.find_makensis({}, cache_dir=self.target, download=offline)

        with self.assertRaises(FileNotFoundError):
            fetch_nsis.find_makensis({"SPAWN_MAKENSIS_PATH": str(self.tmp / "nope.exe")}, cache_dir=self.target)

        custom_exe = self.tmp / "custom-makensis.exe"
        custom_exe.write_bytes(b"MZ")
        self.assertEqual(
            fetch_nsis.find_makensis({"SPAWN_MAKENSIS_PATH": str(custom_exe)}, cache_dir=self.target),
            custom_exe,
        )

        out = io.StringIO()
        err = io.StringIO()
        with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
            rc = fetch_nsis.main(["--print-version"])
        self.assertEqual(rc, 0)
        self.assertEqual(out.getvalue().strip(), fetch_nsis.NSIS_VERSION)

        out = io.StringIO()
        err = io.StringIO()
        with mock.patch.dict("os.environ", {}, clear=True):
            with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
                rc = fetch_nsis.main(["--cache-dir", str(self.target), "--no-fetch"])
        self.assertEqual(rc, 1)
        self.assertIn("NSIS 3.13 not found", err.getvalue())


if __name__ == "__main__":
    unittest.main(verbosity=1)
