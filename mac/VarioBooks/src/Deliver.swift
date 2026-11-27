import Foundation

/// Puts the finished book into the drop folder that vario-sync watches, and reads vario-sync's own
/// state files to tell whether it has reached the display. The app never talks to the display.
struct Delivery {
    // A setting in code (not in the interface). Tests point both at temporary folders.
    var dropFolder = URL(fileURLWithPath: ProcessInfo.processInfo.environment["VARIOBOOKS_DROP"] ?? NSHomeDirectory() + "/VarioUltra")
    var stateFolder = URL(fileURLWithPath: ProcessInfo.processInfo.environment["VARIOBOOKS_STATE"] ?? NSHomeDirectory() + "/.local/state/vario")

    enum Where { case onDisplay, displayPluggedIn, queued }

    /// Writes the book atomically (so vario-sync never sees half a file). Returns the written file.
    func drop(text: String, name: String) throws -> URL {
        let fm = FileManager.default
        try fm.createDirectory(at: dropFolder, withIntermediateDirectories: true)
        let dest = dropFolder.appendingPathComponent(name)
        let tmpDir = fm.temporaryDirectory.appendingPathComponent("vb-drop-" + UUID().uuidString)
        try fm.createDirectory(at: tmpDir, withIntermediateDirectories: true)
        defer { try? fm.removeItem(at: tmpDir) }
        let tmp = tmpDir.appendingPathComponent(name)
        try text.write(to: tmp, atomically: false, encoding: .utf8)
        _ = try fm.replaceItemAt(dest, withItemAt: tmp)   // moves into place; keeps one file per name
        return dest
    }

    /// vario-sync records "name  size mtime" in `pushed` once the display has the file, checked byte
    /// for byte; `present` exists while the display is plugged in. Both are plain files we only read.
    func status(of file: URL) -> Where {
        var st = stat()
        let key: String? = stat(file.path, &st) == 0 ? "\(file.lastPathComponent)  \(st.st_size) \(st.st_mtimespec.tv_sec)" : nil
        if let key = key, let m = try? String(contentsOf: stateFolder.appendingPathComponent("pushed"), encoding: .utf8),
           m.split(separator: "\n", omittingEmptySubsequences: true).contains(where: { String($0) == key }) { return .onDisplay }
        return FileManager.default.fileExists(atPath: stateFolder.appendingPathComponent("present").path) ? .displayPluggedIn : .queued
    }
}
