using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using AddOnLoader;
using ReaderBody;

[assembly: AssemblyTitle("ntAppsReader")]
[assembly: AssemblyVersion("1.5.0.0")]

// The host: NoteTaker calls ntAppsReader.Loader.load() at start-up. It builds exactly one Form (with its one AppManager
// and one FormReader, inside frmReader) and nothing else: nothing is searched or loaded here. When the Reader is opened
// from the main menu, ReaderHost looks for reader_core_NNN.dll in the Flashdisk root and uses it; if there is none, or
// anything goes wrong, the built-in Reader (the same code) runs.
namespace ntAppsReader
{
    public class Loader
    {
        public static frmReader Main;
        public static void load()
        {
            try
            {
                // Safety valve: a file in the Flashdisk root (the Mac can put one there over USB) switches the reader off.
                if (File.Exists("\\Flashdisk\\reader_off.txt")) return;
                Log.Trim();
                Main = new frmReader(true);
                Hooks.MenuClick = new MenuHook(ReaderHost.TryCore);
                Log.W("loaded host " + Info.Version);
            }
            catch (Exception ex) { Log.E("load", ex); }
        }
    }

    internal static class ReaderHost
    {
        // Called on a menu click. True when a core file took over; false means the built-in Reader goes on.
        public static bool TryCore()
        {
            try
            {
                AddOns.Log = new LogFn(Log.W);
                Dictionary<string, string> found = AddOns.Latest("\\Flashdisk", "reader_core", null);
                if (!found.ContainsKey("reader_core")) { Log.W("no reader_core file; using built-in " + Info.Version); return false; }
                string path = found["reader_core"];
                string name = Path.GetFileName(path);
                if (AddOns.HasFailed(path)) { Log.W(name + " failed earlier in this run; using built-in " + Info.Version); return false; }
                Type t = AddOns.GetEntry(path);
                if (t == null) { Log.W("could not load " + name + "; using built-in " + Info.Version); return false; }
                Log.W("opening core " + name);
                if (!AddOns.Open(path, t)) { Log.W("core " + name + " failed to open; using built-in " + Info.Version); return false; }
                return true;
            }
            catch (Exception ex) { Log.E("TryCore", ex); return false; }
        }
    }
}
