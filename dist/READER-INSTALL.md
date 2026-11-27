# Installing Reader 1.3 + Hotspot test

`vario_update_reader4.zip` ("VarioUltra 1.42 + Reader 1.3 + Hotspot test") is the official 1.42 application set plus `ntAppsReader.dll` (Reader 1.3, fixes the book list: CF 3.5 has no TryParse) and `ntAppsHotspot.dll` (test module). Only `Config.xml` differs from official (`frmReader,` first in MainMenuItemOrder). No OS or bootloader change. Both DLLs were checked: every type and member resolves against the ROM's CF assemblies (tool: build/work/tool/cfcheck).

## Install
1. Plug in the charger (mains power is required).
2. The zip is already on the display (`~/.local/bin/vario put dist/vario_update_reader4.zip`).
3. Settings, System, Software Update, choose "VarioUltra 1.42 + Reader 1.3 + Hotspot test", tick retain settings, Prepare, then Update now.

## Hotspot test
- iPhone: Personal Hotspot on, with "Allow Others to Join" on, and keep the Bluetooth settings screen open during the test.
- Log: `\Flashdisk\hotspot_log.txt`. Valve: put `hotspot_off.txt` in the Flashdisk root to switch the module off.

## If anything goes wrong
1. Valves (from the Mac, over USB): `reader_off.txt` or `hotspot_off.txt` in the Flashdisk root switches that module off; restart the display.
2. Full rescue: charger plus D3+D6+B7+B8 installs `Vario_Update_2026_11_26.zip` (official apps only), which is on the display.

## Books
Reader lists .txt, .brf, .rtf, .docx and .doc files in the Flashdisk root and one folder level down. Places and the log are in `\Flashdisk\Reader\` (positions.txt, reader_log.txt). Keys: `READER-KEYS.md`.

## Reader 1.4 (dist/vario_update_reader12.zip, "VarioUltra 1.42 + Reader 1.4")
- Install as above: charger, Settings, System, Software Update, choose "VarioUltra 1.42 + Reader 1.4", tick retain settings, Prepare, Update now.
- After this install the Hotspot test and Book link test apps are gone: the update replaces the whole app folder and this zip has only the stock apps plus the Reader. (The old folder is kept on the display as `VarioUltra_<date>_old` until it is cleaned up.)
- Fixed: a book now reopens where you left off. Cause: NoteTaker's text box puts the cursor back at the start every time it gets the focus, and 1.3 never undid that; places were also saved only on D4 or after 50 keys (not when leaving with a long S3), and an old byte order mark in positions.txt could make the first saved place unreadable. 1.4 puts the cursor back, saves when the place has moved and 8 seconds have passed, on every jump and whenever the book loses the front, and writes positions.txt safely. The log (`\Flashdisk\Reader\reader_log.txt`) now has lines "restore", "save" and "headings found".
- Command menu: tap S3 (the small round key on the front edge, right of the right thumb key), inside a book. This is how BAUM's own apps open their menus. Move with the usual menu keys, select with dot 9 or D6; tap S3 again to close. Items: Books (back to the list), Contents, Where am I, Go to start, Go to end, Go to percent (asks for a number), Find (asks for text; an empty entry finds the next one).
- Contents: choose Contents. The list shows the book's headings in order (Chapter, Part, Book, Prologue, Epilogue, Introduction, Preface, Foreword, Afterword, Appendix, Contents, or short all-capital lines set apart by blank lines), with the one you are in selected. Enter jumps there; D4 goes back to where you were. With fewer than 3 headings the list is Start, 10 percent ... 90 percent (for .brf files with page breaks, pages).
- Two keys while reading: next heading = dot 9 with dots 4 and 5; previous heading = dot 9 with dots 1, 4 and 5. With no headings they move by a tenth of the book. Every jump is saved as your place.

## Reader 1.5 (dist/vario_update_reader13.zip, "VarioUltra 1.42 + Reader 1.5") - the last Reader change that needs an install
- Install as before: charger, Settings, System, Software Update, choose "VarioUltra 1.42 + Reader 1.5", tick retain settings, Prepare, Update now. The zip is reader12 with a new `ntAppsReader.dll` (a small host with Reader 1.5 built in) and a new `ntAppsApps.dll` (see below), and a new description.
- What 1.5 changes for reading: the place that is saved is the place under your fingers (where the braille window starts, which is where NoteTaker's text box keeps its cursor after every pan). It is saved by a timer every 3 seconds whenever it has changed, and whenever the book leaves the front (S3, D4, another application); and it is put back whenever the book comes to the front again, as well as on opening the book. Contents, next and previous heading, Where am I, Go to percent and Find all start from that same place. Where am I now also says which Reader is running, for example "42 percent, book.txt, Reader built-in 1.5".
- The log `\Flashdisk\Reader\reader_log.txt` now records every event the book form and its text box receive (lines starting "ev"), a "tick" line whenever the cursor, the braille window or the saved place changes (with the framework's own braille line, column and window start), and "open: running ..." at each open. It keeps only its last 300 lines. If the place is lost again, copy that log: it will say which events arrived.
- From now on a new Reader is a file copy, not an install: copy `reader_core_NNN.dll` (a bigger number than the last) to the display's top level over USB, leave the Reader (S3 held) and open it again from the main menu. The first core to try is `dist/reader_core_015.dll`, the same Reader 1.5; the log line "open library: running ..." says whether the built-in copy ("built-in 1.5") or the file ("reader_core_015 1.5") is running. If the file is missing or fails, the built-in Reader runs and the log says why. Old core files can be deleted later; a core that has been opened may be locked until the display restarts, so always copy a new number rather than overwriting. Build one with `build/work/reader2/build.sh core NNN` (see docs/MODULES.md).
- New main-menu entry "Your apps": lists add-on apps (files `app_<name>_NNN.dll` in the top level) and opens the one chosen. With none it shows "No apps yet". It is called "Your apps" because the main menu sorts our entries by their text, and this name keeps the Reader first. Log: `\Flashdisk\Apps\apps_log.txt`. Valves: `reader_off.txt` and `apps_off.txt` in the top level.

## Reader 1.6 (reader_core_016.dll) - a file copy, no install
- Fixes a book reopening with the braille at the start although the saved place is right. Cause (from the log): the Reader put the text box's caret back, but NoteTaker's own braille line and window (BO in the form reader) stayed at line 0, so the display showed the start and the first pan dragged the caret back there.
- Now every time the Reader sets the place (opening, put-back on focus, Contents, next and previous heading, Go to start, Go to end, Go to percent, Find) it calls NoteTaker's own caret-to-braille routine by reflection (`bind_vcursor`, then `updateBrl`; fallbacks `ShowOnBrl`, then the form reader's `GotInfo`) and logs one `follow (...)` line with the caret and `brl line/col/start`. A one-shot timer 250 ms after the focus, a menu closing or a jump puts the place back and follows again, logged as `late`.
- Copy `dist/reader_core_016.dll` to the display's top level, leave the Reader (S3 held) and open it again. "Where am I" and the log show 1.6 and `reader_core_016`. Remove it (or copy a newer one) to go back; reader_core_015.dll is the same as the built-in 1.5.
- To check on the display: open a book, leave it, reopen; the log should show `follow` lines whose `brl line/col` match the caret and not `line=0 col=0`.

## Reader 1.7 (reader_core_017.dll) - a file copy, no install; deleting a book
- Copy `dist/reader_core_017.dll` to the display's top level, leave the Reader (S3 held) and open it again. "Where am I" and the log show 1.7 and `reader_core_017`.
- To delete a book: on the book list, put the cursor on the book and press Space with dot 7 (B7+B9, BAUM's own Delete chord in its File manager), or the Delete key on a keyboard, or press S3 and choose Books, Delete book. The display then asks "Delete <book name>? This cannot be undone." The answer is Yes or No, and No is the default; anything else, or leaving the box, deletes nothing.
- Only the book file and its place in positions.txt are removed. Nothing else is ever deleted: update zips, positions.txt, reader_log.txt, reader_core and app files and folders are refused. The list then refreshes with the cursor on the next book (the previous one if it was the last), and reader_log.txt records "deleted <path>".
- To go back to the last Reader, delete reader_core_017.dll or copy a newer number. Not yet run on the display.

## Reader 1.8 (reader_core_018.dll) - a file copy, no install; lists, contents files, no more repeated line
- Copy `dist/reader_core_018.dll` to the display's top level, leave the Reader (S3 held) and open it again. "Where am I" and the log show 1.8 and `reader_core_018`.
- Lists run up and down: in the book list and in Contents, the up and down keys (dots 3 and 6, or the up and down of the navigation pad) move one item at a time, as in BAUM's file manager; left and right still work too.
- Contents are real headings with a contents file. The first time Contents (or next heading) is used, the Reader reads `<book name>.toc` next to the book if it fits the book; otherwise it scans the text (Chapter, Part, Prologue, Epilogue, Contents, # headings and short lines set apart by blank lines) and saves the result as `<book name>.toc`, so the next opening is instant. Vario Books now sends the .toc with each book. Deleting a book deletes its .toc too. Format: docs/MODULES.md.
- Fixed: the braille jumping back to the same line while panning through a long line. The log showed the text box's caret reading 0 in the middle of a pan, and the one-second timer then put the place back, sending the braille back a line, again and again. The put-back now happens only in the short time after the book gets the focus, a window loads, a jump is made or a menu closes; while you read, the braille's own place is taken as yours.
- Not yet run on the display.

## Reader 1.9 (reader_core_019.dll) - a file copy, no install; words are no longer split at the end of the display
- Copy `dist/reader_core_019.dll` to the display's top level, leave the Reader (S3 held) and open it again. "Where am I" and the log show 1.9 and `reader_core_019`.
- BAUM's word wrap is now always on in the book (no setting): a word that would be cut at the end of the 20 cells starts the next display segment instead, as with Tools, Word wrap in BAUM's word processor.
- BAUM does this by padding the braille line with spaces, so the braille object's column is no longer a character offset. The Reader maps the column back through the same padding wherever it reads the place (saving, put-back, Where am I, Contents jumps, window reload), and sets the braille column forward through it when it moves. Checked offline on made-up lines only; not yet run on the display.
- To go back, delete reader_core_019.dll or copy a newer number.
