#!/bin/zsh
# Builds the Reader pieces from build/work/reader2 (and the Apps module from build/work/apps) in a scratch folder.
#   build.sh core NNN     builds dist/reader_core_NNN.dll (a new Reader core to copy to the display's top level)
#   build.sh all          builds ntAppsReader.dll, ntAppsApps.dll and reader_core_<CORE> into $BUILD/out (for a zip)
# Everything happens in $BUILD (default /private/tmp/vario-build, which is deleted at the end unless KEEP=1);
# nothing is written into the project except dist/reader_core_NNN.dll. Needs dotnet and python3. Not run on the display.
set -e
PROJ="${PROJ:-$HOME/Desktop/XCode Projects/Vario Ultra}"
BUILD="${BUILD:-/private/tmp/vario-build}"
APPDIR="$PROJ/firmware/extracted/Update/APPS_UPGRADE/VarioUltra"
mode="$1"; num="$2"
[ "$mode" = core ] && [ -z "$num" ] && { echo "usage: build.sh core NNN | build.sh all [NNN]"; exit 1; }
[ "$mode" = all ] && num="${num:-015}"
mkdir -p "$BUILD/work/ref" "$BUILD/out" "$BUILD/work/reader2" "$BUILD/work/apps"
cp "$PROJ"/build/work/reader2/*.cs "$PROJ"/build/work/reader2/*.csproj "$BUILD/work/reader2/"
cp "$PROJ"/build/work/apps/*.cs "$PROJ"/build/work/apps/*.csproj "$BUILD/work/apps/"
# tools (built from copies: they do not build in place)
for t in rt cc; do mkdir -p "$BUILD/tools/$t"; done
if [ ! -d "$BUILD/tools/rt/out" ]; then cp "$PROJ/build/work/tool/retarget.csproj" "$PROJ/build/work/tool/P.cs" "$BUILD/tools/rt/"; (cd "$BUILD/tools/rt" && dotnet build -c Release -o out >/dev/null); fi
if [ ! -d "$BUILD/tools/cc/out" ]; then cp "$PROJ/build/work/tool/cfcheck/cfcheck.csproj" "$PROJ/build/work/tool/cfcheck/Program.cs" "$BUILD/tools/cc/"; (cd "$BUILD/tools/cc" && dotnet build -c Release -o out >/dev/null); fi
# the Compact Framework assemblies out of the firmware's ROM image
if [ ! -d "$BUILD/cfref" ]; then
  python3 -I "$PROJ/tools/nkbin.py" "$PROJ/firmware/extracted/Update/OS/NK.bin" "$BUILD/nk.img" > "$BUILD/toc.txt"
  python3 -I "$PROJ/build/work/tool/extract_cf_roms.py" "$BUILD/nk.img" "$BUILD/toc.txt" "$BUILD/cfref"; rm -f "$BUILD/nk.img"
fi
RT() { dotnet "$BUILD/tools/rt/out/retarget.dll" "$@" >/dev/null; }
RT todesktop "$APPDIR/nt.dll" "$BUILD/work/ref/nt.dll" "$APPDIR"
RT todesktop "$APPDIR/VarioLib.dll" "$BUILD/work/ref/VarioLib.dll" "$APPDIR"
buildone() {  # buildone <dir> <csproj> <assembly name> [extra dotnet args]
  d="$1"; p="$2"; a="$3"; shift 3
  (cd "$BUILD/work/$d" && dotnet build "$p" -c Release -o "$BUILD/work/$d/bin-$a" "$@" 2>&1 | grep -E "error|Warn|Error" | head -20 || true)
  [ -f "$BUILD/work/$d/bin-$a/$a.dll" ] || { echo "build of $a failed"; exit 1; }
  RT tocf "$BUILD/work/$d/bin-$a/$a.dll" "$BUILD/out/$a.dll" "$APPDIR"
  echo "cfcheck $a:"; dotnet "$BUILD/tools/cc/out/cfcheck.dll" "$BUILD/out/$a.dll" "$BUILD/cfref" "$APPDIR" | tail -8
}
if [ "$mode" = all ]; then
  buildone reader2 ntAppsReader.csproj ntAppsReader
  buildone apps ntAppsApps.csproj ntAppsApps
fi
buildone reader2 reader_core.csproj "reader_core_$num" -p:CoreNum="$num"
if [ "$mode" = core ]; then cp "$BUILD/out/reader_core_$num.dll" "$PROJ/dist/reader_core_$num.dll"; echo "wrote dist/reader_core_$num.dll"; fi
if [ -z "$KEEP" ]; then rm -rf "$BUILD"; fi
