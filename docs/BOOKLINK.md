# Book link (26 Nov 2026)

Book link 2 is in dist/vario_update_reader10.zip ("VarioUltra 1.42 + Reader 1.3 + Hotspot test 4 + Book link 2"). The zip is identical to reader9 except ntAppsBookLink.dll and description.xml (byte comparison of all 583 entries). Display module sources: build/work/link (BookLink.cs, BtLink.cs, DavServer.cs, PanConnect.cs, ntAppsBookLink.csproj). Mac bridge: tools/vario-link. Book link 2 has not yet been run on the display.

## What it does
- Opening "Book link" starts our own Bluetooth service at once and serves \Flashdisk as WebDAV over it. The braille line shows "Book link ready for the Mac" and OK.WAV plays. When the Mac connects it says "Mac connected"; a drop that lasts over 4 s says "Mac disconnected". On failure the reason shows, ERR.WAV plays, and Enter tries again.
- If BTPAN1 already has a hotspot address, it also serves TCP port 8080 on that address as before. It never joins or starts the hotspot itself, and it no longer asks about the iPhone.
- Escape leaves, closes the listener, removes the SDP record and stops the server. Nothing runs at load (one form, docs/MODULES.md); everything runs on background threads.
- Switch off: the file \Flashdisk\booklink_off.txt makes the module do nothing at load.
- Log: \Flashdisk\booklink_log.txt. It has every Bluetooth step ("bt:" lines: socket, bind, channel, SDP record bytes, WSASetServiceW result, error and handle, connections) and one line per request.

## The Bluetooth service
- Service UUID: **166F9001-2DE1-4C6F-B6C4-7E50FE8B4530**. Service name "VarioUltra Book link".
- Socket(AF_BTH 32, SOCK_STREAM, BTHPROTO_RFCOMM 3) through the CF Socket class with our own EndPoint. SOCKADDR_BTH on CE is 40 bytes: family at 0, btAddr at 8, serviceClassId at 16, port at 32. Port 0 when binding lets the stack pick a free channel (the layouts are from 32feet.NET's NETCF code). The channel is read back from LocalEndPoint, or from getsockname if that fails. BAUM's channels 11 to 14 stay with btbraille.dll.
- SO_BTH_AUTHENTICATE (level 3, 0x80000001) is asked for, so only paired devices get in. A refusal is logged and the service carries on.
- SDP record: ServiceClassIDList (our UUID only, not Serial Port, so the Mac never makes a /dev/cu port for it), ProtocolDescriptorList (L2CAP, RFCOMM channel), BrowseGroupList (public root), LanguageBaseAttributeIDList and ServiceName. It is published with ws2.dll WSASetServiceW, or btdrt.dll BthNsSetService if that entry is missing. BTHNS_SETBLOB uses 32feet's layout: pSdpVersion, pRecordHandle, reserved, ulRecordLength at 32, record at 36. It is deleted with RNRSERVICE_DELETE and the same handle.
- One connection at a time; a newer one replaces the old. It is served by DavServer.ServeSocket(socket, persistent: true): the client's "Connection: close" is ignored and there is no idle limit. Only an error or an unread request body ends it, and then the Mac reopens the channel.

## The Mac bridge (tools/vario-link)
- It is a background app (VarioLink.app, so that macOS can ask for Bluetooth permission). It is installed by tools/vario-link/build.sh to ~/.local/lib/vario-link/VarioLink.app, with ~/.local/bin/vario-link linked to its program. It runs from the LaunchAgent ~/Library/LaunchAgents/com.oliverkennett.vario-link.plist (RunAtLoad, KeepAlive). Its log is ~/.local/state/vario/link.log.
- It is signed with the Apple Development certificate, so Bluetooth permission is asked for only once. An ad-hoc signature changes with every build, and every build would ask again and wait, doing nothing, until the prompt is answered.
- It finds the paired device whose name contains "VarioUltra", queries its SDP records and looks for our UUID. It never opens BAUM's channels. If it opened the baseband link only for the query, it closes it again.
- Timings, chosen to spare the display's battery:
  - It looks every 60 s while the display answers but Book link is not open.
  - It looks every 3 minutes when the display cannot be paged (off or out of range), when Bluetooth is off, when permission is missing, or when no paired VarioUltra is found.
  - It makes no SDP queries at all while the link is up.
  - A query with no answer is given up after 60 s.
  - When the channel closes, it reopens it at once, up to 3 tries 1 s apart, with no new query. Only then does it count the link as lost, unmount, and go back to looking every 60 s.
- It listens on 127.0.0.1:8080 and passes whole HTTP requests and responses over the one RFCOMM channel, one exchange at a time, so any number of Finder connections share it. It strips Expect: 100-continue and answers it itself, and it sends "Connection: keep-alive" upstream. When there is no link it answers 503 after waiting 15 s.
- When the link comes up, it mounts with `mount_webdav -S -v VarioUltra http://127.0.0.1:8080/ ~/.local/state/vario/mnt/VarioUltra`. The Finder shows the disk as "VarioUltra". A notification "VarioUltra connected" is posted. When the link is lost it unmounts.
- Test without Bluetooth: `vario-link --upstream 127.0.0.1:9090 --port 8099 --log FILE` uses a TCP server as the display end.

## Checked on the Mac (26 Nov 2026)
- cfcheck: 318 references, only the four known compiler-attribute misses. CF 3.5's EndPoint has virtual AddressFamily, Serialize and Create. CF's Socket.Bind calls getsockname and our Create, and Accept uses our Create. ws2.dll in NK.bin exports WSASetServiceW, WSAStartup, getsockname and WSAGetLastError; btdrt.dll exports BthNsSetService.
- Bridge forwarding, with a desktop build of DavServer.cs and BtService (the same accept loop and persistent path) on TCP 9090 standing in for RFCOMM:
  - A real mount_webdav mount worked.
  - A 2 MB file copied out and a 1.5 MB file copied in were byte-identical. mkdir, move, delete and rename worked.
  - Six parallel 2 MB GETs came back identical.
  - A PUT with Expect, a chunked PUT, HEAD and a GET with Connection: close all worked.
  - When the server closed after a refused PUT, the bridge made exactly one reopen.
  - When the display end went away: 3 reopen tries, then unmount. When it came back: a remount.
- Real Bluetooth: the agent runs and has been granted permission for earlier builds. The display did not answer pages at 17:07 (connection status 0x0a after about 16 s). So the 60 s "service not found" path has not been seen yet.

## Not yet tested
- Everything on the display: socket, bind, SDP publishing, accept, authentication and throughput over RFCOMM.
- The Mac finding the record and opening the channel.

## Behaviour and limits of the server (unchanged from Book link 1)
- Methods: OPTIONS, PROPFIND (depth 0 and 1), GET, HEAD, PUT (to a .part file, then renamed; Content-Length and chunked), DELETE, MKCOL, MOVE, COPY, PROPPATCH (pretended), LOCK and UNLOCK (fake locks, so Finder mounts read-write). No Range and no authentication on TCP (anyone on the hotspot can reach port 8080).
- The root is \Flashdisk only. Paths with .. or characters FAT forbids are refused. Writes, moves and deletes of vario_update_*.zip are refused.
- Finder's ._ files and .DS_Store: PUT answers 201 and stores nothing; they are hidden from listings.
- TCP: up to 4 connections at once, 30 s idle timeout. A PUT that is cut off removes its .part file.

## Reuse by a host form (the Reader later)
- `BookLink.DavServer`: `new DavServer(root, port)`, then `Start()` for TCP, `ServeSocket(socket, persistent)` or `ServeStream(stream, persistent)` for a connection accepted elsewhere, `Stop()`, `IsRunning`, `Host`, `Address`. `FileChanged` is a plain delegate field called on a server thread with (path, kind).
- `BookLink.BtService`: `new BtService(server)`, set `OnState` (state 1 connected, 2 disconnected), `Start()` (false with `LastError`), `Channel`, `Stop()`.
- `BookLink.PanConnector` is kept for the hotspot (`ExistingAddress()`, `ConnectIfNeeded`, `ConnectTo`); Book link 2 uses only `ExistingAddress()`.
- The rule from MODULES.md still applies: one Form per module at load.
