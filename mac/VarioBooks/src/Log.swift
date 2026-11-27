import Foundation

/// A plain text log of what the app does, kept on this Mac only: ~/Library/Logs/Vario Books/vario-books.log.
/// Never write cookies' values, headers, form passwords or the zip password here.
enum Log {
    static let dir = FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Library/Logs/Vario Books")
    static let file = dir.appendingPathComponent("vario-books.log")
    static let queue = DispatchQueue(label: "vario-books.log")
    static let stamp: DateFormatter = {
        let f = DateFormatter(); f.locale = Locale(identifier: "en_US_POSIX"); f.dateFormat = "yyyy-MM-dd HH:mm:ss.SSS"; return f
    }()

    /// Trims the log to its last 2,000 lines and writes the start-up line.
    static func start() {
        queue.sync {
            try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
            if let d = try? Data(contentsOf: file) {
                let lines = String(decoding: d, as: UTF8.self).split(separator: "\n", omittingEmptySubsequences: true)
                if lines.count > 2000 {
                    let kept = lines.suffix(2000).joined(separator: "\n") + "\n"
                    try? kept.data(using: .utf8)?.write(to: file)
                }
            }
        }
        let v = ProcessInfo.processInfo.operatingSystemVersionString
        write("app start: Vario Books, pid \(ProcessInfo.processInfo.processIdentifier), macOS \(v)")
    }

    static func write(_ s: String) {
        let line = s.replacingOccurrences(of: "\r", with: " ").replacingOccurrences(of: "\n", with: " ")
        queue.sync {
            let text = stamp.string(from: Date()) + "  " + String(line.prefix(1500)) + "\n"
            try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
            if !FileManager.default.fileExists(atPath: file.path) { FileManager.default.createFile(atPath: file.path, contents: nil) }
            if let h = try? FileHandle(forWritingTo: file) {
                _ = try? h.seekToEnd(); try? h.write(contentsOf: Data(text.utf8)); try? h.close()
            }
        }
    }

    /// Keeps a copy of the last page of this kind (search, book, history, signin), overwritten each time. Stays on this Mac.
    static func save(kind: String, _ data: Data) {
        queue.sync {
            try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
            try? data.write(to: dir.appendingPathComponent("last-\(kind).html"))
        }
        write("saved last-\(kind).html (\(data.count) bytes)")
    }

    static func title(of html: String) -> String {
        guard let r = html.range(of: "<title[^>]*>(.*?)</title>", options: [.regularExpression, .caseInsensitive]) else { return "(no title)" }
        let t = String(html[r]).replacingOccurrences(of: "<[^>]+>", with: "", options: .regularExpression)
            .replacingOccurrences(of: "\\s+", with: " ", options: .regularExpression).trimmingCharacters(in: .whitespaces)
        return String(t.prefix(150))
    }
    /// Path and query only (no host, no cookies), shortened.
    static func pathQuery(_ u: URL?) -> String {
        guard let u = u else { return "(none)" }
        var s = u.path
        if let q = u.query { s += (u.path.hasPrefix("/dl/") || q.contains("Signature=")) ? "?(signed link hidden)" : "?" + q }
        return String((u.host.map { $0 == "www.bookshare.org" ? "" : "[\($0)]" } ?? "") + s.prefix(300))
    }
}
