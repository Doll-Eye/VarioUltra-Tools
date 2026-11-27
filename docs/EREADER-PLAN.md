# VarioUltra standalone e-reader — plan

Goal: turn the BAUM VarioUltra 20 into a first-class standalone braille book reader, while
keeping its existing use as a braille display for computers. Written 26 Nov 2026.

## The approach, in one line

Add our own reader as an app on the device and trim the app menu down to it — working only in
the notetaker/app layer, never the OS or bootloader, so it's low-risk and fully reversible.

## What we already have (groundwork done)

- The firmware (`firmware/`), extracted, incl. the OS image — our full restore point.
- The device's whole software decompiled to C# (`decompiled/`), including **VarioLib** — the
  braille/key API we build against.
- A working file path from the Mac: the `~/VarioUltra` drop folder + launchd auto-push.
- Confirmed: Windows Embedded CE, .NET Compact Framework 3.5 apps, on-device liblouis, unsigned
  updates (CRC32 integrity only, which we can regenerate).

## Architecture we're slotting into

`NoteTaker.exe` is a shell that loads app modules (Editor, PDFViewer, SSViewer, LineCalculator,
ProntoTimer, FileManager). **Which modules load is a plain list in `Config.xml`.** So:
- our reader is a new module (a .NET CF 3.5 assembly, like the `ntApps*.dll` ones), and
- we edit that list to show only the reader (and FileManager if wanted).

Display mode (acting as a braille display for a computer over the Baum protocol) is served lower
down by the platform, not by these apps, so it is untouched and keeps working.

## The reader itself — features (v1)

- Opens books from the device storage: start with formats the device already handles well after
  our Mac-side conversion — plain text and RTF/DOCX (structure preserved) — then add EPUB parsing
  natively.
- Reading: braille output across all 20 cells via `VarioLib.Braille.SetDots`/`UpdateDots`; panning
  with the thumb/display keys; cursor-routing keys to move within the line.
- Navigation: by line, sentence, paragraph, heading/chapter; go to percentage; table of contents.
- Bookmarks and **remembers your place** per book (a small SQLite file — SQL Server Compact is
  already on the device).
- Library view: list books on the device, sorted, with search.
- Uses the on-device **liblouis** for text→braille (contracted/UEB), reusing the device's own
  braille tables.
- Reading preferences: braille grade/table, whether to show page/percentage, auto-scroll speed.

## Build & install toolchain

- Language: C# targeting **.NET Compact Framework 3.5**, referencing the device's `VarioLib.dll`.
- IDE: **Visual Studio 2008** + a **Windows CE 6 / Compact 2013 SDK** — Windows-only.
  **Host this on PUCK** (the ROG Ally handheld). Set up once.
- Output: a managed assembly. Package it into an update zip in the same layout as the official
  one (`Update/APPS_UPGRADE/VarioUltra/<our files>` + an edited `Config.xml` + regenerated
  `crc32`), copy to the device via the drop folder, apply with Settings > System > Software
  Update (keeps user settings) or D3+D6+B7+B8.

## Milestones

1. **Toolchain on PUCK** — VS2008 + CE SDK, build the empty "hello" CF app, confirm it runs on
   the device as an added module. (Proves the whole add-an-app loop end to end.)
2. **Minimal reader** — open a TXT/RTF already on the device, show it in braille, pan and move by
   line. Read-only, no state.
3. **Navigation + place-memory + bookmarks.**
4. **Library list + search.**
5. **Native EPUB** parsing (so no Mac-side conversion needed for EPUB).
6. **Trim the menu** to reader-only; polish; package as a clean installable update.

## Risk & recovery

- All work is app-layer; display mode and the OS are untouched.
- Keep the original firmware (we have it). If an app change misbehaves, re-apply the official
  update to fully restore.
- Only the deeper "replace the whole shell / change what boots" step would risk display mode —
  not planned unless/until the reader is proven, and even then optional.

## Braille grade, library folders, resume (answering these directly)

- **Braille grade.** The device already translates any text file to braille on the fly with
  on-device liblouis and 57 bundled tables (US contracted/uncontracted, UEB, etc.). Grade is a
  reader *setting*, not baked into the file — our pushed RTF is plain text, so you set contracted,
  uncontracted or UEB on the device and it applies. Our own reader will expose grade/table as a
  per-book preference (reusing the device's liblouis tables). Editor.xml default today = "USA
  English contracted braille", with an uncontracted option.
- **Folders / library.** The device's File Manager *does* support folders (CreateFolder present;
  Flashdisk paths like \Flashdisk\EDIT\). The real limit is the Mac link: our PTP push lands every
  file at the Flashdisk root (`store_00010001`) — it can't create or target device subfolders. So
  from the Mac today it's a flat drop. Our custom reader fixes this at the reader level: it keeps
  its own library (title/author/added-date, search, sort) in a small on-device SQLite DB regardless
  of where files physically sit, so organisation doesn't depend on folders.
- **Resume / bookmarks.** The built-in NoteTaker reader already has bookmark, resume and
  cursor-position concepts in its code. Our reader will remember your place per book (SQLite) and
  add named bookmarks, per milestone 3.

## Feeding it books (see the auto-convert tool)

The device can't take DRM-locked Kindle files (Amazon's lock; not circumvented here). It CAN take
DRM-free books and library content. The Mac-side `vario-convert`/`vario-sync` auto-converts
dropped EPUB/MOBI/etc. to a device-readable format and pushes them. Best sources for a braille
reader: **Bookshare/RNIB**, library EPUBs (Libby/OverDrive), Project Gutenberg, your own files.

## Note on connectivity (answering "is there hidden Wi-Fi?")

No. The hardware has **no Wi-Fi radio** — the FCC filing shows only a Flaircomm BTM805 *Bluetooth*
module. The firmware does contain networking/HTTP code (`Baum.Net.Storage`, WZC/NDIS), but that is
generic Windows CE plumbing that would run over a *tethered* link (a paired phone's Bluetooth
internet, or USB to a PC), not an independent radio. So the device cannot browse book libraries
over the air on its own; books come via the Mac drop folder (or a USB stick).
