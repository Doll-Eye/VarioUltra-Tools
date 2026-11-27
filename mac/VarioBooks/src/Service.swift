import Cocoa
import UserNotifications

/// The macOS Service "Send to VarioUltra" (declared in Info.plist, NSServices) and the menu item for Safari's page.
/// Used as a service the app shows no window and does not come to the front.
@MainActor
final class SendService: NSObject {
    static let shared = SendService()
    var serviceSeen = false
    var pending = 0
    var windowShown = false
    var queue = DispatchQueue(label: "vario-books.send", qos: .userInitiated)

    // Service entry 1: files, links and selected text.
    @objc func sendToVarioUltra(_ pboard: NSPasteboard, userData: String, error: AutoreleasingUnsafeMutablePointer<NSString>) {
        serviceSeen = true
        if let urls = pboard.readObjects(forClasses: [NSURL.self], options: [.urlReadingFileURLsOnly: true]) as? [URL], !urls.isEmpty {
            for u in urls { go(.file(u)) }; return
        }
        if let urls = pboard.readObjects(forClasses: [NSURL.self], options: nil) as? [URL], let u = urls.first(where: { ["http", "https"].contains($0.scheme?.lowercased() ?? "") }) {
            go(.page(u)); return
        }
        if let s = pboard.string(forType: .string), !s.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            let t = s.trimmingCharacters(in: .whitespacesAndNewlines)
            if !t.contains(where: { $0.isWhitespace }), let u = URL(string: t), ["http", "https"].contains(u.scheme?.lowercased() ?? ""), u.host != nil { go(.page(u)) }
            else { go(.text(s)) }
            return
        }
        safariPage()
    }
    // Service entry 2: nothing selected, so read Safari's front tab.
    @objc func sendSafariPage(_ pboard: NSPasteboard, userData: String, error: AutoreleasingUnsafeMutablePointer<NSString>) {
        serviceSeen = true; safariPage()
    }
    @objc func menuSafariPage() { safariPage() }

    /// Reads Safari's front tab address. The first time, macOS asks the user to allow it and waits for the answer, so this runs
    /// off the main thread (the app stays responsive) and gives up after two minutes.
    func safariPage() {
        guard NSWorkspace.shared.runningApplications.contains(where: { $0.bundleIdentifier == "com.apple.Safari" }) else {
            notify("Nothing to send. Select a file, a link or some text, or open a page in Safari."); finishIfIdle(); return
        }
        pending += 1
        queue.async {
            var err: NSDictionary?
            let r = NSAppleScript(source: "tell application \"Safari\" to if (count of documents) > 0 then return URL of front document")?.executeAndReturnError(&err)
            let err2 = err; let s = r?.stringValue
            DispatchQueue.main.async { MainActor.assumeIsolated {
                self.pending -= 1
                if let e = err2 {
                    Log.write("send: Safari page not read (AppleScript error \(e[NSAppleScript.errorNumber] ?? "?"))")
                    self.notify("I could not read Safari's page. Allow Vario Books to control Safari in System Settings, Privacy and Security, Automation.")
                    self.finishIfIdle()
                } else if let s = s, let u = URL(string: s), ["http", "https"].contains(u.scheme?.lowercased() ?? "") { self.go(.page(u)) }
                else { self.notify("Safari has no web page open to send."); self.finishIfIdle() }
            } }
        }
    }

    func go(_ input: SendInput) {
        pending += 1
        Log.write("send: start, \(Sender.describe(input))")
        let delivery = Delivery()
        queue.async {
            let r = Result { try Sender.run(input, delivery: delivery) }
            DispatchQueue.main.async { MainActor.assumeIsolated {
                switch r {
                case .success(let x):
                    Log.write("send: ok, \"\(x.title)\" -> \(x.file.lastPathComponent), \(x.size) bytes, \(x.headings) headings, \(x.state)")
                    self.notify(x.state == .queued ? "Sent to VarioUltra: \(x.title). It will go across when the display is plugged in." : "Sent to VarioUltra: \(x.title)")
                case .failure(let e):
                    let m: String; if case SendError.msg(let t) = e { m = t } else { m = "I could not read that." }
                    Log.write("send: failed: \(m)"); self.notify(m)
                }
                self.pending -= 1; self.finishIfIdle()
            } }
        }
    }

    nonisolated func notify(_ text: String) {
        let c = UNUserNotificationCenter.current()
        c.getNotificationSettings { s in
            func fallback() {
                let esc = text.replacingOccurrences(of: "\\", with: "\\\\").replacingOccurrences(of: "\"", with: "\\\"")
                _ = Converter.run("/usr/bin/osascript", ["-e", "display notification \"\(esc)\" with title \"Vario Books\""])
            }
            func post() {
                let n = UNMutableNotificationContent(); n.title = "Vario Books"; n.body = text; n.sound = .default
                c.add(UNNotificationRequest(identifier: UUID().uuidString, content: n, trigger: nil)) { e in if e != nil { fallback() } }
            }
            switch s.authorizationStatus {
            case .authorized, .provisional: post()
            case .notDetermined: c.requestAuthorization(options: [.alert, .sound]) { ok, _ in if ok { post() } else { fallback() } }
            default: fallback()
            }
        }
    }

    /// When the app was started only to serve a service call, quit once the work is done (after the notification had time to go).
    func finishIfIdle() {
        guard !windowShown, pending == 0 else { return }
        DispatchQueue.main.asyncAfter(deadline: .now() + 3) { MainActor.assumeIsolated { if !self.windowShown, self.pending == 0 { NSApp.terminate(nil) } } }
    }
}
