using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using nt;
using nt.StandardDialogs;
using DateTime = System.DateTime;

[assembly: AssemblyTitle("ntAppsHotspot")]
[assembly: AssemblyVersion("1.0.0.0")]

// Hotspot test: joins an iPhone's Bluetooth Personal Hotspot (PANU -> NAP) and fetches one page.
// Mechanism (docs/HOTSPOT.md): write HKLM\Comm\BTPAN1\Associations\<addr>, then either set
// OID_PAN_CONNECT through NDISUIO ("UIO1:", as btsvc.dll does) or, if that device does not exist,
// signal the PAN driver's named event "system/events/bluetooth/pan/refresh" so it runs an inquiry
// and connects to the associated device. Round 3: the key stays; the "Hotspot off" item removes it.
namespace ntAppsHotspot
{
    internal static class Log
    {
        public const string File_ = "\\Flashdisk\\hotspot_log.txt";
        private static object gate = new object();
        public static void W(string m)
        {
            lock (gate)
            {
                try
                {
                    try { if (File.Exists(File_) && new FileInfo(File_).Length > 400000) File.Delete(File_); } catch (Exception) { }
                    using (StreamWriter w = new StreamWriter(File_, true, Encoding.UTF8))
                        w.WriteLine(DateTime.Now.ToString("HH:mm:ss") + " " + m);
                }
                catch (Exception) { }
            }
        }
        public static void Start()
        {
            try { if (File.Exists(File_) && new FileInfo(File_).Length > 150000) File.Delete(File_); } catch (Exception) { }
        }
        public static void E(string where, Exception ex)
        {
            try { W(where + ": " + ex.GetType().Name + ": " + ex.Message); } catch (Exception) { }
        }
    }

    public class Loader
    {
        public static frmHotspot Main;
        public static void load()
        {
            // One form only (docs/MODULES.md, "one form per module at load"); valve first.
            try
            {
                if (File.Exists("\\Flashdisk\\hotspot_off.txt")) return;
                Main = new frmHotspot();
            }
            catch (Exception) { }
        }
    }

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
        [DllImport("btdrt.dll", SetLastError = true)]
        public static extern int BthCloseConnection(ushort handle);
        [DllImport("coredll.dll", EntryPoint = "PlaySoundW", SetLastError = true)]
        public static extern bool PlaySound(string name, IntPtr hmod, int flags);
        [DllImport("iphlpapi.dll", SetLastError = true)]
        public static extern int GetIfEntry(IntPtr row);

        public const int SND_FILENAME = 0x20000;
        public const int SND_SYNC = 0;
        public const int EVENT_SET = 3;
    }

    internal class Adapter
    {
        public string Name = "", Description = "", Ip = "", Mask = "", Gateway = "", Dhcp = "";
        public int DhcpEnabled, Index;
        public override string ToString()
        {
            return Name + " (" + Description + ") ip=" + Ip + " mask=" + Mask + " gw=" + Gateway + " dhcp=" + DhcpEnabled + " server=" + Dhcp;
        }
    }

    internal static class Net
    {
        // IP_ADAPTER_INFO offsets (32-bit): Next 0, AdapterName 8 (260), Description 268 (132),
        // DhcpEnabled 420, IpAddressList 428 (Next, IpAddress[16] at +4, IpMask[16] at +20),
        // GatewayList 468, DhcpServer 508.
        static string Ansi(IntPtr p, int len)
        {
            byte[] b = new byte[len];
            Marshal.Copy(p, b, 0, len);
            int n = 0; while (n < len && b[n] != 0) n++;
            return Encoding.ASCII.GetString(b, 0, n);
        }
        static IntPtr Add(IntPtr p, int off) { return new IntPtr(p.ToInt32() + off); }

        public static List<Adapter> Adapters(out string err)
        {
            err = null;
            List<Adapter> list = new List<Adapter>();
            IntPtr buf = IntPtr.Zero;
            try
            {
                int size = 0;
                int r = Native.GetAdaptersInfo(IntPtr.Zero, ref size);
                if (size <= 0) { err = "GetAdaptersInfo size " + r; return list; }
                buf = Marshal.AllocHGlobal(size);
                r = Native.GetAdaptersInfo(buf, ref size);
                if (r != 0) { err = "GetAdaptersInfo error " + r; return list; }
                IntPtr p = buf;
                int guard = 0;
                while (p != IntPtr.Zero && guard++ < 20)
                {
                    Adapter a = new Adapter();
                    a.Name = Ansi(Add(p, 8), 260);
                    a.Description = Ansi(Add(p, 268), 132);
                    a.DhcpEnabled = Marshal.ReadInt32(Add(p, 420));
                    a.Index = Marshal.ReadInt32(Add(p, 412));
                    a.Ip = Ansi(Add(p, 428 + 4), 16);
                    a.Mask = Ansi(Add(p, 428 + 20), 16);
                    a.Gateway = Ansi(Add(p, 468 + 4), 16);
                    a.Dhcp = Ansi(Add(p, 508 + 4), 16);
                    list.Add(a);
                    p = new IntPtr(Marshal.ReadInt32(p));
                }
            }
            catch (Exception ex) { err = ex.GetType().Name + ": " + ex.Message; }
            finally { if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf); }
            return list;
        }

        public static Adapter Pan(List<Adapter> l)
        {
            foreach (Adapter a in l)
                if (a.Name.ToUpper().IndexOf("BTPAN") >= 0) return a;
            return null;
        }
    }

    internal static class Reg
    {
        public static string Needle = "";
        static int lines, maxLines;

        static string Fmt(object v)
        {
            try
            {
                if (v == null) return "(null)";
                byte[] b = v as byte[];
                if (b != null)
                {
                    StringBuilder sb = new StringBuilder("binary[" + b.Length + "] ");
                    for (int i = 0; i < b.Length && i < 64; i++) sb.Append(b[i].ToString("x2"));
                    if (b.Length > 64) sb.Append("...");
                    return sb.ToString();
                }
                string[] m = v as string[];
                if (m != null) return "multi[" + string.Join(" | ", m) + "]";
                if (v is int) return "dword " + (int)v + " (0x" + ((int)v).ToString("x") + ")";
                string t = v.ToString();
                if (t.Length > 200) t = t.Substring(0, 200) + "...";
                return "string \"" + t + "\"";
            }
            catch (Exception ex) { return "(format error " + ex.Message + ")"; }
        }

        public static string Show(object v) { return Fmt(v); }

        static void Line(string s)
        {
            if (lines++ < maxLines) Log.W(s);
            else if (lines == maxLines + 1) Log.W("(registry dump line limit reached)");
        }

        public static void Dump(string path, int depth, int limit)
        {
            lines = 0; maxLines = limit;
            try
            {
                RegistryKey k = Registry.LocalMachine.OpenSubKey(path);
                if (k == null) { Log.W("reg HKLM\\" + path + ": not present"); return; }
                Walk(k, path, depth);
                k.Close();
                Log.W("reg dump of HKLM\\" + path + " done, " + lines + " lines");
            }
            catch (Exception ex) { Log.E("reg dump " + path, ex); }
        }

        static void Walk(RegistryKey k, string path, int depth)
        {
            string mark = (Needle.Length > 0 && path.ToLower().IndexOf(Needle) >= 0) ? "   <== iPhone address in key name" : "";
            Line("[" + path + "]" + mark);
            try
            {
                foreach (string vn in k.GetValueNames())
                {
                    string f = Fmt(k.GetValue(vn));
                    string m2 = (Needle.Length > 0 && f.ToLower().IndexOf(Needle) >= 0) ? "   <== iPhone address in value" : "";
                    Line("  " + (vn == "" ? "(default)" : vn) + " = " + f + m2);
                }
            }
            catch (Exception ex) { Log.E("reg values " + path, ex); }
            if (depth <= 0) return;
            try
            {
                foreach (string sn in k.GetSubKeyNames())
                {
                    RegistryKey c = null;
                    try { c = k.OpenSubKey(sn); } catch (Exception) { }
                    if (c == null) { Line("[" + path + "\\" + sn + "] cannot open"); continue; }
                    Walk(c, path + "\\" + sn, depth - 1);
                    c.Close();
                }
            }
            catch (Exception ex) { Log.E("reg subkeys " + path, ex); }
        }
    }

    // Everything here runs on the worker thread. Report() hands lines to the form.
    internal class Test
    {
        public const string NapService = "{00001116-0000-1000-8000-00805F9B34FB}";
        public const string AssocRoot = "Comm\\BTPAN1\\Associations";
        public delegate void ReportFn(string line, bool final);

        long addr;
        string label;
        ReportFn report;
        string keyName;
        bool createdKey;

        public Test(long address, string name, ReportFn fn)
        {
            addr = address & 0xFFFFFFFFFFFFL;
            label = name;
            report = fn;
            keyName = ((int)((addr >> 32) & 0xFFFF)).ToString("x4") + ((uint)(addr & 0xFFFFFFFFL)).ToString("x8");
        }

        void Say(string s) { Log.W(s); try { report(s, false); } catch (Exception) { } }

        public static ushort aclHandle;
        public static bool aclOpen;
        static string lastKey = "";

        static string PanTcpip()
        {
            // HKLM\Comm\BTPAN1\Parms\TCPIP values of interest (the DHCP lease the driver stores).
            StringBuilder sb = new StringBuilder();
            try
            {
                RegistryKey k = Registry.LocalMachine.OpenSubKey("Comm\\BTPAN1\\Parms\\TCPIP");
                if (k == null) return "TCPIP key not present";
                string[] names = new string[] { "DhcpIPAddress", "DhcpSubnetMask", "LeaseObtainedHigh", "LeaseObtainedLow" };
                foreach (string n in names) sb.Append(n + "=" + Reg.Show(k.GetValue(n)) + "; ");
                k.Close();
            }
            catch (Exception ex) { sb.Append("TCPIP read error " + ex.GetType().Name + ": " + ex.Message); }
            return sb.ToString();
        }

        static string AllAdapters(out Adapter pan)
        {
            string err;
            List<Adapter> l = Net.Adapters(out err);
            pan = Net.Pan(l);
            StringBuilder sb = new StringBuilder();
            if (err != null) sb.Append("[" + err + "] ");
            if (l.Count == 0) sb.Append("no adapters");
            foreach (Adapter a in l) sb.Append("{" + a + " " + OperStatus(a.Index) + "} ");
            return sb.ToString();
        }

        // Waits for the Bluetooth stack (up to 3 min, polling each second). Returns true when STACK_UP.
        bool WaitForBluetooth()
        {
            string last = null;
            DateTime end = DateTime.Now.AddSeconds(180);
            DateTime started = DateTime.Now;
            int sec = 0;
            while (true)
            {
                string st;
                try { st = VarioLib.Bluetooth.State.ToString(); }
                catch (Exception ex) { st = "error " + ex.GetType().Name; }
                if (st != last)
                {
                    Log.W("bluetooth state " + st + " after " + (int)(DateTime.Now - started).TotalSeconds + " s");
                    last = st;
                    if (st != "STACK_UP") Say("Waiting for Bluetooth (" + st + ")");
                }
                if (st == "STACK_UP") { Say("Bluetooth is up"); return true; }
                if (DateTime.Now >= end) { Say("Bluetooth not up after 3 min (" + st + "), going on anyway"); return false; }
                if (sec > 0 && sec % 30 == 0) Say("Waiting for Bluetooth, " + sec + " s");
                Thread.Sleep(1000);
                sec++;
            }
        }

        public void Run()
        {
            string result = "Test ended";
            bool success = false;
            try
            {
                Log.Start();
                Log.W("---- round 3 start, device " + label + " addr " + keyName);
                Log.W("device clock " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " (utc " + DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss") + ")");
                Reg.Needle = keyName.ToLower();
                lastKey = keyName;

                // 1. Wait for the Bluetooth stack.
                WaitForBluetooth();

                Log.W("== HKLM\\Comm\\BTPAN1");
                Reg.Dump("Comm\\BTPAN1", 8, 400);

                // 2. Association, baseband connection, wake the PAN driver. The association stays.
                if (!WriteAssociation()) { result = "Failed: could not write association"; return; }
                OpenAcl();
                Connect();

                // 3. Wait up to 3 min for an address, polling every 3 s.
                Say("Waiting for address, 3 min");
                Adapter pan = null;
                DateTime end = DateTime.Now.AddSeconds(180);
                string lastA = null, lastT = null;
                int polls = 0;
                while (true)
                {
                    Adapter p;
                    string a = AllAdapters(out p);
                    string t = PanTcpip();
                    if (a != lastA) { Log.W("adapters: " + a); lastA = a; }
                    if (t != lastT) { Log.W("tcpip: " + t); lastT = t; }
                    if (p != null && p.Ip != "" && p.Ip != "0.0.0.0" && !p.Ip.StartsWith("169.254.")) { pan = p; break; }
                    if (DateTime.Now >= end) break;
                    polls++;
                    if (polls % 10 == 0) Log.W("still waiting, " + (polls * 3) + " s");
                    Thread.Sleep(3000);
                }
                if (pan == null)
                {
                    result = "No address after 3 min (association left in place; use Hotspot off)";
                    return;
                }
                success = true;
                Say("Address " + pan.Ip + " gateway " + pan.Gateway);
                result = "Address " + pan.Ip + " gw " + pan.Gateway + ", page: " + Fetch();
            }
            catch (Exception ex) { Log.E("run", ex); result = "Error: " + ex.GetType().Name + ": " + ex.Message; }
            finally
            {
                Log.W("result: " + result);
                try { report(result, true); } catch (Exception) { }
                Beep(success);
            }
        }

        // "Hotspot off": removes the association(s), wakes the PAN driver, closes our ACL handle.
        public static string Off()
        {
            string r = "Hotspot off:";
            try
            {
                RegistryKey root = Registry.LocalMachine.OpenSubKey(AssocRoot, true);
                if (root == null) { r += " no associations"; }
                else
                {
                    string[] subs = root.GetSubKeyNames();
                    foreach (string sn in subs)
                    {
                        try { root.DeleteSubKey(sn, false); Log.W("off: association " + sn + " removed"); }
                        catch (Exception ex) { Log.E("off delete " + sn, ex); }
                    }
                    root.Close();
                    r += " removed " + subs.Length;
                }
            }
            catch (Exception ex) { Log.E("off", ex); r += " error " + ex.GetType().Name; }
            try { Signal(); } catch (Exception ex) { Log.E("off signal", ex); }
            try
            {
                if (aclOpen)
                {
                    aclOpen = false;
                    int hr = Native.BthCloseConnection(aclHandle);
                    Log.W("off: ACL close handle " + aclHandle + ": result 0x" + hr.ToString("x8"));
                }
            }
            catch (Exception ex) { Log.E("off acl", ex); }
            Log.W(r);
            return r;
        }

        // Plays the display's own OK.WAV or ERR.WAV; logs the outcome.
        void Beep(bool ok)
        {
            try
            {
                string f = "\\VarioUltra\\Beep\\" + (ok ? "OK.WAV" : "ERR.WAV");
                bool r = Native.PlaySound(f, IntPtr.Zero, Native.SND_FILENAME | Native.SND_SYNC);
                Log.W("PlaySound " + f + " -> " + r + " error " + Marshal.GetLastWin32Error());
            }
            catch (Exception ex) { Log.E("playsound", ex); }
        }

        // MIB_IFROW: wszName[256] at 0, dwIndex 512, dwType 516, dwMtu 520, dwSpeed 524,
        // dwPhysAddrLen 528, bPhysAddr[8] 532, dwAdminStatus 540, dwOperStatus 544.
        static string OperStatus(int index)
        {
            IntPtr row = IntPtr.Zero;
            try
            {
                row = Marshal.AllocHGlobal(1024);
                Marshal.Copy(new byte[1024], 0, row, 1024);
                Marshal.WriteInt32(row, 512, index);
                int r = Native.GetIfEntry(row);
                if (r != 0) return "ifentry error " + r;
                return "type=" + Marshal.ReadInt32(row, 516) + " admin=" + Marshal.ReadInt32(row, 540) + " oper=" + Marshal.ReadInt32(row, 544) + " speed=" + Marshal.ReadInt32(row, 524);
            }
            catch (Exception ex) { return "ifentry n/a (" + ex.GetType().Name + ")"; }
            finally { if (row != IntPtr.Zero) Marshal.FreeHGlobal(row); }
        }

        bool WriteAssociation()
        {
            try
            {
                string path = AssocRoot + "\\" + keyName;
                RegistryKey existing = Registry.LocalMachine.OpenSubKey(path);
                if (existing != null) { existing.Close(); createdKey = false; Log.W("association key already there; values kept"); }
                else createdKey = true;
                RegistryKey k = Registry.LocalMachine.CreateSubKey(path);
                if (k == null) { Say("CreateSubKey returned null"); return false; }
                if (createdKey)
                {
                    // Same value names and types btd.dll reads (Address string < 0x208 bytes, SSID string,
                    // Priority DWORD, ServiceId string): found in the association reader at 0xc07547ac.
                    k.SetValue("Address", keyName);
                    k.SetValue("ServiceId", NapService);
                    k.SetValue("SSID", "PAN@" + keyName);
                    k.SetValue("Priority", 1);
                    Log.W("wrote HKLM\\" + path + ": Address(sz)=" + keyName + " ServiceId(sz)=" + NapService + " SSID(sz)=PAN@" + keyName + " Priority(dword)=1");
                }
                k.Close();
                Say("Association written");
                // Read it back.
                RegistryKey r = Registry.LocalMachine.OpenSubKey(path);
                if (r == null) Log.W("read back: key not found");
                else
                {
                    foreach (string vn in r.GetValueNames())
                    {
                        object v = r.GetValue(vn);
                        Log.W("read back: " + vn + " = " + (v == null ? "(null)" : v.GetType().Name + " " + v));
                    }
                    r.Close();
                }
                return true;
            }
            catch (Exception ex) { Log.E("association", ex); Say("Registry error: " + ex.Message); return false; }
        }

        // Baseband (ACL) connection to the phone, kept until "Hotspot off".
        void OpenAcl()
        {
            try
            {
                long a = addr;
                ushort h = 0;
                int hr = Native.BthCreateACLConnection(ref a, out h);
                int le = Marshal.GetLastWin32Error();
                Say("ACL connect: result 0x" + hr.ToString("x8") + " handle " + h + " lasterror " + le);
                if (hr == 0) { aclHandle = h; aclOpen = true; }
            }
            catch (Exception ex) { Log.E("acl connect", ex); Say("ACL connect error: " + ex.GetType().Name); }
        }

        // Sets the PAN driver's refresh event: it re-reads the associations and dials.
        static bool Signal()
        {
            IntPtr ev = IntPtr.Zero;
            try
            {
                ev = Native.CreateEvent(IntPtr.Zero, false, false, "system/events/bluetooth/pan/refresh");
                if (ev == IntPtr.Zero) { Log.W("Refresh event error " + Marshal.GetLastWin32Error()); return false; }
                bool set = Native.EventModify(ev, Native.EVENT_SET);
                Log.W(set ? "PAN refresh signalled" : "Refresh signal failed " + Marshal.GetLastWin32Error());
                return set;
            }
            catch (Exception ex) { Log.E("refresh", ex); return false; }
            finally { if (ev != IntPtr.Zero) try { Native.CloseHandle(ev); } catch (Exception) { } }
        }

        void Connect()
        {
            // The iPhone must be discoverable (Bluetooth settings open): the driver runs an inquiry first.
            Say(Signal() ? "PAN refresh signalled" : "PAN refresh failed");
        }

        // Hard 15 s limit: the request runs on its own thread and is aborted if it overruns.
        string Fetch()
        {
            Say("Fetching captive.apple.com");
            string outcome = "timed out after 15 s";
            HttpWebRequest req = null;
            ManualResetEvent done = new ManualResetEvent(false);
            string[] box = new string[1];
            try
            {
                req = (HttpWebRequest)WebRequest.Create("http://captive.apple.com/hotspot-detect.html");
                req.Timeout = 15000;
                req.ReadWriteTimeout = 15000;
                req.KeepAlive = false;
                HttpWebRequest r = req;
                Thread t = new Thread(delegate()
                {
                    try
                    {
                        using (HttpWebResponse resp = (HttpWebResponse)r.GetResponse())
                        using (StreamReader sr = new StreamReader(resp.GetResponseStream()))
                        {
                            char[] c = new char[2048];
                            int n = sr.Read(c, 0, c.Length);
                            string body = new string(c, 0, n < 0 ? 0 : n);
                            Log.W("http " + (int)resp.StatusCode + " body: " + body.Replace("\r", " ").Replace("\n", " "));
                            box[0] = body.IndexOf("Success") >= 0 ? "Success" : "HTTP " + (int)resp.StatusCode + ", no Success (captive page?)";
                        }
                    }
                    catch (WebException wex) { box[0] = "Web error " + wex.Status + ": " + wex.Message; Log.E("http", wex); }
                    catch (Exception ex) { box[0] = ex.GetType().Name + ": " + ex.Message; Log.E("http", ex); }
                    finally { try { done.Set(); } catch (Exception) { } }
                });
                t.IsBackground = true;
                t.Start();
                if (done.WaitOne(16000, false)) outcome = box[0] ?? "no result";
                else { try { req.Abort(); } catch (Exception) { } }
            }
            catch (Exception ex) { Log.E("fetch", ex); outcome = ex.GetType().Name + ": " + ex.Message; }
            return outcome;
        }
    }


    // Accepts every certificate but logs the problem code (test only; the caller restores the policy).
    internal class LogAllPolicy : ICertificatePolicy
    {
        public int LastProblem;
        public bool CheckValidationResult(ServicePoint sp, System.Security.Cryptography.X509Certificates.X509Certificate cert, WebRequest req, int problem)
        {
            LastProblem = problem;
            string subj = "?";
            try { if (cert != null) subj = cert.GetName() + " / issuer " + cert.GetIssuerName(); } catch (Exception) { }
            Log.W("  certificate problem code 0x" + ((uint)problem).ToString("x8") + " (" + problem + ") for " + subj);
            return true;
        }
    }

    // "Secure page test": HTTPS fetches over the already-connected hotspot. Runs on a worker thread.
    internal class Secure
    {
        Test.ReportFn report;
        public Secure(Test.ReportFn fn) { report = fn; }
        void Say(string s) { Log.W(s); try { report(s, false); } catch (Exception) { } }

        [DllImport("crypt32.dll", EntryPoint = "CertOpenSystemStoreW", SetLastError = true)]
        static extern IntPtr CertOpenSystemStore(IntPtr prov, string name);
        [DllImport("crypt32.dll", SetLastError = true)]
        static extern IntPtr CertEnumCertificatesInStore(IntPtr store, IntPtr prev);
        [DllImport("crypt32.dll", SetLastError = true)]
        static extern bool CertCloseStore(IntPtr store, int flags);

        static string Chain(Exception ex)
        {
            StringBuilder sb = new StringBuilder();
            int n = 0;
            while (ex != null && n++ < 8)
            {
                sb.Append("[" + ex.GetType().FullName + ": " + ex.Message);
                WebException w = ex as WebException;
                if (w != null) sb.Append(" status=" + w.Status);
                sb.Append("] ");
                ex = ex.InnerException;
            }
            return sb.ToString();
        }

        static void RootStore()
        {
            try
            {
                IntPtr st = CertOpenSystemStore(IntPtr.Zero, "ROOT");
                if (st == IntPtr.Zero) { Log.W("ROOT store open failed, error " + Marshal.GetLastWin32Error()); }
                else
                {
                    int n = 0;
                    IntPtr c = IntPtr.Zero;
                    while (n < 2000)
                    {
                        c = CertEnumCertificatesInStore(st, c);
                        if (c == IntPtr.Zero) break;
                        n++;
                    }
                    Log.W("ROOT system store holds " + n + " certificates");
                    CertCloseStore(st, 0);
                }
            }
            catch (Exception ex) { Log.W("ROOT store (crypt32) " + Chain(ex)); }
            try
            {
                RegistryKey k = Registry.LocalMachine.OpenSubKey("Software\\Microsoft\\SystemCertificates\\ROOT\\Certificates");
                if (k == null) Log.W("registry ROOT\\Certificates not present");
                else { Log.W("registry ROOT\\Certificates holds " + k.GetSubKeyNames().Length + " subkeys"); k.Close(); }
            }
            catch (Exception ex) { Log.W("ROOT registry " + Chain(ex)); }
        }

        // One request with a 20 s limit. Returns status code (0 if none), body start, exception text (or null), and web status.
        static int Get(string url, out string body, out string err, out WebExceptionStatus ws)
        {
            string b = "", e = null;
            int code = 0;
            WebExceptionStatus st = WebExceptionStatus.Success;
            ManualResetEvent done = new ManualResetEvent(false);
            HttpWebRequest req = null;
            try
            {
                req = (HttpWebRequest)WebRequest.Create(url);
                req.Timeout = 20000;
                req.ReadWriteTimeout = 20000;
                req.KeepAlive = false;
                HttpWebRequest r = req;
                int[] cb = new int[1];
                string[] bb = new string[2];
                WebExceptionStatus[] sb2 = new WebExceptionStatus[1];
                Thread t = new Thread(delegate()
                {
                    try
                    {
                        HttpWebResponse resp = null;
                        try { resp = (HttpWebResponse)r.GetResponse(); }
                        catch (WebException wex)
                        {
                            sb2[0] = wex.Status;
                            resp = wex.Response as HttpWebResponse;
                            if (resp == null) throw;
                            bb[1] = "HTTP error status " + (int)resp.StatusCode + " (TLS worked): " + wex.Message;
                        }
                        cb[0] = (int)resp.StatusCode;
                        using (resp)
                        using (StreamReader sr = new StreamReader(resp.GetResponseStream()))
                        {
                            char[] c = new char[4000];
                            int n = sr.Read(c, 0, c.Length);
                            bb[0] = new string(c, 0, n < 0 ? 0 : n);
                        }
                    }
                    catch (WebException wex2) { sb2[0] = wex2.Status; bb[1] = Chain(wex2); }
                    catch (Exception ex) { bb[1] = Chain(ex); }
                    finally { try { done.Set(); } catch (Exception) { } }
                });
                t.IsBackground = true;
                t.Start();
                if (done.WaitOne(21000, false))
                {
                    code = cb[0]; b = bb[0] ?? ""; st = sb2[0];
                    if (code == 0) e = bb[1] ?? "no result";
                    else if (bb[1] != null) Log.W("  " + bb[1]);
                }
                else { try { req.Abort(); } catch (Exception) { } e = "timed out after 20 s"; st = WebExceptionStatus.Timeout; }
            }
            catch (Exception ex) { e = Chain(ex); }
            body = b; err = e; ws = st;
            return code;
        }

        static bool TrustProblem(string err, WebExceptionStatus ws)
        {
            if (ws == WebExceptionStatus.TrustFailure || ws == WebExceptionStatus.SecureChannelFailure) return true;
            if (err == null) return false;
            string l = err.ToLower();
            return l.IndexOf("certif") >= 0 || l.IndexOf("trust") >= 0 || l.IndexOf("secure channel") >= 0 || l.IndexOf("ssl") >= 0;
        }

        static string Head(string b)
        {
            if (b == null) return "";
            if (b.Length > 200) b = b.Substring(0, 200);
            return b.Replace("\r", " ").Replace("\n", " ");
        }

        static string Json(string b, string key)
        {
            int i = b.IndexOf("\"" + key + "\"");
            if (i < 0) return "?";
            i = b.IndexOf(':', i);
            if (i < 0) return "?";
            i++;
            while (i < b.Length && (b[i] == ' ' || b[i] == '"')) i++;
            int j = i;
            while (j < b.Length && b[j] != '"' && b[j] != ',' && b[j] != '}') j++;
            return b.Substring(i, j - i);
        }

        // Returns the summary word for one URL.
        string One(string name, string url)
        {
            Log.W("--- " + url);
            string body, err; WebExceptionStatus ws;
            int code = Get(url, out body, out err, out ws);
            string summary;
            if (code != 0)
            {
                Log.W("  status " + code + " body: " + Head(body));
                summary = "OK " + code;
                if (url.IndexOf("howsmyssl") >= 0) { string tv = Json(body, "tls_version"), rt = Json(body, "rating"); Log.W("  tls_version " + tv + " rating " + rt); summary = "OK " + code + " " + tv + " " + rt; }
            }
            else
            {
                Log.W("  failed (status " + ws + "): " + err);
                if (url.StartsWith("https") && TrustProblem(err, ws))
                {
                    ICertificatePolicy old = ServicePointManager.CertificatePolicy;
                    LogAllPolicy lp = new LogAllPolicy();
                    string b2, e2; WebExceptionStatus w2;
                    int c2;
                    try
                    {
                        ServicePointManager.CertificatePolicy = lp;
                        Log.W("  retry accepting all certificates (test only)");
                        c2 = Get(url, out b2, out e2, out w2);
                    }
                    finally { try { ServicePointManager.CertificatePolicy = old; } catch (Exception) { } }
                    if (c2 != 0)
                    {
                        Log.W("  retry status " + c2 + " body: " + Head(b2) + " (problem code 0x" + ((uint)lp.LastProblem).ToString("x8") + ")");
                        summary = "failed, trust; works if unchecked " + c2 + " (old roots)";
                        if (url.IndexOf("howsmyssl") >= 0) { string tv = Json(b2, "tls_version"); Log.W("  tls_version " + tv + " rating " + Json(b2, "rating")); summary = summary + " " + tv; }
                    }
                    else { Log.W("  retry failed (status " + w2 + "): " + e2); summary = "failed, trust, and also unchecked (old TLS?)"; }
                }
                else summary = "failed, " + (ws == WebExceptionStatus.Timeout ? "timeout" : ws.ToString());
            }
            string line = name + ": " + summary;
            Say(line);
            return summary;
        }

        public void Run()
        {
            bool ok = false;
            string final = "Secure page test finished";
            try
            {
                Log.W("=== Secure page test, device clock " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                string err;
                Adapter pan = Net.Pan(Net.Adapters(out err));
                if (pan == null || pan.Ip == "" || pan.Ip == "0.0.0.0" || pan.Ip.StartsWith("169.254."))
                {
                    Log.W("no BTPAN1 address");
                    final = "Connect to iPhone first";
                    try { report(final, true); } catch (Exception) { }
                    return;
                }
                Log.W("BTPAN1 " + pan);
                Reg.Needle = "";
                Reg.Dump("System\\CurrentControlSet\\Control\\SecurityProviders\\SCHANNEL", 6, 120);
                Reg.Dump("Comm\\SecurityProviders\\SCHANNEL", 6, 120);
                RootStore();
                string[,] urls = new string[,] {
                    { "howsmyssl", "https://www.howsmyssl.com/a/check" },
                    { "example.com", "https://example.com/" },
                    { "gutenberg", "https://www.gutenberg.org/" },
                    { "bookshare", "https://api.bookshare.org/v2/" },
                    { "anthropic", "https://api.anthropic.com/" },
                    { "neverssl", "http://neverssl.com/" } };
                for (int i = 0; i < urls.GetLength(0); i++)
                {
                    string s = "failed, exception";
                    try { s = One(urls[i, 0], urls[i, 1]); }
                    catch (Exception ex) { Log.W("request error " + Chain(ex)); Say(urls[i, 0] + ": failed, exception"); }
                    if (urls[i, 0] == "example.com" && s.StartsWith("OK")) ok = true;
                }
            }
            catch (Exception ex) { Log.W("secure test error " + Chain(ex)); final = "Secure page test error"; }
            try
            {
                string f = "\\VarioUltra\\Beep\\" + (ok ? "OK.WAV" : "ERR.WAV");
                bool r = Native.PlaySound(f, IntPtr.Zero, Native.SND_FILENAME | Native.SND_SYNC);
                Log.W("PlaySound " + f + " -> " + r);
            }
            catch (Exception ex) { Log.W("playsound " + Chain(ex)); }
            try { report(ok ? "Secure test done: example.com worked" : "Secure test done: example.com failed", true); } catch (Exception) { }
        }
    }

    // Second menu item: AppManager holds one item per form, so "Hotspot off" has its own small form.
    internal class Row
    {
        public string Text;
        public int Kind; // 0 info, 1 connect, 2 off, 3 device
        public long Addr;
        public Row(string t, int k, long a) { Text = t; Kind = k; Addr = a; }
        public override string ToString() { return Text; }
    }

    public class frmHotspot : Form
    {
        private AppManager appManager;
        private FormReader formReader;
        private nt.Controls.ListBox list;
        private volatile bool running;
        private Queue<string> pending = new Queue<string>();
        private int mode; // 0 choices, 1 devices, 2 results

        public frmHotspot()
        {
            this.Text = "frmHotspot";
            this.WindowState = FormWindowState.Maximized;

            list = new nt.Controls.ListBox();
            list.Name = "HotspotList";
            list.Location = new Point(0, 0);
            list.Size = new Size(200, 200);
            this.Controls.Add(list);

            appManager = new AppManager(this);
            appManager.AddMenuItem("Hotspot test");
            appManager.On_MenuItemClick += new AppManager.On_MenuItemClickEventHandler(OnMenuItem);

            formReader = new FormReader(this);
            formReader.ON_DeviceKey += new FormReader.ON_DeviceKeyEventHandler(OnKey);
        }

        private void OnMenuItem(MenuItem mi)
        {
            try
            {
                if (!this.Visible) this.Show();
                this.BringToFront();
                if (!running) FillChoices();
                formReader.SetInitialFocus(list);
                list.Focus();
            }
            catch (Exception ex) { Log.E("menu", ex); }
        }

        private void FillChoices()
        {
            mode = 0;
            list.BeginUpdate();
            list.Items.Clear();
            list.Items.Add(new Row("Connect to iPhone", 1, 0));
            list.Items.Add(new Row("Hotspot off", 2, 0));
            list.Items.Add(new Row("Secure page test", 4, 0));
            list.EndUpdate();
            list.SelectedIndex = 0;
        }

        private void FillDevices()
        {
            mode = 1;
            list.BeginUpdate();
            list.Items.Clear();
            int n = 0;
            try
            {
                Log.W("bluetooth state " + VarioLib.Bluetooth.State);
                foreach (KeyValuePair<long, VarioLib.Bluetooth.BluetoothDevice> kv in VarioLib.Bluetooth.Devices)
                {
                    VarioLib.Bluetooth.BluetoothDevice d = kv.Value;
                    if (d == null || !d.Trusted) continue;
                    string nm = d.Name;
                    if (nm == null || nm == "") nm = kv.Key.ToString("X12");
                    list.Items.Add(new Row(nm, 3, kv.Key));
                    n++;
                }
            }
            catch (Exception ex) { Log.E("devices", ex); list.Items.Add(new Row("Cannot read paired devices: " + ex.Message, 0, 0)); }
            if (list.Items.Count == 0) list.Items.Add(new Row("No paired devices", 0, 0));
            list.EndUpdate();
            list.SelectedIndex = 0;
        }

        private void OnKey(FormReader.clsControl c, Keyboard.clsDeviceKeys ie, ref bool consumed)
        {
            try
            {
                if (ie.IsCommand(Keyboard.Commands.Button_ActivateCancelButton))
                {
                    consumed = true;
                    this.Hide();
                }
                else if (ie.IsCommand(Keyboard.Commands.Button_ActivateDefaultButton))
                {
                    consumed = true;
                    if (running) { MsgBox.ShowHint("Test still running", MsgBox.enHintType.hint); return; }
                    if (mode == 2) { FillChoices(); return; }
                    int i = list.SelectedIndex;
                    if (i < 0 || i >= list.Items.Count) return;
                    Row r = list.Items[i] as Row;
                    if (r == null) return;
                    if (r.Kind == 1) FillDevices();
                    else if (r.Kind == 2) DoOff();
                    else if (r.Kind == 3) Start(r.Addr, r.Text);
                    else if (r.Kind == 4) StartSecure();
                }
            }
            catch (Exception ex) { Log.E("key", ex); }
        }

        private void DoOff()
        {
            mode = 2;
            string r = "Hotspot off";
            try { r = Test.Off(); Log.W("menu: " + r); }
            catch (Exception ex) { Log.E("off", ex); r = "Hotspot off failed"; }
            list.Items.Clear();
            list.Items.Add(new Row(r + " (Enter: list)", 0, 0));
            list.SelectedIndex = 0;
            MsgBox.ShowHint(r, MsgBox.enHintType.hint);
        }

        private void Start(long addr, string name)
        {
            running = true;
            mode = 2;
            list.Items.Clear();
            list.Items.Add(new Row("Joining " + name, 0, 0));
            list.SelectedIndex = 0;
            Test t = new Test(addr, name, new Test.ReportFn(FromWorker));
            Thread th = new Thread(new ThreadStart(t.Run));
            th.IsBackground = true;
            th.Start();
        }

        private void StartSecure()
        {
            running = true;
            mode = 2;
            list.Items.Clear();
            list.Items.Add(new Row("Secure page test", 0, 0));
            list.SelectedIndex = 0;
            Secure t = new Secure(new Test.ReportFn(FromWorker));
            Thread th = new Thread(new ThreadStart(t.Run));
            th.IsBackground = true;
            th.Start();
        }

        // Called on the worker thread.
        private void FromWorker(string line, bool final)
        {
            lock (pending) pending.Enqueue((final ? "!" : " ") + line);
            try { this.Invoke(new EventHandler(OnPending)); } catch (Exception ex) { Log.E("invoke", ex); }
        }

        // UI thread.
        private void OnPending(object sender, EventArgs e)
        {
            try
            {
                while (true)
                {
                    string s;
                    lock (pending) { if (pending.Count == 0) break; s = pending.Dequeue(); }
                    bool final = s[0] == '!';
                    s = s.Substring(1);
                    if (final) { running = false; s = s + " (Enter: list)"; }
                    list.Items.Add(new Row(s, 0, 0));
                    list.SelectedIndex = list.Items.Count - 1;
                    if (this.Visible) MsgBox.ShowHint(s, final ? MsgBox.enHintType.warning : MsgBox.enHintType.hint);
                }
            }
            catch (Exception ex) { Log.E("pending", ex); }
        }
    }
}
