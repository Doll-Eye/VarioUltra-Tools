# VarioUltra — review and ideas (26 November 2026)

A review of the work so far, and three routes for the e-reader and a phone companion.
Facts marked "found" were checked in the 1.42 firmware; "untested" means not yet tried on the device.

## What the firmware showed (found)

- **Only the OS image is checked.** The update's `crc32` file lists one line, `OS\Nk.bin`. Nothing
  in `APPS_UPGRADE` is checksummed or signed, so app files can be added or replaced freely.
- **The file link is MTP, not plain PTP.** The OS has `MTPUSBFN` (MTP over USB). gphoto2 speaks
  PTP and may simply not understand the device's MTP object listing. `libmtp` (`mtp-files`,
  `mtp-folders`, `mtp-sendfile` with a parent folder id) may list files and target folders.
- **The OS has Bluetooth networking.** `BTD_BTPAN` and a "Bluetooth PANU service" adapter
  (`BTPAN1`) are built in: the device can be a client on a Bluetooth network, which is what an
  iPhone's Personal Hotspot offers over Bluetooth. NoteTaker has no menu for it, so joining would
  need a small app of ours (untested).
- **The File Manager already has FTP and Dropbox accounts** (`FTP_Account`: Name, Server, User,
  Password; copy file, folder or everything). Dropbox uses the old v1 API, shut down in 2017, so
  that part is dead. FTP is generic and should still work given a network (untested).
- **There is also USB networking** (RNDIS, "Windows CE Networking") meant for a Windows PC.
  macOS has no RNDIS driver, so this is not a Mac route.

## Test results, 26 November 2026 (about 09:50 to 10:05)

- **Listing works.** The display lists its files. Its MTP software gives every file a parent
  folder of 0xFFFFFFFF instead of 0, so gphoto2 and macOS hide them all. `tools/vario-mtp.py ls`
  and `get` ask for the objects directly and work. libmtp does not detect the display at all.
- **Copying on with vario-mtp failed.** Its SendObjectInfo stalled the USB pipe, and the tool then
  sent a PTP device reset (class request 0x66) to recover. After that, and after a gphoto2 upload
  and folder attempt that also failed, the display listed **no files**, and its free space had
  risen by 10,297,344 bytes, about the total size of the eight files it held (four BRF books,
  a DOCX and three small test files). So the files were very probably erased. The cause is not
  known; the reset is the first suspect. `put` and `mkdir` in vario-mtp are switched off.
  Never send that reset, or an untried write command, to the display again without a backup of
  its files taken first with `vario-mtp get`.

## Route A — the phone does the work, the Vario is the display (no device code)

An iOS reader app that is fully accessible. VoiceOver drives the Vario as a braille display over
Bluetooth, so every line of the book appears on the Vario and its keys pan and navigate. This is
how EasyReader and Voice Dream do braille. Works today, no firmware work, but the Vario is only a
display: the book lives on the phone.

## Route B — the Vario browses a library served by the phone (the interesting one)

1. A small app of ours on the Vario joins the iPhone's Bluetooth Personal Hotspot (PANU).
2. The iOS app runs a tiny FTP server on the hotspot address.
3. The Vario's own File Manager (or our reader) connects to it as an FTP account.
4. The folders it sees are not real folders: they are the library. "Search", "My Bookshare
   history", "Recently added", "Categories". Opening a book's file makes the phone fetch it from
   Bookshare, convert it, and hand it over.

So you browse and choose books from the Vario itself, with the phone in your pocket. The same
link could later carry other things: notes synced to the phone, a clock and calendar, messages
read in braille. Two unknowns to test first: whether the device's PAN client will join an
iPhone hotspot, and whether iOS keeps the FTP server alive while the app is in the background.

## Route C — push and manage books on the device

The iOS app keeps a library and sends chosen books to the Vario. iPhones cannot talk to a USB
MTP device from an app, and cannot use Bluetooth serial without Apple's MFi programme, so a
plain push from the phone needs Route B's network link anyway. From the Mac, push already works;
`libmtp` may add listing and folders.

## Book sources for the iOS app (checked on the web, 26 November 2026)

- **Bookshare (US)** has a public API (v2, `api.bookshare.org/v2`, docs at apidocs.bookshare.org).
  Each app needs its own key, asked for by email to partner-support@bookshare.org. Members sign
  in with OAuth, so the app never sees their password. Downloads come as DAISY, EPUB3, DOCX, PDF
  and **BRF**, which is ready-made braille the Vario can show without translation.
- **RNIB (UK)** has no public API or OPDS feed that could be found. Its e-braille downloads and
  RNIB Bookshare UK reach apps through partnerships (Dolphin EasyReader is RNIB's app). An RNIB
  integration would mean asking RNIB; until then the app can take files the member downloads
  themselves, through the iOS share sheet or Files.
- **Open catalogues** with OPDS feeds: Project Gutenberg, Standard Ebooks (main feed for paying
  patrons), Internet Archive, and a Calibre library on the Mac mini.
- **NLS BARD (US)** has a metadata API, but content needs eligibility, so it is not for the UK.

## The device-side reader (the existing plan, with two notes)

- **The toolchain may not need Visual Studio 2008.** A .NET CF 3.5 assembly is ordinary IL that
  references the CF libraries. The modern C# compiler can build one on the Mac with
  `-nostdlib` and references to the CF 3.5 reference assemblies (from Microsoft's CF 3.5
  redistributable), keeping to C# features that need no newer runtime. Worth a one-hour test
  before setting up VS2008 on PUCK (untested).
- **Our reader can carry its own sync protocol** over the Bluetooth serial port that already
  shows on the Mac as `/dev/cu.VarioUltra20`. That fixes "can't list files from the Mac": the
  reader answers the list itself.

## Suggested order

1. Try `libmtp` listing from the Mac (minutes).
2. Build the "hello" module, with the Mac compiler first, VS2008 on PUCK if that fails.
3. Make the hello module join the iPhone's Bluetooth hotspot and fetch one page over HTTP.
   If that works, Route B is open.
4. Then the reader, and the iOS companion with Bookshare.
