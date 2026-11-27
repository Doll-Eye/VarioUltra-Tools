# Vario Books

A Mac app (own HTML page in a web view) that searches Bookshare through the member's own signed-in website session and sends the book to the VarioUltra drop folder. Build with `./build.sh` (add `install` to put it in /Applications).

## Log

The app writes a plain text log of what it does at `~/Library/Logs/Vario Books/vario-books.log` (trimmed to the last 2,000 lines at start-up; no cookie values, headers or passwords). The last HTML page of each kind it read is kept beside it as `last-search.html`, `last-book.html`, `last-history.html` and `last-signin.html` (pages the sign-in check flagged). These stay on this Mac.
