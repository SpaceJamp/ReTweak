"""Read-only probe of NVIDIA's power monitor (the card's input rail sensors), as HWMonitor 1.68 reads it.

From HWMonitor's code (Ghidra, FUN_1400a7738):
  0xC12EB19E  power monitor info:   0xCA8 bytes, version 3. +0x10 u32 channel mask, +0x18 u32 mask (summed for
              the card's total), 32 channels of 0x3C bytes from +0x38, byte 0 = rail type.
  0xF40238EF  power monitor status: 0x24D8 bytes, version 1, +0x04 = the info's channel mask in. 32 channels of
              0xD8 bytes from +0x50: +0x00 power mW, +0x0C current mA, +0x10 voltage uV.
Also reads the ASUS connector chip's pins (pinread.py), so a rail can be matched against the 16-pin total.

  python pmon_probe.py [--watch]
"""
import ctypes as C, struct, sys, time
from pinread import NvApi, REG_PINS, be16

ID_INFO, ID_STATUS = 0xC12EB19E, 0xF40238EF
INFO_SIZE, STATUS_SIZE = 0xCA8, 0x24D8

dll = C.WinDLL("nvapi64.dll")
qi = dll.nvapi_QueryInterface
qi.restype, qi.argtypes = C.c_void_p, [C.c_uint32]
def fn(fid):
    p = qi(fid)
    return C.CFUNCTYPE(C.c_int, C.c_void_p, C.c_void_p)(p) if p else None

nv = NvApi()                       # initialises NVAPI
gpu = nv.gpus()[0]
gpu_handle = gpu[0] if isinstance(gpu, tuple) else gpu
info_fn, status_fn = fn(ID_INFO), fn(ID_STATUS)
print("info", "present" if info_fn else "MISSING", "| status", "present" if status_fn else "MISSING")

info = (C.c_ubyte * INFO_SIZE)()
struct.pack_into("<I", info, 0, INFO_SIZE | (3 << 16))
rc = info_fn(gpu_handle, info)
ib = bytes(info)
mask, total_mask = struct.unpack_from("<I", ib, 0x10)[0], struct.unpack_from("<I", ib, 0x18)[0]
print(f"info rc {rc}  mask {mask:#010x}  total mask {total_mask:#010x}  header {ib[:0x38].hex(' ')}")

def chip_total():
    try:
        b = nv.read(gpu_handle, REG_PINS, 24)
        amps = [be16(b, 4 * k + 2) / 1000 for k in range(6)]
        volts = [be16(b, 4 * k) / 1000 for k in range(6)]
        return sum(amps), min(volts), max(volts)
    except Exception as e:
        return None

def once():
    st = (C.c_ubyte * STATUS_SIZE)()
    struct.pack_into("<II", st, 0, STATUS_SIZE | (1 << 16), mask)
    rc = status_fn(gpu_handle, st)
    sb = bytes(st)
    print(f"status rc {rc}")
    for i in range(32):
        if not mask >> i & 1: continue
        e = ib[0x38 + i * 0x3C:0x38 + (i + 1) * 0x3C]
        s = sb[0x50 + i * 0xD8:0x50 + (i + 1) * 0xD8]
        mw, ma, uv = struct.unpack_from("<I", s, 0)[0], struct.unpack_from("<I", s, 0xC)[0], struct.unpack_from("<I", s, 0x10)[0]
        print(f"  [{i:2}] rail {e[0]:#04x}  {mw / 1000:8.2f} W  {ma / 1000:7.3f} A  {uv / 1e6:7.3f} V"
              f"  in total {bool(total_mask >> i & 1)}  info {e[:12].hex(' ')}  status {s[:24].hex(' ')}")
    c = chip_total()
    if c: print(f"  ASUS chip: {c[0]:.3f} A over 6 pins, {c[1]:.3f}-{c[2]:.3f} V")

once()
while "--watch" in sys.argv:
    time.sleep(1); once()
