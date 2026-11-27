import Cocoa
import WebKit

// ---- command-line test helpers (never used in normal running) ----
let argv = CommandLine.arguments
if argv.count > 1, argv[1].hasPrefix("--") {
    func out(_ s: String) { FileHandle.standardOutput.write((s + "\n").data(using: .utf8)!) }
    switch argv[1] {
    case "--parse":
        let h = try! String(contentsOfFile: argv[2], encoding: .utf8)
        for b in BookshareParser.results(h) { out("\(b.spoken) | \(b.id) | \(b.formats) | \(b.url)") }
    case "--formats":
        let h = try! String(contentsOfFile: argv[2], encoding: .utf8); let f = BookshareParser.pageFormats(h, bookID: argv[3])
        out("formats \(f) chosen \(BookshareParser.pickFormat(f) ?? "none") downloadLink \(BookshareParser.hasDownloadLink(h, bookID: argv[3])) token \(BookshareParser.authToken(h) != nil) history \(BookshareParser.historyLink(h, base: WebsiteSource.base)?.absoluteString ?? "none")")
    case "--convert":
        let work = FileManager.default.temporaryDirectory.appendingPathComponent("vb-test-" + UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: work) }
        try? FileManager.default.createDirectory(at: work, withIntermediateDirectories: true)
        do {
            let c = try Converter.bookText(from: URL(fileURLWithPath: argv[2]), work: work, password: argv.count > 3 ? argv[3] : nil)
            if argv.count > 3 && argv[3] == "--toc" { out(TocFile.contents(c)) } else { out(c.text) }
        }
        catch { out("ERROR \(error)") }
    case "--name": out(Naming.fileName(title: argv[2], authors: Array(argv.dropFirst(3))))
    case "--deliver":
        let d = Delivery(); let t = try! String(contentsOfFile: argv[2], encoding: .utf8)
        let f = try! d.drop(text: t, name: Naming.fileName(title: argv[3], authors: [argv[4]]))
        out("\(f.path) \(d.status(of: f))")
    case "--send":
        // --send <file | https://page | text:some words>  (uses VARIO_BOOKS_DROP; prints title, name, sizes)
        let a = argv[2]
        let input: SendInput = a.hasPrefix("http") ? .page(URL(string: a)!) : a.hasPrefix("text:") ? .text(String(a.dropFirst(5))) : .file(URL(fileURLWithPath: a))
        do { let r = try Sender.run(input, delivery: Delivery()); out("title: \(r.title)\nfile: \(r.file.lastPathComponent)\nbytes: \(r.size) headings: \(r.headings) state: \(r.state)") }
        catch { out("ERROR \(error)") }
    case "--status": out("\(Delivery().status(of: URL(fileURLWithPath: argv[2])))")
    default: out("unknown")
    }
    exit(0)
}

@MainActor
final class Controller: NSObject, WKScriptMessageHandler, WKNavigationDelegate, NSApplicationDelegate, NSWindowDelegate {
    var window: NSWindow!
    var web: WKWebView!
    // The one place that chooses where books come from. Swap for an API-backed source later.
    var source: BookSource!
    var delivery = Delivery()
    var books: [Book] = []
    var retry: (() -> Void)?
    var sawLogin = false
    var signingIn = false
    var lastSignInRetry: Date?
    var jobs: [String: Task<Void, Never>] = [:]
    var awaiting: (book: Book, file: URL)?
    var scratch: [URL] = []

    func applicationDidFinishLaunching(_ n: Notification) {
        Log.start()
        let cfg = WKWebViewConfiguration()
        let bridge = """
        (function(){ if (location.hostname !== 'vario-books.invalid') return;
          function send(k, m){ try { window.webkit.messageHandlers.vb.postMessage({type:'js', kind:k, message:String(m).slice(0,800)}); } catch(e){} }
          window.onerror = function(msg, src, line, col){ send('error', msg + ' (line ' + line + ', col ' + col + ')'); };
          window.addEventListener('unhandledrejection', function(e){ send('unhandledrejection', e.reason); });
          ['error','warn'].forEach(function(k){ var o = console[k]; console[k] = function(){ send('console.' + k, Array.prototype.join.call(arguments, ' ')); if (o) o.apply(console, arguments); }; });
        })();
        """
        cfg.userContentController.addUserScript(WKUserScript(source: bridge, injectionTime: .atDocumentStart, forMainFrameOnly: false))
        cfg.websiteDataStore = .default()          // persistent: the sign-in survives restarts
        cfg.userContentController.add(self, name: "vb")
        web = WKWebView(frame: .zero, configuration: cfg)
        web.navigationDelegate = self
        web.setAccessibilityLabel("Vario Books")
        source = WebsiteSource(store: cfg.websiteDataStore)
        window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 900, height: 700), styleMask: [.titled, .closable, .miniaturizable, .resizable], backing: .buffered, defer: false)
        window.title = "Vario Books"; window.contentView = web; window.delegate = self
        window.center(); window.setFrameAutosaveName("VarioBooksMain")
        buildMenu()
        showPage()
        if ProcessInfo.processInfo.environment["VARIOBOOKS_PAGETEST"] != nil { pageTest(); return }
        NSApp.servicesProvider = SendService.shared
        NSUpdateDynamicServices()
        // Started by a service call, the app stays out of sight; started by the user (it is then the active app) it opens its window.
        var waited = 0
        func decide() {
            if SendService.shared.serviceSeen { return }
            if NSApp.isActive || waited >= 16 { Log.write("window: opened (\(NSApp.isActive ? "started by the user" : "no service call came"))"); showWindow() } else { waited += 1; DispatchQueue.main.asyncAfter(deadline: .now() + 0.5) { decide() } }
        }
        decide()
    }
    func showWindow() {
        SendService.shared.windowShown = true
        NSApp.setActivationPolicy(.regular)
        window.makeKeyAndOrderFront(nil); NSApp.activate(ignoringOtherApps: true)
    }
    func applicationShouldHandleReopen(_ s: NSApplication, hasVisibleWindows f: Bool) -> Bool { if !f { showWindow() }; return true }
    func applicationShouldTerminateAfterLastWindowClosed(_ s: NSApplication) -> Bool { true }
    func applicationWillTerminate(_ n: Notification) { Log.write("app quit"); for u in scratch { try? FileManager.default.removeItem(at: u) } }

    func buildMenu() {
        let main = NSMenu(); NSApp.mainMenu = main
        func add(_ title: String, _ items: [(String, Selector?, String)], target: AnyObject? = nil) {
            let m = NSMenu(title: title); let it = NSMenuItem(); it.submenu = m; main.addItem(it)
            for (t, s, k) in items { if t == "-" { m.addItem(.separator()) } else { let mi = m.addItem(withTitle: t, action: s, keyEquivalent: k); mi.target = target } }
        }
        add("Vario Books", [("Hide Vario Books", #selector(NSApplication.hide(_:)), "h"), ("Quit Vario Books", #selector(NSApplication.terminate(_:)), "q")])
        add("Edit", [("Cut", #selector(NSText.cut(_:)), "x"), ("Copy", #selector(NSText.copy(_:)), "c"), ("Paste", #selector(NSText.paste(_:)), "v"), ("Select All", #selector(NSText.selectAll(_:)), "a")])
        add("Send", [("Send Safari's Page to VarioUltra", #selector(SendService.menuSafariPage), "")], target: SendService.shared)
        add("Book", [("Search", #selector(menuSearch), "f"), ("Read Synopsis", #selector(menuDetails), "i")], target: self)
    }
    @objc func menuSearch() { retry = nil; signingIn = false; if web.url?.host?.hasSuffix("bookshare.org") == true { showPage() } else { js("vb.focusSearch()") } }
    @objc func menuDetails() { js("document.dispatchEvent(new KeyboardEvent('keydown',{key:'i',metaKey:true}))") }

    // Keyboard-only self-check of the page (used by tests; never in normal running).
    func pageTest() {
        let script = """
        (function(){ var log=[]; function key(el,k,o){ el.dispatchEvent(new KeyboardEvent('keydown',Object.assign({key:k,bubbles:true},o||{}))); }
          function act(){ var a=document.activeElement; return a.id||a.getAttribute('aria-label')||a.tagName; }
          log.push('headings: '+Array.prototype.map.call(document.querySelectorAll('h1,h2'),function(h){return h.tagName+' '+h.textContent}).join(' | '));
          log.push('search label: '+document.querySelector('label[for=q]').textContent);
          log.push('focus at start: '+act());
          vb.setResults([{spoken:'Herland, by Charlotte Perkins Gilman, 1915'},{spoken:'Moving the Mountain, by Charlotte Perkins Gilman, 1911'},{spoken:'Third, by A and B and others, 2020'}],'3 results for test. Press Down arrow to move into them.');
          var q=document.getElementById('q'); key(q,'ArrowDown'); log.push('after Down from search: '+act());
          key(document.activeElement,'ArrowDown'); log.push('after Down: '+act());
          key(document.activeElement,'ArrowDown'); key(document.activeElement,'ArrowDown'); log.push('Down past end stays on: '+act());
          key(document.activeElement,'ArrowUp'); log.push('Up: '+act());
          key(document.activeElement,'Escape'); log.push('after Escape: '+act());
          key(q,'ArrowDown'); log.push('Down again returns to last item: '+act());
          log.push('tabbable list items: '+document.querySelectorAll('li[tabindex="0"]').length+' of '+document.querySelectorAll('li').length+'; roles: '+document.getElementById('results').getAttribute('role')+'/'+document.querySelector('li').getAttribute('role'));
          log.push('buttons in page: '+document.querySelectorAll('button,[role=button],input[type=button],input[type=submit]').length);
          log.push('live region: '+document.getElementById('status').getAttribute('aria-live')+' / '+document.getElementById('status').getAttribute('role'));
          return log.join('\\n'); })()
        """
        DispatchQueue.main.asyncAfter(deadline: .now() + 1.5) { [self] in
            web.evaluateJavaScript(script) { r, e in print(r ?? "nil", e.map { "\($0)" } ?? ""); fflush(stdout); exit(0) }
        }
    }

    func showPage() { web.loadHTMLString(pageHTML, baseURL: URL(string: "https://vario-books.invalid/")) ; window.title = "Vario Books" }
    func js(_ s: String) { web.evaluateJavaScript(s, completionHandler: nil) }
    func lit(_ s: String) -> String {
        let d = try! JSONSerialization.data(withJSONObject: [s]); let j = String(decoding: d, as: UTF8.self); return String(j.dropFirst().dropLast())
    }
    func say(_ t: String) { js("vb.say(\(lit(t)))") }

    // MARK: messages from the page
    func userContentController(_ c: WKUserContentController, didReceive m: WKScriptMessage) {
        guard let d = m.body as? [String: Any], let type = d["type"] as? String else { Log.write("page message: unreadable"); return }
        switch type {
        case "js": Log.write("page JS \(d["kind"] as? String ?? "?"): \(d["message"] as? String ?? "")")
        case "search": Log.write("page: search typed: \"\(d["q"] as? String ?? "")\"")
        case "send": Log.write("page: book chosen, index \(d["index"] as? Int ?? -1) of \(books.count)\((d["index"] as? Int).flatMap { books.indices.contains($0) ? ": " + books[$0].title : nil } ?? "")")
        case "details": Log.write("page: synopsis asked, index \(d["index"] as? Int ?? -1)")
        case "password": Log.write("page: zip password supplied (not logged)")
        case "cancelPassword": Log.write("page: password cancelled")
        default: Log.write("page: unknown message \(type)")
        }
        switch type {
        case "search": search(d["q"] as? String ?? "")
        case "send": if let i = d["index"] as? Int, books.indices.contains(i) { send(books[i]) }
        case "details": if let i = d["index"] as? Int, books.indices.contains(i) { details(books[i]) }
        case "password": if let a = awaiting { openAndDeliver(a.book, file: a.file, password: d["value"] as? String) }
        case "cancelPassword": if let a = awaiting { try? FileManager.default.removeItem(at: a.file); awaiting = nil; say("Cancelled. \(a.book.title) was not sent.") }
        default: break
        }
    }

    func plain(_ e: Error) -> String {
        Log.write("error shown to Oliver: \(e)")
        switch e {
        case SourceError.unreachable: return "Cannot reach Bookshare. Check the internet connection and try again."
        case SourceError.failed(let s): return s
        case ConvertError.failed(let s): return s
        default: return "Something went wrong: \(e.localizedDescription)"
        }
    }
    func needSignIn(_ again: @escaping () -> Void) {
        let now = Date()
        // If we were just sent to sign in and came straight back flagged again, do not loop for ever.
        if let t = lastSignInRetry, now.timeIntervalSince(t) < 90 {
            lastSignInRetry = nil; signingIn = false; retry = nil
            Log.write("sign-in: still flagged signed out right after a sign-in round; giving up the automatic retry. See last-signin.html")
            say("Bookshare still says you are not signed in, although the sign-in page let you through. Please try again, and if it repeats, tell Claude: the log has the details.")
            return
        }
        Log.write("sign-in: needed; opening Bookshare's login page")
        retry = again; sawLogin = false; signingIn = true
        window.title = "Vario Books: sign in to Bookshare"
        web.load(URLRequest(url: URL(string: "https://www.bookshare.org/login")!))
    }

    func search(_ q: String) {
        Task { @MainActor in
            do {
                let r = try await source.search(q); books = r
                Log.write("search done: \(r.count) results shown")
                let arr = r.map { ["spoken": $0.spoken] }
                let enc = String(decoding: try JSONSerialization.data(withJSONObject: arr), as: UTF8.self)
                let msg = r.isEmpty ? "No books found for \(q)." : "\(r.count) result\(r.count == 1 ? "" : "s") for \(q). Press Down arrow to move into them."
                js("vb.setResults(\(enc),\(lit(msg)))")
            } catch SourceError.needsSignIn { needSignIn { [weak self] in self?.showPage(); DispatchQueue.main.asyncAfter(deadline: .now() + 1) { self?.search(q) } } }
            catch { Log.write("search failed: \(error)"); say(plain(error)) }
        }
    }

    func details(_ b: Book) {
        Task { @MainActor in
            do { let t = try await source.details(b); Log.write("details done for \(b.id)"); js("vb.showSynopsis(\(lit(b.title)),\(lit(t)))") }
            catch SourceError.needsSignIn { needSignIn { [weak self] in self?.showPage(); DispatchQueue.main.asyncAfter(deadline: .now() + 1) { self?.details(b) } } }
            catch { Log.write("details failed: \(error)"); say(plain(error)) }
        }
    }

    // MARK: sending a book
    func send(_ b: Book) {
        if jobs[b.id] != nil { say("\(b.title) is already being sent."); return }
        say("Asking Bookshare for \(b.title).")
        jobs[b.id] = Task { @MainActor in
            defer { jobs[b.id] = nil }
            do {
                Log.write("send: start for book \(b.id) \"\(b.title)\"")
                var ticket = try await source.requestDownload(b)
                if case .preparing = ticket {
                    say("Bookshare is preparing \(b.title). I will keep checking and send it as soon as it is ready.")
                    var waited = 0
                    while case .preparing = ticket, waited < 45 * 60 {
                        try await Task.sleep(nanoseconds: 20_000_000_000); waited += 20
                        let u = try await source.checkReady(b)
                        Log.write("send: polled history after \(waited)s: \(u == nil ? "not ready" : "ready")")
                        if let u = u { ticket = .available(u) }
                    }
                }
                guard case .available(let url) = ticket else { say("Bookshare is still preparing \(b.title). Press Enter on it again later."); return }
                Log.write("send: downloading file")
                say("Downloading \(b.title).")
                let file = try await source.fetchFile(url); scratch.append(file)
                openAndDeliver(b, file: file, password: nil)
            } catch SourceError.needsSignIn { needSignIn { [weak self] in self?.showPage(); DispatchQueue.main.asyncAfter(deadline: .now() + 1) { self?.send(b) } } }
            catch is CancellationError { Log.write("send: cancelled") }
            catch { Log.write("send failed: \(error)"); say(plain(error)) }
        }
    }

    func openAndDeliver(_ b: Book, file: URL, password: String?) {
        awaiting = nil
        say("Converting \(b.title) for the display.")
        let delivery = self.delivery
        Task { @MainActor in
            let work = FileManager.default.temporaryDirectory.appendingPathComponent("vb-work-" + UUID().uuidString)
            try? FileManager.default.createDirectory(at: work, withIntermediateDirectories: true)
            let result: Result<Converted, Error> = await Task.detached { Result { try Converter.bookText(from: file, work: work, password: password) } }.value
            try? FileManager.default.removeItem(at: work)
            switch result {
            case .success(let t): Log.write("convert: ok, \(t.text.count) characters of text, \(t.toc.count) headings")
            case .failure(let e): Log.write("convert: failed: \(e)")
            }
            switch result {
            case .failure(ConvertError.needsPassword): awaiting = (b, file); js("vb.askPassword('Bookshare locked this book\\'s file with a password. Type it, then press Enter.')")
            case .failure(ConvertError.wrongPassword): awaiting = (b, file); js("vb.askPassword('That password did not open the file. Type it again, then press Enter.')")
            case .failure(let e): try? FileManager.default.removeItem(at: file); say(plain(e))
            case .success(let book):
                try? FileManager.default.removeItem(at: file)
                do {
                    let dest = try delivery.drop(text: book.text, toc: book.toc.isEmpty ? nil : TocFile.contents(book), name: Naming.fileName(title: b.title, authors: b.authors))
                    Log.write("deliver: saved \(dest.lastPathComponent), state \(delivery.status(of: dest))")
                    await announce(b, dest)
                } catch { Log.write("deliver failed: \(error)"); say("Could not save \(b.title) to the VarioUltra folder.") }
            }
        }
    }

    func announce(_ b: Book, _ f: URL) async {
        var state = delivery.status(of: f)
        func msg(_ s: Delivery.Where) -> String {
            switch s {
            case .onDisplay: return "\(b.title) is on the VarioUltra."
            case .displayPluggedIn: return "\(b.title) is going onto the VarioUltra now."
            case .queued: return "\(b.title) is queued for the VarioUltra. It will go on when the display is plugged in."
            }
        }
        say(msg(state))
        // while the display is plugged in, wait (up to 3 minutes) for vario-sync to confirm
        var n = 0
        while state == .displayPluggedIn, n < 36 { try? await Task.sleep(nanoseconds: 5_000_000_000); n += 1
            let s = delivery.status(of: f); if s == .onDisplay { say(msg(s)); return }; state = s }
    }

    // MARK: sign-in page handling
    func webView(_ w: WKWebView, didFinish n: WKNavigation!) {
        Log.write("navigation finished: \(w.url?.host ?? "?")\(w.url?.path ?? "") title \"\(w.title ?? "")\" (signingIn \(signingIn), sawLogin \(sawLogin))")
        guard signingIn, let u = w.url else { return }
        if u.host?.hasSuffix("bookshare.org") != true {
            if u.host == "vario-books.invalid" || u.scheme == "about" { return }
            // Sign-in may go through another site (single sign-on); coming back from it counts as having signed in.
            sawLogin = true
            Log.write("sign-in: on another site (\(u.host ?? "?")); will carry on when back on bookshare.org")
            return
        }
        let p = u.path.lowercased()
        let loginish = ["login", "sso", "auth", "password", "reset", "register", "sign-up", "forgot"].contains { p.contains($0) }
        if loginish {
            sawLogin = true
            Log.write("sign-in: login page showing (\(u.path))")
            js("(function(){var m=document.createElement('p');m.setAttribute('role','alert');m.textContent='Sign in to Bookshare. Vario Books will carry on by itself once you have signed in.';m.style.cssText='position:absolute;left:-9999px';document.body.insertBefore(m,document.body.firstChild);})()")
        } else if sawLogin {
            Log.write("sign-in: left the login pages for \(u.path); returning to our page and repeating the request")
            signingIn = false; sawLogin = false; window.title = "Vario Books"; lastSignInRetry = Date()
            let r = retry; retry = nil; r?()
        } else {
            // Bookshare's login page sent us straight on without showing a login form: its web view session is already signed in.
            Log.write("sign-in: /login went straight to \(u.path) with no login page; treating the web view as already signed in and repeating the request")
            signingIn = false; window.title = "Vario Books"; lastSignInRetry = Date()
            let r = retry; retry = nil; r?()
        }
    }
    func webView(_ w: WKWebView, didStartProvisionalNavigation n: WKNavigation!) { Log.write("navigation started: \(w.url?.host ?? "?")\(w.url?.path ?? "")") }
    func webView(_ w: WKWebView, didFail n: WKNavigation!, withError e: Error) { Log.write("navigation FAILED: \(w.url?.host ?? "?")\(w.url?.path ?? ""): \(e)") }
    func webView(_ w: WKWebView, didFailProvisionalNavigation n: WKNavigation!, withError e: Error) { Log.write("navigation FAILED (provisional): \(w.url?.host ?? "?")\(w.url?.path ?? ""): \(e)") }
    func webViewWebContentProcessDidTerminate(_ w: WKWebView) { Log.write("web content process terminated; reloading our page"); if !signingIn { showPage() } }
    func webView(_ w: WKWebView, decidePolicyFor r: WKNavigationResponse, decisionHandler: @escaping (WKNavigationResponsePolicy) -> Void) {
        if let h = r.response as? HTTPURLResponse, h.statusCode >= 400 { Log.write("navigation response: status \(h.statusCode) for \(Log.pathQuery(h.url))") }
        decisionHandler(.allow)
    }
    func webView(_ w: WKWebView, decidePolicyFor a: WKNavigationAction, decisionHandler: @escaping (WKNavigationActionPolicy) -> Void) {
        // our own page may not wander off to arbitrary sites by a stray link
        if let u = a.request.url, a.navigationType == .linkActivated, !signingIn, u.host?.hasSuffix("bookshare.org") != true { Log.write("navigation blocked: link to \(u.host ?? "?")"); decisionHandler(.cancel); return }
        decisionHandler(.allow)
    }
}

let app = NSApplication.shared
let controller = MainActor.assumeIsolated { Controller() }
MainActor.assumeIsolated { app.delegate = controller; app.setActivationPolicy(.accessory) }
app.run()
