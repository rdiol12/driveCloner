#!/usr/bin/env python3
"""Boot a DriveCloner rescue ISO in QEMU and take real screenshots of it.

Used by the "boot-test" CI job (and runnable by hand on any Linux box with qemu + OVMF):

    python3 ci/boot-screenshots.py DriveClonerPE.iso shots/ [--bios] [--steps ci/boot-steps.json]

What it does:
  1. Starts QEMU (KVM when /dev/kvm is usable, otherwise plain emulation) with UEFI firmware (OVMF), the ISO
     as a CD, a blank 64 GB disk, an Intel e1000 network card on QEMU's built-in NAT, and a USB tablet so
     clicks land at exact pixels.
  2. Presses Enter for the first seconds ("Press any key to boot from CD or DVD").
  3. Saves a screenshot every few seconds until the screen stops changing (the app is up), as boot-NN.png.
  4. Runs the steps file: clicks / keys / waits, each "shot" saved as NN-<name>.png.
  5. Writes boot-log.txt (timings, whether the screen settled) and exits 1 if the screen never settled.

Only the Python standard library is used.
"""
import argparse, hashlib, json, os, shutil, socket, struct, subprocess, sys, tempfile, time, zlib


def find_ovmf():
    pairs = [
        ("/usr/share/OVMF/OVMF_CODE_4M.fd", "/usr/share/OVMF/OVMF_VARS_4M.fd"),
        ("/usr/share/OVMF/OVMF_CODE.fd", "/usr/share/OVMF/OVMF_VARS.fd"),
        ("/usr/share/edk2/ovmf/OVMF_CODE.fd", "/usr/share/edk2/ovmf/OVMF_VARS.fd"),
    ]
    for code, vars_ in pairs:
        if os.path.exists(code) and os.path.exists(vars_):
            return code, vars_
    sys.exit("OVMF firmware not found (apt install ovmf)")


class Qmp:
    def __init__(self, path, timeout=30):
        end = time.time() + timeout
        while True:
            try:
                self.s = socket.socket(socket.AF_UNIX)
                self.s.connect(path)
                break
            except OSError:
                if time.time() > end:
                    raise
                time.sleep(0.2)
        self.f = self.s.makefile("rwb")
        self._read()  # greeting
        self.cmd("qmp_capabilities")

    def _read(self):
        while True:
            line = self.f.readline()
            if not line:
                raise EOFError("QEMU closed the QMP socket")
            msg = json.loads(line)
            if "event" in msg:
                continue
            return msg

    def cmd(self, name, **args):
        self.f.write(json.dumps({"execute": name, "arguments": args}).encode() + b"\n")
        self.f.flush()
        r = self._read()
        if "error" in r:
            raise RuntimeError(f"{name}: {r['error']}")
        return r.get("return")


def png_size(path):
    with open(path, "rb") as f:
        head = f.read(24)
    return struct.unpack(">II", head[16:24])


def png_pixels(path):
    """Decode an 8-bit RGB/RGBA non-interlaced PNG (what QEMU writes) into (w, h, bpp, bytes)."""
    with open(path, "rb") as f:
        data = f.read()
    pos, idat, w = 8, b"", 0
    while pos < len(data):
        ln, typ = struct.unpack(">I4s", data[pos:pos + 8])
        body = data[pos + 8:pos + 8 + ln]
        if typ == b"IHDR":
            w, h, depth, ctype = struct.unpack(">IIBB", body[:10])
            bpp = {2: 3, 6: 4}[ctype]
        elif typ == b"IDAT":
            idat += body
        pos += 12 + ln
    raw, stride = zlib.decompress(idat), w * bpp
    out, prev = bytearray(), bytearray(stride)
    i = 0
    for _ in range(h):
        ft, line = raw[i], bytearray(raw[i + 1:i + 1 + stride])
        i += 1 + stride
        for x in range(stride):
            a = line[x - bpp] if x >= bpp else 0
            b = prev[x]
            c = prev[x - bpp] if x >= bpp else 0
            if ft == 1: line[x] = (line[x] + a) & 255
            elif ft == 2: line[x] = (line[x] + b) & 255
            elif ft == 3: line[x] = (line[x] + ((a + b) >> 1)) & 255
            elif ft == 4:
                p_ = a + b - c; pa, pb, pc = abs(p_ - a), abs(p_ - b), abs(p_ - c)
                line[x] = (line[x] + (a if pa <= pb and pa <= pc else b if pb <= pc else c)) & 255
        out += line
        prev = line
    return w, h, bpp, bytes(out)


def changed_fraction(p1, p2):
    """Share of pixels that differ between two screenshots (1.0 when the size differs)."""
    w1, h1, b1, d1 = png_pixels(p1)
    w2, h2, b2, d2 = png_pixels(p2)
    if (w1, h1, b1) != (w2, h2, b2):
        return 1.0
    diff = sum(1 for k in range(0, len(d1), b1 * 4) if d1[k:k + 3] != d2[k:k + 3])  # every 4th pixel
    return diff / (len(d1) / (b1 * 4))


class Vm:
    def __init__(self, qmp, log):
        self.q, self.log = qmp, log
        self.w, self.h = 1024, 768

    def shot(self, path):
        self.q.cmd("screendump", filename=path, format="png")
        for _ in range(50):  # the file is written asynchronously on some versions
            if os.path.exists(path) and os.path.getsize(path) > 24:
                break
            time.sleep(0.1)
        self.w, self.h = png_size(path)
        with open(path, "rb") as f:
            return hashlib.sha1(f.read()).hexdigest()

    def key(self, *names):
        self.q.cmd("send-key", keys=[{"type": "qcode", "data": n} for n in names])

    def move(self, x, y):
        ax = round(x * 32767 / max(1, self.w - 1))
        ay = round(y * 32767 / max(1, self.h - 1))
        self.q.cmd("input-send-event", events=[
            {"type": "abs", "data": {"axis": "x", "value": ax}},
            {"type": "abs", "data": {"axis": "y", "value": ay}}])

    def click(self, x, y, button="left", double=False):
        self.move(x, y)
        time.sleep(0.15)
        for _ in range(2 if double else 1):
            self.q.cmd("input-send-event", events=[{"type": "btn", "data": {"down": True, "button": button}}])
            time.sleep(0.08)
            self.q.cmd("input-send-event", events=[{"type": "btn", "data": {"down": False, "button": button}}])
            time.sleep(0.12)

    def type(self, text):
        special = {" ": "spc", "\n": "ret", ".": "dot", "-": "minus", "\\": "backslash", ":": None, "/": "slash"}
        for ch in text:
            if ch == ":":
                self.key("shift", "semicolon")
            elif ch in special:
                self.key(special[ch])
            elif ch.isupper():
                self.key("shift", ch.lower())
            else:
                self.key(ch)
            time.sleep(0.05)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("iso")
    ap.add_argument("out")
    ap.add_argument("--bios", action="store_true", help="legacy BIOS (SeaBIOS) instead of UEFI")
    ap.add_argument("--steps", help="JSON list of steps to run once the screen has settled")
    ap.add_argument("--boot-timeout", type=int, default=600, help="seconds to wait for the screen to settle")
    ap.add_argument("--settle", type=int, default=3, help="identical screenshots in a row that mean 'settled'")
    ap.add_argument("--interval", type=float, default=8)
    ap.add_argument("--mem", default="4096")
    ap.add_argument("--res", default="1280x800", help="screen size offered to the firmware (UEFI only)")
    ap.add_argument("--extra-disk", help="a second disk for the VM (.vhd / .qcow2 / raw), opened read-only for the test")
    a = ap.parse_args()

    os.makedirs(a.out, exist_ok=True)
    out = os.path.abspath(a.out)
    tmp = tempfile.mkdtemp(prefix="dcboot-")
    logf = open(os.path.join(out, "boot-log.txt"), "w")

    def log(msg):
        line = f"[{time.time() - t0:7.1f}s] {msg}"
        print(line, flush=True)
        logf.write(line + "\n")
        logf.flush()

    t0 = time.time()
    kvm = os.access("/dev/kvm", os.R_OK | os.W_OK)
    disk = os.path.join(tmp, "disk.qcow2")
    subprocess.run(["qemu-img", "create", "-q", "-f", "qcow2", disk, "64G"], check=True)
    sock = os.path.join(tmp, "qmp.sock")
    xres, yres = a.res.split("x")
    cmd = ["qemu-system-x86_64",
           "-machine", "q35,accel=" + ("kvm" if kvm else "tcg"),
           "-cpu", "host" if kvm else "max",
           "-smp", "2" if kvm else str(min(4, os.cpu_count() or 2)),
           "-m", a.mem,
           "-device", f"VGA,xres={xres},yres={yres},edid=on",
           "-display", "none",
           "-qmp", f"unix:{sock},server=on,wait=off",
           "-drive", f"file={disk},if=none,id=hd0,format=qcow2", "-device", "ide-hd,drive=hd0,bus=ide.0",
           "-drive", f"file={os.path.abspath(a.iso)},if=none,id=cd0,media=cdrom,readonly=on",
           "-device", "ide-cd,drive=cd0,bus=ide.1,bootindex=0",
           "-nic", "user,model=e1000",
           "-device", "qemu-xhci", "-device", "usb-tablet",
           "-rtc", "base=localtime"]
    if a.extra_disk:
        fmt = {".vhd": "vpc", ".vhdx": "vhdx", ".qcow2": "qcow2"}.get(os.path.splitext(a.extra_disk)[1].lower(), "raw")
        # snapshot=on: the guest may write (the editor does), the file on disk stays as it was.
        cmd += ["-drive", f"file={os.path.abspath(a.extra_disk)},if=none,id=hd1,format={fmt},snapshot=on",
                "-device", "ide-hd,drive=hd1,bus=ide.2"]
    if not a.bios:
        code, vars_ = find_ovmf()
        vcopy = os.path.join(tmp, "vars.fd")
        shutil.copy(vars_, vcopy)
        cmd += ["-drive", f"if=pflash,format=raw,unit=0,readonly=on,file={code}",
                "-drive", f"if=pflash,format=raw,unit=1,file={vcopy}"]
    log(("UEFI" if not a.bios else "BIOS") + (" with KVM" if kvm else " WITHOUT KVM (slow emulation)"))
    log(" ".join(cmd))
    qemu = subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    vm = Vm(Qmp(sock), log)

    # "Press any key to boot from CD or DVD..." (UEFI efisys.bin; BIOS etfsboot when a disk is present)
    for _ in range(20):
        vm.key("ret")
        time.sleep(1)

    # Settled = the screen changes by less than 0.5% (a ticking clock or spinner is fine) several shots in a row.
    n, last, same, settled = 0, None, 0, False
    probe = os.path.join(tmp, "probe.png")
    while time.time() - t0 < a.boot_timeout:
        time.sleep(a.interval)
        vm.shot(probe)
        frac = 1.0 if last is None else changed_fraction(last, probe)
        if frac < 0.005:
            same += 1
        else:
            same = 0
        if frac > 0.02:  # keep only shots that show something new
            p = os.path.join(out, f"boot-{n:02d}.png")
            shutil.copy(probe, p)
            log(f"screen changed {frac:.0%} -> {os.path.basename(p)} ({vm.w}x{vm.h})")
            n += 1
        last = os.path.join(tmp, "last.png")
        shutil.copy(probe, last)
        if same >= a.settle and n >= 1 and time.time() - t0 > 45:
            settled = True
            shutil.copy(probe, os.path.join(out, f"boot-{n:02d}-settled.png"))
            break
        if qemu.poll() is not None:
            log("QEMU exited: " + qemu.stdout.read().decode(errors="replace"))
            break
    log("screen settled" if settled else "screen did NOT settle before the timeout")

    step_no = 0
    if settled and a.steps:
        with open(a.steps) as f:
            steps = json.load(f)
        for st in steps:
            try:
                if "click" in st:
                    vm.click(*st["click"], button=st.get("button", "left"), double=st.get("double", False))
                if "keys" in st:
                    vm.key(*st["keys"])
                if "type" in st:
                    vm.type(st["type"])
                time.sleep(st.get("wait", 3))
                if "shot" in st:
                    step_no += 1
                    name = f"{step_no:02d}-{st['shot']}.png"
                    vm.shot(os.path.join(out, name))
                    log(f"step shot {name}")
            except Exception as e:  # keep going: one bad step should not lose the rest
                log(f"step {st} failed: {e}")

    try:
        vm.q.cmd("quit")
    except Exception:
        pass
    try:
        qemu.wait(10)
    except subprocess.TimeoutExpired:
        qemu.kill()
    log("done")
    shutil.rmtree(tmp, ignore_errors=True)
    sys.exit(0 if settled else 1)


if __name__ == "__main__":
    main()
