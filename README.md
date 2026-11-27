# Unofficial tools and apps for the BAUM VarioUltra 20

Unofficial tools, add-on apps and notes for the **BAUM VarioUltra 20** braille display. This project is **not made, endorsed or supported by BAUM**. "BAUM" and "VarioUltra" belong to their owners.

## You need your own display and its firmware

You need your own VarioUltra 20. **No BAUM firmware, program, library or decompiled code is included here.** Building the add-ons needs files taken from the firmware update you download from BAUM yourself (the build notes say which); the repository only holds our own source code and notes.

## Warning: writing to the display can stop it working

Putting files on the display, or applying an update, can leave it unable to start. Back up everything first, read [docs/RECOVERY.md](docs/RECOVERY.md) before you try anything, and know how to run the display's built-in recovery. You use all of this at your own risk; the licence gives no warranty.

## What is here

- **build/work/reader2** and **build/work/reader**: a braille Reader module for the display (C#, .NET Compact Framework 3.5), loaded as a file copied onto the display. See docs/MODULES.md and dist/READER-INSTALL.md.
- **build/work/apps**: the "Your apps" module that loads small app files.
- **build/work/hello**, **link**, **net**: a minimal example module, and research modules for a Bluetooth book link and a hotspot test.
- **build/work/tool**: helper tools to retarget and check assemblies for the Compact Framework.
- **tools/**: Mac command-line tools: `vario` (put, list and get files), `vario-sync` (copy a drop folder onto the display), `vario-drive` (show the display as a WebDAV disk), `vario-mtp.py` (direct MTP over USB, including a backup command), `vario-link` (Bluetooth file link, Swift), and small firmware inspection scripts. The `.plist` files are example launchd agents with the author's home folder in them; change the paths.
- **mac/VarioBooks**: Vario Books, a Swift Mac app that finds books on Bookshare and sends them to the display. It uses **your own Bookshare sign-in** and is meant for **Bookshare members' own reading**. It does not bypass Bookshare's terms; follow them and your country's copyright law. No Bookshare key or account details are included.
  It also has **Send to VarioUltra**: select a file in Finder, or text or a link in any app, or be on a page in Safari, then press Control-Option-Command-V (or choose Send to VarioUltra from the right-click menu or the Services menu). Web pages, PDF, Word, RTF, HTML, EPUB and text go to the display as a .txt with a contents file; for Safari's page with nothing selected use Control-Option-Command-P. See mac/VarioBooks/README.md.
- **docs/** and **dist/*.md**: notes on how modules load, recovery, the USB drive, the Bluetooth link, and install steps.

## Status

Experimental, built for one person's display. Expect rough edges.

## Licence

MIT, see [LICENSE](LICENSE).
