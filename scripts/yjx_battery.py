# Read battery from YJX-CHIP receiver (A8A5:2255) per HaloBattery protocol:
# 65-byte output report 00 55 30 A5 0B 2E 01 01 01 -> input report AA 30 ...,
# byte[8] = battery %, byte[9] = charging flag. Output: "MOUSE|<pct>|<charging>"
import hid

VENDOR, PRODUCT = 0xA8A5, 0x2255
QUERY = bytes([0x00, 0x55, 0x30, 0xA5, 0x0B, 0x2E, 0x01, 0x01, 0x01]) + bytes(65 - 9)

best = None
for i in hid.enumerate(VENDOR, PRODUCT):
    if i["usage_page"] != 0xFF01:      # vendor collection,只查它
        continue
    h = None
    try:
        h = hid.device()
        h.open_path(i["path"])
        h.set_nonblocking(False)
        h.write(list(QUERY))
        data = bytes(h.read(64, timeout_ms=1200))
        if len(data) >= 10 and 0 <= data[8] <= 100 and data[:2] == b"\xaa\x30":
            best = (data[8], data[9])
            break
    except Exception:
        pass
    finally:
        if h is not None:
            try:
                h.close()
            except Exception:
                pass

print("MOUSE|%d|%d" % best if best else "MOUSE||")
