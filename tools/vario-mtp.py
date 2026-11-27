#!/Users/oliverkennett/.local/share/vario/venv/bin/python -I
"""vario-mtp — talk MTP straight to the BAUM VarioUltra over USB.

Why this exists: the display's MTP software reports every file's parent folder as 0xFFFFFFFF
instead of 0 (the root). gphoto2 and macOS drop such files, so to them the display looks empty.
This tool asks for the objects directly and ignores the bad parent field.

  vario-mtp ls                 list files (and folders) with sizes
  vario-mtp get <name> [dest]  copy a file off the display
  vario-mtp put <file>         copy a file onto the display (root)
  vario-mtp del <name>         delete a file from the display
  vario-mtp mkdir <name>       try to make a folder at the root
  vario-mtp space              free space

Only the file interface is used; the braille interface (TurnOver's) is not touched.
Needs pyusb (in ~/.local/share/vario/venv) and Homebrew's libusb.
"""
import os, struct, subprocess, sys, time
import usb.core, usb.util, usb.backend.libusb1

VID, PID = 0x0904, 0x6101
ROOT_PARENT = 0  # for listing; the device answers with 0xFFFFFFFF
SEND_PARENT = int(os.environ.get('VARIO_PARENT', '0xFFFFFFFF'), 16)  # for SendObjectInfo
OK = 0x2001


class Vario:
    def __init__(self):
        for name in ("PTPCamera", "ptpcamerad", "mscamerad"):
            subprocess.run(["killall", "-9", name], stderr=subprocess.DEVNULL)
        time.sleep(0.4)
        be = usb.backend.libusb1.get_backend(
            find_library=lambda x: "/opt/homebrew/lib/libusb-1.0.dylib")
        self.d = usb.core.find(idVendor=VID, idProduct=PID, backend=be)
        if self.d is None:
            sys.exit("The VarioUltra is not plugged in.")
        cfg = self.d.get_active_configuration()
        self.intf = [i for i in cfg if i.bInterfaceClass == 6][0]
        usb.util.claim_interface(self.d, self.intf.bInterfaceNumber)
        bulk = [e for e in self.intf if usb.util.endpoint_type(e.bmAttributes) == 2]
        self.out = [e for e in bulk if usb.util.endpoint_direction(e.bEndpointAddress) == usb.util.ENDPOINT_OUT][0]
        self.inp = [e for e in bulk if usb.util.endpoint_direction(e.bEndpointAddress) == usb.util.ENDPOINT_IN][0]
        for e in (self.out, self.inp):          # recover from an earlier stalled transfer
            try:
                self.d.clear_halt(e)
            except usb.core.USBError:
                pass
        self.tid = 0
        try:
            rc = self.cmd(0x1002, 1)[0]
        except usb.core.USBError:              # still wedged: reset only if explicitly allowed
            if os.environ.get("VARIO_ALLOW_RESET") != "1":
                usb.util.release_interface(self.d, self.intf.bInterfaceNumber)
                sys.exit("The display did not answer, and the link reset is switched off "
                         "(set VARIO_ALLOW_RESET=1 to allow it).")
            self.d.ctrl_transfer(0x21, 0x66, 0, self.intf.bInterfaceNumber, None, 5000)
            time.sleep(1)
            rc = self.cmd(0x1002, 1)[0]          # OpenSession
        if rc not in (OK, 0x201E):            # 201E = session already open
            sys.exit("The display refused the session (code %x)." % rc)
        self.storage = self.arr(self.cmd(0x1004)[1])[0]

    def close(self):
        try:
            self.cmd(0x1003)
        finally:
            usb.util.release_interface(self.d, self.intf.bInterfaceNumber)

    def _send(self, typ, code, payload):
        self.out.write(struct.pack("<IHHI", 12 + len(payload), typ, code, self.tid) + payload, 30000)

    def cmd(self, code, *params, data=None):
        self.tid += 1
        self._send(1, code, b"".join(struct.pack("<I", p) for p in params))
        if data is not None:
            self._send(2, code, data)
        got = None
        while True:
            buf = bytes(self.inp.read(1024 * 1024, 60000))
            ln, typ = struct.unpack("<IH", buf[:6])
            while len(buf) < ln:
                buf += bytes(self.inp.read(1024 * 1024, 60000))
            if typ == 2:
                got = buf[12:ln]
                continue
            rc = struct.unpack("<H", buf[6:8])[0]
            params = struct.unpack("<%dI" % ((ln - 12) // 4), buf[12:ln])
            return rc, got, params

    @staticmethod
    def arr(data):
        n = struct.unpack("<I", data[:4])[0]
        return list(struct.unpack("<%dI" % n, data[4:4 + 4 * n]))

    @staticmethod
    def pstr(s):
        if not s:
            return b"\0"
        u = (s + "\0").encode("utf-16le")
        return bytes([len(u) // 2]) + u

    def objects(self):
        rc, data, _ = self.cmd(0x1007, self.storage, 0, ROOT_PARENT)
        out = []
        for h in (self.arr(data) if data else []):
            rc, info, _ = self.cmd(0x1008, h)
            if rc != OK:
                continue
            fmt = struct.unpack("<H", info[4:6])[0]
            size = struct.unpack("<I", info[8:12])[0]
            n = info[52]
            name = info[53:53 + 2 * n].decode("utf-16le").rstrip("\0")
            out.append((h, name, size, fmt))
        return out

    def find(self, name):
        for o in self.objects():
            if o[1] == name:
                return o
        sys.exit("No file called %r on the display." % name)

    def send_object(self, name, fmt, payload):
        info = (struct.pack("<IHHI", 0, fmt, 0, len(payload))        # storage, format, protection, size
                + struct.pack("<HIII", 0, 0, 0, 0)                    # thumb format/size/width/height
                + struct.pack("<IIIIHII", 0, 0, 0, 0,                 # image w/h/depth, parent
                              0x0001 if fmt == 0x3001 else 0, 0, 0)  # association type/desc, seq
                + self.pstr(name) + self.pstr("") + self.pstr("") + self.pstr(""))
        rc, _, params = self.cmd(0x100C, self.storage, SEND_PARENT, data=info)  # SendObjectInfo
        if rc != OK:
            return rc
        if fmt == 0x3001:
            return OK
        return self.cmd(0x100D, data=payload)[0]                         # SendObject


def human(n):
    for unit in ("bytes", "KB", "MB", "GB"):
        if n < 1024 or unit == "GB":
            return ("%d %s" % (n, unit)) if unit == "bytes" else ("%.1f %s" % (n, unit))
        n /= 1024


def main(argv):
    if len(argv) < 2:
        sys.exit(__doc__)
    v = Vario()
    try:
        op = argv[1]
        if op == "ls":
            objs = v.objects()
            for h, name, size, fmt in sorted(objs, key=lambda o: o[1].lower()):
                print(("[folder] " + name) if fmt == 0x3001 else "%s  (%s)" % (name, human(size)))
            print("%d item(s)." % len(objs))
        elif op == "backup":
            dest = os.path.expanduser("~/VarioUltra/Backup")
            os.makedirs(dest, exist_ok=True)
            new = have = bad = 0
            for h, name, size, fmt in v.objects():
                if fmt == 0x3001 or "/" in name or name in ("", ".", ".."):
                    continue
                path = os.path.join(dest, name)
                if os.path.isfile(path) and os.path.getsize(path) == size:
                    have += 1
                    continue
                rc, data, _ = v.cmd(0x1009, h)                   # GetObject (read only)
                if rc != OK:
                    bad += 1
                    continue
                tmp = path + ".part"
                open(tmp, "wb").write(data)
                os.replace(tmp, path)
                new += 1
            print("Backup: %d new, %d already saved, %d failed, in %s." % (new, have, bad, dest))
        elif op == "get":
            h, name, size, fmt = v.find(argv[2])
            dest = argv[3] if len(argv) > 3 else name
            if os.path.isdir(dest):
                dest = os.path.join(dest, name)
            rc, data, _ = v.cmd(0x1009, h)                       # GetObject
            if rc != OK:
                sys.exit("The display would not send it (code %x)." % rc)
            open(dest, "wb").write(data)
            print("Copied %s to %s." % (name, dest))
        elif op in ("put", "mkdir") and not os.environ.get("VARIO_UNSAFE"):
            sys.exit("put and mkdir are switched off: on 26 Nov 2026 a failed put, followed by a "
                     "link reset, coincided with every file on the display disappearing. "
                     "Use 'vario put' (gphoto2) instead.")
        elif op == "put":
            path = argv[2]
            rc = v.send_object(os.path.basename(path), 0x3000, open(path, "rb").read())
            print("Copied %s onto the display." % os.path.basename(path) if rc == OK
                  else "The display refused it (code %x)." % rc)
        elif op == "del":
            h = v.find(argv[2])[0]
            rc = v.cmd(0x100B, h, 0)[0]                          # DeleteObject
            print("Deleted %s." % argv[2] if rc == OK else "The display refused (code %x)." % rc)
        elif op == "mkdir":
            rc = v.send_object(argv[2], 0x3001, b"")
            print("Made folder %s." % argv[2] if rc == OK else "The display refused (code %x)." % rc)
        elif op == "space":
            rc, data, _ = v.cmd(0x1005, v.storage)               # GetStorageInfo
            cap, free = struct.unpack("<QQ", data[6:22])
            print("%s free of %s." % (human(free), human(cap)))
        else:
            sys.exit(__doc__)
    finally:
        v.close()


if __name__ == "__main__":
    main(sys.argv)
