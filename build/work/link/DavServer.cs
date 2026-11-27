using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

// Small WebDAV server for the VarioUltra's \Flashdisk (Compact Framework 3.5 and desktop .NET).
// Class 1,2 (fake locks) so that the Mac's Finder mounts it read-write. One thread per connection,
// at most MaxConnections at once. Written in C# 3 on purpose (no optional arguments, no async).
namespace BookLink
{
    public static class BLog
    {
        public static string File_ = "\\Flashdisk\\booklink_log.txt";
        static object gate = new object();
        public static void W(string m)
        {
            lock (gate)
            {
                try
                {
                    try { if (File.Exists(File_) && new FileInfo(File_).Length > 120000) File.Delete(File_); } catch (Exception) { }
                    using (StreamWriter w = new StreamWriter(File_, true, Encoding.UTF8))
                        w.WriteLine(DateTime.Now.ToString("HH:mm:ss") + " " + m);
                }
                catch (Exception) { }
            }
        }
    }

    internal class Conn
    {
        public Stream Ns; // a NetworkStream (TCP or Bluetooth socket) or any other Stream
        byte[] buf = new byte[8192];
        int pos, len;
        public Conn(Stream ns) { Ns = ns; }
        public bool HasData { get { return pos < len; } }

        public int Read(byte[] b, int o, int n)
        {
            if (pos < len)
            {
                int k = len - pos; if (k > n) k = n;
                Buffer.BlockCopy(buf, pos, b, o, k);
                pos += k;
                return k;
            }
            return Ns.Read(b, o, n);
        }

        // Returns null at end of stream before any byte. Throws on a line over 8000 bytes.
        public string ReadLine()
        {
            StringBuilder sb = new StringBuilder();
            bool any = false;
            while (true)
            {
                if (pos >= len)
                {
                    pos = 0; len = Ns.Read(buf, 0, buf.Length);
                    if (len <= 0) { len = 0; return any ? sb.ToString() : null; }
                }
                any = true;
                byte c = buf[pos++];
                if (c == 10) break;
                if (c != 13) sb.Append((char)c);
                if (sb.Length > 8000) throw new IOException("line too long");
            }
            return sb.ToString();
        }
    }

    // Request body: Content-Length or chunked.
    internal class Body
    {
        Conn c;
        long remaining;
        bool chunked, done;
        long chunkLeft;
        public long Declared = -1; // -1 unknown (chunked)
        public Body(Conn conn, long contentLength, bool isChunked)
        {
            c = conn; remaining = contentLength; chunked = isChunked;
            if (chunked) Declared = -1; else Declared = contentLength;
            if (!chunked && contentLength <= 0) done = true;
        }
        public bool Done { get { return done; } }
        public long Remaining { get { return chunked ? (done ? 0 : -1) : remaining; } }

        public int Read(byte[] b, int o, int n)
        {
            if (done) return 0;
            if (!chunked)
            {
                int want = (int)Math.Min((long)n, remaining);
                int k = c.Read(b, o, want);
                if (k <= 0) throw new IOException("body ended early");
                remaining -= k;
                if (remaining <= 0) done = true;
                return k;
            }
            while (chunkLeft == 0)
            {
                string line = c.ReadLine();
                if (line == null) throw new IOException("chunk header missing");
                int semi = line.IndexOf(';'); if (semi >= 0) line = line.Substring(0, semi);
                line = line.Trim();
                if (line.Length == 0) continue; // the CRLF after the previous chunk
                chunkLeft = Convert.ToInt64(line, 16);
                if (chunkLeft == 0)
                {
                    while (true) { string t = c.ReadLine(); if (t == null || t.Length == 0) break; }
                    done = true;
                    return 0;
                }
            }
            int w = (int)Math.Min((long)n, chunkLeft);
            int r = c.Read(b, o, w);
            if (r <= 0) throw new IOException("chunk ended early");
            chunkLeft -= r;
            return r;
        }

        public void Drain()
        {
            byte[] t = new byte[4096];
            while (!done) Read(t, 0, t.Length);
        }
    }

    internal class Ctx
    {
        public Conn C;
        public string Method, RawTarget, Version, Rel = "";
        public Dictionary<string, string> H = new Dictionary<string, string>();
        public Body B;
        public bool Keep = true;
        public int Code;
        public string Header(string k) { return H.ContainsKey(k) ? H[k] : null; }
    }

    public class DavServer
    {
        public string Root;
        public int Port = 8080;
        public const int MaxConnections = 4;
        public string LastError = "";
        public int Requests;

        TcpListener listener;
        Thread acceptThread;
        volatile bool stop;
        object gate = new object();
        object fsLock = new object();
        List<object> active = new List<object>(); // Socket or Stream of each open connection

        static readonly string[] Days = new string[] { "Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat" };
        static readonly string[] Months = new string[] { "Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec" };

        public DavServer(string root, int port) { Root = root; Port = port; }

        public bool IsRunning { get { return acceptThread != null && !stop; } }
        public bool Stopped { get { return stop; } }
        public bool Running { get { return IsRunning; } }

        // Address text for display: Host (set by the host form once it knows the PAN address) and the port.
        public string Host = "";
        public string Address { get { return Host + ":" + Port; } }

        // Raised on a server thread (not the UI thread) after a file or folder was added, replaced,
        // deleted, moved or created. kind is "added", "replaced", "deleted", "moved", "copied" or "folder".
        public delegate void FileChangedHandler(string name, string kind);
        public FileChangedHandler FileChanged; // a plain delegate field (CF 3.5 lacks the generic Interlocked an event needs): host does server.FileChanged += handler
        void Changed(string rel, string kind)
        {
            try { FileChangedHandler h = FileChanged; if (h != null) h(rel, kind); } catch (Exception) { }
        }

        public bool Start(string rootPath, int port) { Root = rootPath; Port = port; return Start(); }

        public bool Start()
        {
            try
            {
                if (!Directory.Exists(Root)) { LastError = "folder missing"; return false; }
                stop = false;
                listener = new TcpListener(IPAddress.Any, Port);
                listener.Start();
                acceptThread = new Thread(new ThreadStart(AcceptLoop));
                acceptThread.IsBackground = true;
                acceptThread.Start();
                BLog.W("server started on port " + Port + ", root " + Root);
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.GetType().Name + ": " + ex.Message;
                BLog.W("server start failed: " + LastError);
                return false;
            }
        }

        public void Stop()
        {
            stop = true;
            try { if (listener != null) listener.Stop(); } catch (Exception) { }
            lock (gate)
            {
                foreach (object o in active) CloseQuietly(o);
            }
            try { if (acceptThread != null) acceptThread.Join(3000); } catch (Exception) { }
            acceptThread = null;
            BLog.W("server stopped, " + Requests + " requests");
        }

        void AcceptLoop()
        {
            while (!stop)
            {
                try
                {
                    if (!listener.Pending()) { Thread.Sleep(50); continue; }
                    Socket s = listener.AcceptSocket();
                    bool ok;
                    lock (gate) { ok = active.Count < MaxConnections; if (ok) active.Add(s); }
                    if (!ok)
                    {
                        try { s.Send(Encoding.ASCII.GetBytes("HTTP/1.1 503 Busy\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")); } catch (Exception) { }
                        try { s.Close(); } catch (Exception) { }
                        continue;
                    }
                    Worker w = new Worker(this, s);
                    Thread t = new Thread(new ThreadStart(w.Run));
                    t.IsBackground = true;
                    t.Start();
                }
                catch (Exception ex)
                {
                    if (stop) break;
                    BLog.W("accept error " + ex.GetType().Name + ": " + ex.Message);
                    Thread.Sleep(200);
                }
            }
        }

        internal class Worker
        {
            DavServer owner; Socket sock;
            public Worker(DavServer o, Socket s) { owner = o; sock = s; }
            public void Run() { owner.HandleThread(sock); }
        }

        static void CloseQuietly(object o)
        {
            try
            {
                Socket s = o as Socket;
                if (s != null) { s.Close(); return; }
                Stream st = o as Stream;
                if (st != null) st.Close();
            }
            catch (Exception) { }
        }

        void HandleThread(Socket s)
        {
            try { Handle(s, null, false); }
            catch (Exception ex) { if (!stop) BLog.W("connection error " + ex.GetType().Name + ": " + ex.Message); }
            finally
            {
                try { s.Close(); } catch (Exception) { }
                lock (gate) { active.Remove(s); }
            }
        }

        // Serves one connection that was accepted elsewhere (the Bluetooth link) on the calling thread,
        // until it ends or Stop() is called. persistent: the connection is a long-lived pipe from the
        // Mac's bridge, so the client's "Connection: close" is ignored and there is no idle limit; only
        // a protocol error, an unread body or the end of the stream ends it. The socket is closed after.
        public void ServeSocket(Socket s, bool persistent)
        {
            if (stop) { try { s.Close(); } catch (Exception) { } return; }
            lock (gate) { active.Add(s); }
            try { Handle(s, null, persistent); }
            catch (Exception ex) { if (!stop) BLog.W("connection error " + ex.GetType().Name + ": " + ex.Message); }
            finally
            {
                try { s.Close(); } catch (Exception) { }
                lock (gate) { active.Remove(s); }
            }
        }

        // The same for any Stream (no socket, so no idle check). The stream is closed after.
        public void ServeStream(Stream st, bool persistent)
        {
            if (stop) { try { st.Close(); } catch (Exception) { } return; }
            lock (gate) { active.Add(st); }
            try { Handle(null, st, persistent); }
            catch (Exception ex) { if (!stop) BLog.W("connection error " + ex.GetType().Name + ": " + ex.Message); }
            finally
            {
                try { st.Close(); } catch (Exception) { }
                lock (gate) { active.Remove(st); }
            }
        }

        void Handle(Socket s, Stream st, bool persistent)
        {
            if (s != null)
            {
                // Each option on its own: a Bluetooth socket may refuse some of them.
                try { s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReceiveTimeout, persistent ? 0 : 30000); } catch (Exception) { }
                try { s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.SendTimeout, persistent ? 120000 : 30000); } catch (Exception) { }
                if (!persistent) { try { s.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.NoDelay, 1); } catch (Exception) { } }
                st = new NetworkStream(s, false);
            }
            Conn c = new Conn(st);
            bool pollOk = s != null;
            while (!stop)
            {
                if (pollOk && !c.HasData)
                {
                    if (persistent)
                    {
                        // Wait for the next request, checking for Stop() once a second.
                        bool ready = false;
                        try { ready = s.Poll(1000 * 1000, SelectMode.SelectRead); }
                        catch (Exception ex) { BLog.W("poll failed, blocking reads from now: " + ex.GetType().Name + ": " + ex.Message); pollOk = false; ready = true; }
                        if (!ready) continue;
                    }
                    else if (!s.Poll(30 * 1000 * 1000, SelectMode.SelectRead)) break; // idle too long
                }
                if (stop) break;
                Ctx x = ReadRequest(c, persistent);
                if (x == null) break;
                Requests++;
                try { Dispatch(x); }
                catch (Exception ex)
                {
                    BLog.W(x.Method + " " + x.Rel + " error " + ex.GetType().Name + ": " + ex.Message);
                    x.Keep = false;
                    if (x.Code == 0) { try { SendStatus(x, 500, "Server error"); } catch (Exception) { } }
                }
                // Keep the connection only if the whole body was read.
                if (x.Keep && x.B != null && !x.B.Done)
                {
                    long rem = x.B.Remaining;
                    if (rem >= 0 && rem <= 1000000) { try { x.B.Drain(); } catch (Exception) { x.Keep = false; } }
                    else x.Keep = false;
                }
                BLog.W(x.Method + " " + x.Rel + " -> " + x.Code);
                if (!x.Keep) break;
            }
        }

        Ctx ReadRequest(Conn c, bool persistent)
        {
            string line;
            do { line = c.ReadLine(); } while (line != null && line.Length == 0);
            if (line == null) return null;
            string[] p = line.Split(' ');
            Ctx x = new Ctx();
            x.C = c;
            if (p.Length < 3) { x.Method = "?"; x.Rel = "?"; SendStatus(x, 400, "Bad request"); return null; }
            x.Method = p[0].ToUpper();
            x.RawTarget = p[1];
            x.Version = p[2].ToUpper();
            int n = 0;
            while (true)
            {
                string h = c.ReadLine();
                if (h == null) return null;
                if (h.Length == 0) break;
                if (n++ > 80) { SendStatus(x, 431, "Too many headers"); return null; }
                int i = h.IndexOf(':');
                if (i <= 0) continue;
                x.H[h.Substring(0, i).Trim().ToLower()] = h.Substring(i + 1).Trim();
            }
            string conn = x.Header("connection");
            conn = conn == null ? "" : conn.ToLower();
            x.Keep = x.Version == "HTTP/1.1" ? conn.IndexOf("close") < 0 : conn.IndexOf("keep-alive") >= 0;
            if (persistent) x.Keep = true; // the pipe stays open; the Mac's bridge closes its own client
            string te = x.Header("transfer-encoding");
            long cl = 0;
            string cls = x.Header("content-length");
            if (cls != null) { try { cl = long.Parse(cls); } catch (Exception) { cl = 0; } }
            x.B = new Body(c, cl, te != null && te.ToLower().IndexOf("chunked") >= 0);
            string ex = x.Header("expect");
            if (ex != null && ex.ToLower().IndexOf("100") >= 0 && !x.B.Done)
            {
                try { byte[] b = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n"); c.Ns.Write(b, 0, b.Length); } catch (Exception) { return null; }
            }
            return x;
        }

        // ---------------------------------------------------------------- paths

        static string Decode(string s)
        {
            if (s.IndexOf('%') < 0) return s;
            List<byte> bytes = new List<byte>();
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                if (ch == '%' && i + 2 < s.Length)
                {
                    try { bytes.Add(Convert.ToByte(s.Substring(i + 1, 2), 16)); i += 2; continue; } catch (Exception) { }
                }
                byte[] u = Encoding.UTF8.GetBytes(ch.ToString());
                for (int k = 0; k < u.Length; k++) bytes.Add(u[k]);
            }
            byte[] arr = bytes.ToArray();
            return Encoding.UTF8.GetString(arr, 0, arr.Length);
        }

        static string Encode(string s)
        {
            byte[] u = Encoding.UTF8.GetBytes(s);
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < u.Length; i++)
            {
                byte b = u[i];
                if ((b >= 'a' && b <= 'z') || (b >= 'A' && b <= 'Z') || (b >= '0' && b <= '9') || b == '-' || b == '_' || b == '.' || b == '~')
                    sb.Append((char)b);
                else sb.Append('%').Append(b.ToString("X2"));
            }
            return sb.ToString();
        }

        static string Esc(string s)
        {
            return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
        }

        // URL (path or absolute) to a clean "/a/b" and the file system path; null when not allowed.
        string Map(string target, out string rel)
        {
            rel = "/";
            string t = target;
            int sch = t.IndexOf("://");
            if (sch >= 0 && sch < 10) { int sl = t.IndexOf('/', sch + 3); t = sl < 0 ? "/" : t.Substring(sl); }
            int q = t.IndexOf('?'); if (q >= 0) t = t.Substring(0, q);
            int hsh = t.IndexOf('#'); if (hsh >= 0) t = t.Substring(0, hsh);
            t = Decode(t);
            string[] segs = t.Split('/');
            StringBuilder r = new StringBuilder();
            string fs = Root;
            foreach (string sg in segs)
            {
                if (sg.Length == 0 || sg == ".") continue;
                if (sg == "..") return null;
                if (sg.IndexOfAny(new char[] { '\\', ':', '*', '?', '"', '<', '>', '|', '\0' }) >= 0) return null;
                foreach (char ch in sg) if (ch < 32) return null;
                r.Append('/').Append(sg);
                fs = fs + Path.DirectorySeparatorChar + sg;
            }
            rel = r.Length == 0 ? "/" : r.ToString();
            return fs;
        }

        static string LastSeg(string rel)
        {
            int i = rel.LastIndexOf('/');
            return i < 0 ? rel : rel.Substring(i + 1);
        }

        static bool IsJunk(string rel)
        {
            string n = LastSeg(rel);
            return n.StartsWith("._") || n == ".DS_Store";
        }

        static bool IsProtectedName(string n)
        {
            string l = n.ToLower();
            return l.StartsWith("vario_update_") && l.EndsWith(".zip");
        }

        static bool ContainsProtected(string dir)
        {
            try
            {
                foreach (string f in Directory.GetFiles(dir)) if (IsProtectedName(Path.GetFileName(f))) return true;
                foreach (string d in Directory.GetDirectories(dir)) if (ContainsProtected(d)) return true;
            }
            catch (Exception) { }
            return false;
        }

        static string ParentOf(string fs)
        {
            int i = fs.LastIndexOf(Path.DirectorySeparatorChar);
            return i <= 0 ? fs : fs.Substring(0, i);
        }

        // ---------------------------------------------------------------- responses

        static string HttpDate(DateTime u)
        {
            return Days[(int)u.DayOfWeek] + ", " + u.Day.ToString("00") + " " + Months[u.Month - 1] + " " + u.Year.ToString("0000") + " " +
                u.Hour.ToString("00") + ":" + u.Minute.ToString("00") + ":" + u.Second.ToString("00") + " GMT";
        }

        static string IsoDate(DateTime u)
        {
            return u.Year.ToString("0000") + "-" + u.Month.ToString("00") + "-" + u.Day.ToString("00") + "T" +
                u.Hour.ToString("00") + ":" + u.Minute.ToString("00") + ":" + u.Second.ToString("00") + "Z";
        }

        static string Reason(int code)
        {
            switch (code)
            {
                case 100: return "Continue";
                case 200: return "OK";
                case 201: return "Created";
                case 204: return "No Content";
                case 207: return "Multi-Status";
                case 400: return "Bad Request";
                case 403: return "Forbidden";
                case 404: return "Not Found";
                case 405: return "Method Not Allowed";
                case 409: return "Conflict";
                case 412: return "Precondition Failed";
                case 431: return "Request Header Fields Too Large";
                case 500: return "Internal Server Error";
                case 501: return "Not Implemented";
                case 503: return "Service Unavailable";
                case 507: return "Insufficient Storage";
            }
            return "Status";
        }

        void SendHead(Ctx x, int code, string ctype, long length, string extra)
        {
            x.Code = code;
            StringBuilder sb = new StringBuilder();
            sb.Append("HTTP/1.1 ").Append(code).Append(' ').Append(Reason(code)).Append("\r\n");
            sb.Append("Server: BookLink\r\nDate: ").Append(HttpDate(DateTime.UtcNow)).Append("\r\n");
            if (ctype != null) sb.Append("Content-Type: ").Append(ctype).Append("\r\n");
            if (length >= 0) sb.Append("Content-Length: ").Append(length).Append("\r\n");
            if (extra != null) sb.Append(extra);
            sb.Append("Connection: ").Append(x.Keep ? "keep-alive" : "close").Append("\r\n\r\n");
            byte[] h = Encoding.ASCII.GetBytes(sb.ToString());
            x.C.Ns.Write(h, 0, h.Length);
        }

        void SendBytes(Ctx x, int code, string ctype, byte[] body, string extra, bool head)
        {
            SendHead(x, code, ctype, body.Length, extra);
            if (!head && body.Length > 0) x.C.Ns.Write(body, 0, body.Length);
        }

        void SendStatus(Ctx x, int code, string text)
        {
            if (x.Method == "HEAD") { SendHead(x, code, null, 0, null); return; }
            SendHead(x, code, null, 0, null);
        }

        // ---------------------------------------------------------------- dispatch

        void Dispatch(Ctx x)
        {
            string rel;
            string fs = Map(x.RawTarget, out rel);
            x.Rel = rel;
            if (x.Method == "OPTIONS")
            {
                SendHead(x, 200, null, 0, "DAV: 1, 2\r\nMS-Author-Via: DAV\r\nAllow: OPTIONS, PROPFIND, GET, HEAD, PUT, DELETE, MKCOL, MOVE, COPY, LOCK, UNLOCK\r\n");
                return;
            }
            if (fs == null) { SendStatus(x, 403, "Forbidden"); return; }
            switch (x.Method)
            {
                case "PROPFIND": DoPropfind(x, fs, rel); break;
                case "GET": DoGet(x, fs, rel, false); break;
                case "HEAD": DoGet(x, fs, rel, true); break;
                case "PUT": DoPut(x, fs, rel); break;
                case "DELETE": DoDelete(x, fs, rel); break;
                case "MKCOL": DoMkcol(x, fs, rel); break;
                case "MOVE": DoMoveCopy(x, fs, rel, true); break;
                case "COPY": DoMoveCopy(x, fs, rel, false); break;
                case "LOCK": DoLock(x, fs, rel); break;
                case "UNLOCK": SendStatus(x, 204, "No Content"); break;
                case "PROPPATCH": DoProppatch(x, rel); break;
                default: SendStatus(x, 405, "Method not allowed"); break;
            }
        }

        // Writes are refused for update zips (any folder) and the root itself.
        static bool WriteRefused(string rel)
        {
            if (rel == "/") return true;
            return IsProtectedName(LastSeg(rel));
        }

        void DoProppatch(Ctx x, string rel)
        {
            // Pretend success (Finder sets times); nothing is stored.
            x.B.Drain();
            string xml = "<?xml version=\"1.0\" encoding=\"utf-8\"?><D:multistatus xmlns:D=\"DAV:\"><D:response><D:href>" + Esc(Encode2(rel)) +
                "</D:href><D:propstat><D:prop/><D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response></D:multistatus>";
            SendBytes(x, 207, "application/xml; charset=utf-8", Encoding.UTF8.GetBytes(xml), null, false);
        }

        static string Encode2(string rel)
        {
            string[] segs = rel.Split('/');
            StringBuilder sb = new StringBuilder();
            foreach (string s in segs) { if (s.Length == 0) continue; sb.Append('/').Append(Encode(s)); }
            return sb.Length == 0 ? "/" : sb.ToString();
        }

        static string ContentType(string name)
        {
            string e = Path.GetExtension(name).ToLower();
            switch (e)
            {
                case ".txt": case ".log": return "text/plain; charset=utf-8";
                case ".html": case ".htm": return "text/html; charset=utf-8";
                case ".xml": return "application/xml";
                case ".pdf": return "application/pdf";
                case ".epub": return "application/epub+zip";
                case ".zip": return "application/zip";
                case ".mp3": return "audio/mpeg";
                case ".wav": return "audio/wav";
                case ".jpg": case ".jpeg": return "image/jpeg";
                case ".png": return "image/png";
                case ".doc": return "application/msword";
                case ".rtf": return "application/rtf";
            }
            return "application/octet-stream";
        }

        void AddProps(StringBuilder sb, string rel, string fs, bool dir)
        {
            string name = rel == "/" ? "Book link" : LastSeg(rel);
            string href = Encode2(rel);
            long len = 0;
            DateTime mod, cre;
            if (dir)
            {
                DirectoryInfo di = new DirectoryInfo(fs);
                mod = di.LastWriteTime; cre = di.CreationTime;
                if (href != "/") href += "/";
                else href = "/";
            }
            else
            {
                FileInfo fi = new FileInfo(fs);
                len = fi.Length; mod = fi.LastWriteTime; cre = fi.CreationTime;
            }
            sb.Append("<D:response><D:href>").Append(Esc(href)).Append("</D:href><D:propstat><D:prop>");
            sb.Append("<D:displayname>").Append(Esc(name)).Append("</D:displayname>");
            if (dir) sb.Append("<D:resourcetype><D:collection/></D:resourcetype><D:getcontenttype>httpd/unix-directory</D:getcontenttype>");
            else sb.Append("<D:resourcetype/><D:getcontentlength>").Append(len).Append("</D:getcontentlength><D:getcontenttype>").Append(Esc(ContentType(name))).Append("</D:getcontenttype>");
            sb.Append("<D:getlastmodified>").Append(HttpDate(mod.ToUniversalTime())).Append("</D:getlastmodified>");
            sb.Append("<D:creationdate>").Append(IsoDate(cre.ToUniversalTime())).Append("</D:creationdate>");
            sb.Append("</D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response>");
        }

        void DoPropfind(Ctx x, string fs, string rel)
        {
            x.B.Drain();
            bool isDir = Directory.Exists(fs);
            bool isFile = !isDir && File.Exists(fs);
            if ((!isDir && !isFile) || IsJunk(rel)) { SendStatus(x, 404, "Not found"); return; }
            string depth = x.Header("depth");
            bool deep = depth != "0";
            StringBuilder sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?><D:multistatus xmlns:D=\"DAV:\">");
            AddProps(sb, rel, fs, isDir);
            if (isDir && deep)
            {
                string baseRel = rel == "/" ? "" : rel;
                try
                {
                    foreach (string d in Directory.GetDirectories(fs))
                    {
                        string n = Path.GetFileName(d);
                        if (IsJunk("/" + n)) continue;
                        try { AddProps(sb, baseRel + "/" + n, d, true); } catch (Exception) { }
                    }
                    foreach (string f in Directory.GetFiles(fs))
                    {
                        string n = Path.GetFileName(f);
                        if (IsJunk("/" + n)) continue;
                        try { AddProps(sb, baseRel + "/" + n, f, false); } catch (Exception) { }
                    }
                }
                catch (Exception ex) { BLog.W("list error " + ex.GetType().Name + ": " + ex.Message); }
            }
            sb.Append("</D:multistatus>");
            SendBytes(x, 207, "application/xml; charset=utf-8", Encoding.UTF8.GetBytes(sb.ToString()), null, false);
        }

        void DoGet(Ctx x, string fs, string rel, bool head)
        {
            x.B.Drain();
            if (IsJunk(rel)) { SendStatus(x, 404, "Not found"); return; }
            if (Directory.Exists(fs))
            {
                StringBuilder sb = new StringBuilder("<html><head><meta charset=\"utf-8\"><title>Book link</title></head><body><h1>" + Esc(rel) + "</h1><ul>");
                string baseRel = rel == "/" ? "" : rel;
                foreach (string d in Directory.GetDirectories(fs)) { string n = Path.GetFileName(d); if (!IsJunk("/" + n)) sb.Append("<li><a href=\"" + Esc(Encode2(baseRel + "/" + n)) + "/\">" + Esc(n) + "/</a></li>"); }
                foreach (string f in Directory.GetFiles(fs)) { string n = Path.GetFileName(f); if (!IsJunk("/" + n)) sb.Append("<li><a href=\"" + Esc(Encode2(baseRel + "/" + n)) + "\">" + Esc(n) + "</a></li>"); }
                sb.Append("</ul></body></html>");
                SendBytes(x, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(sb.ToString()), null, head);
                return;
            }
            if (!File.Exists(fs)) { SendStatus(x, 404, "Not found"); return; }
            FileStream fsr = null;
            try { fsr = new FileStream(fs, FileMode.Open, FileAccess.Read, FileShare.Read); }
            catch (Exception) { SendStatus(x, 404, "Not found"); return; }
            try
            {
                long len = fsr.Length;
                SendHead(x, 200, ContentType(rel), len, "Last-Modified: " + HttpDate(new FileInfo(fs).LastWriteTime.ToUniversalTime()) + "\r\n");
                if (head) return;
                byte[] buf = new byte[32768];
                long left = len;
                while (left > 0)
                {
                    int k = fsr.Read(buf, 0, (int)Math.Min((long)buf.Length, left));
                    if (k <= 0) { x.Keep = false; break; }
                    x.C.Ns.Write(buf, 0, k);
                    left -= k;
                }
            }
            finally { fsr.Close(); }
        }

        void DoPut(Ctx x, string fs, string rel)
        {
            if (IsJunk(rel)) { x.B.Drain(); SendStatus(x, 201, "Created"); return; }
            if (WriteRefused(rel)) { x.Keep = false; SendStatus(x, 403, "Forbidden"); return; }
            if (Directory.Exists(fs)) { x.Keep = false; SendStatus(x, 405, "Is a folder"); return; }
            if (!Directory.Exists(ParentOf(fs))) { x.Keep = false; SendStatus(x, 409, "No parent folder"); return; }
            string part = fs + ".part";
            bool existed = File.Exists(fs);
            FileStream o = null;
            bool ok = false;
            try
            {
                try { o = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None); }
                catch (Exception ex) { BLog.W("PUT open error " + ex.Message); x.Keep = false; SendStatus(x, 409, "Cannot create"); return; }
                byte[] buf = new byte[32768];
                long total = 0;
                bool inWrite = false;
                try
                {
                    while (true)
                    {
                        inWrite = false;
                        int k = x.B.Read(buf, 0, buf.Length);
                        if (k <= 0) break;
                        inWrite = true;
                        o.Write(buf, 0, k);
                        total += k;
                    }
                    o.Close(); o = null;
                }
                catch (IOException ex)
                {
                    // Either the client went away (nothing to answer) or the disk is full.
                    bool clientGone = !inWrite;
                    try { if (o != null) o.Close(); } catch (Exception) { } o = null;
                    BLog.W("PUT failed after bytes: " + ex.Message);
                    x.Keep = false;
                    if (!clientGone) { try { SendStatus(x, 507, "Disk full"); } catch (Exception) { } }
                    return;
                }
                lock (fsLock)
                {
                    if (existed && File.Exists(fs)) File.Delete(fs);
                    File.Move(part, fs);
                }
                ok = true;
                SendStatus(x, existed ? 204 : 201, "Done");
                Changed(rel, existed ? "replaced" : "added");
            }
            catch (Exception ex)
            {
                BLog.W("PUT error " + ex.GetType().Name + ": " + ex.Message);
                x.Keep = false;
                if (x.Code == 0) { try { SendStatus(x, 500, "Server error"); } catch (Exception) { } }
            }
            finally
            {
                try { if (o != null) o.Close(); } catch (Exception) { }
                if (!ok) { try { if (File.Exists(part)) File.Delete(part); } catch (Exception) { } }
            }
        }

        void DoDelete(Ctx x, string fs, string rel)
        {
            x.B.Drain();
            if (IsJunk(rel) && !File.Exists(fs) && !Directory.Exists(fs)) { SendStatus(x, 204, "Gone"); return; }
            if (WriteRefused(rel)) { SendStatus(x, 403, "Forbidden"); return; }
            lock (fsLock)
            {
                if (Directory.Exists(fs))
                {
                    if (ContainsProtected(fs)) { SendStatus(x, 403, "Holds an update file"); return; }
                    Directory.Delete(fs, true);
                }
                else if (File.Exists(fs)) File.Delete(fs);
                else { SendStatus(x, 404, "Not found"); return; }
            }
            SendStatus(x, 204, "Deleted");
            Changed(rel, "deleted");
        }

        void DoMkcol(Ctx x, string fs, string rel)
        {
            x.B.Drain();
            if (WriteRefused(rel) || IsJunk(rel)) { SendStatus(x, 403, "Forbidden"); return; }
            if (Directory.Exists(fs) || File.Exists(fs)) { SendStatus(x, 405, "Exists"); return; }
            if (!Directory.Exists(ParentOf(fs))) { SendStatus(x, 409, "No parent folder"); return; }
            Directory.CreateDirectory(fs);
            SendStatus(x, 201, "Created");
            Changed(rel, "folder");
        }

        static void CopyDir(string src, string dst)
        {
            Directory.CreateDirectory(dst);
            foreach (string f in Directory.GetFiles(src)) File.Copy(f, dst + Path.DirectorySeparatorChar + Path.GetFileName(f), true);
            foreach (string d in Directory.GetDirectories(src)) CopyDir(d, dst + Path.DirectorySeparatorChar + Path.GetFileName(d));
        }

        void DoMoveCopy(Ctx x, string fs, string rel, bool move)
        {
            x.B.Drain();
            string dest = x.Header("destination");
            if (dest == null) { SendStatus(x, 400, "No destination"); return; }
            string drel;
            string dfs = Map(dest, out drel);
            if (dfs == null || WriteRefused(drel)) { SendStatus(x, 403, "Forbidden"); return; }
            if (IsJunk(drel)) { SendStatus(x, 403, "Not stored"); return; }
            bool srcDir = Directory.Exists(fs), srcFile = !srcDir && File.Exists(fs);
            if (!srcDir && !srcFile) { SendStatus(x, 404, "Not found"); return; }
            if (move && WriteRefused(rel)) { SendStatus(x, 403, "Forbidden"); return; }
            if (move && srcDir && ContainsProtected(fs)) { SendStatus(x, 403, "Holds an update file"); return; }
            if (drel.ToLower() == rel.ToLower()) { SendStatus(x, 403, "Same place"); return; }
            if (srcDir && drel.ToLower().StartsWith(rel.ToLower() + "/")) { SendStatus(x, 403, "Inside itself"); return; }
            string ow = x.Header("overwrite");
            bool overwrite = ow == null || ow.ToUpper() != "F";
            bool destExists = Directory.Exists(dfs) || File.Exists(dfs);
            if (destExists && !overwrite) { SendStatus(x, 412, "Exists"); return; }
            if (!Directory.Exists(ParentOf(dfs))) { SendStatus(x, 409, "No parent folder"); return; }
            lock (fsLock)
            {
                if (destExists)
                {
                    if (Directory.Exists(dfs)) { if (ContainsProtected(dfs)) { SendStatus(x, 403, "Holds an update file"); return; } Directory.Delete(dfs, true); }
                    else File.Delete(dfs);
                }
                if (move)
                {
                    if (srcDir) Directory.Move(fs, dfs); else File.Move(fs, dfs);
                }
                else
                {
                    if (srcDir) CopyDir(fs, dfs); else File.Copy(fs, dfs, true);
                }
            }
            SendStatus(x, destExists ? 204 : 201, "Done");
            Changed(drel, move ? "moved" : "copied");
        }

        void DoLock(Ctx x, string fs, string rel)
        {
            x.B.Drain();
            string token = "opaquelocktoken:" + Guid.NewGuid().ToString();
            string xml = "<?xml version=\"1.0\" encoding=\"utf-8\"?><D:prop xmlns:D=\"DAV:\"><D:lockdiscovery><D:activelock>" +
                "<D:locktype><D:write/></D:locktype><D:lockscope><D:exclusive/></D:lockscope><D:depth>0</D:depth>" +
                "<D:owner>booklink</D:owner><D:timeout>Second-600</D:timeout><D:locktoken><D:href>" + token + "</D:href></D:locktoken>" +
                "<D:lockroot><D:href>" + Esc(Encode2(rel)) + "</D:href></D:lockroot></D:activelock></D:lockdiscovery></D:prop>";
            SendBytes(x, 200, "application/xml; charset=utf-8", Encoding.UTF8.GetBytes(xml), "Lock-Token: <" + token + ">\r\n", false);
        }
    }
}
