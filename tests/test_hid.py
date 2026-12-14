"""Run with python tests/test_hid.py. No physical device required."""
import io
import runpy
import sys
from contextlib import redirect_stdout
from pathlib import Path
from unittest.mock import MagicMock, patch

script = Path(__file__).resolve().parents[1] / "scripts" / "yjx_battery.py"
for data, expected in [(b"", ""), (b"\xaa\x30", ""), (None, "")] + [
    (bytes([170, 48] + [0] * 6 + [n, 1]), str(n) if n <= 100 else "")
    for n in (0, 20, 100, 150, 255)
]:
    hid = MagicMock()
    hid.enumerate.return_value = [{"usage_page": 0xFF01, "path": b"mock"}]
    handle = hid.device.return_value
    if data is None:
        handle.read.side_effect = OSError("unplugged")
    handle.read.return_value = data
    with patch.dict(sys.modules, hid=hid), redirect_stdout(io.StringIO()) as out:
        runpy.run_path(str(script))
    assert out.getvalue().strip().split("|")[1] == expected
    handle.close.assert_called_once()
print("PASS: 8 HID cases")
