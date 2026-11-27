using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

// Book link 2: our own RFCOMM service for the Mac (docs/BOOKLINK.md). A Winsock Bluetooth server socket
// (AF_BTH 32, BTHPROTO_RFCOMM 3) on a free channel, published with WSASetService under our own service
// UUID, so BAUM's "Braille Port" services (channels 11-14) are never touched. One connection at a time;
// it is handed to DavServer as a long-lived HTTP pipe. Layouts from 32feet.NET's NETCF code.
namespace BookLink
{
    // SOCKADDR_BTH on Windows CE (natural alignment, 40 bytes): family at 0, btAddr at 8,
    // serviceClassId at 16, port at 32.
    public class BtEndPoint : EndPoint
    {
        public const int AF_BTH = 32;
        public long Address;
        public int Port;
        public BtEndPoint(long address, int port) { Address = address; Port = port; }
        public override AddressFamily AddressFamily { get { return (AddressFamily)AF_BTH; } }
        public override SocketAddress Serialize()
        {
            SocketAddress sa = new SocketAddress((AddressFamily)AF_BTH, 40);
            sa[0] = (byte)AF_BTH; sa[1] = 0;
            for (int i = 0; i < 8; i++) sa[8 + i] = (byte)(Address >> (8 * i));
            for (int i = 0; i < 4; i++) sa[32 + i] = (byte)(Port >> (8 * i));
            return sa;
        }
        public override EndPoint Create(SocketAddress sa)
        {
            long a = 0; int p = 0;
            if (sa.Size >= 36)
            {
                for (int i = 0; i < 8; i++) a |= ((long)sa[8 + i]) << (8 * i);
                for (int i = 0; i < 4; i++) p |= ((int)sa[32 + i]) << (8 * i);
            }
            return new BtEndPoint(a, p);
        }
        public override string ToString() { return (Address & 0xFFFFFFFFFFFFL).ToString("X12") + " channel " + Port; }
    }

    internal static class BtNative
    {
        [DllImport("ws2.dll", EntryPoint = "WSAStartup", SetLastError = true)]
        public static extern int WSAStartup(short version, byte[] data);
        [DllImport("ws2.dll", EntryPoint = "WSAGetLastError")]
        public static extern int WSAGetLastError();
        [DllImport("ws2.dll", EntryPoint = "WSASetServiceW", SetLastError = true)]
        public static extern int WSASetService(IntPtr querySet, int op, int flags);
        [DllImport("btdrt.dll", EntryPoint = "BthNsSetService", SetLastError = true)]
        public static extern int BthNsSetService(IntPtr querySet, int op, int flags);
        [DllImport("ws2.dll", EntryPoint = "getsockname", SetLastError = true)]
        public static extern int getsockname(IntPtr s, byte[] name, ref int namelen);
        public const int RNRSERVICE_REGISTER = 0, RNRSERVICE_DELETE = 2, NS_BTH = 16;
    }

    public class BtService
    {
        // Our service UUID (docs/BOOKLINK.md). Big-endian, as written.
        public const string UuidText = "166F9001-2DE1-4C6F-B6C4-7E50FE8B4530";
        public const string ServiceName = "VarioUltra Book link";
        static readonly byte[] Uuid = new byte[] { 0x16, 0x6F, 0x90, 0x01, 0x2D, 0xE1, 0x4C, 0x6F, 0xB6, 0xC4, 0x7E, 0x50, 0xFE, 0x8B, 0x45, 0x30 };

        public delegate void StateFn(int state, string text); // 0 progress, 1 connected, 2 disconnected, 3 failed
        public StateFn OnState;
        public string LastError = "";
        public int Channel;

        DavServer dav;
        Socket listener;
        Socket current;
        Thread acceptThread;
        volatile bool stop;
        uint recordHandle;
        bool registered;
        object gate = new object();
        bool announced; // "Mac connected" said, "Mac disconnected" not yet

        public BtService(DavServer server) { dav = server; }

        void Report(int state, string text) { try { StateFn f = OnState; if (f != null) f(state, text); } catch (Exception) { } }

        static string SockErr(Exception ex)
        {
            SocketException se = ex as SocketException;
            if (se != null) return "SocketException " + se.ErrorCode + ": " + se.Message;
            return ex.GetType().Name + ": " + ex.Message;
        }

        // SDP record: ServiceClassIDList (our UUID), ProtocolDescriptorList (L2CAP, RFCOMM channel),
        // BrowseGroupList (public root), LanguageBaseAttributeIDList (en, UTF-8, 0x0100), ServiceName.
        public static byte[] BuildRecord(int channel)
        {
            MemoryStream m = new MemoryStream();
            m.Write(new byte[] { 0x09, 0x00, 0x01, 0x35, 0x11, 0x1C }, 0, 6);
            m.Write(Uuid, 0, 16);
            m.Write(new byte[] { 0x09, 0x00, 0x04, 0x35, 0x0C, 0x35, 0x03, 0x19, 0x01, 0x00, 0x35, 0x05, 0x19, 0x00, 0x03, 0x08, (byte)channel }, 0, 17);
            m.Write(new byte[] { 0x09, 0x00, 0x05, 0x35, 0x03, 0x19, 0x10, 0x02 }, 0, 8);
            m.Write(new byte[] { 0x09, 0x00, 0x06, 0x35, 0x09, 0x09, 0x65, 0x6E, 0x09, 0x00, 0x6A, 0x09, 0x01, 0x00 }, 0, 14);
            byte[] name = Encoding.UTF8.GetBytes(ServiceName);
            m.Write(new byte[] { 0x09, 0x01, 0x00, 0x25, (byte)name.Length }, 0, 5);
            m.Write(name, 0, name.Length);
            byte[] inner = m.ToArray();
            byte[] rec = new byte[inner.Length + 2];
            rec[0] = 0x35; rec[1] = (byte)inner.Length;
            Buffer.BlockCopy(inner, 0, rec, 2, inner.Length);
            return rec;
        }

        static string Hex(byte[] b)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < b.Length; i++) sb.Append(b[i].ToString("X2"));
            return sb.ToString();
        }

        // Starts the Bluetooth service: socket, bind to a free channel, listen, SDP record, accept thread.
        public bool Start()
        {
            try
            {
                stop = false;
                try { byte[] wsd = new byte[512]; int r = BtNative.WSAStartup(0x0202, wsd); BLog.W("bt: WSAStartup -> " + r); }
                catch (Exception ex) { BLog.W("bt: WSAStartup " + ex.GetType().Name + ": " + ex.Message); }

                Socket s;
                try { s = new Socket((AddressFamily)BtEndPoint.AF_BTH, SocketType.Stream, (ProtocolType)3); }
                catch (Exception ex) { LastError = "Bluetooth socket: " + SockErr(ex); BLog.W("bt: " + LastError); return false; }
                BLog.W("bt: socket created");
                try { s.Bind(new BtEndPoint(0, 0)); }
                catch (Exception ex) { LastError = "Bluetooth bind: " + SockErr(ex); BLog.W("bt: " + LastError); try { s.Close(); } catch (Exception) { } return false; }
                int ch = 0;
                try { BtEndPoint le = s.LocalEndPoint as BtEndPoint; if (le != null) ch = le.Port; BLog.W("bt: LocalEndPoint " + (le == null ? "null" : le.ToString())); }
                catch (Exception ex) { BLog.W("bt: LocalEndPoint " + SockErr(ex)); }
                if (ch <= 0 || ch > 30)
                {
                    try
                    {
                        byte[] sa = new byte[40]; int n = 40;
                        int r = BtNative.getsockname(s.Handle, sa, ref n);
                        int p = sa[32] | (sa[33] << 8) | (sa[34] << 16) | (sa[35] << 24);
                        BLog.W("bt: getsockname -> " + r + ", len " + n + ", err " + (r != 0 ? BtNative.WSAGetLastError().ToString() : "0") + ", port " + p);
                        if (r == 0) ch = p;
                    }
                    catch (Exception ex) { BLog.W("bt: getsockname " + ex.GetType().Name + ": " + ex.Message); }
                }
                if (ch <= 0 || ch > 30) { LastError = "No Bluetooth channel (" + ch + ")"; BLog.W("bt: " + LastError); try { s.Close(); } catch (Exception) { } return false; }
                Channel = ch;
                BLog.W("bt: bound to channel " + ch);
                // Only paired devices: ask the stack to authenticate the link (SOL_RFCOMM 3, SO_BTH_AUTHENTICATE).
                try { s.SetSocketOption((SocketOptionLevel)3, (SocketOptionName)unchecked((int)0x80000001), 1); BLog.W("bt: authenticate on"); }
                catch (Exception ex) { BLog.W("bt: authenticate option " + SockErr(ex)); }
                try { s.Listen(1); }
                catch (Exception ex) { LastError = "Bluetooth listen: " + SockErr(ex); BLog.W("bt: " + LastError); try { s.Close(); } catch (Exception) { } return false; }
                BLog.W("bt: listening");
                listener = s;
                if (!Register(ch)) { Stop(); return false; }
                acceptThread = new Thread(new ThreadStart(AcceptLoop));
                acceptThread.IsBackground = true;
                acceptThread.Start();
                return true;
            }
            catch (Exception ex)
            {
                LastError = SockErr(ex);
                BLog.W("bt: start error " + LastError);
                try { Stop(); } catch (Exception) { }
                return false;
            }
        }

        // For tests on the Mac: the same accept and serve loop on a listening socket made elsewhere.
        public void StartOn(Socket listening)
        {
            stop = false;
            listener = listening;
            acceptThread = new Thread(new ThreadStart(AcceptLoop));
            acceptThread.IsBackground = true;
            acceptThread.Start();
        }

        // BTHNS_SETBLOB as 32feet.NET lays it out for CE: pSdpVersion (0), pRecordHandle (4), reserved,
        // ulRecordLength (32), record (36). Then WSAQUERYSET (60 bytes): dwSize 0, dwNameSpace 20, lpBlob 56.
        int SetService(int op, byte[] rec)
        {
            int blobLen = 36 + rec.Length;
            int offVer = (blobLen + 3) & ~3, offHandle = offVer + 4, offBlobHdr = offHandle + 4, offQs = offBlobHdr + 8;
            int total = offQs + 60;
            IntPtr mem = Marshal.AllocHGlobal(total);
            try
            {
                byte[] z = new byte[total];
                Marshal.Copy(z, 0, mem, total);
                int b = mem.ToInt32();
                Marshal.WriteInt32(new IntPtr(b + offVer), 1);                       // BTH_SDP_VERSION
                Marshal.WriteInt32(new IntPtr(b + offHandle), (int)recordHandle);
                Marshal.WriteInt32(new IntPtr(b + 0), b + offVer);
                Marshal.WriteInt32(new IntPtr(b + 4), b + offHandle);
                Marshal.WriteInt32(new IntPtr(b + 32), rec.Length);
                Marshal.Copy(rec, 0, new IntPtr(b + 36), rec.Length);
                Marshal.WriteInt32(new IntPtr(b + offBlobHdr), blobLen);             // BLOB.cbSize
                Marshal.WriteInt32(new IntPtr(b + offBlobHdr + 4), b);               // BLOB.pBlobData
                Marshal.WriteInt32(new IntPtr(b + offQs), 60);                       // dwSize
                Marshal.WriteInt32(new IntPtr(b + offQs + 20), BtNative.NS_BTH);     // dwNameSpace
                Marshal.WriteInt32(new IntPtr(b + offQs + 56), b + offBlobHdr);      // lpBlob
                int r; int err = 0; string via = "WSASetServiceW";
                try { r = BtNative.WSASetService(new IntPtr(b + offQs), op, 0); if (r != 0) err = BtNative.WSAGetLastError(); }
                catch (MissingMethodException)
                {
                    via = "BthNsSetService";
                    r = BtNative.BthNsSetService(new IntPtr(b + offQs), op, 0);
                    if (r != 0) err = Marshal.GetLastWin32Error();
                }
                uint h = (uint)Marshal.ReadInt32(new IntPtr(b + offHandle));
                BLog.W("bt: " + via + (op == BtNative.RNRSERVICE_REGISTER ? " register" : " delete") + " -> " + r + ", error " + err + ", handle 0x" + h.ToString("X8"));
                if (r == 0 && op == BtNative.RNRSERVICE_REGISTER) recordHandle = h;
                return r == 0 ? 0 : (err != 0 ? err : -1);
            }
            finally { Marshal.FreeHGlobal(mem); }
        }

        bool Register(int ch)
        {
            try
            {
                byte[] rec = BuildRecord(ch);
                BLog.W("bt: SDP record " + Hex(rec));
                recordHandle = 0;
                int e = SetService(BtNative.RNRSERVICE_REGISTER, rec);
                if (e != 0) { LastError = "SDP record not published, error " + e; return false; }
                registered = true;
                return true;
            }
            catch (Exception ex) { LastError = "SDP record: " + ex.GetType().Name + ": " + ex.Message; BLog.W("bt: " + LastError); return false; }
        }

        void Unregister()
        {
            if (!registered) return;
            registered = false;
            try { SetService(BtNative.RNRSERVICE_DELETE, BuildRecord(Channel)); }
            catch (Exception ex) { BLog.W("bt: SDP delete " + ex.GetType().Name + ": " + ex.Message); }
            recordHandle = 0;
        }

        void AcceptLoop()
        {
            bool pollOk = true;
            while (!stop)
            {
                try
                {
                    if (pollOk)
                    {
                        bool ready;
                        try { ready = listener.Poll(500 * 1000, SelectMode.SelectRead); }
                        catch (Exception ex) { if (stop) break; BLog.W("bt: poll on listener failed, blocking accept: " + SockErr(ex)); pollOk = false; ready = true; }
                        if (!ready) continue;
                    }
                    Socket c = listener.Accept();
                    if (stop) { try { c.Close(); } catch (Exception) { } break; }
                    string who = "?";
                    try { who = c.RemoteEndPoint.ToString(); } catch (Exception) { }
                    BLog.W("bt: connection from " + who);
                    Socket old;
                    lock (gate) { old = current; current = c; }
                    if (old != null) { BLog.W("bt: newer connection replaces the old one"); try { old.Close(); } catch (Exception) { } }
                    Thread t = new Thread(new ThreadStart(new Serve(this, c).Run));
                    t.IsBackground = true;
                    t.Start();
                }
                catch (Exception ex)
                {
                    if (stop) break;
                    BLog.W("bt: accept error " + SockErr(ex));
                    Thread.Sleep(500);
                }
            }
        }

        class Serve
        {
            BtService o; Socket s;
            public Serve(BtService owner, Socket sock) { o = owner; s = sock; }
            public void Run()
            {
                try
                {
                    bool say;
                    lock (o.gate) { say = !o.announced; o.announced = true; }
                    if (say) o.Report(1, "Mac connected");
                    o.dav.ServeSocket(s, true);
                }
                catch (Exception ex) { BLog.W("bt: serve " + ex.GetType().Name + ": " + ex.Message); }
                bool last;
                lock (o.gate) { last = o.current == s; if (last) o.current = null; }
                BLog.W("bt: connection ended");
                if (!last || o.stop) return;
                // The Mac's bridge reopens the channel at once after a reset; only a lasting drop is said.
                Thread.Sleep(4000);
                bool gone;
                lock (o.gate) { gone = o.current == null && o.announced && !o.stop; if (gone) o.announced = false; }
                if (gone) o.Report(2, "Mac disconnected");
            }
        }

        public void Stop()
        {
            stop = true;
            Unregister();
            try { if (listener != null) listener.Close(); } catch (Exception) { }
            Socket c;
            lock (gate) { c = current; current = null; }
            if (c != null) { try { c.Close(); } catch (Exception) { } }
            try { if (acceptThread != null && acceptThread != Thread.CurrentThread) acceptThread.Join(3000); } catch (Exception) { }
            acceptThread = null;
            listener = null;
            BLog.W("bt: stopped");
        }
    }
}
