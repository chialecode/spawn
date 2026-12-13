"""Offline stdlib-only unit tests for scripts/generate_icons.py (P0-3).

Run from any directory:
    python -B scripts/test_generate_icons.py
"""

from __future__ import annotations

import contextlib
import io
from pathlib import Path
import struct
import sys
import tempfile
import unittest

SCRIPTS_DIR = Path(__file__).resolve().parent
REPO_ROOT = SCRIPTS_DIR.parent
if str(SCRIPTS_DIR) not in sys.path:
    sys.path.insert(0, str(SCRIPTS_DIR))
sys.dont_write_bytecode = True

import generate_icons as gi  # noqa: E402


class GenerateIconsTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.expected_files = gi.render_all_expected_icons()

    def test_committed_icon_assets_match_deterministic_generator(self) -> None:
        out_buf = io.StringIO()
        err_buf = io.StringIO()
        with contextlib.redirect_stdout(out_buf), contextlib.redirect_stderr(err_buf):
            ok = gi.check_all_icons(REPO_ROOT / "assets", expected_files=self.expected_files)
        self.assertTrue(ok, err_buf.getvalue())
        self.assertIn("check passed", out_buf.getvalue())

    def test_png_and_ico_headers_dimensions_and_sizes_contract(self) -> None:
        for stem in ("icon", "icon-dev"):
            png = self.expected_files[f"{stem}.png"]
            self.assertTrue(png.startswith(b"\x89PNG\r\n\x1a\n"))
            width, height, bit_depth, color_type = struct.unpack(">IIBB", png[16:26])
            self.assertEqual((width, height, bit_depth, color_type), (gi.PNG_SIZE, gi.PNG_SIZE, 8, 6))

            ico = self.expected_files[f"{stem}.ico"]
            reserved, ico_type, count = struct.unpack("<HHH", ico[:6])
            self.assertEqual((reserved, ico_type, count), (0, 1, len(gi.ICO_SIZES)))
            dims: list[int] = []
            for idx in range(count):
                entry = ico[6 + idx * 16 : 6 + (idx + 1) * 16]
                w_byte, h_byte, _pal, _res, _planes, bpp, size, offset = struct.unpack("<BBBBHHII", entry)
                dim = 256 if w_byte == 0 else w_byte
                self.assertEqual(w_byte, h_byte)
                self.assertEqual(bpp, 32)
                self.assertTrue(ico[offset : offset + size].startswith(b"\x89PNG\r\n\x1a\n"))
                dims.append(dim)
            self.assertEqual(tuple(dims), gi.ICO_SIZES)

    def test_brand_colors_and_dev_badge_geometry(self) -> None:
        # Center of background rounded square (outside S stroke) is #3C4043.
        self.assertEqual(gi.sample_release(150.0, 512.0), gi.BACKGROUND)
        # Center of middle S bar is pure white #FFFFFF.
        self.assertEqual(gi.sample_release(512.0, 512.0), gi.LETTER)
        # Outside rounded square corner is transparent (None).
        self.assertIsNone(gi.sample_release(10.0, 10.0))
        # Dev amber badge region (#F3A115) vs badge glyph (#202124) exists only on dev mark.
        self.assertEqual(gi.sample_dev(600.0, 880.0), gi.BADGE)
        self.assertEqual(gi.sample_dev(735.0, 880.0), gi.BADGE_TEXT)
        self.assertEqual(gi.sample_release(600.0, 880.0), gi.BACKGROUND)

    def test_check_detects_missing_or_tampered_icons(self) -> None:
        with tempfile.TemporaryDirectory(prefix="spawn-gen-icons-") as td:
            tmp_dir = Path(td)
            err = io.StringIO()
            with contextlib.redirect_stderr(err):
                rc = gi.main(["--check", "--assets-dir", str(tmp_dir)])
            self.assertEqual(rc, 1)
            self.assertIn("missing icon.png", err.getvalue())

            for name, payload in self.expected_files.items():
                (tmp_dir / name).write_bytes(payload)

            self.assertTrue(gi.check_all_icons(tmp_dir, expected_files=self.expected_files))

            tampered = bytearray(self.expected_files["icon.png"])
            tampered[-5] ^= 0x01
            (tmp_dir / "icon.png").write_bytes(bytes(tampered))

            err = io.StringIO()
            with contextlib.redirect_stderr(err):
                self.assertFalse(gi.check_all_icons(tmp_dir, expected_files=self.expected_files))
            self.assertIn("icon.png differs", err.getvalue())

    def test_downsample_box_rgba_preserves_solid_color(self) -> None:
        solid = bytes((0x3C, 0x40, 0x43, 0xFF)) * (8 * 8)
        down = gi.downsample_box_rgba(solid, 8, 4)
        self.assertEqual(len(down), 4 * 4 * 4)
        self.assertEqual(down[:4], bytes((0x3C, 0x40, 0x43, 0xFF)))
        non_int = gi.downsample_box_rgba(solid, 8, 3)
        self.assertEqual(len(non_int), 3 * 3 * 4)
        self.assertEqual(non_int[:4], bytes((0x3C, 0x40, 0x43, 0xFF)))


if __name__ == "__main__":
    unittest.main(verbosity=1)
