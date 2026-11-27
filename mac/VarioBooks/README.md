# Vario Books

A Mac app (own HTML page in a web view) that searches Bookshare through the member's own signed-in website session and sends the book to the VarioUltra drop folder. Build with `./build.sh` (add `install` to put it in /Applications).

## Log

The app writes a plain text log of what it does at `~/Library/Logs/Vario Books/vario-books.log` (trimmed to the last 2,000 lines at start-up; no cookie values, headers or passwords). The last HTML page of each kind it read is kept beside it as `last-search.html`, `last-book.html`, `last-history.html` and `last-signin.html` (pages the sign-in check flagged). These stay on this Mac.

## Send to VarioUltra

Vario Books also provides a macOS Service, so anything you are reading can go to the display in one step, with no window and no questions.

- **Files**: select them in Finder and press Control-Option-Command-V, or right-click, then Quick Actions or Services, then Send to VarioUltra. Understood: PDF, Word (.docx, .doc), RTF and RTFD, HTML, web archives, EPUB, and plain text (.txt, .md and other text).
- **Text or a link**: select it in any app and press Control-Option-Command-V, or choose Services, then Send to VarioUltra. A link (or text that is only a web address) is fetched and the article is sent.
- **Safari's page**: with nothing selected, press Control-Option-Command-P (Services, Send Safari's Page to VarioUltra), or choose Send, then Send Safari's Page to VarioUltra, in Vario Books' own menu. The first time, macOS asks to allow Vario Books to control Safari (System Settings, Privacy and Security, Automation).
- A notification says "Sent to VarioUltra: <title>", or says what could not be read. If the display is not plugged in, it says the file will go across when it is.

The result is "<Title>.txt" (and a ".toc" contents file where there are headings) in ~/VarioUltra, named for the display's file system; a second file of the same title gets " 2", " 3". Web pages are fetched with a plain request (no cookies, no sign-in), so pages behind a login or a pay wall give what the public sees. The article is the `<article>` or `<main>` part, else the part with most paragraph text; menus, adverts and comments are dropped, headings are kept, links are text only. PDFs use the outline for headings when there is one and join broken lines into paragraphs; scanned PDFs without text cannot be read.

Tests: `VARIO_BOOKS_DROP=/some/folder "Vario Books" --send <file | https://page | text:some words>` converts into that folder instead of ~/VarioUltra and prints the title, file name and sizes. The log (see above) gets one line per send (kind, title, size; never the contents).
