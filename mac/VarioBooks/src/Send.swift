import Foundation
import PDFKit
import AppKit

/// "Send to VarioUltra": turns a file, a web page or selected text into the same .txt plus .toc as a book.
/// Titles and sizes only go in the log, never the contents.
enum SendInput { case file(URL), page(URL), text(String) }

struct Prepared { var title: String; var converted: Converted }

enum SendError: Error { case msg(String) }

enum HTMLText {
    static let dropTags: Set<String> = ["script", "style", "noscript", "nav", "footer", "aside", "form", "svg", "iframe", "button", "select",
        "template", "head", "dialog", "canvas", "audio", "video", "object", "embed", "input", "textarea", "menu", "figure"]
    static let dropRoles: Set<String> = ["navigation", "banner", "contentinfo", "complementary", "search", "dialog", "alert"]
    static let junk = try! NSRegularExpression(pattern: "(^|[-_ ])(comments?|comment-list|respond|advert|adverts|advertisement|ads?|adslot|promo|promos|sidebar|share|sharing|social|newsletter|cookies?|consent|related|popup|modal|subscribe|subscription|breadcrumbs?|navbox|infobox|mw-editsection|noprint|toc|hatnote|metadata|sistersitebox|catlinks|printfooter|reflist|references|paywall|outbrain|taboola|recommended|most-read|more-on)([-_ ]|$)", options: [.caseInsensitive])

    static func attr(_ e: XMLElement, _ n: String) -> String { e.attribute(forName: n)?.stringValue ?? "" }
    static func name(_ n: XMLNode) -> String {
        if let e = n as? XMLElement, let t = e.attribute(forName: "data-vbtag")?.stringValue { return t }
        return (n.name ?? "").lowercased() }

    static func isJunk(_ e: XMLElement) -> Bool {
        let t = name(e)
        if dropTags.contains(t) { return true }
        if e.attribute(forName: "hidden") != nil || attr(e, "aria-hidden") == "true" { return true }
        if dropRoles.contains(attr(e, "role").lowercased()) { return true }
        if t == "sup", attr(e, "class").contains("reference") { return true }
        let cls = attr(e, "class") + " " + attr(e, "id")
        if cls.count > 1, junk.firstMatch(in: cls, range: NSRange(location: 0, length: (cls as NSString).length)) != nil { return true }
        if let d = e.attribute(forName: "data-component")?.stringValue, ["ad-slot", "links-block", "tag-list", "related-content", "topic-list", "share-tools", "comment"].contains(where: { d.contains($0) }) { return true }
        return false
    }

    static func paraText(_ n: XMLNode) -> Int {
        var total = 0
        func go(_ x: XMLNode) {
            guard let e = x as? XMLElement else { return }
            if isJunk(e) { return }
            if name(e) == "p" { total += (e.stringValue ?? "").trimmingCharacters(in: .whitespacesAndNewlines).count; return }
            for c in e.children ?? [] { go(c) }
        }
        go(n); return total
    }
    static func descendants(_ n: XMLNode, _ tags: Set<String>) -> [XMLElement] {
        var out: [XMLElement] = []
        func go(_ x: XMLNode) { for c in x.children ?? [] { if let e = c as? XMLElement { if tags.contains(name(e)) { out.append(e) }; go(e) } } }
        go(n); return out
    }

    static func chooseRoot(_ body: XMLNode) -> XMLNode {
        let arts = descendants(body, ["article"]).map { ($0, paraText($0)) }.sorted { $0.1 > $1.1 }
        if let a = arts.first, a.1 >= 150 { return a.0 }
        let mains = descendants(body, ["main"]).map { ($0, paraText($0)) }.sorted { $0.1 > $1.1 }
        if let m = mains.first, m.1 >= 150 { return m.0 }
        // otherwise the element with the most paragraph text of its own (counting only paragraphs that are direct children)
        var best: (XMLNode, Int) = (body, 0)
        for e in descendants(body, ["div", "section", "td", "body"]) + [body as? XMLElement].compactMap({ $0 }) {
            let own = (e.children ?? []).reduce(0) { acc, c in
                guard let ce = c as? XMLElement, name(ce) == "p", !isJunk(ce) else { return acc }
                return acc + (ce.stringValue ?? "").trimmingCharacters(in: .whitespacesAndNewlines).count }
            if own > best.1 { best = (e, own) }
        }
        if best.1 > 0 { return best.0 }
        return arts.first?.0 ?? mains.first?.0 ?? body
    }

    static let blockTags: Set<String> = ["p", "div", "section", "article", "main", "blockquote", "pre", "address", "header", "figcaption", "dd", "dt", "dl", "details", "summary", "center", "fieldset", "body", "hgroup"]

    static func cleanTitle(_ t: String) -> String {
        var s = t.replacingOccurrences(of: "\\s+", with: " ", options: .regularExpression).trimmingCharacters(in: .whitespaces)
        for sep in [" | ", " - ", " – ", " — ", " :: ", " · ", " • "] {
            if let r = s.range(of: sep), s.distance(from: s.startIndex, to: r.lowerBound) >= 8 { s = String(s[..<r.lowerBound]); break }
        }
        return s.trimmingCharacters(in: .whitespaces)
    }

    static func convert(html: String) throws -> Prepared {
        // The HTML 4 parser nests everything after an unknown element such as <picture> or <source> inside it; take those out first.
        var html = html
        for rx in ["<!--.*?-->", "<script\\b.*?</script\\s*>", "<style\\b.*?</style\\s*>", "<noscript\\b.*?</noscript\\s*>", "<svg\\b.*?</svg\\s*>", "<picture\\b.*?</picture\\s*>", "<video\\b.*?</video\\s*>", "<template\\b.*?</template\\s*>", "<(source|track|img|link|meta|embed|wbr)\\b[^>]*>"] {
            html = html.replacingOccurrences(of: "(?s)" + rx, with: "", options: [.regularExpression, .caseInsensitive])
        }
        // The parser does not know HTML 5 section elements and drops them; carry them as divs that remember their name.
        html = html.replacingOccurrences(of: "(?i)<(article|main|section|header|footer|nav|aside|figure|figcaption|hgroup|details|summary)\\b", with: "<div data-vbtag=\"$1\"", options: .regularExpression)
        html = html.replacingOccurrences(of: "(?i)</(article|main|section|header|footer|nav|aside|figure|figcaption|hgroup|details|summary)\\s*>", with: "</div>", options: .regularExpression)
        let doc: XMLDocument
        do { doc = try XMLDocument(xmlString: html, options: [.documentTidyHTML, .nodeLoadExternalEntitiesNever]) }
        catch { throw SendError.msg("I could not read that page.") }
        guard let rootEl = doc.rootElement() else { throw SendError.msg("I could not read that page.") }
        let body = descendants(rootEl, ["body"]).first ?? rootEl
        let root = chooseRoot(body)
        var lines: [String?] = []; var cur = ""
        func flush() {
            let t = cur.replacingOccurrences(of: "[\\s\\x{00A0}]+", with: " ", options: .regularExpression).trimmingCharacters(in: .whitespaces)
            cur = ""; if !t.isEmpty { lines.append(t); lines.append(nil) }
        }
        func flushItem() {
            let t = cur.replacingOccurrences(of: "[\\s\\x{00A0}]+", with: " ", options: .regularExpression).trimmingCharacters(in: .whitespaces)
            cur = ""; if !t.isEmpty { lines.append(t) }
        }
        var sawH1: String? = nil
        func walk(_ n: XMLNode, isRoot: Bool = false) {
            if n.kind == .text { cur += n.stringValue ?? ""; return }
            guard let e = n as? XMLElement else { return }
            let t = name(e)
            if !isRoot, isJunk(e) { return }
            if t == "header" || t == "hgroup" { /* kept: may hold the article's heading; its other parts are plain paragraphs */ }
            if t.count == 2, t.first == "h", let lv = Int(String(t.last!)), (1...6).contains(lv) {
                flush()
                let txt = (e.stringValue ?? "").replacingOccurrences(of: "[\\s\\x{00A0}]+", with: " ", options: .regularExpression).trimmingCharacters(in: .whitespaces)
                if !txt.isEmpty {
                    if lv == 1, sawH1 == nil { sawH1 = txt }
                    while lines.last.map({ $0 != nil }) ?? false { lines.append(nil) }
                    lines.append("\(MarkupToText.mark)\(lv)" + txt); lines.append(nil)
                }
                return
            }
            switch t {
            case "br": flush(); return
            case "li": flush(); for c in e.children ?? [] { walk(c) }; flushItem(); return
            case "ul", "ol", "menu": flush(); for c in e.children ?? [] { walk(c) }; flush(); return
            case "tr": flush(); for c in e.children ?? [] { walk(c); if let ce = c as? XMLElement, ["td", "th"].contains(name(ce)) { cur += " ; " } }; cur = cur.trimmingCharacters(in: CharacterSet(charactersIn: " ;")); flushItem(); return
            case "table": flush(); for c in e.children ?? [] { walk(c) }; flush(); return
            default: break
            }
            let blk = blockTags.contains(t)
            if blk { flush() }
            for c in e.children ?? [] { walk(c) }
            if blk { flush() }
        }
        walk(root, isRoot: true); flush()
        var title = sawH1 ?? ""
        if title.isEmpty { title = (descendants(body, ["h1"]).first?.stringValue ?? "").trimmingCharacters(in: .whitespacesAndNewlines) }
        let pageTitle = descendants(rootEl, ["title"]).first?.stringValue ?? ""
        if title.isEmpty { title = cleanTitle(pageTitle) }
        title = title.replacingOccurrences(of: "\\s+", with: " ", options: .regularExpression).trimmingCharacters(in: .whitespaces)
        if title.isEmpty { title = "Web page" }
        if sawH1 == nil { lines = ["\(MarkupToText.mark)1" + title, nil] + lines }
        // drop the page furniture that follows the article
        let stops: Set<String> = ["related topics", "more on this story", "related stories", "related articles", "related content", "share this article", "comments", "leave a comment", "most read", "more from", "you may also like", "read more", "explore more on these topics", "reuse this content"]
        if let i = lines.firstIndex(where: { l in l.map { stops.contains($0.lowercased().trimmingCharacters(in: CharacterSet(charactersIn: ": \u{E000}0123456789"))) } ?? false }), i > lines.count / 3 { lines = Array(lines[..<i]) }
        let c = Converter.finish(lines)
        if c.text.count < 80 { throw SendError.msg("I could not find any article text on that page.") }
        return Prepared(title: title, converted: c)
    }

    static func decode(_ data: Data, contentType: String?) -> String {
        var enc: String.Encoding? = nil
        if let ct = contentType?.lowercased(), let r = ct.range(of: "charset=") {
            let cs = ct[r.upperBound...].trimmingCharacters(in: CharacterSet(charactersIn: " \"';"))
            let cf = CFStringConvertIANACharSetNameToEncoding(cs as CFString)
            if cf != kCFStringEncodingInvalidId { enc = String.Encoding(rawValue: CFStringConvertEncodingToNSStringEncoding(cf)) }
        }
        if let e = enc, let s = String(data: data, encoding: e) { return s }
        if let s = String(data: data, encoding: .utf8) { return s }
        return String(data: data, encoding: .windowsCP1252) ?? String(decoding: data, as: UTF8.self)
    }
}

enum Sender {
    static let userAgent = "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Safari/605.1.15"

    static func fetch(_ url: URL) throws -> (Data, String?) {
        let cfg = URLSessionConfiguration.ephemeral
        cfg.httpShouldSetCookies = false; cfg.httpCookieStorage = nil; cfg.urlCache = nil; cfg.timeoutIntervalForRequest = 30
        var req = URLRequest(url: url); req.setValue(userAgent, forHTTPHeaderField: "User-Agent")
        req.setValue("text/html,application/xhtml+xml,application/pdf;q=0.9,*/*;q=0.5", forHTTPHeaderField: "Accept")
        req.setValue("en-GB,en;q=0.9", forHTTPHeaderField: "Accept-Language")
        let sem = DispatchSemaphore(value: 0)
        var result: (Data?, URLResponse?, Error?) = (nil, nil, nil)
        URLSession(configuration: cfg).dataTask(with: req) { d, r, e in result = (d, r, e); sem.signal() }.resume()
        if sem.wait(timeout: .now() + 60) == .timedOut { throw SendError.msg("The page took too long to load.") }
        guard let d = result.0, result.2 == nil else { throw SendError.msg("I could not load that page.") }
        if let h = result.1 as? HTTPURLResponse, h.statusCode >= 400 { throw SendError.msg("The site refused the page (error \(h.statusCode)).") }
        return (d, (result.1 as? HTTPURLResponse)?.value(forHTTPHeaderField: "Content-Type"))
    }

    static func prepare(_ input: SendInput) throws -> Prepared {
        switch input {
        case .text(let s):
            let t = s.replacingOccurrences(of: "\r\n", with: "\n").replacingOccurrences(of: "\r", with: "\n")
            let words = t.split(whereSeparator: { $0.isWhitespace }).prefix(6).joined(separator: " ")
            if words.isEmpty { throw SendError.msg("There was no text to send.") }
            return Prepared(title: words, converted: Converted(text: t.trimmingCharacters(in: .whitespacesAndNewlines) + "\n", toc: []))
        case .page(let url):
            let (d, ct) = try fetch(url)
            if d.starts(with: Array("%PDF".utf8)) || (ct ?? "").contains("pdf") {
                var p = try pdf(data: d, name: url.deletingPathExtension().lastPathComponent); if p.title.isEmpty { p.title = "PDF" }; return p
            }
            return try HTMLText.convert(html: HTMLText.decode(d, contentType: ct))
        case .file(let f):
            let ext = f.pathExtension.lowercased(); let base = f.deletingPathExtension().lastPathComponent
            let data: () throws -> Data = { guard let d = try? Data(contentsOf: f) else { throw SendError.msg("I could not read \(f.lastPathComponent).") }; return d }
            switch ext {
            case "pdf": return try pdf(data: try data(), name: base)
            case "html", "htm", "xhtml":
                var p = try HTMLText.convert(html: HTMLText.decode(try data(), contentType: nil)); if p.title == "Web page" { p.title = base }; return p
            case "webarchive":
                guard let plist = try? PropertyListSerialization.propertyList(from: try data(), format: nil) as? [String: Any],
                      let main = plist["WebMainResource"] as? [String: Any], let d = main["WebResourceData"] as? Data
                else { throw SendError.msg("I could not read that web archive.") }
                return try HTMLText.convert(html: HTMLText.decode(d, contentType: main["WebResourceTextEncodingName"].map { "charset=\($0)" }))
            case "epub":
                let work = FileManager.default.temporaryDirectory.appendingPathComponent("vb-send-" + UUID().uuidString)
                try? FileManager.default.createDirectory(at: work, withIntermediateDirectories: true); defer { try? FileManager.default.removeItem(at: work) }
                do { return Prepared(title: base, converted: try Converter.bookText(from: f, work: work, password: nil)) }
                catch { throw SendError.msg("I could not read \(f.lastPathComponent).") }
            case "doc", "docx", "rtf", "rtfd", "odt", "wordml":
                return try word(f, name: base)
            default:
                var enc = String.Encoding.utf8
                if let s = try? String(contentsOf: f, usedEncoding: &enc), !s.contains("\0") {
                    return Prepared(title: base, converted: Converted(text: s.replacingOccurrences(of: "\r\n", with: "\n").replacingOccurrences(of: "\r", with: "\n"), toc: []))
                }
                if let a = try? NSAttributedString(url: f, options: [:], documentAttributes: nil), a.length > 0 { return try word(f, name: base) }
                throw SendError.msg("I cannot read that kind of file (\(f.lastPathComponent)).")
            }
        }
    }

    // MARK: PDF
    static func pdf(data: Data, name: String) throws -> Prepared {
        guard let doc = PDFDocument(data: data) else { throw SendError.msg("I could not open that PDF.") }
        if doc.isLocked { throw SendError.msg("That PDF is locked with a password.") }
        // outline entries by page index
        var outline: [Int: [(Int, String)]] = [:]
        func walk(_ o: PDFOutline, depth: Int) {
            for i in 0..<o.numberOfChildren {
                guard let c = o.child(at: i) else { continue }
                if let l = c.label, let pg = c.destination?.page { let idx = doc.index(for: pg); if idx != NSNotFound { outline[idx, default: []].append((min(depth, 6), l)) } }
                walk(c, depth: depth + 1)
            }
        }
        if let r = doc.outlineRoot { walk(r, depth: 1) }
        var out: [String?] = []
        var open = ""   // paragraph in progress, carried across pages
        func endPara() { let t = open.trimmingCharacters(in: .whitespaces); open = ""; if !t.isEmpty { out.append(t); out.append(nil) } }
        var anyText = false
        for pi in 0..<doc.pageCount {
            guard let page = doc.page(at: pi), let raw = page.string else { continue }
            let ls = raw.replacingOccurrences(of: "\r\n", with: "\n").replacingOccurrences(of: "\r", with: "\n").components(separatedBy: "\n").map { $0.trimmingCharacters(in: .whitespaces) }
            let maxLen = ls.map { $0.count }.max() ?? 0
            let present = Set(ls.map { $0.lowercased() })
            var pending = (outline[pi] ?? []).filter { present.contains($0.1.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()) }
            // outline entries whose line is not in the page text go at the top of the page
            let loose = (outline[pi] ?? []).filter { !present.contains($0.1.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()) }
            if !loose.isEmpty { endPara(); for h in loose { out.append("\(MarkupToText.mark)\(h.0)" + h.1.trimmingCharacters(in: .whitespacesAndNewlines)); out.append(nil); anyText = true } }
            for l in ls {
                if l.isEmpty { endPara(); continue }
                if let k = pending.firstIndex(where: { $0.1.trimmingCharacters(in: .whitespacesAndNewlines).lowercased() == l.lowercased() }) {
                    endPara(); let h = pending.remove(at: k)
                    out.append("\(MarkupToText.mark)\(h.0)" + l); out.append(nil); anyText = true; continue
                }
                anyText = true
                // a short line with no closing punctuation, between longer ones, is a heading or title of its own
                if l.count < 60, Double(l.count) < 0.5 * Double(maxLen), let f = l.first, f.isUppercase || f.isNumber, !",;:-–—".contains(l.last!), !".!?”\"’)".contains(l.last!) {
                    endPara(); out.append(l); out.append(nil); continue
                }
                if open.isEmpty { open = l }
                else if open.hasSuffix("-"), let f = l.first, f.isLowercase, open.count >= 2, open.dropLast().last?.isLetter == true { open.removeLast(); open += l }
                else { open += " " + l }
                // a short line that ends a sentence ends the paragraph
                let last = l.last ?? " "
                if ".!?:”\"’)".contains(last), maxLen > 0, Double(l.count) < 0.6 * Double(maxLen) { endPara() }
            }
        }
        endPara()
        if !anyText { throw SendError.msg("That PDF has no text I can read; it may be scanned pictures.") }
        return Prepared(title: (doc.documentAttributes?[PDFDocumentAttribute.titleAttribute] as? String).flatMap { $0.count > 3 ? $0 : nil } ?? name, converted: Converter.finish(out))
    }

    // MARK: Word, RTF
    static func word(_ f: URL, name: String) throws -> Prepared {
        guard let a = try? NSAttributedString(url: f, options: [:], documentAttributes: nil), a.length > 0 else { throw SendError.msg("I could not read \(f.lastPathComponent).") }
        let ns = a.string as NSString
        var paras: [(String, CGFloat, Bool)] = []   // text, font size, bold
        var weight: [CGFloat: Int] = [:]
        ns.enumerateSubstrings(in: NSRange(location: 0, length: ns.length), options: .byParagraphs) { s, r, _, _ in
            guard let s = s else { return }
            var size: CGFloat = 12; var bold = false
            if r.length > 0, let f = a.attribute(.font, at: r.location, effectiveRange: nil) as? NSFont { size = (f.pointSize * 2).rounded() / 2; bold = NSFontManager.shared.traits(of: f).contains(.boldFontMask) }
            let t = s.replacingOccurrences(of: "[\\s\\x{00A0}\\x{000C}]+", with: " ", options: .regularExpression).trimmingCharacters(in: .whitespaces)
            if !t.isEmpty { weight[size, default: 0] += t.count }
            paras.append((t, size, bold))
        }
        let body = weight.max { $0.value < $1.value }?.key ?? 12
        func isHead(_ p: (String, CGFloat, Bool)) -> Bool { !p.0.isEmpty && p.0.count < 100 && !p.0.hasSuffix(".") && (p.1 >= body * 1.15 || (p.2 && p.1 >= body && p.0.count < 70 && false)) }
        let sizes = Set(paras.filter(isHead).map { $0.1 }).sorted(by: >)
        var out: [String?] = []
        for p in paras {
            if p.0.isEmpty { continue }
            if isHead(p), let i = sizes.firstIndex(of: p.1) {
                while out.last.map({ $0 != nil }) ?? false { out.append(nil) }
                out.append("\(MarkupToText.mark)\(min(i + 1, 3))" + p.0); out.append(nil)
            } else { out.append(p.0); out.append(nil) }
        }
        let c = Converter.finish(out)
        if c.text.count < 2 { throw SendError.msg("That document has no text.") }
        return Prepared(title: name, converted: c)
    }

    // MARK: naming and delivery
    static func uniqueName(title: String, delivery: Delivery) -> String {
        let fm = FileManager.default
        let pushed = (try? String(contentsOf: delivery.stateFolder.appendingPathComponent("pushed"), encoding: .utf8)) ?? ""
        let base = String(Naming.fileName(title: title, authors: []).dropLast(4))   // without ".txt"
        func taken(_ n: String) -> Bool {
            fm.fileExists(atPath: delivery.dropFolder.appendingPathComponent(n).path) || pushed.contains(n + "  ")
        }
        var name = base + ".txt"; var i = 2
        while taken(name) { name = base + " \(i).txt"; i += 1 }
        return name
    }

    /// Converts and puts the result in the drop folder. Returns the title, the file name and where it stands.
    static func run(_ input: SendInput, delivery: Delivery = Delivery()) throws -> (title: String, file: URL, state: Delivery.Where, headings: Int, size: Int) {
        let p = try prepare(input)
        let name = uniqueName(title: p.title, delivery: delivery)
        let dest: URL
        do { dest = try delivery.drop(text: p.converted.text, toc: p.converted.toc.isEmpty ? nil : TocFile.contents(p.converted), name: name) }
        catch { throw SendError.msg("I could not save it to the VarioUltra folder.") }
        return (p.title, dest, delivery.status(of: dest), p.converted.toc.count, p.converted.text.utf8.count)
    }

    static func logPage(_ u: URL) -> String { (u.host ?? "?") + u.path }
    static func describe(_ i: SendInput) -> String {
        switch i { case .file(let f): return "file \(f.pathExtension.lowercased())"; case .page(let u): return "page \(logPage(u))"; case .text(let s): return "text, \(s.count) characters" }
    }
}
