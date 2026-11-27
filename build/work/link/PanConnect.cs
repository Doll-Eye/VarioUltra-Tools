using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using DateTime = System.DateTime;

// Joins the iPhone's Bluetooth hotspot (recipe from docs/HOTSPOT.md). Self-contained: a host form (Book link,
// later the Reader) calls PanConnector.ConnectIfNeeded from a worker thread, never the UI thread.
namespace BookLink
{
    internal static class Native
    {
        [DllImport("coredll.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr h);
        [DllImport("coredll.dll", EntryPoint = "CreateEventW", SetLastError = true)]
        public static extern IntPtr CreateEvent(IntPtr sec, bool manual, bool initial, string name);
        [DllImport("coredll.dll", SetLastError = true)]
        public static extern bool EventModify(IntPtr h, int func);
        [DllImport("iphlpapi.dll", SetLastError = true)]
        public static extern int GetAdaptersInfo(IntPtr buf, ref int size);
        [DllImport("btdrt.dll", SetLastError = true)]
        public static extern int BthCreateACLConnection(ref long addr, out ushort handle);
        [DllImport("coredll.dll", EntryPoint = "PlaySoundW", SetLastError = true)]
        public static extern bool PlaySound(string name, IntPtr hmod, int flags);

        public const int SND_FILENAME = 0x20000;
        public const int SND_SYNC = 0;
        public const int EVENT_SET = 3;
    }

    internal class Adapter
    {
        public string Name = "", Description = "", Ip = "", Mask = "", Gateway = "";
    }

    internal static class Net
    {
        static string Ansi(IntPtr p, int len)
        {
            byte[] b = new byte[len];
            Marshal.Copy(p, b, 0, len);
            int n = 0; while (n < len && b[n] != 0) n++;
            return Encoding.ASCII.GetString(b, 0, n);
        }
        static IntPtr Add(IntPtr p, int off) { return new IntPtr(p.ToInt32() + off); }

        public static List<Adapter> Adapters()
        {
            List<Adapter> list = new List<Adapter>();
            IntPtr buf = IntPtr.Zero;
            try
            {
                int size = 0;
                Native.GetAdaptersInfo(IntPtr.Zero, ref size);
                if (size <= 0) return list;
                buf = Marshal.AllocHGlobal(size);
                int r = Native.GetAdaptersInfo(buf, ref size);
                if (r != 0) return list;
                IntPtr p = buf;
                int guard = 0;
                while (p != IntPtr.Zero && guard++ < 20)
                {
                    Adapter a = new Adapter();
                    a.Name = Ansi(Add(p, 8), 260);
                    a.Description = Ansi(Add(p, 268), 132);
                    a.Ip = Ansi(Add(p, 428 + 4), 16);
                    a.Mask = Ansi(Add(p, 428 + 20), 16);
                    a.Gateway = Ansi(Add(p, 468 + 4), 16);
                    list.Add(a);
                    p = new IntPtr(Marshal.ReadInt32(p));
                }
            }
            catch (Exception ex) { BLog.W("adapters: " + ex.GetType().Name + ": " + ex.Message); }
            finally { if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf); }
            return list;
        }

        // The PAN adapter's address when it has a real one, else null.
        public static string PanIp()
        {
            foreach (Adapter a in Adapters())
                if (a.Name.ToUpper().IndexOf("BTPAN") >= 0 && a.Ip != "" && a.Ip != "0.0.0.0" && !a.Ip.StartsWith("169.254.")) return a.Ip;
            return null;
        }
    }

    public static class Memory
    {
        public static bool Load(string File_, out long addr, out string name)
        {
            addr = 0; name = "";
            try
            {
                if (!File.Exists(File_)) return false;
                string txt;
                using (StreamReader sr = new StreamReader(File_)) txt = sr.ReadToEnd();
                string[] l = txt.Replace("\r", "").Split('\n');
                if (l.Length < 1 || l[0].Trim().Length == 0) return false;
                addr = Convert.ToInt64(l[0].Trim(), 16);
                name = l.Length > 1 ? l[1].Trim() : "";
                return addr != 0;
            }
            catch (Exception) { return false; }
        }
        public static void Save(string File_, long addr, string name)
        {
            try
            {
                if (!Directory.Exists("\\Flashdisk\\Reader")) Directory.CreateDirectory("\\Flashdisk\\Reader");
                using (StreamWriter sw = new StreamWriter(File_, false, Encoding.UTF8)) sw.Write(addr.ToString("X12") + "\r\n" + name + "\r\n");
            }
            catch (Exception ex) { BLog.W("remember failed: " + ex.Message); }
        }
    }


    public class PanConnector
    {
        public const string NapService = "{00001116-0000-1000-8000-00805F9B34FB}";
        public const string AssocRoot = "Comm\\BTPAN1\\Associations";

        public delegate void ProgressFn(string line);
        public ProgressFn OnProgress;       // called on the calling (worker) thread
        public volatile bool Cancel;        // set from another thread to give up waiting

        void Say(string s) { BLog.W(s); try { if (OnProgress != null) OnProgress(s); } catch (Exception) { } }

        // The PAN adapter's address if it already has one, else null.
        public static string ExistingAddress() { return Net.PanIp(); }

        // Uses an existing PAN address, else joins the iPhone remembered in rememberedFile
        // (first line the Bluetooth address in hex, second line its name; see Memory).
        // Returns true with the address, or false with the reason in error
        // ("no iPhone remembered" means the host must ask the user and call Memory.Save).
        public bool ConnectIfNeeded(string rememberedFile, out string address, out string error)
        {
            address = Net.PanIp(); error = "";
            if (address != null) { Say("Using existing address " + address); return true; }
            long a; string n;
            if (!Memory.Load(rememberedFile, out a, out n)) { error = "no iPhone remembered"; return false; }
            return ConnectTo(a, n == "" ? a.ToString("X12") : n, out address, out error);
        }

        public bool ConnectTo(long addr, string label, out string address, out string error)
        {
            error = ""; address = Net.PanIp();
            if (address != null) return true;
            addr = addr & 0xFFFFFFFFFFFFL;
            string keyName = ((int)((addr >> 32) & 0xFFFF)).ToString("x4") + ((uint)(addr & 0xFFFFFFFFL)).ToString("x8");
            Say("Joining " + label);
            WaitForBluetooth();
            if (Cancel) { error = "cancelled"; return false; }
            if (!WriteAssociation(keyName)) { error = "registry error"; return false; }
            try
            {
                long x = addr; ushort h = 0;
                int hr = Native.BthCreateACLConnection(ref x, out h);
                BLog.W("ACL connect 0x" + hr.ToString("x8") + " handle " + h);
            }
            catch (Exception ex) { BLog.W("acl: " + ex.GetType().Name); }
            Say(Signal() ? "Waiting for address, 3 min" : "Waiting for address (refresh failed), 3 min");
            DateTime end = DateTime.Now.AddSeconds(180);
            int polls = 0;
            while (!Cancel)
            {
                address = Net.PanIp();
                if (address != null) return true;
                if (DateTime.Now >= end) { error = "No address after 3 min. Is the iPhone's Bluetooth settings page open?"; return false; }
                if (++polls % 20 == 0) Signal();
                Thread.Sleep(3000);
            }
            error = "cancelled";
            return false;
        }

        bool WaitForBluetooth()
        {
            string last = null;
            DateTime end = DateTime.Now.AddSeconds(180);
            while (!Cancel)
            {
                string st;
                try { st = VarioLib.Bluetooth.State.ToString(); }
                catch (Exception ex) { st = "error " + ex.GetType().Name; }
                if (st != last) { last = st; if (st != "STACK_UP") Say("Waiting for Bluetooth (" + st + ")"); }
                if (st == "STACK_UP") return true;
                if (DateTime.Now >= end) { Say("Bluetooth not up after 3 min, going on"); return false; }
                Thread.Sleep(1000);
            }
            return false;
        }

        bool WriteAssociation(string keyName)
        {
            try
            {
                string path = AssocRoot + "\\" + keyName;
                RegistryKey existing = Registry.LocalMachine.OpenSubKey(path);
                bool created = existing == null;
                if (existing != null) existing.Close();
                RegistryKey k = Registry.LocalMachine.CreateSubKey(path);
                if (k == null) { Say("Registry key not created"); return false; }
                if (created)
                {
                    k.SetValue("Address", keyName);
                    k.SetValue("ServiceId", NapService);
                    k.SetValue("SSID", "PAN@" + keyName);
                    k.SetValue("Priority", 1);
                }
                k.Close();
                return true;
            }
            catch (Exception ex) { BLog.W("association: " + ex.GetType().Name + ": " + ex.Message); Say("Registry error: " + ex.Message); return false; }
        }

        static bool Signal()
        {
            IntPtr ev = IntPtr.Zero;
            try
            {
                ev = Native.CreateEvent(IntPtr.Zero, false, false, "system/events/bluetooth/pan/refresh");
                if (ev == IntPtr.Zero) return false;
                return Native.EventModify(ev, Native.EVENT_SET);
            }
            catch (Exception) { return false; }
            finally { if (ev != IntPtr.Zero) try { Native.CloseHandle(ev); } catch (Exception) { } }
        }

    }
}
