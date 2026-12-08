"""Synthetic end-to-end fixtures; usage: python3 test_cli.py dotnet path/to/tool.dll."""
import json
from pathlib import Path
import struct
import subprocess
import sys
from tempfile import TemporaryDirectory
import unittest

COMMAND = sys.argv[1:]
sys.argv[1:] = []


def dds(width, height, mips, payload_bytes, *, fourcc=b"DXT1", dxgi=None,
        dim=3, layers=1, cube=False, caps=0, rgb=False, depth=0):
    data = bytearray(128)
    data[:4] = b"DDS "
    for off, val in {4: 124, 8: 0x1007, 12: height, 16: width, 24: depth,
                     28: mips, 76: 32, 80: 0x41 if rgb else 4,
                     108: 0x1000, 112: caps}.items():
        struct.pack_into("<I", data, off, val)
    if rgb:
        struct.pack_into("<IIIII", data, 88, 32, 255, 65280, 16711680, 4278190080)
    else:
        data[84:88] = b"DX10" if dxgi is not None else fourcc
    if dxgi is not None:
        data.extend(struct.pack("<IIIII", dxgi, dim, 4 if cube else 0, layers, 0))
    return bytes(data) + bytes(payload_bytes)


class CliTests(unittest.TestCase):
    def setUp(self):
        self.tmp = TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)

    def put(self, data, name="test.dds"):
        path = Path(self.tmp.name, name)
        path.write_bytes(data)
        return path

    def run_cli(self, *args, code=0):
        process = subprocess.run([*COMMAND, *map(str, args)], capture_output=True, text=True, timeout=10)
        self.assertEqual(process.returncode, code, process.stderr)
        return process

    def parsed(self, *args, code=0):
        return json.loads(self.run_cli("--json", *args, code=code).stdout)

    def test_npot_bc1_rounds_up_and_halves(self):
        x = self.parsed(self.put(dds(9, 5, 4, 72)))
        self.assertEqual(x["totalBytes"], 72)
        self.assertEqual([m["totalBytes"] for m in x["textures"][0]["mips"]], [48, 8, 8, 8])

    def test_rgba_exact_texels(self):
        x = self.parsed(self.put(dds(3, 5, 3, 72, rgb=True)))
        self.assertEqual(x["totalBytes"], 72)
        self.assertEqual([m["bytesPerFace"] for m in x["textures"][0]["mips"]], [60, 8, 4])

    def test_bc7_cube_array_per_face_total(self):
        x = self.parsed(self.put(dds(8, 8, 4, 1344, dxgi=99, layers=2, cube=True)))
        t = x["textures"][0]
        self.assertEqual((t["format"], t["faces"], t["layers"]), ("BC7", 6, 2))
        self.assertEqual(x["totalBytes"], 1344)
        self.assertEqual([m["totalBytes"] for m in t["mips"]], [768, 192, 192, 192])

    def test_bc4_texture_array_and_zero_mips(self):
        x = self.parsed(self.put(dds(1, 1, 0, 24, dxgi=81, layers=3)))
        self.assertEqual(x["totalBytes"], 24)
        self.assertEqual(len(x["textures"][0]["mips"]), 1)

    def test_legacy_full_cube(self):
        x = self.parsed(self.put(dds(4, 4, 1, 48, caps=0xfe00)))
        self.assertEqual(x["textures"][0]["faces"], 6)

    def test_budget_equality_and_over(self):
        a = self.put(dds(1, 1, 1, 8), "a.dds")
        b = self.put(dds(1, 1, 1, 16, fourcc=b"DXT5"), "b.dds")
        self.assertFalse(self.parsed("--max-bytes", "24", a, b)["overBudget"])
        self.assertTrue(self.parsed("--max-bytes", "23", a, b, code=1)["overBudget"])

    def test_truncated_payload(self):
        p = self.put(dds(4, 4, 1, 7))
        result = self.run_cli("--json", p, code=2)
        self.assertIn("Truncated payload", result.stderr)
        self.assertFalse(result.stdout)

    def test_header_validation(self):
        cases = [b"DDS ", b"BAD!" + bytes(124),
                 b"DDS " + bytes(124), dds(4, 4, 1, 0, dxgi=98)[:147]]
        for content, error in zip(cases, ["DDS header", "DDS magic", "header size", "DX10 header"]):
            with self.subTest(error=error):
                self.assertIn(error, self.run_cli(self.put(content), code=2).stderr)

    def test_unsupported_layouts(self):
        cases = [
            (dds(1, 1, 1, 16, depth=2), "Volume"),
            (dds(1, 1, 1, 16, dxgi=98, dim=2), "Texture2D"),
            (dds(1, 1, 1, 16, dxgi=103), "Unsupported DXGI"),
            (dds(1, 1, 1, 16, fourcc=b"BAAD"), "Unsupported legacy"),
            (dds(1, 1, 1, 16, caps=0x0200), "Partial"),
            (dds(1, 1, 1, 16, dxgi=98, layers=0), "array size"),
            (dds(1, 2, 1, 16, dxgi=98, cube=True), "square"),
            (dds(1, 1, 2, 16), "Mip count"),
            (dds(1, 0, 1, 16), "dimensions"),
        ]
        for content, error in cases:
            with self.subTest(error=error):
                self.assertIn(error, self.run_cli(self.put(content), code=2).stderr)

    def test_checked_overflow(self):
        p = self.put(dds(0xFFFFFFFF, 0xFFFFFFFF, 1, 0, rgb=True))
        self.assertIn("overflow", self.run_cli(p, code=2).stderr.lower())

    def test_duplicate_paths_and_invalid_options(self):
        p = self.put(dds(1, 1, 1, 8))
        self.assertIn("more than once", self.run_cli(p, p, code=2).stderr)
        self.assertIn("--max-bytes", self.run_cli("--max-bytes", "-1", p, code=2).stderr)


if __name__ == "__main__":
    if not COMMAND:
        raise SystemExit("Usage: python3 test_cli.py COMMAND [ARG ...]")
    unittest.main()
