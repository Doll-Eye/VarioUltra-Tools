using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

// Shared by every host that can run an add-on from a file (the Reader host and the Apps module). Compiled into each of
// them; it is small and stable on purpose, because changing it means another Software Update install.
//
// The agreed interface of an add-on file (see docs/MODULES.md):
//   file name   <stem>_NNN.dll in the Flashdisk root (the Reader's stem is reader_core, an app's stem is app_<name>);
//               the highest NNN of a stem wins; the assembly name must differ for every NNN
//   type        AddOn.Entry (public static class)
//   methods     public static void Open()      shows the add-on's own form (builds it the first time)
//               public static string Title()   the plain title for a list (optional; apps only)
// Nothing else is shared, so no type crosses the border and no version of the host can break an old add-on.
namespace AddOnLoader
{
    public delegate void LogFn(string message);

    public static class AddOns
    {
        public const string EntryType = "AddOn.Entry";
        public static LogFn Log;

        private static Dictionary<string, Type> loaded = new Dictionary<string, Type>();
        private static Dictionary<string, string> failed = new Dictionary<string, string>();

        private static void L(string m)
        {
            try { if (Log != null) Log(m); } catch (Exception) { }
        }

        // stem (lower case) -> path of the highest-numbered file. exactStem or stemPrefix selects the stems.
        public static Dictionary<string, string> Latest(string dir, string exactStem, string stemPrefix)
        {
            Dictionary<string, string> best = new Dictionary<string, string>();
            Dictionary<string, int> bestNum = new Dictionary<string, int>();
            try
            {
                foreach (string f in Directory.GetFiles(dir))
                {
                    try
                    {
                        string fn = Path.GetFileName(f).ToLower();
                        if (!fn.EndsWith(".dll")) continue;
                        string b = fn.Substring(0, fn.Length - 4);
                        int u = b.LastIndexOf('_');
                        if (u <= 0 || u >= b.Length - 1 || b.Length - u - 1 > 6) continue;
                        string digits = b.Substring(u + 1);
                        bool ok = true;
                        foreach (char c in digits) if (c < '0' || c > '9') { ok = false; break; }
                        if (!ok) continue;
                        string stem = b.Substring(0, u);
                        if (exactStem != null) { if (stem != exactStem) continue; }
                        else if (stemPrefix == null || !stem.StartsWith(stemPrefix) || stem.Length <= stemPrefix.Length) continue;
                        int n = int.Parse(digits);
                        if (!bestNum.ContainsKey(stem) || n > bestNum[stem]) { bestNum[stem] = n; best[stem] = f; }
                    }
                    catch (Exception) { }
                }
            }
            catch (Exception ex) { L("search " + dir + ": " + ex.GetType().Name + ": " + ex.Message); }
            return best;
        }

        public static bool HasFailed(string path) { return failed.ContainsKey(path.ToLower()); }

        public static void MarkFailed(string path, string why)
        {
            failed[path.ToLower()] = why;
            L("FAILED " + Path.GetFileName(path) + ": " + why + " (not tried again until the display restarts)");
        }

        // Loads the file once per run. Returns null (and remembers the failure) when anything is wrong.
        public static Type GetEntry(string path)
        {
            string key = path.ToLower();
            if (failed.ContainsKey(key)) return null;
            if (loaded.ContainsKey(key)) return loaded[key];
            try
            {
                Assembly asm = Assembly.LoadFrom(path);
                Type t = asm.GetType(EntryType, false);
                if (t == null) { MarkFailed(path, "no type " + EntryType); return null; }
                if (t.GetMethod("Open", BindingFlags.Public | BindingFlags.Static) == null) { MarkFailed(path, "no static Open method"); return null; }
                loaded[key] = t;
                L("loaded " + Path.GetFileName(path));
                return t;
            }
            catch (Exception ex) { MarkFailed(path, ex.GetType().Name + ": " + ex.Message); return null; }
        }

        // The add-on's title, or null when it has none.
        public static string Title(string path, Type t)
        {
            try
            {
                MethodInfo m = t.GetMethod("Title", BindingFlags.Public | BindingFlags.Static);
                if (m == null) return null;
                object r = m.Invoke(null, new object[0]);
                return r as string;
            }
            catch (Exception ex) { L("title of " + Path.GetFileName(path) + ": " + ex.GetType().Name + ": " + ex.Message); return null; }
        }

        // Runs Entry.Open(). False (and the file marked failed) when it throws.
        public static bool Open(string path, Type t)
        {
            try
            {
                MethodInfo m = t.GetMethod("Open", BindingFlags.Public | BindingFlags.Static);
                m.Invoke(null, new object[0]);
                return true;
            }
            catch (Exception ex)
            {
                Exception inner = ex.InnerException != null ? ex.InnerException : ex;
                MarkFailed(path, "Open: " + inner.GetType().Name + ": " + inner.Message);
                return false;
            }
        }
    }
}
