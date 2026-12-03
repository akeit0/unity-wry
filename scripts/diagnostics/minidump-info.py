"""Prints the exception code, faulting module+offset, and access address of minidumps.

    python scripts/diagnostics/minidump-info.py <Crash_*/crash.dmp> [...]

Also reports whether the UnityWRY plugin or WebView2 was loaded at the time of the crash.
"""
import struct, sys, ntpath
for path in sys.argv[1:]:
    d = open(path, 'rb').read()
    _, _, n, rva = struct.unpack_from('<IIII', d, 0)
    streams = {}
    for i in range(n):
        t, size, r = struct.unpack_from('<III', d, rva + 12 * i)
        streams[t] = r
    def s(r):
        ln = struct.unpack_from('<I', d, r)[0]
        return d[r+4:r+4+ln].decode('utf-16-le')
    r = streams[4]; cnt = struct.unpack_from('<I', d, r)[0]
    mods = []
    for i in range(cnt):
        base, size = struct.unpack_from('<QI', d, r + 4 + 108 * i)
        mods.append((base, size, ntpath.basename(s(struct.unpack_from('<I', d, r + 4 + 108 * i + 20)[0]))))
    where = lambda a: next((f"{nm}+0x{a-b:x}" for b, sz, nm in mods if b <= a < b + sz), hex(a))
    r = streams[6]
    tid, _, code, _, _, addr, np_, _ = struct.unpack_from('<IIIIQQII', d, r)
    params = struct.unpack_from('<15Q', d, r + 40)[:np_]
    names = {nm.lower() for _, _, nm in mods}
    print(ntpath.basename(ntpath.dirname(path)), f"code=0x{code:08x}", where(addr),
          "access", [hex(p) for p in params],
          "| unity_wry.dll loaded:", "unity_wry.dll" in names,
          "| WebView2 loaded:", "embeddedbrowserwebview.dll" in names)
