// vario-link: the Mac end of Book link 2 (docs/BOOKLINK.md).
// Finds the paired VarioUltra, looks up our Book link RFCOMM service by its UUID, opens it, and serves
// it to Finder as http://127.0.0.1:8080/ by passing whole HTTP requests and responses over the one
// RFCOMM channel, one exchange at a time (so any number of Finder connections can share it). Mounts the
// share in Finder when the link comes up and unmounts it when the link is gone.
// BAUM's "Braille Port" services are never opened; only SDP queries and our own channel are used.
//
// Build: tools/vario-link/build.sh. Test without Bluetooth: vario-link --upstream 127.0.0.1:9090
// (a TCP server that behaves like the display's persistent link), optional --port N, --no-mount.

import Foundation
import IOBluetooth
import CoreBluetooth

let serviceUUID: [UInt8] = [0x16, 0x6F, 0x90, 0x01, 0x2D, 0xE1, 0x4C, 0x6F, 0xB6, 0xC4, 0x7E, 0x50, 0xFE, 0x8B, 0x45, 0x30]
let lookupEvery: TimeInterval = 60      // display in range, Book link not open
let backoffEvery: TimeInterval = 180    // display out of range, not paged, or Bluetooth off
let home = FileManager.default.homeDirectoryForCurrentUser.path
let stateDir = home + "/.local/state/vario"
let mountPoint = stateDir + "/mnt/VarioUltra"

// MARK: - options
var listenPort: UInt16 = 48620  // not 8080: other apps probe that port (Steam polls /json/list)
var upstreamHost: String? = nil
var upstreamPort: UInt16 = 0
var doMount = true
var logPath = stateDir + "/link.log"
do {
    var a = CommandLine.arguments.dropFirst().makeIterator()
    while let x = a.next() {
        switch x {
        case "--port": listenPort = UInt16(a.next() ?? "") ?? 48620
        case "--upstream":
            let v = (a.next() ?? "").split(separator: ":")
            if v.count == 2 { upstreamHost = String(v[0]); upstreamPort = UInt16(v[1]) ?? 0 }
        case "--no-mount": doMount = false
        case "--log": logPath = a.next() ?? logPath
        default: FileHandle.standardError.write("unknown option \(x)\n".data(using: .utf8)!); exit(2)
        }
    }
}

// MARK: - log
let logLock = NSLock()
func log(_ s: String) {
    logLock.lock(); defer { logLock.unlock() }
    let f = DateFormatter(); f.dateFormat = "yyyy-MM-dd HH:mm:ss"
    let line = f.string(from: Date()) + " " + s + "\n"
    let fm = FileManager.default
    try? fm.createDirectory(atPath: (logPath as NSString).deletingLastPathComponent, withIntermediateDirectories: true)
    if let at = try? fm.attributesOfItem(atPath: logPath), let n = at[.size] as? Int, n > 1_000_000 {
        try? fm.removeItem(atPath: logPath + ".old"); try? fm.moveItem(atPath: logPath, toPath: logPath + ".old")
    }
    if !fm.fileExists(atPath: logPath) { fm.createFile(atPath: logPath, contents: nil) }
    if let h = FileHandle(forWritingAtPath: logPath) { h.seekToEndOfFile(); h.write(line.data(using: .utf8)!); h.closeFile() }
}

// MARK: - the link: bytes from the display, and a way to send bytes to it
final class Link {
    let cond = NSCondition()
    private var buf = [UInt8]()
    private var start = 0
    private(set) var up = false
    private(set) var gen = 0
    var writer: (([UInt8]) -> Bool)?
    var resetter: (() -> Void)?

    func attach() { cond.lock(); buf.removeAll(); start = 0; up = true; gen += 1; cond.broadcast(); cond.unlock() }
    func detach() { cond.lock(); up = false; cond.broadcast(); cond.unlock() }
    func feed(_ p: UnsafeRawPointer, _ n: Int) {
        cond.lock(); buf.append(contentsOf: UnsafeRawBufferPointer(start: p, count: n)); cond.broadcast(); cond.unlock()
    }
    // Waits until the link is up; returns its generation.
    func waitUp(_ seconds: TimeInterval) -> Int? {
        let until = Date().addingTimeInterval(seconds)
        cond.lock(); defer { cond.unlock() }
        while !up { if !cond.wait(until: until) { return up ? gen : nil } }
        return gen
    }
    // Up to max bytes; nil if the link dropped (or a new generation began) or nothing came in time.
    func read(_ max: Int, gen g: Int, timeout: TimeInterval) -> [UInt8]? {
        let until = Date().addingTimeInterval(timeout)
        cond.lock(); defer { cond.unlock() }
        while true {
            if gen != g { return nil }
            if start < buf.count {
                let n = min(max, buf.count - start)
                let out = Array(buf[start..<(start + n)]); start += n
                if start > 65536 { buf.removeFirst(start); start = 0 }
                return out
            }
            if !up { return nil }
            if !cond.wait(until: until) { return nil }
        }
    }
    func write(_ b: [UInt8], gen g: Int) -> Bool {
        cond.lock(); let ok = up && gen == g; let w = writer; cond.unlock()
        guard ok, let w = w else { return false }
        return w(b)
    }
    // Close the channel so both ends start clean; the manager reopens it.
    func reset(_ why: String, gen g: Int) {
        log("link reset: " + why)
        guard let r = resetter else { return }
        DispatchQueue.main.async { if self.gen == g && self.up { r() } }  // only the link this exchange used
    }
}
let link = Link()
let exchange = NSLock()

// MARK: - socket helpers
final class FdReader {
    let fd: Int32
    var buf = [UInt8](); var pos = 0
    init(_ fd: Int32) { self.fd = fd }
    func fill() -> Bool {
        if pos >= buf.count { buf.removeAll(); pos = 0 }
        var tmp = [UInt8](repeating: 0, count: 65536)
        let n = tmp.withUnsafeMutableBytes { recv(fd, $0.baseAddress, 65536, 0) }
        if n <= 0 { return false }
        buf.append(contentsOf: tmp[0..<n]); return true
    }
    func readSome(_ max: Int) -> [UInt8]? {
        if pos >= buf.count && !fill() { return nil }
        let n = min(max, buf.count - pos); let out = Array(buf[pos..<(pos + n)]); pos += n; return out
    }
}
func sendAll(_ fd: Int32, _ b: [UInt8]) -> Bool {
    var off = 0
    while off < b.count {
        let n = b.withUnsafeBytes { send(fd, $0.baseAddress! + off, b.count - off, 0) }
        if n <= 0 { return false }
        off += n
    }
    return true
}

// Reads an HTTP head (through the blank line) from a byte source.
func readHead(_ next: () -> [UInt8]?, _ pending: inout [UInt8]) -> [UInt8]? {
    while true {
        if let r = findCRLFCRLF(pending) {
            let head = Array(pending[0..<r]); pending.removeFirst(r); return head
        }
        if pending.count > 65536 { return nil }
        guard let more = next() else { return nil }
        pending.append(contentsOf: more)
    }
}
func findCRLFCRLF(_ b: [UInt8]) -> Int? {
    if b.count < 4 { return nil }
    for i in 0...(b.count - 4) where b[i] == 13 && b[i+1] == 10 && b[i+2] == 13 && b[i+3] == 10 { return i + 4 }
    return nil
}
struct Head {
    var first = ""
    var fields: [(String, String)] = []
    func get(_ k: String) -> String? { fields.first { $0.0.lowercased() == k }?.1 }
    init?(_ b: [UInt8]) {
        guard let s = String(bytes: b, encoding: .isoLatin1) else { return nil }
        var lines = s.components(separatedBy: "\r\n").filter { !$0.isEmpty }
        if lines.isEmpty { return nil }
        first = lines.removeFirst()
        for l in lines { if let c = l.firstIndex(of: ":") { fields.append((String(l[..<c]), l[l.index(after: c)...].trimmingCharacters(in: .whitespaces))) } }
    }
    func bytes() -> [UInt8] {
        var s = first + "\r\n"; for (k, v) in fields { s += k + ": " + v + "\r\n" }; s += "\r\n"
        return Array(s.utf8)
    }
}

// Copies an HTTP body (Content-Length or chunked) from a source to a sink, keeping the framing as is.
// Returns false if the source ended early. The sink's failure is remembered but does not stop reading,
// so the source stays in step.
final class BodyCopier {
    var pending: [UInt8]
    let next: () -> [UInt8]?
    let sink: ([UInt8]) -> Bool
    var sinkOK = true
    init(_ pending: [UInt8], _ next: @escaping () -> [UInt8]?, _ sink: @escaping ([UInt8]) -> Bool) { self.pending = pending; self.next = next; self.sink = sink }
    func out(_ b: [UInt8]) { if sinkOK && !b.isEmpty { sinkOK = sink(b) } }
    func take(_ n: Int) -> [UInt8]? {
        if pending.isEmpty { guard let m = next() else { return nil }; pending = m }
        let k = min(n, pending.count); let o = Array(pending[0..<k]); pending.removeFirst(k); return o
    }
    func line() -> [UInt8]? {
        while true {
            if let i = pending.firstIndex(of: 10) { let l = Array(pending[0...i]); pending.removeFirst(i + 1); return l }
            if pending.count > 8192 { return nil }
            guard let m = next() else { return nil }; pending.append(contentsOf: m)
        }
    }
    func length(_ n: Int) -> Bool {
        var left = n
        while left > 0 { guard let b = take(min(left, 65536)) else { return false }; out(b); left -= b.count }
        return true
    }
    func chunked() -> Bool {
        while true {
            guard let l = line() else { return false }
            out(l)
            var t = String(bytes: l, encoding: .isoLatin1)!.trimmingCharacters(in: .whitespacesAndNewlines)
            if let s = t.firstIndex(of: ";") { t = String(t[..<s]) }
            if t.isEmpty { continue }
            guard let size = Int(t, radix: 16) else { return false }
            if size == 0 {
                while true { guard let tl = line() else { return false }; out(tl); if tl == [13, 10] || tl == [10] { return true } }
            }
            if !length(size) { return false }
        }
    }
    func untilEnd() { while let b = take(65536) { out(b) } }
}

func simple(_ fd: Int32, _ code: Int, _ text: String) {
    _ = sendAll(fd, Array("HTTP/1.1 \(code) \(text)\r\nContent-Length: 0\r\nConnection: close\r\n\r\n".utf8))
}

// One Finder connection. Each request is sent whole over the link and its response read whole before
// the next exchange starts, under the exchange lock.
func serveClient(_ fd: Int32) {
    var one: Int32 = 1
    setsockopt(fd, Int32(IPPROTO_TCP), TCP_NODELAY, &one, socklen_t(MemoryLayout<Int32>.size))
    var nosig: Int32 = 1
    setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &nosig, socklen_t(MemoryLayout<Int32>.size))
    let cr = FdReader(fd)
    var cpend = [UInt8]()
    defer { close(fd) }
    while true {
        guard let hb = readHead({ cr.readSome(65536) }, &cpend), var req = Head(hb) else { return }
        let parts = req.first.split(separator: " ")
        let method = parts.first.map(String.init)?.uppercased() ?? "?"
        let version = parts.count > 2 ? String(parts[2]).uppercased() : "HTTP/1.0"
        let connHdr = (req.get("connection") ?? "").lowercased()
        let clientClose = version == "HTTP/1.1" ? connHdr.contains("close") : !connHdr.contains("keep-alive")
        let expect = (req.get("expect") ?? "").contains("100")
        let chunked = (req.get("transfer-encoding") ?? "").lowercased().contains("chunked")
        let clen = Int(req.get("content-length") ?? "0") ?? 0
        req.fields.removeAll { ["connection", "keep-alive", "expect", "proxy-connection"].contains($0.0.lowercased()) }
        req.fields.append(("Connection", "keep-alive"))

        exchange.lock()
        defer { exchange.unlock() }
        guard let g = link.waitUp(15) else { simple(fd, 503, "VarioUltra not connected"); return }
        if !link.write(req.bytes(), gen: g) { simple(fd, 502, "Link failed"); return }
        if expect { _ = sendAll(fd, Array("HTTP/1.1 100 Continue\r\n\r\n".utf8)) }
        let up = BodyCopier(cpend, { cr.readSome(65536) }, { link.write($0, gen: g) })
        let bodyOK = chunked ? up.chunked() : up.length(clen)
        cpend = up.pending
        if !bodyOK || !up.sinkOK {
            link.reset(bodyOK ? "write to display failed" : "Finder stopped mid-request", gen: g)
            if bodyOK { simple(fd, 502, "Link failed") }
            return
        }
        // Response.
        var lpend = [UInt8]()
        let fromLink: () -> [UInt8]? = { link.read(65536, gen: g, timeout: 120) }
        var resp: Head
        while true {
            guard let rb = readHead(fromLink, &lpend), let r = Head(rb) else {
                link.reset("no answer from display", gen: g); simple(fd, 504, "No answer from VarioUltra"); return
            }
            let code = Int(r.first.split(separator: " ").dropFirst().first ?? "") ?? 0
            if code >= 100 && code < 200 { _ = sendAll(fd, r.bytes()); continue }
            resp = r; break
        }
        let code = Int(resp.first.split(separator: " ").dropFirst().first ?? "") ?? 0
        let serverClose = (resp.get("connection") ?? "").lowercased().contains("close")
        let rchunked = (resp.get("transfer-encoding") ?? "").lowercased().contains("chunked")
        let rlen = resp.get("content-length").flatMap { Int($0) }
        let noBody = method == "HEAD" || code == 204 || code == 304
        if clientClose { resp.fields.removeAll { $0.0.lowercased() == "connection" }; resp.fields.append(("Connection", "close")) }
        var clientOK = sendAll(fd, resp.bytes())
        let down = BodyCopier(lpend, fromLink, { sendAll(fd, $0) })
        down.sinkOK = clientOK
        var ok = true
        if !noBody {
            if rchunked { ok = down.chunked() }
            else if let n = rlen { ok = down.length(n) }
            else { down.untilEnd(); ok = false }
        }
        clientOK = down.sinkOK
        if !ok { link.reset("display answer cut off", gen: g); return }
        if !down.pending.isEmpty { link.reset("extra bytes after answer", gen: g); return }
        if serverClose { link.reset("display closed the connection after \(method) \(code)", gen: g) }
        if clientClose || serverClose || !clientOK { return }
    }
}

func startListener() {
    let s = socket(AF_INET, SOCK_STREAM, 0)
    var yes: Int32 = 1
    setsockopt(s, SOL_SOCKET, SO_REUSEADDR, &yes, socklen_t(MemoryLayout<Int32>.size))
    var addr = sockaddr_in()
    addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size); addr.sin_family = sa_family_t(AF_INET)
    addr.sin_port = listenPort.bigEndian; addr.sin_addr.s_addr = inet_addr("127.0.0.1")
    let r = withUnsafePointer(to: &addr) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(s, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) } }
    if r != 0 || listen(s, 16) != 0 { log("cannot listen on 127.0.0.1:\(listenPort): errno \(errno)"); exit(1) }
    log("listening on 127.0.0.1:\(listenPort)")
    Thread.detachNewThread {
        while true {
            let c = accept(s, nil, nil)
            if c < 0 { usleep(100_000); continue }
            Thread.detachNewThread { serveClient(c) }
        }
    }
}

// MARK: - mounting
func run(_ path: String, _ args: [String]) -> Int32 {
    let p = Process(); p.executableURL = URL(fileURLWithPath: path); p.arguments = args
    p.standardOutput = FileHandle.nullDevice; p.standardError = FileHandle.nullDevice
    do { try p.run() } catch { return -1 }
    p.waitUntilExit(); return p.terminationStatus
}
func isMounted() -> Bool {
    var st = statfs()
    return statfs(mountPoint, &st) == 0 && withUnsafePointer(to: &st.f_fstypename) {
        String(cString: UnsafeRawPointer($0).assumingMemoryBound(to: CChar.self)) } == "webdav"
}
let mountQueue = DispatchQueue(label: "mount")
func mountShare() {
    mountQueue.async {
        if !doMount || isMounted() { return }
        try? FileManager.default.createDirectory(atPath: mountPoint, withIntermediateDirectories: true)
        let r = run("/sbin/mount_webdav", ["-S", "-v", "VarioUltra", "http://127.0.0.1:\(listenPort)/", mountPoint])
        log("mount_webdav -> \(r)")
        if r == 0 {
            _ = run("/usr/bin/osascript", ["-e", "display notification \"VarioUltra connected\" with title \"Book link\""])
        }
    }
}
func unmountShare() {
    mountQueue.async {
        if !doMount || !isMounted() { return }
        var r = run("/sbin/umount", [mountPoint])
        if r != 0 { r = run("/usr/sbin/diskutil", ["unmount", "force", mountPoint]) }
        log("unmount -> \(r)")
    }
}

// MARK: - transports (called on the main thread)
protocol Transport: AnyObject {
    func open(_ done: @escaping (Bool, String) -> Void)
    func close()
    var onClosed: (() -> Void)? { get set }
}

final class TcpTransport: Transport {
    var fd: Int32 = -1
    var onClosed: (() -> Void)?
    func open(_ done: @escaping (Bool, String) -> Void) {
        let s = socket(AF_INET, SOCK_STREAM, 0)
        var addr = sockaddr_in()
        addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size); addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = upstreamPort.bigEndian; addr.sin_addr.s_addr = inet_addr(upstreamHost!)
        let r = withUnsafePointer(to: &addr) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { connect(s, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) } }
        if r != 0 { Darwin.close(s); done(false, "connect errno \(errno)"); return }
        var nosig: Int32 = 1
        setsockopt(s, SOL_SOCKET, SO_NOSIGPIPE, &nosig, socklen_t(MemoryLayout<Int32>.size))
        fd = s
        link.writer = { b in sendAll(s, b) }
        link.attach()
        let myFd = s
        Thread.detachNewThread { [weak self] in
            var tmp = [UInt8](repeating: 0, count: 65536)
            while true {
                let n = tmp.withUnsafeMutableBytes { recv(myFd, $0.baseAddress, 65536, 0) }
                if n <= 0 { break }
                tmp.withUnsafeBytes { link.feed($0.baseAddress!, n) }
            }
            DispatchQueue.main.async {
                guard let self = self, self.fd == myFd else { return }
                Darwin.close(myFd); self.fd = -1; link.detach(); self.onClosed?()
            }
        }
        done(true, "tcp")
    }
    func close() { if fd >= 0 { shutdown(fd, SHUT_RDWR) } }
}

final class RfcommTransport: NSObject, Transport, IOBluetoothRFCOMMChannelDelegate {
    let device: IOBluetoothDevice
    let channelID: BluetoothRFCOMMChannelID
    var chan: IOBluetoothRFCOMMChannel?
    var onClosed: (() -> Void)?
    var pendingDone: ((Bool, String) -> Void)?
    let space = DispatchSemaphore(value: 0)
    var writeErrors = 0
    init(_ d: IOBluetoothDevice, _ ch: BluetoothRFCOMMChannelID) { device = d; channelID = ch }
    func open(_ done: @escaping (Bool, String) -> Void) {
        pendingDone = done
        var c: IOBluetoothRFCOMMChannel? = nil
        let r = device.openRFCOMMChannelAsync(&c, withChannelID: channelID, delegate: self)
        if r != kIOReturnSuccess { pendingDone = nil; done(false, String(format: "openRFCOMMChannelAsync 0x%08x", r)); return }
        chan = c
    }
    func close() { _ = chan?.close() }
    func rfcommChannelOpenComplete(_ ch: IOBluetoothRFCOMMChannel!, status: IOReturn) {
        let done = pendingDone; pendingDone = nil
        if status != kIOReturnSuccess { chan = nil; done?(false, String(format: "open status 0x%08x", status)); return }
        chan = ch
        let mtu = Int(ch.getMTU())
        // Upload path (27 Nov 2026): writeSync from the main thread sent one 666-byte frame every 0.37 s
        // (1.7 KB/s) and the channel dropped on anything over about 30 KB. Frames are now queued with
        // writeAsync; when the queue is full the sending thread waits for the queue-space callback.
        // Each frame's bytes are kept alive until its write-complete callback.
        let space = self.space
        link.writer = { [weak ch, weak self] b in
            guard let ch = ch else { return false }
            let frame = mtu > 0 ? mtu : 127
            var off = 0
            var lastProgress = Date()
            while off < b.count {
                let n = min(frame, b.count - off)
                let mem = UnsafeMutablePointer<UInt8>.allocate(capacity: n)
                b.withUnsafeBufferPointer { mem.update(from: $0.baseAddress! + off, count: n) }
                var r: IOReturn = kIOReturnError
                DispatchQueue.main.sync {
                    if self?.chan === ch { r = ch.writeAsync(mem, length: UInt16(n), refcon: mem) }
                    else { r = kIOReturnNotOpen }
                }
                if r == kIOReturnSuccess { off += n; lastProgress = Date(); continue }
                mem.deallocate()
                if r == kIOReturnNotOpen { return false }
                if Date().timeIntervalSince(lastProgress) > 30 { log(String(format: "writeAsync stuck for 30 s, last 0x%08x", r)); return false }
                _ = space.wait(timeout: .now() + 0.25)   // queue full: wait for space, then try again
            }
            return true
        }
        link.attach()
        log("RFCOMM channel \(channelID) open, MTU \(mtu)")
        done?(true, "rfcomm")
    }
    func rfcommChannelWriteComplete(_ ch: IOBluetoothRFCOMMChannel!, refcon: UnsafeMutableRawPointer!, status: IOReturn) {
        if let m = refcon { m.assumingMemoryBound(to: UInt8.self).deallocate() }
        if status != kIOReturnSuccess { writeErrors += 1; if writeErrors <= 3 { log(String(format: "write complete with 0x%08x", status)) } }
        space.signal()
    }
    func rfcommChannelQueueSpaceAvailable(_ ch: IOBluetoothRFCOMMChannel!) { space.signal() }
    func rfcommChannelData(_ ch: IOBluetoothRFCOMMChannel!, data p: UnsafeMutableRawPointer!, length n: Int) {
        link.feed(p, n)
    }
    func rfcommChannelClosed(_ ch: IOBluetoothRFCOMMChannel!) {
        if let done = pendingDone { pendingDone = nil; chan = nil; done(false, "closed while opening"); return }
        guard ch === chan else { return }
        chan = nil
        link.detach()
        onClosed?()
    }
}

// MARK: - manager (main thread)
final class Manager: NSObject, CBCentralManagerDelegate {
    var central: CBCentralManager?
    var transport: Transport?
    var device: IOBluetoothDevice?
    var channelID: BluetoothRFCOMMChannelID = 0
    var timer: Timer?
    var linked = false
    var reopenTries = 0
    var querying = false
    var btReady = false
    var queryStarted: Date?
    var weConnected = false
    var lastNote = ""

    func note(_ s: String) { if s != lastNote { log(s); lastNote = s } }

    func start() {
        link.resetter = { [weak self] in self?.transport?.close() }
        if upstreamHost != nil { schedule(0); return }
        let auth = CBManager.authorization
        log("Bluetooth permission: \(auth.rawValue) (0 not asked, 1 restricted, 2 denied, 3 allowed)")
        central = CBCentralManager(delegate: self, queue: nil)  // asks for Bluetooth permission if needed
        // IOBluetooth is first used on the main thread, only after CoreBluetooth has answered (below).
        // It delivers its callbacks (connectionComplete, sdpQueryComplete, RFCOMM) on the run loop of
        // the thread that first used it; Book link 2's first bridge made that first use on a worker
        // thread that then ended, so no query ever got an answer (26 Nov 2026).
    }
    func centralManagerDidUpdateState(_ c: CBCentralManager) {
        log("Bluetooth state \(c.state.rawValue) (5 on, 4 off, 3 unauthorized)")
        guard c.state == .poweredOn else { return }
        if !btReady {
            let t = Date()
            let h = IOBluetoothHostController.default()
            let n = (IOBluetoothDevice.pairedDevices() as? [IOBluetoothDevice])?.count ?? 0
            log(String(format: "IOBluetooth ready after %.1f s on the main thread (controller %@, %d paired)", Date().timeIntervalSince(t), h == nil ? "missing" : "found", n))
            btReady = true
        }
        if !linked && !querying { schedule(1) }
    }

    func schedule(_ after: TimeInterval) {
        timer?.invalidate()
        timer = Timer.scheduledTimer(withTimeInterval: after, repeats: false) { [weak self] _ in self?.tick() }
    }

    func tick() {
        if linked || querying { return }
        if upstreamHost != nil { openTransport(TcpTransport(), first: true); return }
        if !btReady { return }
        if CBManager.authorization == .denied || CBManager.authorization == .restricted {
            note("Bluetooth permission is not given to vario-link; retrying in 3 minutes"); schedule(backoffEvery); return
        }
        guard let host = IOBluetoothHostController.default(), host.powerState == kBluetoothHCIPowerStateON else {
            note("Bluetooth is off; retrying in 3 minutes"); schedule(backoffEvery); return
        }
        let paired = (IOBluetoothDevice.pairedDevices() as? [IOBluetoothDevice]) ?? []
        guard let d = paired.first(where: { ($0.name ?? "").contains("VarioUltra") }) else {
            note("no paired VarioUltra found (\(paired.count) paired devices); retrying in 3 minutes"); schedule(backoffEvery); return
        }
        device = d
        weConnected = !d.isConnected()
        querying = true
        queryStarted = Date()
        // The plain query (all records); the UUID-filtered variant gave no callback at all on a failed page.
        let r = d.performSDPQuery(self)
        log("SDP query to \(d.name ?? "?") (\(d.addressString ?? "?"), already connected: \(!weConnected)) -> " + String(format: "0x%08x", r))
        if r != kIOReturnSuccess { querying = false; note(String(format: "SDP query not started 0x%08x; retrying in 3 minutes", r)); schedule(backoffEvery); return }
        // sdpQueryComplete is not always delivered (26 Nov 2026: the records arrived, the callback never
        // did), so also look every 2 s for a services update newer than this query.
        let started = queryStarted!
        func poll(_ n: Int) {
            DispatchQueue.main.asyncAfter(deadline: .now() + 2) { [weak self] in
                guard let self = self, self.querying, self.queryStarted == started else { return }
                if let u = d.getLastServicesUpdate(), u >= started, (d.services?.count ?? 0) > 0 {
                    log("SDP results seen without the callback (\(d.services?.count ?? 0) records)")
                    self.sdpQueryComplete(d, status: kIOReturnSuccess)
                    return
                }
                if n < 28 { poll(n + 1) }
            }
        }
        poll(0)
        // Watchdog: if no answer comes, give up on this query and try later.
        DispatchQueue.main.asyncAfter(deadline: .now() + 60) { [weak self] in
            guard let self = self, self.querying, let t = self.queryStarted, Date().timeIntervalSince(t) >= 59 else { return }
            self.querying = false
            log("SDP query got no answer in 60 s (connected now: \(d.isConnected()), last services update: \(String(describing: d.getLastServicesUpdate())), \(d.services?.count ?? 0) records known)")
            // Diagnostic: a plain baseband connection, which blocks for at most the page timeout.
            if !d.isConnected() {
                let t = Date()
                let oc = d.openConnection()
                log(String(format: "openConnection -> 0x%08x after %.1f s, connected: %@", oc, Date().timeIntervalSince(t), d.isConnected() ? "yes" : "no"))
                if oc == kIOReturnSuccess {
                    let q = d.performSDPQuery(self)
                    log(String(format: "second SDP query on the open link -> 0x%08x", q))
                    self.querying = true; self.queryStarted = Date()
                    DispatchQueue.main.asyncAfter(deadline: .now() + 30) { [weak self] in
                        guard let self = self, self.querying else { return }
                        self.querying = false
                        log("second SDP query got no answer in 30 s either; \(d.services?.count ?? 0) records known")
                        self.schedule(backoffEvery)
                    }
                    return
                }
            }
            log("retrying in 3 minutes")
            self.schedule(backoffEvery)
        }
    }

    // performSDPQuery reports a failed page (display off or out of range) here, not in sdpQueryComplete.
    @objc func connectionComplete(_ d: IOBluetoothDevice!, status: IOReturn) {
        log(String(format: "connectionComplete 0x%08x", status))
        guard querying, status != kIOReturnSuccess else { return }
        querying = false
        note(String(format: "VarioUltra not reached over Bluetooth (page failed, 0x%08x); retrying in 3 minutes", status))
        schedule(backoffEvery)
    }

    @objc func sdpQueryComplete(_ d: IOBluetoothDevice!, status: IOReturn) {
        log(String(format: "sdpQueryComplete 0x%08x, %d records", status, d.services?.count ?? 0))
        if !querying { return }
        querying = false
        if status != kIOReturnSuccess {
            note(String(format: "VarioUltra not reached (SDP status 0x%08x); retrying in 3 minutes", status))
            schedule(backoffEvery); return
        }
        let uuid = IOBluetoothSDPUUID(bytes: serviceUUID, length: 16)
        var ch: BluetoothRFCOMMChannelID = 0
        guard let rec = d.getServiceRecord(for: uuid), rec.getRFCOMMChannelID(&ch) == kIOReturnSuccess, ch > 0 else {
            note("service not found: Book link is not open on the VarioUltra; looking again in 60 s")
            if weConnected && d.isConnected() { _ = d.closeConnection() }  // only a link we opened for the query
            schedule(lookupEvery); return
        }
        log("Book link service found on channel \(ch)")
        channelID = ch
        openTransport(RfcommTransport(d, ch), first: true)
    }

    func openTransport(_ t: Transport, first: Bool) {
        transport = t
        t.onClosed = { [weak self] in self?.closed() }
        t.open { [weak self] ok, info in
            guard let self = self else { return }
            if ok {
                self.reopenTries = 0
                if !self.linked { self.linked = true; self.lastNote = ""; log("link up (\(info))"); mountShare() }
            } else {
                log("open failed: \(info)")
                self.retryOrGiveUp()
            }
        }
    }
    func closed() {
        log("link closed; reopening")
        reopenTries = 0
        reopen()
    }
    func reopen() {
        if upstreamHost != nil { openTransport(TcpTransport(), first: false); return }
        guard let d = device, channelID > 0 else { lost(); return }
        openTransport(RfcommTransport(d, channelID), first: false)
    }
    func retryOrGiveUp() {
        reopenTries += 1
        if linked && reopenTries < 3 {
            DispatchQueue.main.asyncAfter(deadline: .now() + 1) { [weak self] in self?.reopen() }
        } else { lost() }
    }
    func lost() {
        transport = nil
        if linked { log("link lost; unmounting"); unmountShare() }
        linked = false
        schedule(upstreamHost != nil ? 5 : lookupEvery)
    }
}

var signalSources: [DispatchSourceSignal] = []
signal(SIGPIPE, SIG_IGN)
log("vario-link starting" + (upstreamHost != nil ? " (test upstream \(upstreamHost!):\(upstreamPort))" : ""))
startListener()
let manager = Manager()
manager.start()
for sig in [SIGTERM, SIGINT] {
    signal(sig, SIG_IGN)
    let src = DispatchSource.makeSignalSource(signal: sig, queue: .main)
    src.setEventHandler { log("stopping"); if isMounted() { _ = run("/sbin/umount", [mountPoint]) }; manager.transport?.close(); exit(0) }
    src.resume()
    signalSources.append(src)
}
RunLoop.main.run()
