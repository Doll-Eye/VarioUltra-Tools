# How NoteTaker loads modules and applies updates (found in the 1.42 decompile, 26 Nov 2026)

## Module loading (nt.decompiled.cs, LoadApplications / CallLoader, about line 70430)
- NoteTaker scans its folder and `Applications\` for files named `ntApp*.dll` and loads each with
  `Assembly.LoadFrom`. It then looks for the type `<dll name without .dll>.Loader` (so
  `ntAppsHello.Loader`) and calls its public method `load()` by reflection (static is fine).
- There is no list of assemblies and no interface. `load()` just creates a Form. The Form creates an
  `nt.AppManager(form)`, calls `AddMenuItem("label")` for its main-menu entry, and creates an
  `nt.FormReader(form)`, which turns the form's controls into braille and speech and raises
  `ON_DeviceKey(control, Keyboard.clsDeviceKeys, ref consumed)` for keys. Braille and keys go through
  nt.dll's framework, not VarioLib directly. Leaving a module is `form.Hide()`.
- `MainMenuItemOrder` in Config.xml is only an ordering. Each name is matched (substring) against the
  Form's class name; unlisted forms are sorted to where "NewApplications" is, or to the end. So a new
  module needs no Config.xml change to appear. Removing a name from the list does NOT hide a module;
  to hide one, remove its ntApp*.dll.
- Smallest template: ntAppsCalculator.dll (Loader + frmLineCalculator, only loads if
  Localize\LineCalculator.XML exists).

## Update (ntAppsSystem.decompiled.cs, class clsUpdate, about lines 2140-2660)
- The zip needs a top folder `Update\` with a `description.xml` file (else "no valid file") and
  explicit folder entries named APPS_UPGRADE, OS, CHILD_UPDATE (they set the flags).
- `crc32` is optional: it is only checked if present, and lists only OS\Nk.bin. Our zip has none.
- No version check anywhere (the "not allowed for this device" status is never set), so 1.42 can be
  re-applied over 1.42. No code runs an arbitrary .exe after the update. Only the other update path,
  CHILD_UPDATE, starts the device updater.
- An apps-only zip is allowed. But the apps step REPLACES the whole `\VarioUltra` folder: the old one
  is renamed `VarioUltra_<timestamp>_old` and the zip's `APPS_UPGRADE\VarioUltra` is moved into
  place. So the zip must contain every application file, not just ours. With "retain settings"
  ticked, the current `User` folder is copied into the new one first. Then the OS restarts.
- Risk: a zip missing NoteTaker.exe or other files would leave no working NoteTaker. Ours has the
  complete set. The official zip (in `firmware/`) restores everything; the renamed `_old` folder also
  stays on the device (it uses space, and can be moved back by hand over the file link only if one
  exists).
- Needs AC power connected before "Update now".

## Why our build should load (not yet proven on a device)
nt.dll, VarioLib.dll and the ntApps*.dll all use the Compact Framework identities
(mscorlib/System/System.Windows.Forms/System.Drawing 3.5.0.0, token 969db8053d3322ac, metadata
v2.0.50727). Our DLL was compiled against desktop net35 reference assemblies and the nt.dll/VarioLib.dll
from the firmware (copies with desktop references, only for compiling), then its assembly references
were rewritten to the CF identities with Mono.Cecil. The CF Framework itself could not be obtained.

## Rebuild
Sources: build/work/hello (Hello.cs, ntAppsHello.csproj, needs the NuGet package
Microsoft.NETFramework.ReferenceAssemblies.net35) and build/work/tool (Cecil retargeting tool,
`retarget todesktop|tocf in out [searchdir]`). Steps: retarget nt.dll and VarioLib.dll `todesktop`
into build/work/ref, `dotnet build hello`, retarget the result `tocf`, zip. Delete out/obj/ref after.

- The update screen lists only files named `vario_update_*.zip` in the root of \Flashdisk or in a USB stick folder (`\stick*`). The part after the prefix is the name it shows.

## Rule: one form per module at load (26 Nov 2026, learned twice)
Both freezes so far came from a module building a SECOND Form (with its own AppManager/FormReader) inside Loader.load(): Reader 1 built frmReaderBook there, Hotspot test 3 built frmHotspotOff there. Reader 1.1+ and Hotspot tests 1-2, with one form at load, started fine. So Loader.load() builds exactly one Form with one AppManager and one FormReader, and nothing else; any other screen is built later, when the user asks for it, and extra commands go inside that one form, not as extra menu items.

## Add-ons loaded from a file (27 Nov 2026, Reader 1.5 and the Apps module)
Since reader13 an update to the Reader, or a new app, is a file copy to the top level of the display's Flashdisk (the Mac can only upload there) instead of a Software Update install. Two small host modules do the loading: `ntAppsReader.dll` (the Reader, with Reader 1.5 built in as the fall-back) and `ntAppsApps.dll` (main-menu entry "Your apps"). Each still builds exactly one Form at load and searches or loads nothing at load time. Everything below happens on a menu click, inside try/catch.
- Shared loader: build/work/reader2/AddOnLoader.cs (`AddOnLoader.AddOns`), compiled into both hosts. It finds `<stem>_NNN.dll` files (NNN digits, up to 6), takes the highest number per stem, loads each file once per run with `Assembly.LoadFrom`, and remembers a file that failed so it is not tried again until the display restarts. All of these calls pass cfcheck against the ROM's CF 3.5 assemblies.
- The agreed interface, the only thing a host and an add-on share (no type crosses the border, so an old add-on keeps working with any host): a public static class `AddOn.Entry` with `public static void Open()` (show the add-on's own form, building it the first time) and, for apps, `public static string Title()` (the plain title shown in the list; optional). A form an add-on builds inside Open() is allowed (like the Contents form); it gets a FormReader, and no AppManager. Leaving is `form.Hide()`.
- File names: the Reader's core is `reader_core_NNN.dll`; an app is `app_<name>_NNN.dll`. The assembly name must be the file name without .dll (a newer number loads beside an older one without a restart). A loaded file may be locked until the display restarts, so copy a new number, never overwrite.
- Build a new Reader core: `build/work/reader2/build.sh core 016` (edit `Info.Version` in Reader.cs first when the version changes). It works in a scratch folder (default /private/tmp/vario-build, deleted at the end), builds the retarget and cfcheck tools from copies, rebuilds the reference DLLs and the CF assemblies from the firmware, compiles, retargets to CF, runs cfcheck and writes `dist/reader_core_016.dll`. `build.sh all` builds the two hosts and a core into `$BUILD/out` (with `KEEP=1` it is kept). Not run on the display.
- Worked example, a "hello" app, source only (build it like the Reader core: net35, LangVersion 3, references System.Windows.Forms, System.Drawing, nt.dll; AssemblyName `app_hello_001`; then retarget to CF and run cfcheck):
```
using System; using System.Drawing; using System.Windows.Forms; using nt;
namespace AddOn {
  public static class Entry {
    private static Form form; private static FormReader reader;
    public static string Title() { return "Hello"; }
    public static void Open() {
      if (form == null) {
        form = new Form(); form.Text = "Hello"; form.WindowState = FormWindowState.Maximized;
        nt.Controls.ListBox list = new nt.Controls.ListBox(); list.Name = "L"; list.Location = new Point(0, 0); list.Size = new Size(200, 200);
        list.Items.Add("Hello from a file"); form.Controls.Add(list);
        reader = new FormReader(form);
        reader.ON_DeviceKey += delegate(FormReader.clsControl c, Keyboard.clsDeviceKeys ie, ref bool consumed) {
          if (ie.IsCommand(Keyboard.Commands.Button_ActivateCancelButton)) { consumed = true; form.Hide(); } };
      }
      form.Show(); form.BringToFront(); reader.SetInitialFocus(form.Controls[0]);
    }
  }
}
```
  Copy `app_hello_001.dll` to the display's top level and open "Your apps". (Example not compiled or run.)

## Contents files, ".toc" (Reader 1.8, 27 Nov 2026)
A book's headings live in a file named exactly like the book with ".toc" added, in the same folder (`Mort ... Pratchett.txt.toc`). The Finder drive hides `.toc` files (tools/vario-drive, SYSTEM_SUFFIXES); the Reader's book list never shows them (it lists only book extensions).
- Format: UTF-8 without a byte order mark, Unix line ends (the Reader accepts CR LF too). Line 1: `VARIOTOC 1<TAB>book size in bytes<TAB>date`. Then one line per heading: `offset<TAB>level<TAB>title`.
- `date` is the book file's `LastWriteTime.Ticks` as the display reports it, or `-` when the writer does not know it (Vario Books on the Mac writes `-`, because the display stamps the file itself). The Reader uses the file only when the size matches and, if a date is given, the date matches; otherwise it scans the book again and replaces the file.
- `offset` is a count of UTF-16 characters from the start of the book text exactly as `TextLoader.Read` returns it: BOM removed, `\r\n` and `\r` turned into `\n`, NUL removed, form feed turned into `\n` (all of which keep the count). It points at the first character of the heading's line. `level` is 1 to 6 (1 = part or top heading). `title` has no tab or line break and is at most 60 characters. Offsets must be rising; a file that breaks this, or has an offset outside the text, is ignored and rebuilt.
- Where headings come from: (a) the `.toc` file if it fits the book; otherwise (b) the Reader's scan (`Headings.Scan`), after which it saves the result as the `.toc` (a temporary file `<name>.toc.tmp`, then the old file is deleted and the temporary one renamed, as for positions.txt). The scan finds: lines starting with 1 to 6 `#` and a space (level = number of `#`); lines such as Chapter 1, CHAPTER ONE, Part Two, Book III, Prologue, Epilogue, Introduction, Preface, Foreword, Afterword, Appendix, Contents with a blank line before; and any other line under 80 characters with a blank line before and after, no full stop, comma or semicolon at the end, not starting with a lower-case letter, `[` or `*` (dropped altogether when it would pick more than one line in 15, a sign that every paragraph is set apart by blank lines). With fewer than 3 headings the Contents list falls back to pages (.brf) or tenths of the book.
- Deleting a book in the Reader deletes its `.toc` (and a left-over `.toc.tmp`) with it, after the usual checks; a `.toc` is never deleted on its own.
- Vario Books writes the `.toc` itself from the EPUB or DAISY structure (h1 to h6; `hd` and other DAISY headings as level 2; the title-page elements doctitle, docauthor and covertitle are left out), with offsets counted in the text it writes. It drops the `.toc` into `~/VarioUltra` just before the book; vario-sync pushes every plain file in that folder, so it needed no change.

## Lists and keys (Reader 1.8)
The framework's `nt.Controls.ListBox` (FormReader.clsListBoxControl, nt.decompiled.cs line 51264) steps only on `Commands.List_Prev` / `List_Next` (nt.decompiled.cs lines 67780-67781: B1/B4, W2/W4, left and right). The up and down keys (`Tree_Prev` / `Tree_Next`, B3/B6 and W1/W3, lines 67784-67785) are what BAUM's file manager list (clsFileListBoxControl, line 51841) answers, and the main menu answers `Menu_Prev` / `Menu_Next` (lines 67765-67766). A plain ListBox ignores up and down (they only reach `Dialog_Next`, which has no other control to go to), so a list in a module felt horizontal. The Reader's lists (book list, Contents) now handle `Tree_Prev` / `Tree_Next` in their own key handler (`ListKeys.Vertical`) by moving `SelectedIndex`, and the framework's SelectedIndexChanged handler then speaks and shows the item.

## Place put-back (Reader 1.8)
NoteTaker's text box resets its caret to 0 on focus and in `BO.ResetCursor` (nt.decompiled.cs line 49132). The Reader puts the kept place back only in the 1.3 seconds after a focus event, window load, jump or menu closing. The periodic tick never puts the place back: if the caret reads 0 while reading it takes the braille object's own line and column (`BO.brl_cursor_line`, `brl_cursor`) as the place.
