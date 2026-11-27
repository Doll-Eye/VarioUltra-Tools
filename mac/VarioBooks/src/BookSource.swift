import Foundation
import WebKit

// ---------------------------------------------------------------------------------------------
// The one small interface between the app and Bookshare. Today it is backed by the website
// (WebsiteSource, below). When the Bookshare API key arrives, write an ApiSource that conforms to
// BookSource and change one line in main.swift; nothing else in the app knows where books come from.
// ---------------------------------------------------------------------------------------------

struct Book: Codable, Equatable {
    var id: String
    var title: String
    var authors: [String]
    var year: String
    var formats: [String]
    var url: String
    /// "Title, by Author, year" as read aloud.
    var spoken: String {
        var s = title
        if !authors.isEmpty { s += ", by " + authors.prefix(2).joined(separator: " and ") + (authors.count > 2 ? " and others" : "") }
        if !year.isEmpty { s += ", " + year }
        return s
    }
}

enum SourceError: Error {
    case needsSignIn          // Bookshare wants Oliver to sign in
    case unreachable          // network or site down
    case failed(String)       // anything else, in plain words
}

enum Ticket {
    case available(URL)       // a file link is ready now
    case preparing            // Bookshare is preparing it; look in the download history later
}

protocol BookSource {
    func search(_ query: String) async throws -> [Book]
    func details(_ book: Book) async throws -> String
    func requestDownload(_ book: Book) async throws -> Ticket
    /// Looks in the member's download history; nil means "not ready yet".
    func checkReady(_ book: Book) async throws -> URL?
    /// Downloads the file to a new temporary file and returns it (zip or plain).
    func fetchFile(_ url: URL) async throws -> URL
}

// MARK: - Website implementation

final class WebsiteSource: BookSource {
    static let base = URL(string: "https://www.bookshare.org")!
    static let userAgent = "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Safari/605.1.15 VarioBooks/0.1"
    let store: WKWebsiteDataStore
    let cookies = HTTPCookieStorage.sharedCookieStorage(forGroupContainerIdentifier: "com.oliverkennett.vario-books")
    lazy var session: URLSession = {
        let c = URLSessionConfiguration.default
        c.httpCookieStorage = cookies
        c.httpCookieAcceptPolicy = .always
        c.httpShouldSetCookies = true
        c.timeoutIntervalForRequest = 40
        c.httpAdditionalHeaders = ["User-Agent": WebsiteSource.userAgent, "Accept-Language": "en"]
        return URLSession(configuration: c)
    }()

    init(store: WKWebsiteDataStore) { self.store = store }

    // The sign-in lives in the web view (never in our code); we copy its cookies for each job.
    @MainActor func pullCookies() async {
        let all = await store.httpCookieStore.allCookies()
        for c in cookies.cookies ?? [] { cookies.deleteCookie(c) }
        for c in all where c.domain.hasSuffix("bookshare.org") { cookies.setCookie(c) }
        let names = all.filter { $0.domain.hasSuffix("bookshare.org") }.map { "\($0.name)@\($0.domain)\($0.isSecure ? "" : " insecure")\($0.expiresDate == nil ? " session" : "")" }
        Log.write("cookies: web view holds \(all.count) cookies in all, \(names.count) for bookshare.org (names only): \(names.sorted().joined(separator: ", ")); copied for requests: \((cookies.cookies ?? []).count)")
    }
    @MainActor func pushCookies() async {
        for c in cookies.cookies ?? [] { await store.httpCookieStore.setCookie(c) }
    }

    func get(_ url: URL, form: [(String, String)]? = nil, kind: String = "") async throws -> (Data, HTTPURLResponse) {
        await pullCookies()
        var req = URLRequest(url: url)
        if let form = form {
            req.httpMethod = "POST"
            req.setValue("application/x-www-form-urlencoded", forHTTPHeaderField: "Content-Type")
            req.httpBody = form.map { Self.enc($0.0) + "=" + Self.enc($0.1) }.joined(separator: "&").data(using: .utf8)
        }
        do {
            Log.write("request: \(req.httpMethod ?? "GET") \(Log.pathQuery(url))\(form != nil ? " (form fields: " + form!.map { $0.0 }.joined(separator: ",") + ")" : "")")
            let (d, r) = try await session.data(for: req)
            await pushCookies()
            guard let h = r as? HTTPURLResponse else { Log.write("response: not an HTTP response"); throw SourceError.unreachable }
            let isHTML = (h.mimeType ?? "").contains("html")
            let page = isHTML ? html(d) : ""
            Log.write("response: status \(h.statusCode), final \(Log.pathQuery(h.url)), type \(h.mimeType ?? "?"), \(d.count) bytes, title \"\(isHTML ? Log.title(of: page) : "-")\"")
            if isHTML, !kind.isEmpty { Log.save(kind: kind, d) }
            if h.statusCode >= 500 { throw SourceError.failed("Bookshare had a problem (error \(h.statusCode)). Try again in a moment.") }
            return (d, h)
        } catch let e as SourceError { Log.write("error: \(e)"); throw e }
        catch { Log.write("error: request failed: \(error)"); throw SourceError.unreachable }
    }
    static func enc(_ s: String) -> String {
        s.addingPercentEncoding(withAllowedCharacters: CharacterSet(charactersIn: "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-._~"))!
    }

    func html(_ d: Data) -> String { String(decoding: d, as: UTF8.self) }
    func looksSignedOut(_ h: String, _ r: HTTPURLResponse) -> Bool {
        let p = r.url?.path.lowercased() ?? ""
        var why: [String] = []
        if p.contains("login") { why.append("final path contains 'login'") }
        if p.contains("/sso") { why.append("final path contains '/sso'") }
        if h.contains("intended for users that are logged in") { why.append("page says 'intended for users that are logged in'") }
        if h.contains("Log in to access this title") { why.append("page says 'Log in to access this title'") }
        if why.isEmpty { Log.write("sign-in check: not flagged for \(Log.pathQuery(r.url))"); return false }
        Log.write("sign-in check: FLAGGED signed out for \(Log.pathQuery(r.url)): \(why.joined(separator: "; "))")
        Log.save(kind: "signin", Data(h.utf8))
        return true
    }
    func describe(_ b: Book) -> String { "id \(b.id), title \"\(b.title)\", authors \(b.authors), year \"\(b.year)\", formats \(b.formats), url \(b.url)" }

    // MARK: search
    func search(_ query: String) async throws -> [Book] {
        var c = URLComponents(url: Self.base.appendingPathComponent("search"), resolvingAgainstBaseURL: false)!
        c.queryItems = [URLQueryItem(name: "keyword", value: query), URLQueryItem(name: "sortOrder", value: "RELEVANCE")]
        Log.write("search: \"\(query)\"")
        let (d, r) = try await get(c.url!, kind: "search")
        let h = html(d)
        if looksSignedOut(h, r) { throw SourceError.needsSignIn }
        let found = BookshareParser.results(h)
        if let f = found.first { Log.write("search parser: \(found.count) books; first: \(describe(f))") }
        else {
            let rows = BookshareParser.rx("<tr[^>]*>(.*?)</tr>", h)
            let withLink = rows.filter { $0[1].contains("/browse/book/") }.count
            Log.write("search parser: NOTHING FOUND. <tr> rows: \(rows.count); rows with /browse/book/ link: \(withLink); /browse/book/ occurrences: \(h.components(separatedBy: "/browse/book/").count - 1); td.author cells: \(BookshareParser.rx("<td[^>]*class=\"[^\"]*author", h).count); <li> items: \(BookshareParser.rx("<li[ >]", h).count); <article> elements: \(BookshareParser.rx("<article", h).count); resultsBook blocks: \(h.components(separatedBy: "class=\"resultsBook ").count - 1). The parser needs a div.resultsBook block (or an old <tr> row) holding a visible-text link to /browse/book/ID; see last-search.html")
        }
        return found
    }

    // MARK: details
    func details(_ book: Book) async throws -> String {
        Log.write("details: \(describe(book))")
        let (d, r) = try await get(URL(string: book.url)!, kind: "book")
        let h = html(d)
        if r.url?.path.lowercased().contains("login") == true { Log.write("sign-in check: FLAGGED (details: final path contains 'login')"); Log.save(kind: "signin", d); throw SourceError.needsSignIn }
        if let t = BookshareParser.synopsis(h) { Log.write("synopsis parser: found \(t.count) characters"); return t }
        Log.write("synopsis parser: NOTHING FOUND. No 'Synopsis' heading followed by text, and no usable <meta name=description>; see last-book.html")
        return "Bookshare has no synopsis for this book."
    }

    // MARK: download request
    // Bookshare's book page has no <form>. Its "Download" button (a React component) calls
    //   GET /api/bookshare/titles/{id}/{formatId}   (formatId e.g. EPUB3, DAISY, DOCX, BRF; the browser's cookies are enough)
    // which answers 200/202 with JSON {"data":{"redirectUrl":"https://..."}} once the file is packaged, and with no
    // redirectUrl while it is still being prepared; the page repeats the request every 3 seconds until the link appears.
    // The member's history page is https://www.bookshare.org/bookHistory (drawn by script, so its HTML holds no rows).
    var chosenFormat: [String: String] = [:]

    func requestDownload(_ book: Book) async throws -> Ticket {
        Log.write("download requested: \(describe(book))")
        let (d, r) = try await get(URL(string: book.url)!, kind: "book")
        let h = html(d)
        if looksSignedOut(h, r) { throw SourceError.needsSignIn }
        let offered = BookshareParser.pageFormats(h, bookID: book.id)
        Log.write("download: formats on the book page: \(offered.map { "\($0.1)=\($0.0)" }.joined(separator: " | ")); has download link: \(BookshareParser.hasDownloadLink(h, bookID: book.id)); token on page: \(BookshareParser.authToken(h) != nil)")
        if offered.isEmpty {
            Log.write("download: the page lists no formats for this book; see last-book.html")
            throw SourceError.failed("Bookshare lists no download formats for this book on your account.")
        }
        guard let fmt = BookshareParser.pickFormat(offered) else {
            Log.write("download: none of the offered formats matches the preference list \(BookshareParser.preference)")
            throw SourceError.failed("Bookshare offers this book only in formats I cannot read for the display (\(offered.map { $0.1 }.joined(separator: ", "))).")
        }
        chosenFormat[book.id] = fmt
        Log.write("download: format chosen: \(fmt)")
        let token = BookshareParser.authToken(h)
        for attempt in 1...200 {   // about ten minutes at 3 seconds
            if let u = try await titleLink(book.id, fmt, token: token, attempt: attempt) { Log.write("download: file link ready after \(attempt) request(s): \(Log.pathQuery(u))"); return .available(u) }
            try await Task.sleep(nanoseconds: 3_000_000_000)
        }
        Log.write("download: still preparing after about ten minutes; the app will keep asking")
        return .preparing
    }

    /// One call to the download endpoint. nil means "still being prepared".
    func titleLink(_ id: String, _ fmt: String, token: String?, attempt: Int) async throws -> URL? {
        await pullCookies()
        let url = Self.base.appendingPathComponent("api/bookshare/titles/\(id)/\(fmt)")
        var tryToken: String? = nil
        for pass in 0..<2 {
            var req = URLRequest(url: url)
            req.cachePolicy = .reloadIgnoringLocalCacheData
            req.setValue("application/json", forHTTPHeaderField: "Accept")
            if let t = tryToken { req.setValue(t, forHTTPHeaderField: "authorization") }
            let d: Data, h: HTTPURLResponse
            do {
                let (dd, rr) = try await session.data(for: req)
                guard let hh = rr as? HTTPURLResponse else { throw SourceError.unreachable }
                d = dd; h = hh
            } catch let e as SourceError { throw e } catch { Log.write("error: download request failed: \(error)"); throw SourceError.unreachable }
            let obj = (try? JSONSerialization.jsonObject(with: d)) as? [String: Any]
            let data = obj?["data"] as? [String: Any]
            let link = (data?["redirectUrl"] as? String).flatMap { URL(string: $0) }
            if attempt <= 2 || attempt % 10 == 0 || link != nil || h.statusCode >= 300 {
                Log.write("download API (try \(attempt), pass \(pass)): status \(h.statusCode), \(d.count) bytes, top keys \((obj?.keys.sorted() ?? []).joined(separator: ",")), data keys \((data?.keys.sorted() ?? []).joined(separator: ",")), link \(link != nil ? "yes" : "no")\(h.statusCode >= 300 ? ", body starts: " + String(decoding: d.prefix(160), as: UTF8.self).replacingOccurrences(of: "\n", with: " ") : "")")
            }
            if h.statusCode == 401 || h.statusCode == 403 {
                if pass == 0, let t = token { tryToken = t; Log.write("download API: refused with cookies alone; retrying with the page's account token (value not logged)"); continue }
                throw SourceError.needsSignIn
            }
            if h.statusCode == 404 { throw SourceError.failed("Bookshare says it has no \(fmt) file for this book.") }
            if ![200, 202].contains(h.statusCode) { throw SourceError.failed("Bookshare would not prepare the download (error \(h.statusCode)).") }
            return link
        }
        return nil
    }

    func checkReady(_ book: Book) async throws -> URL? {
        // The website's own way of finding out: ask the same download endpoint again.
        Log.write("ready check for book \(book.id)")
        var fmt = chosenFormat[book.id]
        var token: String? = nil
        if fmt == nil {
            let (d, r) = try await get(URL(string: book.url)!, kind: "book")
            let h = html(d)
            if looksSignedOut(h, r) { throw SourceError.needsSignIn }
            fmt = BookshareParser.pickFormat(BookshareParser.pageFormats(h, bookID: book.id)); token = BookshareParser.authToken(h)
        }
        guard let f = fmt else { Log.write("ready check: no usable format"); return nil }
        return try await titleLink(book.id, f, token: token, attempt: 1)
    }


    func fetchFile(_ url: URL) async throws -> URL {
        await pullCookies()
        do {
            Log.write("request: GET (file) \(Log.pathQuery(url))")
            let (tmp, r) = try await session.download(from: url)
            let size = ((try? FileManager.default.attributesOfItem(atPath: tmp.path))?[.size] as? Int) ?? -1
            Log.write("response: status \((r as? HTTPURLResponse)?.statusCode ?? -1), final \(Log.pathQuery(r.url)), type \(r.mimeType ?? "?"), \(size) bytes")
            guard (r as? HTTPURLResponse)?.statusCode == 200 else { throw SourceError.failed("Bookshare would not give the file.") }
            let keep = FileManager.default.temporaryDirectory.appendingPathComponent("vb-" + UUID().uuidString)
            try FileManager.default.moveItem(at: tmp, to: keep)
            if (try? Data(contentsOf: keep, options: .mappedIfSafe).prefix(15)).map({ String(decoding: $0, as: UTF8.self).lowercased().contains("<!doctype") || String(decoding: $0, as: UTF8.self).lowercased().contains("<html") }) == true {
                try? FileManager.default.removeItem(at: keep); Log.write("file fetch: got an HTML page instead of a file; treating as signed out"); throw SourceError.needsSignIn
            }
            return keep
        } catch let e as SourceError { Log.write("error: \(e)"); throw e } catch { Log.write("error: file download failed: \(error)"); throw SourceError.unreachable }
    }
}

// MARK: - Reading Bookshare's pages

enum BookshareParser {
    static func decode(_ s: String) -> String { TextTools.entities(s).replacingOccurrences(of: "\\s+", with: " ", options: .regularExpression).trimmingCharacters(in: .whitespacesAndNewlines) }
    static func strip(_ s: String) -> String {
        decode(s.replacingOccurrences(of: "<[^>]+>", with: " ", options: .regularExpression))
    }
    static func rx(_ p: String, _ s: String, opts: NSRegularExpression.Options = [.dotMatchesLineSeparators, .caseInsensitive]) -> [[String]] {
        guard let re = try? NSRegularExpression(pattern: p, options: opts) else { return [] }
        let ns = s as NSString
        return re.matches(in: s, range: NSRange(location: 0, length: ns.length)).map { m in
            (0..<m.numberOfRanges).map { m.range(at: $0).location == NSNotFound ? "" : ns.substring(with: m.range(at: $0)) }
        }
    }

    /// Signed-in results page: repeating <div class="resultsBook"> blocks with <h2 class="bookTitle"><a href=".../browse/book/ID">,
    /// <span class="bookAuthor"><a>Name</a></span>, a "Copyright:" metadata field and a download-format <select>.
    static func blockResults(_ h: String) -> [Book] {
        var out: [Book] = []; var seen = Set<String>()
        let parts = h.components(separatedBy: "class=\"resultsBook ").dropFirst()
        for part in parts {
            let r = part
            var id = "", title = "", href = ""
            for a in rx("<a\\s([^>]*)>(.*?)</a>", r) {
                guard let m = rx("/browse/book/(\\d+)", a[1]).first, !a[1].contains("aria-hidden") else { continue }
                let t = strip(a[2]); if t.isEmpty { continue }
                id = m[1]; title = t
                href = rx("href=\"([^\"]+)\"", a[1]).first.map { decode($0[1]) } ?? ""
                break
            }
            if id.isEmpty || seen.contains(id) { continue }
            seen.insert(id)
            var authors: [String] = []
            for sp in rx("<span[^>]*class=\"[^\"]*bookAuthor[^\"]*\"[^>]*>(.*?)</span>", r) {
                let t = strip(sp[1]); if !t.isEmpty { authors.append(t) }
            }
            var year = ""
            if let m = rx("Copyright:?\\s*</strong>\\s*([^<]*)<", r).first { year = decode(m[1]) }
            var formats: [String] = []
            if let sel = rx("<select([^>]*)>(.*?)</select>", r).first {
                formats = rx("<option([^>]*)>(.*?)</option>", sel[2]).filter { !$0[1].contains("setPreferences") }.map { strip($0[2]) }.filter { !$0.isEmpty }
            }
            let url = URL(string: href, relativeTo: WebsiteSource.base)?.absoluteURL.absoluteString ?? "\(WebsiteSource.base)browse/book/\(id)"
            out.append(Book(id: id, title: title, authors: authors, year: year, formats: formats, url: url.components(separatedBy: "?").first ?? url))
        }
        return out
    }

    static func results(_ h: String) -> [Book] {
        let b = blockResults(h)
        return b.isEmpty ? tableResults(h) : b
    }

    /// Older form: <tr> with a link to /browse/book/ID, an author cell and a copyright cell.
    static func tableResults(_ h: String) -> [Book] {
        var out: [Book] = []; var seen = Set<String>()
        for row in rx("<tr[^>]*>(.*?)</tr>", h) {
            let r = row[1]
            // the title link is the one with visible text (the cover link is aria-hidden)
            var id = "", title = "", href = ""
            for a in rx("<a\\s([^>]*)>(.*?)</a>", r) {
                guard let m = rx("/browse/book/(\\d+)", a[1]).first, !a[1].contains("aria-hidden") else { continue }
                let t = strip(a[2]); if t.isEmpty { continue }
                id = m[1]; title = t
                href = rx("href=\"([^\"]+)\"", a[1]).first.map { decode($0[1]) } ?? ""
                break
            }
            if id.isEmpty || seen.contains(id) { continue }
            seen.insert(id)
            var authors: [String] = []
            if let cell = rx("<td[^>]*class=\"[^\"]*author[^\"]*\"[^>]*>(.*?)</td>", r).first {
                authors = rx("<a[^>]*>(.*?)</a>", cell[1]).map { strip($0[1]) }.filter { !$0.isEmpty }
                if authors.isEmpty { let t = strip(cell[1]); if !t.isEmpty { authors = [t] } }
            }
            let year = rx("<td[^>]*class=\"[^\"]*copyright[^\"]*\"[^>]*>(.*?)</td>", r).first.map { strip($0[1]) } ?? ""
            var formats: [String] = []
            if let cell = rx("<td[^>]*class=\"[^\"]*downloadLinks[^\"]*\"[^>]*>(.*?)</td>", r).first {
                formats = rx("<(?:a|option|span)[^>]*>([^<]{2,30})</", cell[1]).map { decode($0[1]) }.filter { !$0.isEmpty }
            }
            let url = URL(string: href, relativeTo: WebsiteSource.base)?.absoluteURL.absoluteString ?? "\(WebsiteSource.base)browse/book/\(id)"
            // keep the link tidy: drop the returnPath
            let clean = url.components(separatedBy: "?").first ?? url
            out.append(Book(id: id, title: title, authors: authors, year: year, formats: formats, url: clean))
        }
        return out
    }

    static func synopsis(_ h: String) -> String? {
        // "Synopsis" heading followed by its text
        if let m = rx("Synopsis\\s*</[^>]+>(.*?)(?:<h2|<h3|Details\\s*</)", h).first {
            let t = strip(m[1]); if t.count > 20 { return t }
        }
        if let m = rx("<meta[^>]*name=\"description\"[^>]*content=\"([^\"]*)\"", h).first { let t = decode(m[1]); if !t.isEmpty { return t } }
        return nil
    }

    struct Form { var action: URL; var fields: [(String, String)]; var formatName: String = "" }
    /// The member's download form: a <form> with a Download button and a format <select>.
    /// The format is chosen here by the app (EPUB first, then DAISY text, Word, braille-ready).
    static func downloadForm(_ h: String, pageURL: URL) -> Form? {
        for f in rx("<form([^>]*)>(.*?)</form>", h) {
            let body = f[2]
            let hasDownload = rx("<(?:button|input)[^>]*(?:value=\"|>)\\s*Download\\b", body).count > 0 || body.range(of: "Download", options: .caseInsensitive) != nil
            guard hasDownload, let sel = rx("<select([^>]*)>(.*?)</select>", body).first else {
                if hasDownload { Log.write("download form: a form mentions Download but has no <select> (action \(rx("action=\"([^\"]*)\"", f[1]).first?[1] ?? "none"))") }
                continue
            }
            guard let name = rx("name=\"([^\"]+)\"", sel[1]).first?[1] else { continue }
            let options = rx("<option([^>]*)>(.*?)</option>", sel[2]).map { o -> (String, String) in
                (rx("value=\"([^\"]*)\"", o[1]).first?[1] ?? strip(o[2]), strip(o[2]))
            }
            Log.write("download form: select \"\(rx("name=\"([^\"]+)\"", sel[1]).first?[1] ?? "?")\" offers formats: \(options.map { "\($0.1)=\($0.0)" }.joined(separator: " | "))")
            guard let chosen = pickFormat(options) else { Log.write("download form: no offered format matches the preference list \(preference)"); continue }
            Log.write("download form: format chosen: \(chosen)")
            var fields: [(String, String)] = []
            for i in rx("<input([^>]*)>", body) {
                let a = i[1]; let type = rx("type=\"([^\"]*)\"", a).first?[1].lowercased() ?? "text"
                guard let n = rx("name=\"([^\"]+)\"", a).first?[1], ["hidden", "text"].contains(type) else { continue }
                fields.append((n, decode(rx("value=\"([^\"]*)\"", a).first?[1] ?? "")))
            }
            fields.append((name, chosen))
            if let b = rx("<(?:input|button)([^>]*)>", body).first(where: { $0[1].lowercased().contains("download") || ($0[1].contains("submit")) }),
               let bn = rx("name=\"([^\"]+)\"", b[1]).first?[1] {
                fields.append((bn, decode(rx("value=\"([^\"]*)\"", b[1]).first?[1] ?? "Download")))
            }
            let act = rx("action=\"([^\"]*)\"", f[1]).first.map { decode($0[1]) } ?? ""
            guard let url = URL(string: act, relativeTo: pageURL)?.absoluteURL else { continue }
            return Form(action: url, fields: fields, formatName: name)
        }
        return nil
    }
    /// What reads best on the display: EPUB 3 (clean headings), else DAISY text, Word, then braille-ready.
    static let preference = ["epub", "daisy text", "daisy", "text", "word", "docx", "brf", "braille"]
    static func pickFormat(_ options: [(String, String)]) -> String? {
        for want in preference {
            if let o = options.first(where: { $0.1.lowercased().contains(want) && !$0.1.lowercased().contains("audio") && !$0.1.lowercased().contains("image") }) { return o.0 }
        }
        for want in ["epub", "daisy"] { if let o = options.first(where: { $0.1.lowercased().contains(want) && !$0.1.lowercased().contains("audio") }) { return o.0 } }
        return nil
    }

    /// The formats the book page itself lists for this title, as (formatId, name).
    static func pageFormats(_ h: String, bookID: String) -> [(String, String)] {
        var best: [(String, String)] = []
        for m in rx("\"formats\":\\[((?:\\{[^{}]*\\},?)+)\\]", h) {
            let items = rx("\"formatId\":\"([^\"]+)\",\"name\":\"([^\"]+)\"", m[1]).map { ($0[1], $0[2]) }
            if !items.isEmpty { best = items; break }   // the first list on the page belongs to the book itself
        }
        return best
    }
    static func hasDownloadLink(_ h: String, bookID: String) -> Bool { h.contains("api.bookshare.org/v2/titles/\(bookID)/{format}") }
    static func authToken(_ h: String) -> String? { rx("\"authToken\":\"([^\"]+)\"", h).first?[1] }
    static func historyLink(_ h: String, base: URL) -> URL? {
        for a in rx("<a\\s([^>]*)>(.*?)</a>", h) where strip(a[2]).lowercased().contains("my history") || strip(a[2]).lowercased() == "history" {
            if let hr = rx("href=\"([^\"]+)\"", a[1]).first { return URL(string: decode(hr[1]), relativeTo: base)?.absoluteURL }
        }
        return URL(string: "/bookHistory", relativeTo: base)?.absoluteURL   // the site's own history page
    }
    /// In the history table: the row for this book whose status link reads "Available".
    static func availableLink(_ h: String, book: Book, base: URL) -> URL? {
        for row in rx("<tr[^>]*>(.*?)</tr>", h) {
            let r = row[1]
            guard r.contains("/browse/book/\(book.id)") || strip(r).lowercased().contains(book.title.lowercased().prefix(40)) else { continue }
            for a in rx("<a\\s([^>]*)>(.*?)</a>", r) where strip(a[2]).lowercased().hasPrefix("available") {
                if let hr = rx("href=\"([^\"]+)\"", a[1]).first { return URL(string: decode(hr[1]), relativeTo: base)?.absoluteURL }
            }
        }
        return nil
    }
    /// After a download request, the response page may already offer the file.
    static func fileLink(_ h: String, base: URL) -> URL? {
        for a in rx("<a\\s([^>]*)>(.*?)</a>", h) where strip(a[2]).lowercased().hasPrefix("available") {
            if let hr = rx("href=\"([^\"]+)\"", a[1]).first { return URL(string: decode(hr[1]), relativeTo: base)?.absoluteURL }
        }
        return nil
    }
}
