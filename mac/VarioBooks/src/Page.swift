// The interface: one HTML page, built for a screen reader first. No buttons.
let pageHTML = #"""
<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<title>Vario Books</title>
<meta name="viewport" content="width=device-width, initial-scale=1">
<style>
  :root { color-scheme: light dark; }
  body { font: 20px/1.5 -apple-system, "Helvetica Neue", sans-serif; margin: 0; padding: 1.5rem 2rem; max-width: 52rem; }
  h1 { font-size: 1.6rem; margin: 0 0 1rem; }
  h2 { font-size: 1.1rem; margin: 1.6rem 0 .4rem; }
  label { display: block; font-weight: 600; margin-bottom: .3rem; }
  input[type=search], input[type=password] { width: 100%; box-sizing: border-box; font: inherit; padding: .5rem .7rem; border: 2px solid #777; border-radius: 8px; }
  input:focus, li:focus { outline: 4px solid #1a73e8; outline-offset: 2px; }
  ul { list-style: none; margin: 0; padding: 0; }
  li { padding: .6rem .8rem; border-radius: 8px; border: 1px solid transparent; }
  li:focus { background: rgba(26,115,232,.12); }
  #status { min-height: 1.5em; margin: 0; }
  #synopsis p { white-space: pre-wrap; margin: 0; }
  [hidden] { display: none !important; }
</style>
</head>
<body>
<h1>Vario Books</h1>
<main>
  <section aria-labelledby="h-search">
    <h2 id="h-search">Search Bookshare</h2>
    <label for="q">Search for a book, then press Enter</label>
    <input id="q" type="search" autocomplete="off" autocapitalize="off" spellcheck="false">
  </section>
  <section aria-labelledby="h-results">
    <h2 id="h-results">Results</h2>
    <ul id="results" role="listbox" aria-labelledby="h-results"></ul>
    <p id="none">No search yet.</p>
  </section>
  <section id="pw" hidden aria-labelledby="h-pw">
    <h2 id="h-pw">Password for this book</h2>
    <label for="pwf">Type the password for this book's file. It is used only to open the file.</label>
    <input id="pwf" type="password" autocomplete="off">
  </section>
  <section id="synopsis" hidden aria-labelledby="h-syn">
    <h2 id="h-syn">Synopsis</h2>
    <p id="syn"></p>
  </section>
  <section aria-labelledby="h-status">
    <h2 id="h-status">Status</h2>
    <p id="status" role="status" aria-live="polite"></p>
  </section>
</main>
<script>
(function () {
  var q = document.getElementById('q'), list = document.getElementById('results'), none = document.getElementById('none');
  var statusEl = document.getElementById('status'), syn = document.getElementById('synopsis'), synp = document.getElementById('syn');
  var pw = document.getElementById('pw'), pwf = document.getElementById('pwf');
  var last = 0;
  function post(m) { window.webkit.messageHandlers.vb.postMessage(m); }
  function say(t) { statusEl.textContent = ''; setTimeout(function () { statusEl.textContent = t; }, 60); }
  function items() { return Array.prototype.slice.call(list.children); }
  function focusItem(i) {
    var its = items(); if (!its.length) return;
    i = Math.max(0, Math.min(its.length - 1, i)); last = i;
    its.forEach(function (li, k) { li.tabIndex = k === i ? 0 : -1; li.setAttribute('aria-selected', k === i ? 'true' : 'false'); });
    its[i].focus();
  }
  function focusSearch() { pw.hidden = true; q.focus(); q.select(); }
  window.vb = {
    say: say,
    focusSearch: focusSearch,
    setResults: function (books, message) {
      list.textContent = '';
      books.forEach(function (b, i) {
        var li = document.createElement('li');
        li.setAttribute('role', 'option'); li.setAttribute('aria-selected', 'false'); li.tabIndex = -1;
        li.setAttribute('aria-label', b.spoken); li.textContent = b.spoken;
        list.appendChild(li);
      });
      none.hidden = books.length > 0; none.textContent = books.length ? '' : message;
      if (books.length) items()[0].tabIndex = 0;
      syn.hidden = true; last = 0; say(message);
    },
    showSynopsis: function (title, text) { syn.hidden = false; synp.textContent = text; say('Synopsis of ' + title + '. ' + text); },
    askPassword: function (message) { pw.hidden = false; pwf.value = ''; pwf.focus(); say(message); }
  };
  q.addEventListener('keydown', function (e) {
    if (e.key === 'Enter') { e.preventDefault(); var v = q.value.trim(); if (v) { say('Searching for ' + v + '.'); post({ type: 'search', q: v }); } }
    else if (e.key === 'ArrowDown') { e.preventDefault(); if (items().length) focusItem(last); else say('No results to move into.'); }
  });
  pwf.addEventListener('keydown', function (e) {
    if (e.key === 'Enter') { e.preventDefault(); var v = pwf.value; pwf.value = ''; pw.hidden = true; post({ type: 'password', value: v }); focusSearch(); }
    else if (e.key === 'Escape') { e.preventDefault(); pwf.value = ''; focusSearch(); post({ type: 'cancelPassword' }); }
  });
  list.addEventListener('keydown', function (e) {
    var i = items().indexOf(document.activeElement); if (i < 0) return;
    if (e.key === 'ArrowDown') { e.preventDefault(); focusItem(i + 1); }
    else if (e.key === 'ArrowUp') { e.preventDefault(); if (i === 0) focusSearch(); else focusItem(i - 1); }
    else if (e.key === 'Home') { e.preventDefault(); focusItem(0); }
    else if (e.key === 'End') { e.preventDefault(); focusItem(items().length - 1); }
    else if (e.key === 'Enter') { e.preventDefault(); post({ type: 'send', index: i }); }
    else if (!e.metaKey && !e.ctrlKey && !e.altKey && (e.key === 'i' || e.key === 'I')) { e.preventDefault(); post({ type: 'details', index: i }); }
  });
  list.addEventListener('focusin', function (e) { var i = items().indexOf(e.target); if (i >= 0) last = i; });
  document.addEventListener('keydown', function (e) {
    if (e.key === 'Escape' && document.activeElement !== q) { e.preventDefault(); focusSearch(); }
    else if ((e.metaKey) && (e.key === 'i' || e.key === 'I') && items().length) { e.preventDefault(); post({ type: 'details', index: last }); }
  });
  focusSearch();
})();
</script>
</body>
</html>
"""#
