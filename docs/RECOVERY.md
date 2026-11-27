# Getting NoteTaker back without NoteTaker's menus (26 Nov 2026)

## The short answer
The display has a small native program, VarioShell.exe, built into the operating system. It
starts NoteTaker at boot and listens for key chords by itself, without NoteTaker. One chord
restarts NoteTaker. Another chord, D3+D6+B7+B8, starts the operating system's own updater,
DeviceUpdate.exe, which installs a `Vario_Update_....zip` from the Flashdisk root. That route does
not use NoteTaker at all. A clean apps-only recovery zip is built: `dist/Vario_Update_2026_11_26.zip`.
It holds the official 1.42 app files exactly as BAUM shipped them, with no Reader or hello, and no
operating system or bootloader parts, so nothing is flashed.

## Steps for Oliver (safest first)

### Route A: test the chords, then the built-in updater (try this first)
1. Leave the display connected to the Mac by USB. Plug its charger in as well, because the updater
   refuses to run without mains power.
2. Set the mode switch to the NoteTaker position.
3. Test the chord listener first. Press B3, B6, D1 and D4 together, hold them for a moment, then
   release all four. This is "restart apps": it closes NoteTaker and starts it again. Listen for a
   short confirmation sound. If you hear it, the chords work. NoteTaker will probably freeze again
   in the same way, because the Reader module is still installed. That is expected.
4. Tell Claude whether you heard a sound. Claude then copies the recovery zip onto the display:
   `vario put "dist/Vario_Update_2026_11_26.zip"` (the same proven copy method as before).
5. Press D3, D6, B7 and B8 together, then release all four. The display should play a warning
   sound and restart in update mode. It then unpacks the zip, replaces the app folder and restarts
   again. Leave it alone and on the charger until it has restarted twice and NoteTaker speaks.
6. Expect your NoteTaker settings to be back to the defaults. The old app folder is kept on the
   display, renamed `VarioUltra_<date>_old`.
7. The built-in updater (D3+D6+B7+B8) appears to delete `Vario_Update_YYYY_MM_DD.zip` from the display after it runs, so copy it back with `vario put` after each rescue (seen 26 Nov 2026).

How sure: high that this route exists and works this way, because it is read straight from the
code (evidence below). Not checked: whether the display passes key chords to VarioShell while
NoteTaker is frozen and display mode is on. Step 3 tests exactly that, and it is harmless.

### Route B: if no chord gets a sound
1. Unplug the USB cable and switch the display off and on, or let the battery run flat and then
   charge it. A restart alone does not fix anything, because NoteTaker loads Reader again. It
   gives the chords a second chance from a clean start, with the switch in the NoteTaker position.
2. Then repeat Route A from step 3.

How sure: low. Nothing in the code shows a forced reset by a long press of the power key.
VarioShell only logs power-key events, and the power handling is NoteTaker's own.

### Route C: the official full update (higher risk, last resort)
Use this only if Route A starts but refuses the apps-only zip. In that case, copy BAUM's whole
1.42 update zip onto the display under a name the updater accepts, for example
`Vario_Update_2017_09_15.zip`, then use the D3+D6+B7+B8 chord. It also reflashes the operating
system and the bootloader, which is BAUM's documented route but adds risk.

## Why NoteTaker never leaves display mode (most probable)
- Display mode itself runs in the display's driver (vario.dll). NoteTaker (nt.dll) turns it on and
  off when the mode switch moves (`BrailleDisplayMode.VarioUltraInputEx_OnModeSwitch`). NoteTaker
  also draws the "connected to" message (`BrlDispMode_ConnectionChanged`, then `ShowMessage`). So
  if NoteTaker is frozen or has quit, the display keeps its last message, and the mode switch and
  keys do nothing. That matches what you see. The USB sound and the MTP link do not need NoteTaker.
- An exception cannot be the cause on its own: `CallLoader` (nt.decompiled.cs, about line 70459)
  catches every exception thrown by a module's `load()`, and Reader's timer catches its own.
- The likely cause is that NoteTaker's main thread hangs, or ends, after start-up. The prime
  suspect is Reader's 2-second timer. For up to 30 seconds it removes menu items and calls
  `SortMenu`, which clears and rebuilds the main menu (`AppManager.UpdateMenu`) while NoteTaker's
  own menu reader and display-mode message are live. hello had no timer and worked. A second Form
  with a FormReader is less likely, because nt's own apps do the same. This is not proven, because
  the logs (`\errorlog.txt`, `\VarioUltra\User\Syslog.txt`) are outside the folder MTP can see.
- VarioShell does not watch NoteTaker or restart it when it hangs. It starts NoteTaker only at
  boot and when a chord asks for it.

## Evidence
- NK.bin registry: `Launch90 = VarioShell.exe` (after device, gwes, explorer, servicesStart).
- VarioShell.exe (disassembled from the image): its app table holds `\Windows\BthKbd.exe`,
  `\VarioUltra\Notetaker.exe` (plays ack.wav or nack.wav when started or stopped) and
  `\Windows\DeviceUpdate.exe`. Its event thread collects pressed keys into two bytes (braille keys
  B1-B8, then D1-D6, the same bit layout nt uses) and acts when all keys are released:
  - B1+B4 + D1+D4: start apps
  - B2+B5 + D1+D4: stop apps (posts WM_QUIT, then TerminateProcess after 1 s, so a hung NoteTaker
    is closed by force)
  - B3+B6 + D1+D4: restart apps
  - B7+B8 + D3+D6 (bytes 0xC0, 0x24): "TRYING TO START THE UPDATE", which runs
    `DeviceUpdate.exe -c` when the device is not already in update mode. NoteTaker's own Software
    Update calls the same program with " -c" (ntAppsSystem `StartUpdate`).
- DeviceUpdate.exe:
  - `-c` checks for mains power and an update file, plays a warning sound, sets update mode in the
    driver and restarts.
  - In update mode, VarioShell runs it with `-u`. It unpacks the zip to `\Update` and then does
    each step only if its file exists: bootloader, factory OS, `OS\nk.bin`, `APPS_UPGRADE`
    (renames the old `\VarioUltra`, moves the new one in), `APPS_UPDATE`, BIOS. It then deletes
    `\Update` and the zip.
  - The crc32 file is optional ("Crc file not found: skipping crc check").
- Update file names: the native updater looks only in `\Flashdisk` (no USB-stick path). A name is
  accepted only if it matches `Vario_Update_%4d_%2d_%2d.zip` or `Vario_Update_V%2d.%2d_%2s-%2s.zip`,
  and the letters must match exactly, capitals included. The files now on the display
  (`vario_update_reader.zip`, `vario_update_hello.zip`, `hello-update.zip`, `Reader test.txt`, as
  listed by `vario-mtp ls` at 12:10) do not match, so the updater skips them. BAUM's CHILD_UPDATE
  zip is named `Vario_Update_2099_01_01.zip` and holds only the bootloader.
- Recovery zip check: built from `firmware/extracted/Update` (description.xml and APPS_UPGRADE
  only). Its 563 app files are identical to those in BAUM's 1.42 zip (`diff -rq`). It contains no
  ntAppsReader.dll or ntAppsHello.dll.

## Files that could change start-up from the MTP root: none
- The MTP root is `\Flashdisk` (registry `StorageRoot = \Flashdisk`).
- NoteTaker loads modules only from `\VarioUltra` and `\VarioUltra\Applications`, and reads
  Config.xml from `\VarioUltra`. Nothing in the `\Flashdisk` root changes how it starts.
- The only useful file is Reader's own `\Flashdisk\Reader\showall.txt`. Its first timer tick checks
  for it before touching the menu, so it would stop the main suspect. But it sits in a subfolder.
- NoteTaker's `VarioUltra\EmbeddedUpdate` start-up update needs NoteTaker running and sits outside
  `\Flashdisk`.

## Sending a file into a folder over MTP: not safe
Every object on the display reports a parent of 0xFFFFFFFF, so its folder handling is non-standard.
The only time a SendObjectInfo was sent, it stalled the USB link, and the reset that followed erased
all eight files (docs/IDEAS.md). A folder-targeted upload uses that same untested command, and
`\Flashdisk\Reader` may not even exist yet. It is not worth the risk while Route A exists.

## Bonus found on the way
The Compact Framework 3.5 assemblies are in the ROM (`GAC_mscorlib_v3_5_0_0_cneutral_1.dll` and
others), so the real CF reference assemblies can be pulled out of NK.bin for future builds.
