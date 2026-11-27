# VarioUltra USB drive (vario-drive)

What it is: while the display is plugged in over USB, it shows in Finder (under Locations) as a drive called "VarioUltra". You can open it, copy books on and off, rename and delete files. A notification "VarioUltra connected" appears. Nothing to do but plug in.

How it works: a Python daemon polls `ioreg -r -n VarioUltra20` every 3 s (this does not claim the USB interface). When the display is there it lists it, serves WebDAV on 127.0.0.1:48621 and mounts it with mount_webdav at ~/.local/state/vario/mnt/VarioUltra. On unplug it unmounts (umount, then diskutil unmount force) and stops serving. A stale mount is also cleared at daemon start and on SIGTERM.

## Pieces
- tools/vario-drive (installed as ~/.local/bin/vario-drive; run by the vario venv python). It imports the Vario class from ~/.local/bin/vario-mtp for listing and reading, runs `vario put` (gphoto2) to copy on, and `vario-mtp del` to delete.
- tools/com.oliverkennett.vario-drive.plist (installed in ~/Library/LaunchAgents; RunAtLoad, KeepAlive).
- Log: ~/.local/state/vario/drive.log. Cache: ~/.local/state/vario/drive-cache (200 MB cap, cleared on unplug). Temp: drive-tmp.
- One USB operation at a time: an in-process lock plus vario-sync's lock folder ~/.local/state/vario/lock.d. A request waits up to 20 s, then answers 503. vario-sync is unchanged.

## Stop and start
```
launchctl bootout gui/$(id -u)/com.oliverkennett.vario-drive      # stop (unmounts first)
launchctl bootstrap gui/$(id -u) ~/Library/LaunchAgents/com.oliverkennett.vario-drive.plist   # start
```
Test without the display: VARIO_DRIVE_FAKE=<folder> VARIO_DRIVE_PORT=48631 VARIO_DRIVE_STATE=<scratch> VARIO_DRIVE_MOUNT=<scratch mount point> VARIO_DRIVE_QUIET=1 tools/vario-drive (VARIO_DRIVE_NOMOUNT=1 to serve only).

## Safety rules (the display has been bricked and rescued three times)
- Only these device operations are used: listing, get, `vario put` to the root, `vario-mtp del`. No mkdir, rename command, subfolder upload, format or reset.
- Never deleted, overwritten or renamed (answer 403): Vario_Update_2026_11_26.zip, anything starting vario_update_, booklink.txt, positions.txt, reader_log.txt, booklink_log.txt, the Reader folder.
- A PUT answers 201 only after the display's listing shows the file with the right size; otherwise 502 or 507, with the reason in the log.
- Names starting with "." (._*, .DS_Store, .Spotlight-V100, .Trashes, .fseventsd, .metadata_never_index, .TemporaryItems ...) live only in memory and never reach the display.

## Known limits
- Only the root is shown. Folders (Reader) appear but their contents are not listed, and MKCOL and writes inside folders answer 403; vario-mtp has no safe folder reading yet.
- Copying onto a name that already exists answers 403 (no overwrite; delete first). Finder's 0-byte placeholder files are kept in memory only until the real content arrives.
- Rename = copy under the new name, check the size, then delete the old: slow for big files (about 9 s for 400 KB). COPY inside the drive is refused.
- Files are read whole into the Mac's memory and cache, so very large files are slow to start.
- If you eject the volume in Finder, it is not mounted again until the display is replugged.
- The display gives no file dates; dates shown are when the daemon first saw the file.
- Listing is refreshed after each change and, when older than 30 s, on the next request.

## Checked uploads (27 Nov 2026)
`vario put` could silently store a file with a run of 21 wrong bytes (right size, exit 0). Now `vario put <file>` uploads, reads the file back with `vario-mtp get` into a temporary folder and compares it byte for byte. On a mismatch it deletes that one copy (`vario-mtp del`, only the file just uploaded) and uploads again, up to 3 tries. It prints one line, "checked: ..." or "FAILED: ...", and exits 0 only when checked; exit 1 = still different after 3 tries (copy deleted), 3 = a file of that name is already on the display (nothing uploaded or deleted, which keeps protected files safe). `vario put-raw` is the old unchecked upload; `vario check <file>` only compares. vario-drive runs `vario put` inside its own lock, so the read-back needs no lock (no deadlock); anything but exit 0 with "checked:" answers 502, and drive.log records "PUT name check: ..." or "CHECK FAILED". vario-sync records a file in its manifest only after `vario put` says checked. Tested only with fake gphoto2/vario-mtp stubs (VARIO_GPHOTO2, VARIO_MTP, VARIO_NOSHOO=1 override the tools); the drive agent needs a restart to use the new vario-drive.

## Tidy listing, dates and free space (27 Nov 2026)
Finder's listing shows only books: .txt, .brf, .doc, .docx, .rtf and .pdf. Folders, logs, positions.txt, reader_core_*.dll and app_*.dll, every .zip, .toc files and the other system names are left out of the listing only; they are still read, written and deleted by exact name, with the same protections. The rules are the lists BOOK_EXTENSIONS, SYSTEM_NAMES and SYSTEM_SUFFIXES near the top of tools/vario-drive (is_book). A non-book copied in through Finder (a .zip, say) is stored but will not appear in the listing. Also treated as Mac litter, held in memory only: Temporary Items, Network Trash Folder, Desktop DB and Desktop DF, besides names starting with ".".
Dates: the display's object info gives no date, so each file's date is when it was first seen, kept in ~/.local/state/vario/drive-seen.json so it stays the same across listings and restarts (the drive itself has one steady date too). Free space: the root answers quota-available-bytes and quota-used-bytes from the storage info, cached 60 s and refreshed in the background (QUOTA_MAX_AGE), so a Finder question never waits on the display. Tested with fakes only; the agent needs a restart to use it.
