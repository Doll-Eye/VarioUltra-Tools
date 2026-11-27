import Foundation

enum TextTools {
    static let named: [String: String] = ["amp": "&", "lt": "<", "gt": ">", "quot": "\"", "apos": "'", "nbsp": " ", "mdash": "—", "ndash": "–",
        "hellip": "…", "lsquo": "‘", "rsquo": "’", "ldquo": "“", "rdquo": "”", "copy": "©", "eacute": "é", "egrave": "è", "agrave": "à",
        "aacute": "á", "uuml": "ü", "ouml": "ö", "auml": "ä", "ccedil": "ç", "ntilde": "ñ", "iacute": "í", "oacute": "ó", "uacute": "ú", "shy": ""]
    static func entities(_ s: String) -> String {
        guard s.contains("&") else { return s }
        var out = ""; var i = s.startIndex
        while i < s.endIndex {
            if s[i] == "&", let semi = s[i...].prefix(12).firstIndex(of: ";") {
                let name = String(s[s.index(after: i)..<semi]); var rep: String? = nil
                if name.hasPrefix("#x") || name.hasPrefix("#X"), let v = UInt32(name.dropFirst(2), radix: 16), let u = Unicode.Scalar(v) { rep = String(Character(u)) }
                else if name.hasPrefix("#"), let v = UInt32(name.dropFirst()), let u = Unicode.Scalar(v) { rep = String(Character(u)) }
                else { rep = named[name] }
                if let r = rep { out += r; i = s.index(after: semi); continue }
            }
            out.append(s[i]); i = s.index(after: i)
        }
        return out
    }
}

/// Turns XHTML (EPUB) or DTBook (DAISY) into plain text. Headings sit on a line of their own with a
/// blank line before and after; ordinary paragraphs are one line each, with no blank lines between.
enum MarkupToText {
    static let headings: Set<String> = ["h1", "h2", "h3", "h4", "h5", "h6", "hd", "doctitle", "docauthor", "covertitle"]
    static let blocks: Set<String> = ["p", "div", "li", "tr", "blockquote", "br", "section", "article", "ul", "ol", "table", "pre", "dd", "dt",
        "level", "level1", "level2", "level3", "level4", "level5", "level6", "line", "linegroup", "poem", "caption", "figure", "aside", "header", "footer"]
    static let skip: Set<String> = ["script", "style", "head", "title", "pagenum", "noteref_"]

    /// A heading line starts with this private-use character and one digit (its level, 0 = a title-page line that is not listed);
    /// `Converter.finish` removes both and records the heading.
    static let mark: Character = "\u{E000}"
    static func level(of tag: String) -> Int {
        switch tag {
        case "h1", "h2", "h3", "h4", "h5", "h6": return Int(String(tag.last!))!
        case "doctitle", "docauthor", "covertitle": return 0
        default: return 2
        }
    }

    /// Returns lines; a nil entry is a blank line.
    static func lines(_ src: String) -> [String?] {
        var out: [String?] = []; var cur = ""; var headingDepth = 0; var headingLevel = 1; var skipDepth = 0; var skipTag = ""
        func flush() {
            let t = cur.replacingOccurrences(of: "[\\s\\x{00A0}]+", with: " ", options: .regularExpression).trimmingCharacters(in: .whitespaces)
            cur = ""; if t.isEmpty { return }
            if headingDepth > 0 { while out.last.map({ $0 != nil }) ?? false { out.append(nil) }; out.append("\(mark)\(headingLevel)" + t); out.append(nil) }
            else { out.append(t) }
        }
        guard let tagRx = try? NSRegularExpression(pattern: "<!--.*?-->|<[?!][^>]*>|<!\\[CDATA\\[(.*?)\\]\\]>|<(/?)([A-Za-z][A-Za-z0-9:_-]*)([^>]*?)(/?)>", options: [.dotMatchesLineSeparators]) else { return [] }
        let ns = src as NSString; var pos = 0
        for m in tagRx.matches(in: src, range: NSRange(location: 0, length: ns.length)) {
            if m.range.location > pos, skipDepth == 0 { cur += TextTools.entities(ns.substring(with: NSRange(location: pos, length: m.range.location - pos))) }
            pos = m.range.location + m.range.length
            if m.range(at: 1).location != NSNotFound { if skipDepth == 0 { cur += ns.substring(with: m.range(at: 1)) }; continue }
            if m.range(at: 3).location == NSNotFound { continue }
            let closing = m.range(at: 2).length > 0; var tag = ns.substring(with: m.range(at: 3)).lowercased()
            if let c = tag.firstIndex(of: ":") { tag = String(tag[tag.index(after: c)...]) }
            let selfClose = m.range(at: 5).length > 0
            if skipDepth > 0 { if tag == skipTag { if closing { skipDepth -= 1 } else if !selfClose { skipDepth += 1 } }; continue }
            if !closing && !selfClose && skip.contains(tag) { skipDepth = 1; skipTag = tag; continue }
            if tag == "img" && !closing {
                let attrs = ns.substring(with: m.range(at: 4))
                if let a = BookshareParser.rx("alt=\"([^\"]+)\"", attrs).first?[1], a.count > 1 { cur += " [Image: \(TextTools.entities(a))] " }
                continue
            }
            if headings.contains(tag) {
                flush()
                if closing { headingDepth = max(0, headingDepth - 1) } else if !selfClose { if headingDepth == 0 { headingLevel = level(of: tag) }; headingDepth += 1 }
                continue
            }
            if blocks.contains(tag) { flush() }
        }
        if pos < ns.length, skipDepth == 0 { cur += TextTools.entities(ns.substring(from: pos)) }
        flush()
        return out
    }
}

/// One line of the contents file (.toc) written next to a book: where the heading line starts, how deep it is, its text.
/// `offset` counts UTF-16 code units from the start of the text, which is how the Reader on the display counts characters.
struct TocEntry: Equatable { var offset: Int; var level: Int; var title: String }

/// The finished text of a book and the headings found in its structure.
struct Converted { var text: String; var toc: [TocEntry] }

enum TocFile {
    /// The format is defined in docs/MODULES.md ("Contents files"). The date field is "-": the Mac does not know the date
    /// the display will give the file, so the Reader checks only the size for a file that came from here.
    static func contents(_ c: Converted) -> String {
        var s = "VARIOTOC 1\t\(c.text.utf8.count)\t-\n"
        for e in c.toc { s += "\(e.offset)\t\(e.level)\t\(e.title)\n" }
        return s
    }
}

enum ConvertError: Error { case needsPassword, wrongPassword, failed(String) }

enum Converter {
    static func run(_ exe: String, _ args: [String]) -> (Int32, String) {
        let p = Process(); p.executableURL = URL(fileURLWithPath: exe); p.arguments = args
        let pipe = Pipe(); p.standardOutput = pipe; p.standardError = pipe; p.standardInput = FileHandle.nullDevice
        do { try p.run() } catch { return (127, "\(error)") }
        let d = pipe.fileHandleForReading.readDataToEndOfFile(); p.waitUntilExit()
        return (p.terminationStatus, String(decoding: d, as: UTF8.self))
    }

    /// Opens a downloaded file (zip or plain) and returns the finished text of the book.
    /// `work` is a fresh empty folder owned by the caller, which deletes it afterwards.
    static func bookText(from file: URL, work: URL, password: String?) throws -> Converted {
        let fm = FileManager.default
        let pkg = work.appendingPathComponent("pkg"); try fm.createDirectory(at: pkg, withIntermediateDirectories: true)
        let magic = (try? FileHandle(forReadingFrom: file).read(upToCount: 4)) ?? Data()
        if magic.starts(with: [0x50, 0x4B]) {
            var args = ["-xf", file.path, "-C", pkg.path]
            if let p = password, !p.isEmpty { args += ["--passphrase", p] }
            let (rc, out) = run("/usr/bin/bsdtar", args)
            if rc != 0 {
                let o = out.lowercased()
                if o.contains("passphrase") || o.contains("encrypt") || o.contains("password") { throw password == nil || password!.isEmpty ? ConvertError.needsPassword : ConvertError.wrongPassword }
                throw ConvertError.failed("The downloaded file could not be opened.")
            }
        } else {
            try fm.copyItem(at: file, to: pkg.appendingPathComponent("book.bin"))
        }
        // The EPUB may itself sit inside the package; open it too.
        var files = allFiles(pkg)
        if let epub = files.first(where: { $0.pathExtension.lowercased() == "epub" }) {
            let e = work.appendingPathComponent("epub"); try fm.createDirectory(at: e, withIntermediateDirectories: true)
            if run("/usr/bin/bsdtar", ["-xf", epub.path, "-C", e.path]).0 == 0 { return try epubText(e) }
        }
        if files.contains(where: { $0.lastPathComponent == "container.xml" && $0.path.contains("META-INF") }) { return try epubText(pkg) }
        if let dt = files.first(where: { $0.pathExtension.lowercased() == "xml" && (try? String(contentsOf: $0, encoding: .utf8))?.contains("<dtbook") == true }) {
            let s = try String(contentsOf: dt, encoding: .utf8)
            return finish(MarkupToText.lines(bodyOf(s)))
        }
        if let brf = files.first(where: { ["brf", "brl"].contains($0.pathExtension.lowercased()) }) {
            files = files.filter { ["brf", "brl"].contains($0.pathExtension.lowercased()) }.sorted { $0.path < $1.path }
            _ = brf
            return Converted(text: files.compactMap { try? String(contentsOf: $0, encoding: .utf8) }.joined(separator: "\n"), toc: [])
        }
        if let docx = files.first(where: { $0.pathExtension.lowercased() == "docx" }) {
            let calibre = "/Applications/calibre.app/Contents/MacOS/ebook-convert"
            let out = work.appendingPathComponent("word.txt")
            guard fm.isExecutableFile(atPath: calibre), run(calibre, [docx.path, out.path, "--txt-output-formatting=plain"]).0 == 0,
                  let t = try? String(contentsOf: out, encoding: .utf8) else { throw ConvertError.failed("A Word file came back, but Calibre is needed to read it.") }
            return Converted(text: t, toc: [])
        }
        throw ConvertError.failed("The downloaded package held no book I can read.")
    }

    static func allFiles(_ dir: URL) -> [URL] {
        guard let en = FileManager.default.enumerator(at: dir, includingPropertiesForKeys: [.isRegularFileKey]) else { return [] }
        return en.compactMap { $0 as? URL }.filter { (try? $0.resourceValues(forKeys: [.isRegularFileKey]).isRegularFile) == true }
    }
    static func bodyOf(_ s: String) -> String { s }

    /// EPUB: read container.xml -> package file -> spine, then each page in order.
    static func epubText(_ root: URL) throws -> Converted {
        let container = root.appendingPathComponent("META-INF/container.xml")
        guard let c = try? String(contentsOf: container, encoding: .utf8),
              let opfPath = BookshareParser.rx("full-path=\"([^\"]+)\"", c).first?[1] else { throw ConvertError.failed("The EPUB has no package file.") }
        let opfURL = root.appendingPathComponent(opfPath)
        guard let opf = try? String(contentsOf: opfURL, encoding: .utf8) else { throw ConvertError.failed("The EPUB package file is unreadable.") }
        var manifest: [String: String] = [:]
        for it in BookshareParser.rx("<item\\s([^>]*)/?>", opf) {
            if let id = BookshareParser.rx("\\bid=\"([^\"]+)\"", it[1]).first?[1], let h = BookshareParser.rx("href=\"([^\"]+)\"", it[1]).first?[1] { manifest[id] = h }
        }
        let dir = opfURL.deletingLastPathComponent()
        var all: [String?] = []
        for ref in BookshareParser.rx("<itemref\\s([^>]*)/?>", opf) {
            guard let idref = BookshareParser.rx("idref=\"([^\"]+)\"", ref[1]).first?[1], let href = manifest[idref] else { continue }
            let clean = (href.removingPercentEncoding ?? href).components(separatedBy: "#")[0]
            guard let s = try? String(contentsOf: dir.appendingPathComponent(clean), encoding: .utf8) else { continue }
            all += MarkupToText.lines(s)
            if all.last != nil { all.append(nil) }
        }
        if all.compactMap({ $0 }).isEmpty { throw ConvertError.failed("The EPUB held no text.") }
        return finish(all)
    }

    /// Tidy: no run of more than one blank line, no blank lines at the ends, UTF-8 with Unix line ends. Also lists the headings
    /// (see MarkupToText.mark) with the offset of the start of each heading line in the finished text.
    static func finish(_ lines: [String?]) -> Converted {
        var out: [String] = []; var blank = true
        var heads: [(Int, Int, String)] = []        // index in out, level, title
        for l in lines {
            if var t = l {
                if t.first == MarkupToText.mark {
                    let level = Int(String(t[t.index(after: t.startIndex)])) ?? 2
                    t = String(t.dropFirst(2))
                    if level > 0 { heads.append((out.count, level, t)) }
                }
                out.append(t); blank = false
            } else if !blank { out.append(""); blank = true }
        }
        while out.last == "" { out.removeLast() }
        var starts: [Int] = []; var off = 0
        for l in out { starts.append(off); off += l.utf16.count + 1 }
        var toc: [TocEntry] = []
        for (i, level, t0) in heads where i < out.count {
            var t = t0.replacingOccurrences(of: "[\\t\\r\\n\\f]", with: " ", options: .regularExpression).trimmingCharacters(in: .whitespaces)
            if t.utf16.count > 60 { t = String(decoding: Array(t.utf16.prefix(60)), as: UTF16.self).trimmingCharacters(in: .whitespaces) }
            if t.isEmpty || (toc.last.map { $0.title.lowercased() == t.lowercased() } ?? false) { continue }
            toc.append(TocEntry(offset: starts[i], level: level, title: t))
        }
        return Converted(text: out.joined(separator: "\n") + "\n", toc: toc)
    }
}

enum Naming {
    /// "Title - Author.txt" without characters the display's file system cannot take.
    static func fileName(title: String, authors: [String], ext: String = "txt") -> String {
        func clean(_ s: String) -> String {
            let bad = CharacterSet(charactersIn: "/\\:*?\"<>|").union(.controlCharacters).union(CharacterSet(charactersIn: "~"))
            var t = String(String.UnicodeScalarView(s.unicodeScalars.map { bad.contains($0) ? " " : $0 }))
            t = t.replacingOccurrences(of: "\\s+", with: " ", options: .regularExpression).trimmingCharacters(in: CharacterSet(charactersIn: " .-"))
            return t
        }
        func cut(_ s: String, _ n: Int) -> String { s.count <= n ? s : String(s.prefix(n)).trimmingCharacters(in: .whitespaces) }
        // the long subtitle after a colon is dropped when the title is long
        var t = title; if t.count > 60, let c = t.firstIndex(of: ":") { t = String(t[..<c]) }
        let a = clean(authors.prefix(2).joined(separator: " and "))
        var name = cut(clean(t), 70)
        if !a.isEmpty { name += " - " + cut(a, 40) }
        if name.isEmpty { name = "Book" }
        return name + "." + ext
    }
}
