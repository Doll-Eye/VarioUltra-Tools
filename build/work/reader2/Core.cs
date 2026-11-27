using System;
using System.IO;
using System.Reflection;
using ReaderBody;

[assembly: AssemblyVersion("1.6.0.0")]

// The core: the same Reader code as the built-in copy, in an assembly that is named reader_core_NNN (the build script
// sets the name), so a newer core can be loaded beside an older one without restarting the display.
namespace AddOn
{
    public static class Entry
    {
        private static frmReader lib;

        public static string Title() { return "Reader"; }

        public static void Open()
        {
            string name = Assembly.GetExecutingAssembly().GetName().Name;
            Info.Source = name;
            Log.W("core Open: running " + Info.Label);
            if (lib == null) lib = new frmReader(false);
            lib.ShowLibrary();
        }
    }
}
