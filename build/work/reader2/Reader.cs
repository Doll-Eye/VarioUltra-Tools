using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows.Forms;
using nt;
using nt.StandardDialogs;

namespace ReaderBody
{
    // The whole Reader. It is compiled twice: into the host (ntAppsReader.dll, the built-in copy) and into every
    // reader_core_NNN.dll (the copy that can be replaced by copying a file). Version and source are logged at each open.
    public delegate bool MenuHook();

    public static class Hooks
    {
        // Set only by the host; the library form calls it on a menu click and, when it returns true, does nothing more.
        public static MenuHook MenuClick;
    }

    // BAUM's word wrap (nt.dll Braille.FormatNoWordWrap, used when a text box has ShowWholeWords on): the braille line is
    // padded with spaces so that a word that would be split at the end of a display segment starts the next one. The
    // braille object then counts in the padded line (brl_cursor, StartPos), so a column there is not a character offset
    // in the text. This is a copy of its logic that also records where every character lands.
    public static class WordWrapMap
    {
        // map[i] = place of s[i] in the padded line (map[s.Length] = the end of the last word); plen = padded length.
        public static int[] Build(string s, int cells, out int plen)
        {
            int[] map = new int[s.Length + 1];
            StringBuilder sb = new StringBuilder();
            int num = 0, o = 0;
            if (cells < 1) cells = 1;
            string[] words = s.Split(' ');
            for (int w = 0; w < words.Length; w++)
            {
                string t = words[w];
                if (num + t.Length > cells) { sb.Append(' ', cells - num); num = 0; }
                int at = sb.Length;
                sb.Append(t);
                num += t.Length;
                for (int k = 0; k < t.Length; k++) map[o + k] = at + k;
                map[o + t.Length] = sb.Length;
                while (num >= cells) num -= cells;
                if (num > 0) { sb.Append(' '); num++; }
                o += t.Length + 1;
            }
            plen = sb.Length;
            return map;
        }

        // The padded place of character i.
        public static int Forward(int[] map, int i)
        {
            if (i < 0) i = 0;
            if (i >= map.Length) i = map.Length - 1;
            return map[i];
        }

        // The character shown at padded place p; in a padding gap, the first character after it.
        public static int Back(int[] map, int p)
        {
            int best = -1;
            for (int i = 0; i < map.Length; i++)
            {
                if (map[i] == p) best = i;
                else if (map[i] > p) { if (best < 0) best = i; break; }
            }
            return best < 0 ? map.Length - 1 : best;
        }
    }

    public static class Info
    {
        public const string Version = "1.9";
        public static string Source = "built-in";
        public static string Label { get { return Source + " " + Version; } }
    }

    internal static class Log
    {
        const int KeepLines = 300, MaxBytes = 40000;
        static string F { get { return "\\Flashdisk\\Reader\\reader_log.txt"; } }

        // Keeps only the last n lines (called at load and when the file grows too big).
        public static void Trim(int n)
        {
            try
            {
                if (!File.Exists(F)) return;
                List<string> lines = new List<string>();
                using (StreamReader r = new StreamReader(F, Encoding.UTF8))
                {
                    string l;
                    while ((l = r.ReadLine()) != null) lines.Add(l.Replace("\uFEFF", ""));
                }
                if (lines.Count <= n) return;
                string tmp = F + ".tmp";
                using (StreamWriter w = new StreamWriter(tmp, false, new UTF8Encoding(false)))
                {
                    for (int i = lines.Count - n; i < lines.Count; i++) w.WriteLine(lines[i]);
                }
                File.Delete(F);
                File.Move(tmp, F);
            }
            catch (Exception) { }
        }

        public static void Trim() { Trim(KeepLines); }

        public static void W(string m)
        {
            try
            {
                string dir = "\\Flashdisk\\Reader";
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                try { if (File.Exists(F) && new FileInfo(F).Length > MaxBytes) Trim(KeepLines); } catch (Exception) { }
                using (StreamWriter w = new StreamWriter(F, true, new UTF8Encoding(false)))
                    w.WriteLine(System.DateTime.Now.ToString("HH:mm:ss") + " " + m);
            }
            catch (Exception) { }
        }
        public static void E(string where, Exception ex)
        {
            try { W(where + ": " + ex.GetType().Name + ": " + ex.Message); } catch (Exception) { }
        }
    }

    internal static class Store
    {
        public const string Dir = "\\Flashdisk\\Reader";
        public static string PosFile { get { return Dir + "\\positions.txt"; } }
        public static string TmpFile { get { return Dir + "\\positions.tmp"; } }

        // path -> [offset, ticks]
        public static Dictionary<string, long[]> Load()
        {
            Dictionary<string, long[]> d = new Dictionary<string, long[]>();
            int bad = 0;
            try
            {
                string f = PosFile;
                // A save that was cut off between deleting the old file and renaming the new one leaves only the tmp file.
                if (!File.Exists(f) && File.Exists(TmpFile)) f = TmpFile;
                if (!File.Exists(f)) return d;
                using (StreamReader r = new StreamReader(f, Encoding.UTF8))
                {
                    string line;
                    while ((line = r.ReadLine()) != null)
                    {
                        // Older versions wrote a byte order mark, which this device's StreamReader keeps as a character
                        // in front of the first number, so the first entry could never be read back.
                        line = line.Replace("\uFEFF", "").Trim('\r', '\n');
                        if (line.Length == 0) continue;
                        string[] p = line.Split('\t');
                        if (p.Length < 3) { bad++; continue; }
                        long off, ticks;
                        try { off = long.Parse(p[0].Trim()); ticks = long.Parse(p[1].Trim()); } catch (Exception) { bad++; continue; }
                        d[p[2]] = new long[] { off, ticks };
                    }
                }
            }
            catch (Exception ex) { Log.E("Store.Load", ex); }
            if (bad > 0) Log.W("positions: " + bad.ToString() + " unreadable line(s) skipped, " + d.Count.ToString() + " read");
            return d;
        }

        public static void Save(Dictionary<string, long[]> d)
        {
            try
            {
                if (!Directory.Exists(Dir)) Directory.CreateDirectory(Dir);
                // Written without a byte order mark, to a tmp file first, so a power cut cannot leave a half file.
                using (StreamWriter w = new StreamWriter(TmpFile, false, new UTF8Encoding(false)))
                {
                    foreach (KeyValuePair<string, long[]> kv in d)
                        w.WriteLine(kv.Value[0].ToString() + "\t" + kv.Value[1].ToString() + "\t" + kv.Key);
                }
                if (File.Exists(PosFile)) File.Delete(PosFile);
                File.Move(TmpFile, PosFile);
            }
            catch (Exception ex) { Log.E("Store.Save", ex); }
        }
    }

    internal static class TextLoader
    {
        const string AsciiBraille = " A1B'K2L@CIF/MSP\"E3H9O6R^DJG>NTQ,*5<-U8V.%[$+X!&;:4\\0Z7(_?W]#Y)=";

        public static List<int> PageBreaks = new List<int>();

        public static bool IsBook(string ext)
        {
            ext = ext.ToLower();
            return ext == ".txt" || ext == ".brf" || ext == ".rtf" || ext == ".docx" || ext == ".doc";
        }

        // Returns the book text with plain \n line ends.
        public static string Read(string path)
        {
            string ext = Path.GetExtension(path).ToLower();
            string s;
            if (ext == ".brf") s = BrfToUnicode(DecodeBytes(ReadChunks(path)));
            else if (ext == ".rtf") s = StripRtf(DecodeBytes(ReadChunks(path)));
            else if (ext == ".docx" || ext == ".doc") s = ConvertWithDoc2Txt(path);
            else s = DecodeBytes(ReadChunks(path));
            s = s.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\0", "");
            // Form feeds are page breaks (kept as offsets for the Contents list); they show as line ends.
            PageBreaks = new List<int>();
            for (int i = 0; i < s.Length; i++) if (s[i] == '\f') PageBreaks.Add(i + 1);
            s = s.Replace('\f', '\n');
            return s;
        }

        const int MaxBytes = 4 * 1024 * 1024;

        // Reads in 32 KB chunks; refuses files that are too big for the device's memory.
        static byte[] ReadChunks(string path)
        {
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                long len = fs.Length;
                if (len > MaxBytes) throw new Exception("file too big (4 MB limit)");
                byte[] all = new byte[(int)len];
                int got = 0;
                while (got < all.Length)
                {
                    int n = fs.Read(all, got, Math.Min(32768, all.Length - got));
                    if (n <= 0) break;
                    got += n;
                }
                if (got < all.Length) { byte[] t = new byte[got]; Array.Copy(all, t, got); all = t; }
                return all;
            }
        }

        static string DecodeBytes(byte[] b)
        {
            if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE) return Encoding.Unicode.GetString(b, 2, b.Length - 2);
            if (b.Length >= 2 && b[0] == 0xFE && b[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(b, 2, b.Length - 2);
            if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF) return Encoding.UTF8.GetString(b, 3, b.Length - 3);
            // UTF-16 without a mark: many zero bytes
            int zeros = 0, n = Math.Min(b.Length, 400);
            for (int i = 0; i < n; i++) if (b[i] == 0) zeros++;
            if (n > 0 && zeros * 4 > n) return Encoding.Unicode.GetString(b, 0, b.Length);
            try { return new UTF8Encoding(false, true).GetString(b, 0, b.Length); }
            catch (Exception) { return Encoding.GetEncoding(1252).GetString(b, 0, b.Length); }
        }

        // Ready-made braille ASCII becomes Unicode braille cells, so it is shown as cells and never translated again.
        static string BrfToUnicode(string s)
        {
            StringBuilder sb = new StringBuilder(s.Length);
            foreach (char c0 in s)
            {
                char c = c0;
                if (c == '\r' || c == '\n' || c == '\f') { sb.Append(c); continue; }
                if (c >= 'a' && c <= 'z') c = (char)(c - 32);
                int i = c >= ' ' && c <= '_' ? AsciiBraille.IndexOf(c) : -1;
                if (i >= 0) sb.Append((char)(0x2800 + i));
                else sb.Append((char)0x2800);
            }
            return sb.ToString();
        }

        static string ConvertWithDoc2Txt(string path)
        {
            if (new FileInfo(path).Length > MaxBytes) throw new Exception("file too big (4 MB limit)");
            string tmp = "\\Temp\\reader_conv.txt";
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception) { }
            string p = path.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&apos;");
            Process pr = Process.Start(Strings.Pathes.Local + "\\doc2txt.exe",
                "<doc2txt><open>" + p + "</open><save>" + tmp + "</save></doc2txt>");
            if (pr == null) throw new Exception("converter missing");
            if (!pr.WaitForExit(30000))
            {
                try { pr.Kill(); } catch (Exception) { }
                throw new Exception("converter timed out");
            }
            if (pr.ExitCode != 0 || !File.Exists(tmp)) throw new Exception("could not convert");
            string s = DecodeBytes(ReadChunks(tmp));
            try { File.Delete(tmp); } catch (Exception) { }
            return s;
        }

        static string StripRtf(string rtf)
        {
            StringBuilder sb = new StringBuilder();
            Stack<bool> skipStack = new Stack<bool>();
            bool skip = false; int n = rtf.Length; int i = 0; int uc = 1;
            while (i < n)
            {
                char c = rtf[i];
                if (c == '{') { skipStack.Push(skip); i++; }
                else if (c == '}') { if (skipStack.Count > 0) skip = skipStack.Pop(); i++; }
                else if (c == '\\')
                {
                    i++; if (i >= n) break;
                    char d = rtf[i];
                    if (d == '\\' || d == '{' || d == '}') { if (!skip) sb.Append(d); i++; }
                    else if (d == '\'')
                    {
                        if (i + 2 < n) { try { int v = Convert.ToInt32(rtf.Substring(i + 1, 2), 16); if (!skip) sb.Append(Encoding.GetEncoding(1252).GetString(new byte[] { (byte)v }, 0, 1)); } catch (Exception) { } }
                        i += 3;
                    }
                    else if (d == '*') { skip = true; i++; }
                    else if (d == '~') { if (!skip) sb.Append(' '); i++; }
                    else if (d == '\n' || d == '\r') { if (!skip) sb.Append('\n'); i++; }
                    else if (char.IsLetter(d))
                    {
                        int st = i; while (i < n && char.IsLetter(rtf[i])) i++;
                        string w = rtf.Substring(st, i - st);
                        int sign = 1; int num = 0; bool hasNum = false;
                        if (i < n && rtf[i] == '-') { sign = -1; i++; }
                        while (i < n && char.IsDigit(rtf[i])) { num = num * 10 + (rtf[i] - '0'); hasNum = true; i++; }
                        if (i < n && rtf[i] == ' ') i++;
                        if (w == "fonttbl" || w == "colortbl" || w == "stylesheet" || w == "info" || w == "pict" || w == "header" || w == "footer" || w == "footnote") skip = true;
                        else if (w == "uc" && hasNum) uc = num;
                        else if (!skip)
                        {
                            if (w == "par" || w == "line" || w == "sect" || w == "page") sb.Append('\n');
                            else if (w == "tab") sb.Append('\t');
                            else if (w == "emdash") sb.Append('-');
                            else if (w == "endash") sb.Append('-');
                            else if (w == "u" && hasNum)
                            {
                                int cp = sign * num; if (cp < 0) cp += 65536;
                                sb.Append((char)cp);
                                int k = uc; while (k > 0 && i < n) { if (rtf[i] == '\\' && i + 3 < n && rtf[i + 1] == '\'') i += 4; else i++; k--; }
                            }
                        }
                    }
                    else i++;
                }
                else { if (!skip && c != '\r' && c != '\n') sb.Append(c); i++; }
            }
            return sb.ToString();
        }
    }

    // ----- library -----
    // The constructor does what hello's did: one Form, its AppManager and its FormReader. Nothing else.
    internal class BookItem
    {
        public string Path, Name;
        public BookItem(string p) { Path = p; Name = System.IO.Path.GetFileName(p); }
        public override string ToString() { return Name; }
    }

    public class frmReader : Form
    {
        private AppManager appManager;
        private FormReader formReader;
        private nt.Controls.ListBox list;
        private List<string> paths = new List<string>();
        private frmReaderBook book;
        private MenuItem miDelete;
        private string deletePath;          // the book waiting for the menu to close, then for the yes or no
        private string askingPath;          // the book the yes/no box is about
        private System.Windows.Forms.Timer askTimer;

        // hostForm is true only for the form the host builds at load (it owns the main-menu entry).
        // A core builds its own library form later, with hostForm false: no AppManager, as Contents does.
        public frmReader(bool hostForm)
        {
            this.Text = "frmReader";
            this.WindowState = FormWindowState.Maximized;

            list = new nt.Controls.ListBox();
            list.Name = "BookList";
            list.Location = new Point(0, 0);
            list.Size = new Size(200, 200);
            this.Controls.Add(list);

            if (!hostForm)
            {
                // The command menu (the display's S3 key opens it, as in BAUM's own apps). Only on the form a core
                // builds later: the host's form at load stays exactly as it was (docs/MODULES.md, one form per module).
                MainMenu mm = new MainMenu();
                MenuItem top = new MenuItem();
                top.Text = "Books";
                miDelete = new MenuItem();
                miDelete.Text = "Delete book";
                miDelete.Click += new EventHandler(OnDeleteMenuClick);
                top.MenuItems.Add(miDelete);
                mm.MenuItems.Add(top);
                this.Menu = mm;
            }

            if (hostForm)
            {
                appManager = new AppManager(this);
                appManager.AddMenuItem("Reader");
                appManager.On_MenuItemClick += new AppManager.On_MenuItemClickEventHandler(OnMenuItem);
            }

            formReader = new FormReader(this);
            formReader.ON_DeviceKey += new FormReader.ON_DeviceKeyEventHandler(OnKey);
            if (!hostForm) formReader.ON_MenuClosed += new FormReader.ON_MenuClosedEventHandler(OnLibMenuClosed);
        }

        private void OnMenuItem(MenuItem mi)
        {
            Log.W("menu click");
            try
            {
                // The host may hand the work to a reader_core file; when it does not, the built-in Reader goes on.
                MenuHook h = Hooks.MenuClick;
                if (h != null)
                {
                    bool handled = false;
                    try { handled = h(); } catch (Exception ex) { Log.E("MenuHook", ex); }
                    if (handled) return;
                }
                Info.Source = "built-in";
                Log.W("open library: running " + Info.Label);
                if (!this.Visible) this.Show();
                this.BringToFront();
                FillList();
                formReader.SetInitialFocus(list);
            }
            catch (Exception ex) { Log.E("OnMenuItem", ex); }
        }

        public void ShowLibrary()
        {
            try
            {
                Log.W("show library: running " + Info.Label);
                this.Show();
                this.BringToFront();
                FillList();
                formReader.SetInitialFocus(list);
            }
            catch (Exception ex) { Log.E("ShowLibrary", ex); }
        }

        private void FillList()
        {
            Dictionary<string, long[]> pos = Store.Load();
            List<string> found = new List<string>();
            string root = "\\Flashdisk";
            AddFrom(root, found);
            try
            {
                foreach (string d in Directory.GetDirectories(root))
                {
                    string name = Path.GetFileName(d);
                    if (string.Compare(name, "Reader", true) == 0) continue;
                    AddFrom(d, found);
                }
            }
            catch (Exception ex) { Log.E("GetDirectories", ex); }
            found.Sort(delegate(string a, string b)
            {
                long ta = pos.ContainsKey(a) ? pos[a][1] : 0, tb = pos.ContainsKey(b) ? pos[b][1] : 0;
                if (ta != tb) return tb.CompareTo(ta);
                return string.Compare(Path.GetFileName(a), Path.GetFileName(b), true);
            });
            paths = found;
            list.BeginUpdate();
            list.Items.Clear();
            if (found.Count == 0) list.Items.Add(new BookItem("No books found in Flashdisk"));
            foreach (string f in found) list.Items.Add(new BookItem(f));
            list.EndUpdate();
            if (list.Items.Count > 0) list.SelectedIndex = 0;
            Log.W("FillList found " + found.Count.ToString() + ", list has " + list.Items.Count.ToString());
        }

        private static void AddFrom(string dir, List<string> found)
        {
            try
            {
                foreach (string f in Directory.GetFiles(dir))
                {
                    string fn = Path.GetFileName(f);
                    if (fn.ToLower().StartsWith("vario_update")) continue;
                    if (TextLoader.IsBook(Path.GetExtension(f))) found.Add(f);
                }
            }
            catch (Exception ex) { Log.E("AddFrom " + dir, ex); }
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
                    int i = list.SelectedIndex;
                    if (i >= 0 && i < paths.Count) { Log.W("open " + paths[i]); OpenBook(paths[i]); }
                }
                else if (ListKeys.Vertical(list, ie)) consumed = true;
                else if (ie.IsCommand("B97,B907") || ie.IsCommand("'delete'"))
                {
                    // BAUM's file manager deletes with B7+Space (shortcut "B79" in FileManager.xml) or the Delete key.
                    consumed = true;
                    AskDelete();
                }
            }
            catch (Exception ex) { Log.E("OnKey", ex); Fail(ex); }
        }

        // ----- deleting a book (Reader 1.7) -----
        private void OnDeleteMenuClick(object sender, EventArgs e)
        {
            try
            {
                int i = list.SelectedIndex;
                deletePath = (i >= 0 && i < paths.Count) ? paths[i] : null;
                // The question is asked when the menu has closed; the timer is the fall-back if that event comes first.
                if (askTimer == null)
                {
                    askTimer = new System.Windows.Forms.Timer();
                    askTimer.Interval = 500;
                    askTimer.Tick += new EventHandler(delegate(object o, EventArgs ea) { askTimer.Enabled = false; AskPending(); });
                }
                askTimer.Enabled = false;
                askTimer.Enabled = true;
            }
            catch (Exception ex) { Log.E("DeleteMenuClick", ex); }
        }

        private void OnLibMenuClosed(bool manually)
        {
            try { AskPending(); }
            catch (Exception ex) { Log.E("LibMenuClosed", ex); }
        }

        private void AskPending()
        {
            string p = deletePath;
            deletePath = null;
            if (p != null) AskDeleteOf(p);
        }

        private void AskDelete()
        {
            int i = list.SelectedIndex;
            if (i < 0 || i >= paths.Count) { MsgBox.ShowHint("No book to delete", MsgBox.enHintType.hint); return; }
            AskDeleteOf(paths[i]);
        }

        // Only a file that is in the list just shown, is a book, and is not one of the protected names can be deleted.
        private bool CanDelete(string p)
        {
            if (p == null || !paths.Contains(p)) return false;
            string fn = Path.GetFileName(p);
            string lo = fn.ToLower();
            if (lo.StartsWith("vario_update")) return false;
            if (lo == "positions.txt" || lo == "positions.tmp" || lo == "reader_log.txt") return false;
            if (lo.StartsWith("reader_core_") || lo.StartsWith("app_")) return false;
            if (!TextLoader.IsBook(Path.GetExtension(p))) return false;
            if (Directory.Exists(p) || !File.Exists(p)) return false;
            return true;
        }

        private void AskDeleteOf(string p)
        {
            if (!CanDelete(p)) { Log.W("delete refused: " + p); MsgBox.ShowHint("Cannot delete this", MsgBox.enHintType.warning); return; }
            askingPath = p;
            Log.W("delete asked: " + p);
            MsgBox.Show("Delete " + Path.GetFileName(p) + "? This cannot be undone.", MsgBox.enButtons.YesNo, MsgBox.enDefaultBt.BtNo, new MsgBox.MsgBoxDone(OnDeleteAnswer));
        }

        private void OnDeleteAnswer(DialogResult r)
        {
            string p = askingPath;
            askingPath = null;
            try
            {
                if (p == null || r != DialogResult.Yes) { Log.W("delete not confirmed"); return; }
                if (!CanDelete(p)) { Log.W("delete refused at the end: " + p); return; }
                int idx = list.SelectedIndex;
                File.Delete(p);
                // Its contents file goes with it, and only with it: the name is always the book's own name plus ".toc".
                try { string tf = TocFile.PathFor(p); if (File.Exists(tf)) File.Delete(tf); if (File.Exists(tf + ".tmp")) File.Delete(tf + ".tmp"); }
                catch (Exception ex) { Log.E("delete toc", ex); }
                try
                {
                    Dictionary<string, long[]> pos = Store.Load();
                    if (pos.Remove(p)) Store.Save(pos);
                }
                catch (Exception ex) { Log.E("delete positions", ex); }
                Log.W("deleted " + p);
                FillList();
                // The order does not change, so the same place holds the next book (the previous one if it was the last).
                int n = paths.Count;
                if (n > 0) list.SelectedIndex = Math.Min(idx < 0 ? 0 : idx, n - 1);
                MsgBox.ShowHint("Deleted", MsgBox.enHintType.hint);
            }
            catch (Exception ex)
            {
                Log.E("delete", ex);
                try { MsgBox.ShowHint("Could not delete", MsgBox.enHintType.warning); } catch (Exception) { }
            }
            try { formReader.SetInitialFocus(list); } catch (Exception) { }
        }

        private void OpenBook(string path)
        {
            try
            {
                // The book form is built only now, when the user opens a book.
                if (book == null) book = new frmReaderBook(this);
                if (book.Open(path))
                {
                    book.Show();
                    book.BringToFront();
                    book.Focus();
                }
            }
            catch (Exception ex) { Log.E("OpenBook", ex); Fail(ex); }
        }

        internal static void Fail(Exception ex)
        {
            Log.E("Fail", ex);
            try
            {
                string m = ex.Message; if (m == null) m = "error";
                if (m.Length > 30) m = m.Substring(0, 30);
                MsgBox.ShowHint("Cannot open: " + m, MsgBox.enHintType.warning);
            }
            catch (Exception) { }
        }
    }

    // ----- contents -----
    // TOC-LOGIC-BEGIN (pure logic, no device classes: extracted and run on the Mac by the offline check)
    internal class ContentItem
    {
        public int Pos; public string Title; public int Level;
        public ContentItem(int pos, string title) { Pos = pos; Title = title; Level = 1; }
        public ContentItem(int pos, int level, string title) { Pos = pos; Title = title; Level = level; }
        public override string ToString() { return Title; }
    }

    internal static class Headings
    {
        static readonly string[] Numbered = { "chapter", "part", "book" };
        static readonly string[] Plain = { "prologue", "epilogue", "introduction", "preface", "foreword", "afterword", "appendix", "contents" };
        static readonly string[] NumWords = { "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven", "twelve",
            "thirteen", "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen", "twenty", "thirty", "forty", "fifty", "sixty",
            "seventy", "eighty", "ninety", "hundred", "first", "second", "third", "fourth", "fifth", "sixth", "seventh", "eighth", "ninth", "tenth" };

        static bool StartsWord(string lower, string key)
        {
            if (!lower.StartsWith(key)) return false;
            return lower.Length == key.Length || !char.IsLetter(lower[key.Length]);
        }

        static bool IsNumberToken(string t)
        {
            if (t.Length == 0) return false;
            if (char.IsDigit(t[0])) return true;
            foreach (string w in NumWords) if (t == w) return true;
            if (t.Length <= 8)
            {
                bool roman = true;
                foreach (char c in t) if ("ivxlcdm".IndexOf(c) < 0) { roman = false; break; }
                if (roman) return true;
            }
            return false;
        }

        static bool IsHeadingWord(string ln)
        {
            string lower = ln.ToLower();
            foreach (string k in Plain) if (StartsWord(lower, k)) return ln.Length <= 60;
            foreach (string k in Numbered)
            {
                if (!StartsWord(lower, k)) continue;
                if (ln.Length > 80) return false;
                int i = k.Length;
                while (i < lower.Length && !char.IsLetterOrDigit(lower[i])) i++;
                int st = i;
                while (i < lower.Length && char.IsLetterOrDigit(lower[i])) i++;
                return IsNumberToken(lower.Substring(st, i - st));
            }
            return false;
        }

        public const int MaxTitle = 60;

        static string CleanTitle(string ln)
        {
            string t = ln.Replace('\t', ' ').Replace('\r', ' ').Replace('\f', ' ').Trim();
            if (t.Length > MaxTitle) t = t.Substring(0, MaxTitle).Trim();
            return t;
        }

        static int WordLevel(string ln)
        {
            string lower = ln.ToLower();
            if (StartsWord(lower, "chapter")) return 2;
            return 1;
        }

        static bool HasLetterOrDigit(string s)
        {
            foreach (char c in s) if (char.IsLetterOrDigit(c)) return true;
            return false;
        }

        // A heading in plain text, found three ways (docs/MODULES.md, "Contents files"):
        //  1. a line that starts with 1 to 6 "#" and a space (level = the number of #);
        //  2. a line such as "Chapter 1", "CHAPTER ONE", "Part Two", "Prologue", "Epilogue", "Contents" with a blank line before it;
        //  3. any short line (under 80 characters, no full stop at the end, not starting with a lower-case letter) with a blank line
        //     before and after. Rule 3 is dropped when it would pick out more than one line in 15, which means the book has a blank
        //     line between all its paragraphs and these lines are only short paragraphs.
        // pos is where the line starts, counted in characters of the text exactly as TextLoader.Read returns it.
        public static List<ContentItem> Scan(string t)
        {
            int n = t.Length;
            List<int> ls = new List<int>(), le = new List<int>();
            List<bool> blank = new List<bool>();
            int pos = 0, nonBlank = 0;
            while (pos < n)
            {
                int e = t.IndexOf('\n', pos);
                if (e < 0) e = n;
                bool bl = true;
                for (int i = pos; i < e; i++) if (!char.IsWhiteSpace(t[i])) { bl = false; break; }
                ls.Add(pos); le.Add(e); blank.Add(bl);
                if (!bl) nonBlank++;
                pos = e + 1;
            }
            List<ContentItem> all = new List<ContentItem>();
            List<bool> generic = new List<bool>();
            int genCount = 0;
            for (int i = 0; i < ls.Count; i++)
            {
                if (blank[i] || le[i] - ls[i] > 120) continue;
                string ln = t.Substring(ls[i], le[i] - ls[i]).Trim();
                bool prevBlank = i == 0 || blank[i - 1];
                bool nextBlank = i == ls.Count - 1 || blank[i + 1];
                ContentItem item = null; bool gen = false;
                if (ln[0] == '#')
                {
                    int h = 0;
                    while (h < ln.Length && ln[h] == '#') h++;
                    if (h <= 6 && (h == ln.Length || ln[h] == ' ' || ln[h] == '\t'))
                    {
                        string title = CleanTitle(ln.Substring(h).Trim());
                        if (title.Length > 0) item = new ContentItem(ls[i], h, title);
                    }
                }
                if (item == null && prevBlank && IsHeadingWord(ln)) item = new ContentItem(ls[i], WordLevel(ln), CleanTitle(ln));
                if (item == null && prevBlank && nextBlank && ln.Length < 80 && HasLetterOrDigit(ln))
                {
                    char last = ln[ln.Length - 1];
                    if (last != '.' && last != ',' && last != ';' && !char.IsLower(ln[0]) && ln[0] != '[' && ln[0] != '*')
                    {
                        item = new ContentItem(ls[i], 2, CleanTitle(ln)); gen = true;
                    }
                }
                if (item == null) continue;
                if (all.Count > 0 && string.Compare(all[all.Count - 1].Title, item.Title, true) == 0) continue;
                all.Add(item); generic.Add(gen);
                if (gen) genCount++;
            }
            if (genCount * 15 > nonBlank)
            {
                List<ContentItem> keep = new List<ContentItem>();
                for (int i = 0; i < all.Count; i++) if (!generic[i]) keep.Add(all[i]);
                return keep;
            }
            return all;
        }

        public static List<ContentItem> Tenths(int len)
        {
            List<ContentItem> r = new List<ContentItem>();
            for (int k = 0; k < 10; k++)
                r.Add(new ContentItem((int)((long)len * k / 10), k == 0 ? "Start" : (k * 10).ToString() + " percent"));
            return r;
        }

        public static List<ContentItem> Pages(List<int> breaks, int len)
        {
            List<ContentItem> r = new List<ContentItem>();
            r.Add(new ContentItem(0, "Page 1"));
            foreach (int b in breaks)
                if (b > 0 && b < len && b > r[r.Count - 1].Pos) r.Add(new ContentItem(b, "Page " + (r.Count + 1).ToString()));
            return r;
        }
    }

    // The contents file: "<book file name>.toc" next to the book (docs/MODULES.md, "Contents files").
    internal static class TocFile
    {
        public const string Magic = "VARIOTOC 1";
        public static string PathFor(string book) { return book + ".toc"; }

        // The headings in the file, or null when there is no usable file (missing, unreadable, or written for another
        // version of the book: the size or the date does not match).
        public static List<ContentItem> Load(string book, long size, long ticks, int textLen)
        {
            try
            {
                string f = PathFor(book);
                if (!File.Exists(f)) return null;
                List<ContentItem> r = new List<ContentItem>();
                using (StreamReader rd = new StreamReader(f, Encoding.UTF8))
                {
                    string line = rd.ReadLine();
                    if (line == null) return null;
                    line = line.Replace("\uFEFF", "").Trim('\r', '\n');
                    string[] h = line.Split('\t');
                    if (h.Length < 3 || h[0].Trim() != Magic) return null;
                    if (long.Parse(h[1].Trim()) != size) return null;
                    string d = h[2].Trim();
                    if (d != "-" && long.Parse(d) != ticks) return null;
                    int last = -1;
                    while ((line = rd.ReadLine()) != null)
                    {
                        line = line.Trim('\r', '\n');
                        if (line.Length == 0) continue;
                        string[] p = line.Split('\t');
                        if (p.Length < 3) return null;
                        int off = int.Parse(p[0].Trim()), lev = int.Parse(p[1].Trim());
                        if (off < 0 || off >= textLen || off <= last || p[2].Trim().Length == 0) return null;
                        last = off;
                        r.Add(new ContentItem(off, lev, p[2].Trim()));
                    }
                }
                return r;
            }
            catch (Exception) { return null; }
        }

        // Written to a temporary file first and then put in place, as positions.txt is, so a power cut cannot leave half a file.
        public static void Save(string book, long size, long ticks, List<ContentItem> items)
        {
            string f = PathFor(book), tmp = f + ".tmp";
            using (StreamWriter w = new StreamWriter(tmp, false, new UTF8Encoding(false)))
            {
                w.Write(Magic + "\t" + size.ToString() + "\t" + ticks.ToString() + "\n");
                foreach (ContentItem c in items)
                    w.Write(c.Pos.ToString() + "\t" + c.Level.ToString() + "\t" + c.Title.Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ') + "\n");
            }
            if (File.Exists(f)) File.Delete(f);
            File.Move(tmp, f);
        }
    }
    // TOC-LOGIC-END

    // Moves a list one item up or down on the vertical keys. The framework's ListBox steps only on the left and right keys
    // (Commands.List_Prev, List_Next); BAUM's own vertical lists (file manager) answer the up and down keys (Tree_Prev, Tree_Next).
    // Setting SelectedIndex makes the framework speak and show the new item by itself.
    internal static class ListKeys
    {
        public static bool Vertical(nt.Controls.ListBox list, Keyboard.clsDeviceKeys ie)
        {
            int d;
            if (ie.IsCommand(Keyboard.Commands.Tree_Next)) d = 1;
            else if (ie.IsCommand(Keyboard.Commands.Tree_Prev)) d = -1;
            else return false;
            int n = list.Items.Count, i = list.SelectedIndex + d;
            if (n == 0) return true;
            if (i < 0 || i >= n) { try { Audio.beep(Audio.enBeep.err, false); } catch (Exception) { } return true; }
            list.SelectedIndex = i;
            return true;
        }
    }

    // Built only when Contents is first asked for, never at load.
    internal class frmContents : Form
    {
        private FormReader formReader;
        private nt.Controls.ListBox list;
        private frmReaderBook owner;
        private List<ContentItem> items = new List<ContentItem>();

        public frmContents(frmReaderBook o)
        {
            owner = o;
            this.Text = "frmContents";
            this.WindowState = FormWindowState.Maximized;
            list = new nt.Controls.ListBox();
            list.Name = "ContentsList";
            list.Location = new Point(0, 0);
            list.Size = new Size(200, 200);
            this.Controls.Add(list);
            formReader = new FormReader(this);
            formReader.ON_DeviceKey += new FormReader.ON_DeviceKeyEventHandler(OnKey);
        }

        public void ShowList(List<ContentItem> its, int sel)
        {
            items = its;
            list.BeginUpdate();
            list.Items.Clear();
            foreach (ContentItem c in its) list.Items.Add(c);
            list.EndUpdate();
            if (list.Items.Count > 0) list.SelectedIndex = Math.Max(0, Math.Min(sel, list.Items.Count - 1));
            this.Show();
            this.BringToFront();
            formReader.SetInitialFocus(list);
        }

        private void OnKey(FormReader.clsControl c, Keyboard.clsDeviceKeys ie, ref bool consumed)
        {
            try
            {
                if (ie.IsCommand(Keyboard.Commands.Button_ActivateCancelButton))
                {
                    consumed = true;
                    this.Hide();
                    owner.ContentsDone(-1);
                }
                else if (ie.IsCommand(Keyboard.Commands.Button_ActivateDefaultButton))
                {
                    consumed = true;
                    int i = list.SelectedIndex;
                    if (i >= 0 && i < items.Count) { this.Hide(); owner.ContentsDone(items[i].Pos); }
                }
                else if (ListKeys.Vertical(list, ie)) consumed = true;
            }
            catch (Exception ex) { Log.E("ContentsKey", ex); }
        }
    }

    // ----- one open book (no timers: the window is checked on every key) -----
    public class frmReaderBook : Form
    {
        private const int Window = 3000, EdgeZone = 500, Before = 1200, TickMs = 3000;
        private FormReader formReader;
        private nt.Controls.TextBox box;
        private frmReader lib;
        private string path;
        private string text = "";
        private int wStart, wLen;
        private int lastAbs;            // the reader's place, kept in step with every move
        private int savedAbs = -1;
        private System.Windows.Forms.Timer timer;
        private System.Windows.Forms.Timer late;     // one-shot: puts the place back a moment after NoteTaker's own focus handling
        private string lastState = "";
        private int tickCount;
        private string lastFind = "";
        private string pendingHint;
        private bool scanned;
        private List<ContentItem> heads = new List<ContentItem>();
        private List<ContentItem> tenths;
        private frmContents contents;
        private MenuItem miBooks, miContents, miWhere, miStart, miEnd, miPercent, miFind;

        public frmReaderBook(frmReader owner)
        {
            lib = owner;
            this.Text = "frmReaderBook";
            this.WindowState = FormWindowState.Maximized;
            box = new nt.Controls.TextBox();
            box.Name = "BookText";
            box.Multiline = true;
            box.ReadOnly = true;
            box.ShowWholeWords = true;     // BAUM's word wrap: words are not split at the end of the braille display (Reader 1.9)
            box.Location = new Point(0, 0);
            box.Size = new Size(200, 200);
            this.Controls.Add(box);

            // The command menu (the display's S3 key opens it, as in BAUM's own apps): one top menu whose items are listed.
            MainMenu mm = new MainMenu();
            MenuItem top = new MenuItem();
            top.Text = "Reader";
            miBooks = AddItem(top, "Books");
            miContents = AddItem(top, "Contents");
            miWhere = AddItem(top, "Where am I");
            miStart = AddItem(top, "Go to start");
            miEnd = AddItem(top, "Go to end");
            miPercent = AddItem(top, "Go to percent");
            miFind = AddItem(top, "Find");
            mm.MenuItems.Add(top);
            this.Menu = mm;

            formReader = new FormReader(this);
            formReader.ON_DeviceKey += new FormReader.ON_DeviceKeyEventHandler(OnKey);
            formReader.ON_MenuOpened += new FormReader.ON_MenuOpenedEventHandler(OnMenuOpened);
            formReader.ON_MenuClosed += new FormReader.ON_MenuClosedEventHandler(OnMenuClosed);
            // NoteTaker's text box puts the cursor back at the start of the text every time it gets the focus
            // (nt.dll: its GotFocus selects all and resets the cursor). This handler runs after that and puts it back.
            box.GotFocus += new EventHandler(OnBoxGotFocus);

            // Every event the form and its text box get is logged, because going to another application and back
            // is known to leave the place behind and the next log has to show which events really arrive.
            this.Activated += new EventHandler(delegate(object o, EventArgs e) { Ev("form Activated", true, false); });
            this.GotFocus += new EventHandler(delegate(object o, EventArgs e) { Ev("form GotFocus", true, false); });
            this.LostFocus += new EventHandler(delegate(object o, EventArgs e) { Ev("form LostFocus", false, true); });
            this.EnabledChanged += new EventHandler(delegate(object o, EventArgs e) { bool v = this.Enabled; Ev("form EnabledChanged " + v.ToString(), v, !v); });
            this.Closing += new System.ComponentModel.CancelEventHandler(delegate(object o, System.ComponentModel.CancelEventArgs e) { Ev("form Closing", false, true); });
            this.Closed += new EventHandler(delegate(object o, EventArgs e) { Ev("form Closed", false, true); });
            box.LostFocus += new EventHandler(delegate(object o, EventArgs e) { Ev("box LostFocus", false, true); });
            box.EnabledChanged += new EventHandler(delegate(object o, EventArgs e) { bool v = box.Enabled; Ev("box EnabledChanged " + v.ToString(), v, !v); });

            timer = new System.Windows.Forms.Timer();
            timer.Interval = TickMs;
            timer.Tick += new EventHandler(OnTick);

            late = new System.Windows.Forms.Timer();
            late.Interval = 250;
            late.Tick += new EventHandler(OnLate);
        }

        // ----- making NoteTaker's braille follow the caret -----
        // nt.dll: the braille line and window of a text box live in its FormReader's BO (clsTextBoxControl.myBrlOutIfc).
        // Its own cursor keys end in BO.bind_vcursor() (caret to brl_cursor_line / brl_cursor, window reset when the line
        // changes), and the display is redrawn by BO.updateBrl(). Setting box.SelectionStart alone leaves BO behind, so the
        // braille shows the old line and the next pan drags the caret back to it. Every call is by reflection, in try/catch.
        private const BindingFlags AnyInst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private static MethodInfo FindMethod(object o, string name, Type[] args)
        {
            for (Type t = o.GetType(); t != null; t = t.BaseType)
            {
                MethodInfo m = t.GetMethod(name, AnyInst | BindingFlags.DeclaredOnly, null, args, null);
                if (m != null) return m;
            }
            return null;
        }

        private static FieldInfo FindField(object o, string name)
        {
            for (Type t = o.GetType(); t != null; t = t.BaseType)
            {
                FieldInfo f = t.GetField(name, AnyInst | BindingFlags.DeclaredOnly);
                if (f != null) return f;
            }
            return null;
        }

        private void FollowCaret(string why)
        {
            string tried = "";
            try
            {
                object fr = GetMember(box, "formReaderTextBox");
                object bo = fr == null ? null : GetMember(fr, "BO");
                if (bo == null) { Log.W("follow (" + why + ") no BO: " + Snap()); return; }
                // 1. caret -> braille line, column and window
                try
                {
                    MethodInfo bv = FindMethod(bo, "bind_vcursor", new Type[0]);
                    if (bv == null) tried += " bind_vcursor=missing";
                    else { bv.Invoke(bo, null); tried += " bind_vcursor=ok"; }
                }
                catch (Exception ex) { tried += " bind_vcursor=" + ex.GetType().Name; }
                // 1b. bind_vcursor sets the column as a character offset; the braille object counts in the padded line
                try
                {
                    int ln, col, rawStart, lineLen; string label, lineText;
                    if (BoLine(bo, out ln, out col, out rawStart, out lineLen, out label, out lineText))
                    {
                        int plen;
                        int[] map = WordWrapMap.Build(label + lineText, WrapCells(), out plen);
                        int padded = WordWrapMap.Forward(map, Math.Min(box.SelectionStart - rawStart, lineLen) + (ln == 0 ? label.Length : 0));
                        FieldInfo bc = FindField(bo, "brl_cursor");
                        if (bc != null) { bc.SetValue(bo, padded); tried += " padded=" + padded.ToString(); }
                    }
                }
                catch (Exception ex) { tried += " padded=" + ex.GetType().Name; }
                // 2. say it was a cursor move, so the window slides to show the caret
                try
                {
                    FieldInfo lc = FindField(bo, "LastCmd");
                    if (lc != null) { lc.SetValue(bo, Enum.Parse(lc.FieldType, "NavigateChar", true)); tried += " lastcmd=ok"; }
                }
                catch (Exception ex) { tried += " lastcmd=" + ex.GetType().Name; }
                // 3. redraw the display from it; if that is not possible, ask the control to show itself, then the form reader
                bool shown = false;
                try
                {
                    MethodInfo ub = FindMethod(bo, "updateBrl", new Type[] { typeof(bool) });
                    if (ub != null) { ub.Invoke(bo, new object[] { false }); shown = true; tried += " updateBrl=ok"; }
                    else tried += " updateBrl=missing";
                }
                catch (Exception ex) { tried += " updateBrl=" + ex.GetType().Name; }
                if (!shown)
                {
                    try
                    {
                        MethodInfo sb = FindMethod(fr, "ShowOnBrl", new Type[] { typeof(bool), typeof(bool) });
                        if (sb != null) { sb.Invoke(fr, new object[] { false, false }); shown = true; tried += " ShowOnBrl=ok"; }
                        else tried += " ShowOnBrl=missing";
                    }
                    catch (Exception ex) { tried += " ShowOnBrl=" + ex.GetType().Name; }
                }
                if (!shown)
                {
                    try { formReader.GotInfo(); tried += " GotInfo=ok"; }
                    catch (Exception ex) { tried += " GotInfo=" + ex.GetType().Name; }
                }
            }
            catch (Exception ex) { tried += " error=" + ex.GetType().Name + " " + ex.Message; }
            Log.W("follow (" + why + "):" + tried + " " + Snap());
        }

        // A moment after the focus (or a menu) has done its own resetting: put the place back and make the braille follow again.
        private void ArmLate() { StartGrace(); try { late.Enabled = false; late.Enabled = true; } catch (Exception) { } }

        private void OnLate(object sender, EventArgs e)
        {
            try
            {
                late.Enabled = false;
                if (path == null || !this.Visible) return;
                Log.W("late: " + Snap());
                if (RawAbs() != lastAbs) { Log.W("late: cursor " + RawAbs().ToString() + " put back to " + lastAbs.ToString()); SetCursor(lastAbs); }
                else FollowCaret("late");
            }
            catch (Exception ex) { Log.E("Late", ex); }
        }

        // ----- the place -----
        // After a pan, NoteTaker's text box puts the cursor at the start of the braille window (nt.dll: Scoll_Right and
        // Scoll_Left end in bind_textcursor), so the cursor is the place under the fingers. It is read here, on a timer
        // and at every event, never only on keys (the key event arrives before the pan is carried out, and a pan key
        // may not reach ON_DeviceKey at all).
        private static object GetMember(object o, string name)
        {
            for (Type t = o.GetType(); t != null; t = t.BaseType)
            {
                FieldInfo f = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (f != null) return f.GetValue(o);
            }
            return null;
        }

        // For the log only: the framework's own record of the braille window (line, cursor column, start of the window).
        private string BrlInfo()
        {
            try
            {
                object fr = GetMember(box, "formReaderTextBox");
                if (fr == null) return "brl=none";
                object bo = GetMember(fr, "BO");
                if (bo == null) return "brl=nobo";
                int[] sp = GetMember(bo, "StartPos") as int[];
                object line = GetMember(bo, "brl_cursor_line");
                object cur = GetMember(bo, "brl_cursor");
                return "brl line=" + (line == null ? "?" : line.ToString()) + " col=" + (cur == null ? "?" : cur.ToString()) + " start=" + (sp == null ? "?" : sp[0].ToString());
            }
            catch (Exception) { return "brl=err"; }
        }

        private string Snap()
        {
            return "caret=" + RawAbs().ToString() + " sel=" + box.SelectionStart.ToString() + " win=" + wStart.ToString() + "+" + wLen.ToString()
                + " last=" + lastAbs.ToString() + " saved=" + savedAbs.ToString() + " vis=" + this.Visible.ToString() + " foc=" + box.Focused.ToString() + " " + BrlInfo();
        }

        // True when the cursor has fallen to the very start of the text window although the reader was well inside it:
        // the text box does that on every GotFocus, and it is never the place the reader chose.
        private bool Fallen()
        {
            return path != null && box.SelectionStart == 0 && lastAbs - wStart > 600;
        }

        // The put-back of the kept place is allowed only in this short time after a focus event, a window load, a jump or a
        // menu closing (every ArmLate), which is when NoteTaker's text box resets the caret (BO.ResetCursor sets
        // SelectionStart = 0). While the reader is simply reading, a caret that reads 0 is never put back (Reader 1.8): in the
        // 1.7 log the caret read 0 in the middle of a pan to the next line, and the put-back sent the braille back a line, again and again.
        private int graceUntil;
        private bool InGrace() { return unchecked(Environment.TickCount - graceUntil) < 0; }
        private void StartGrace() { graceUntil = unchecked(Environment.TickCount + 1300); }

        // The braille output object's own place (line and column), as an offset in the whole text; -1 when it cannot be read.
        // This is what the display shows, and it is not touched by the caret resets.
        private int WrapCells()
        {
            try
            {
                FieldInfo f = typeof(nt.Braille).GetField("BrlDev_intern", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                object dev = f == null ? null : f.GetValue(null);
                PropertyInfo pi = dev == null ? null : dev.GetType().GetProperty("CellCnt", AnyInst);
                if (pi != null) { object v = pi.GetValue(dev, null); if (v is int && (int)v > 0) return (int)v; }
            }
            catch (Exception) { }
            return 20;
        }

        // The braille object's line number, column (in its padded line, label included), where that line starts in box.Text,
        // its length, its label and its text. False when it cannot be read.
        private bool BoLine(object bo, out int ln, out int col, out int rawStart, out int lineLen, out string label, out string lineText)
        {
            ln = 0; col = 0; rawStart = 0; lineLen = 0; label = ""; lineText = "";
            object line = GetMember(bo, "brl_cursor_line"), cur = GetMember(bo, "brl_cursor");
            if (!(line is int) || !(cur is int)) return false;
            ln = (int)line; col = (int)cur;
            object lb = GetMember(bo, "Label");
            label = lb as string; if (label == null) label = "";
            string w = box.Text;
            int p = 0;
            for (int k = 0; k < ln; k++)
            {
                int e = w.IndexOf('\n', p);
                if (e < 0) return false;
                p = e + 1;
            }
            int lineEnd = w.IndexOf('\r', p);
            if (lineEnd < 0) lineEnd = w.Length;
            rawStart = p; lineLen = lineEnd - p; lineText = w.Substring(p, lineLen);
            return true;
        }

        // The character offset in the line (label not counted) that a column of the padded line stands for.
        private int RealCol(int ln, int col, string label, string lineText)
        {
            int plen;
            int[] map = WordWrapMap.Build(label + lineText, WrapCells(), out plen);
            int u = WordWrapMap.Back(map, col) - (ln == 0 ? label.Length : 0);
            return Math.Max(0, Math.Min(lineText.Length, u));
        }

        private int RawToAbs(int raw)
        {
            string w = box.Text;
            raw = Math.Min(raw, w.Length);
            int cr = 0;
            for (int i = 0; i < raw; i++) if (w[i] == '\r') cr++;
            return Math.Max(0, Math.Min(text.Length - 1, wStart + raw - cr));
        }

        private int BoAbs()
        {
            try
            {
                object fr = GetMember(box, "formReaderTextBox");
                object bo = fr == null ? null : GetMember(fr, "BO");
                if (bo == null) return -1;
                int ln, col, p, len; string label, lt;
                if (!BoLine(bo, out ln, out col, out p, out len, out label, out lt)) return -1;
                int real = RealCol(ln, col, label, lt);
                return RawToAbs(p + real);
            }
            catch (Exception) { return -1; }
        }

        // When the caret is exactly where the braille object's own panning left it (bind_textcursor: line start plus its
        // padded column, which is wrong whenever padding comes before it), the place is the braille object's column
        // mapped back through the padding. Otherwise (a caret set by this Reader, which is a true offset) -1.
        private int PannedAbs(int sel)
        {
            try
            {
                object fr = GetMember(box, "formReaderTextBox");
                object bo = fr == null ? null : GetMember(fr, "BO");
                if (bo == null) return -1;
                int ln, col, p, len; string label, lt;
                if (!BoLine(bo, out ln, out col, out p, out len, out label, out lt)) return -1;
                int expected = ln == 0 ? Math.Max(0, col - label.Length) : p + col;
                if (sel != Math.Min(expected, box.Text.Length)) return -1;
                int real = RealCol(ln, col, label, lt);
                if (p + real == sel) return -1;
                return RawToAbs(p + real);
            }
            catch (Exception) { return -1; }
        }

        // The place the reader is at now. A caret at the window start is read from the braille object instead (the reader's own
        // pan), except in the moments after a focus event, when it is the text box's reset and the kept place stands.
        private int CurrentAbs()
        {
            if (!Fallen()) return RawAbs();
            if (InGrace()) return lastAbs;
            int b = BoAbs();
            return b >= 0 ? b : lastAbs;
        }

        private void Ev(string name, bool back, bool leaving)
        {
            if (path == null) return;
            try
            {
                Log.W("ev " + name + " " + Snap());
                if (leaving) NoteLeave(name);
                if (back) { StartGrace(); Reassert(name); }
            }
            catch (Exception ex) { Log.E("Ev " + name, ex); }
        }

        // The book left the front: remember and save the place as it is now.
        private void NoteLeave(string why)
        {
            if (path == null) return;
            lastAbs = CurrentAbs();
            if (lastAbs != savedAbs) SavePos(lastAbs, "leave: " + why);
        }

        // The book came back to the front: put the cursor where the reader was.
        private void Reassert(string why)
        {
            if (path == null) return;
            if (RawAbs() != lastAbs)
            {
                Log.W("back (" + why + "): cursor " + RawAbs().ToString() + " put back to " + lastAbs.ToString());
                SetCursor(lastAbs);
            }
        }

        private void OnTick(object sender, EventArgs e)
        {
            try
            {
                if (path == null) return;
                tickCount++;
                bool vis = this.Visible;
                if (vis)
                {
                    // Never a put-back from here (Reader 1.8): what is read is the reader's place.
                    int cur = CurrentAbs();
                    if (Fallen() && cur != lastAbs) Log.W("tick: caret at the window start, taking the braille place " + cur.ToString());
                    lastAbs = cur;
                    if (lastAbs != savedAbs) SavePos(lastAbs, "timer");
                }
                string st = Snap();
                if (st != lastState || tickCount == 1)
                {
                    Log.W("tick " + tickCount.ToString() + " " + st);
                    lastState = st;
                }
            }
            catch (Exception ex) { Log.E("Tick", ex); }
        }

        private MenuItem AddItem(MenuItem top, string label)
        {
            MenuItem mi = new MenuItem();
            mi.Text = label;
            mi.Click += new EventHandler(OnMenuClick);
            top.MenuItems.Add(mi);
            return mi;
        }

        public bool Open(string p)
        {
            string t = TextLoader.Read(p);
            if (t.Length == 0) throw new Exception("book is empty");
            path = p; text = t;
            scanned = false; heads = new List<ContentItem>(); tenths = null;
            Dictionary<string, long[]> pos = Store.Load();
            int abs = 0;
            if (pos.ContainsKey(p))
            {
                abs = (int)Math.Min(pos[p][0], (long)(text.Length - 1));
                Log.W("restore " + abs.ToString() + " of " + text.Length.ToString() + " " + p);
            }
            else Log.W("restore none (" + pos.Count.ToString() + " saved) " + p);
            if (abs < 0) abs = 0;
            SetWindow(abs);
            SavePos(abs, "open");
            Log.W("open: running " + Info.Label + " " + Snap());
            tickCount = 0; lastState = "";
            timer.Enabled = true;
            ArmLate();
            return true;
        }

        private int LineStart(int i)
        {
            if (i <= 0) return 0;
            int k = text.LastIndexOf('\n', i - 1);
            return k < 0 ? 0 : k + 1;
        }

        // Shows a window of the book containing absolute offset abs, with the cursor there.
        private void SetWindow(int abs)
        {
            int s = LineStart(Math.Max(0, abs - Before));
            int e = Math.Min(text.Length, s + Window);
            if (e < text.Length)
            {
                int k = text.LastIndexOf('\n', e - 1);
                if (k > abs && k > s) e = k + 1;
            }
            if (e <= abs) e = Math.Min(text.Length, abs + 1);
            wStart = s; wLen = e - s;
            string w = text.Substring(s, wLen);
            int nl = 0;
            int upto = Math.Min(abs - s, w.Length);
            for (int i = 0; i < upto; i++) if (w[i] == '\n') nl++;
            box.Text = w.Replace("\n", "\r\n");
            box.SelectionLength = 0;
            box.SelectionStart = Math.Min(box.Text.Length, upto + nl);
            lastAbs = abs;
            FollowCaret("window");
        }

        // Puts the cursor at abs inside the current window, or builds a new window around it.
        private void SetCursor(int abs)
        {
            abs = Math.Max(0, Math.Min(text.Length - 1, abs));
            if (abs >= wStart && abs < wStart + wLen)
            {
                int local = abs - wStart; int nl = 0;
                string w = text.Substring(wStart, wLen);
                for (int i = 0; i < local && i < w.Length; i++) if (w[i] == '\n') nl++;
                box.SelectionLength = 0;
                box.SelectionStart = Math.Min(box.Text.Length, local + nl);
                lastAbs = abs;
                FollowCaret("cursor");
            }
            else SetWindow(abs);
        }

        // The place for every command (Contents, headings, Where am I, Go to percent, Find): the cursor as it is now,
        // unless it has just fallen to the window start, in which case the kept place.
        private int Abs()
        {
            int a = CurrentAbs();
            lastAbs = a;
            return a;
        }

        private int RawAbs()
        {
            string w = box.Text;
            int sel = Math.Min(box.SelectionStart, w.Length);
            int pa = PannedAbs(sel);
            if (pa >= 0) return pa;
            return RawToAbs(sel);
        }

        private void OnBoxGotFocus(object sender, EventArgs e)
        {
            if (path == null) return;
            try
            {
                StartGrace();
                int now = RawAbs();
                Log.W("ev box GotFocus " + Snap());
                if (now != lastAbs) Log.W("focus moved the cursor from " + lastAbs.ToString() + " to " + now.ToString() + "; put back");
                SetCursor(lastAbs);
                formReader.GotInfo();
                ArmLate();
            }
            catch (Exception ex) { Log.E("BoxGotFocus", ex); }
        }

        private void OnMenuOpened()
        {
            try { if (path != null) { int a = Abs(); Log.W("menu opened " + Snap()); } } catch (Exception) { }
        }

        private void OnMenuClosed(bool manually)
        {
            try
            {
                ArmLate();
                if (pendingHint != null) { string h = pendingHint; pendingHint = null; MsgBox.ShowHint(h, MsgBox.enHintType.hint); }
            }
            catch (Exception ex) { Log.E("MenuClosed", ex); }
        }

        private void Goto(int abs)
        {
            abs = Math.Max(0, Math.Min(text.Length - 1, abs));
            if (abs >= wStart + EdgeZone && abs < wStart + wLen - EdgeZone || (abs >= wStart && wStart == 0 && abs < wStart + wLen - EdgeZone)
                || (abs >= wStart && wStart + wLen >= text.Length))
            {
                SetCursor(abs);
            }
            else SetWindow(abs);
            lastAbs = abs;
        }

        // A jump (heading, percent, start, end, find): moves and saves the place at once.
        private void JumpTo(int abs)
        {
            Goto(abs);
            SavePos(lastAbs, "jump");
            ArmLate();
        }

        // Called on every key that is not ours: moves the text window when the cursor nears its edge (the cursor is
        // read before this key is carried out, which the margin covers). Saving is done by the timer.
        private void CheckWindow()
        {
            int abs = Abs();
            int local = abs - wStart;
            if ((local < EdgeZone && wStart > 0) || (local > wLen - EdgeZone && wStart + wLen < text.Length))
            {
                SetWindow(abs);
            }
        }

        private void SavePos(int abs, string why)
        {
            if (path == null) return;
            Dictionary<string, long[]> pos = Store.Load();
            pos[path] = new long[] { abs, System.DateTime.Now.Ticks / 10000000L };
            Store.Save(pos);
            savedAbs = abs;
            if (why != "timer") Log.W("save " + abs.ToString() + " of " + text.Length.ToString() + " (" + why + ") " + path);
        }

        // Whenever the book loses the front (D4, the Books menu item, S3 held to go to the main menu) the place is saved.
        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            Ev("form Deactivate", false, true);
        }

        private void LeaveBook()
        {
            try { SavePos(Abs(), "leave"); } catch (Exception ex) { Log.E("SavePos", ex); }
            this.Hide();
            lib.ShowLibrary();
        }

        private void NextParagraph()
        {
            int a = Abs();
            int k = text.IndexOf('\n', a);
            if (k < 0) { MsgBox.ShowHint("End of book", MsgBox.enHintType.hint); return; }
            k++;
            while (k < text.Length && text[k] == '\n') k++;
            Goto(Math.Min(k, text.Length - 1));
        }

        private void PrevParagraph()
        {
            int a = Abs();
            int ls = LineStart(a);
            int target = ls < a ? ls : (ls > 0 ? LineStart(ls - 1) : 0);
            while (target > 0 && text[target] == '\n') target = LineStart(target - 1);
            Goto(target);
        }

        private string WhereText(int a)
        {
            int pct = (int)((long)a * 100 / Math.Max(1, text.Length));
            return pct.ToString() + " percent, " + System.IO.Path.GetFileName(path) + ", Reader " + Info.Label;
        }

        private void WhereAmI()
        {
            MsgBox.ShowHint(WhereText(Abs()), MsgBox.enHintType.hint);
        }

        // ----- headings -----
        private void EnsureScanned()
        {
            if (scanned) return;
            scanned = true;
            try
            {
                long size = 0, ticks = 0;
                try { FileInfo fi = new FileInfo(path); size = fi.Length; ticks = fi.LastWriteTime.Ticks; } catch (Exception ex) { Log.E("stat", ex); }
                List<ContentItem> fromFile = TocFile.Load(path, size, ticks, text.Length);
                if (fromFile != null) { heads = fromFile; Log.W("headings from the contents file: " + heads.Count.ToString()); return; }
                heads = Headings.Scan(text);
                try { TocFile.Save(path, size, ticks, heads); Log.W("contents file saved: " + heads.Count.ToString()); }
                catch (Exception ex) { Log.E("toc save", ex); }
            }
            catch (Exception ex) { Log.E("Scan", ex); heads = new List<ContentItem>(); }
            Log.W("headings found: " + heads.Count.ToString());
        }

        // The list the next/previous heading keys walk: real headings, or tenths of the book.
        private List<ContentItem> NavList()
        {
            EnsureScanned();
            if (heads.Count >= 3) return heads;
            if (tenths == null) tenths = Headings.Tenths(text.Length);
            return tenths;
        }

        private void NextHeading()
        {
            int a = Abs();
            List<ContentItem> l = NavList();
            foreach (ContentItem c in l) if (c.Pos > a) { JumpTo(c.Pos); return; }
            MsgBox.ShowHint("No more headings", MsgBox.enHintType.hint);
        }

        private void PrevHeading()
        {
            int a = Abs();
            List<ContentItem> l = NavList();
            for (int i = l.Count - 1; i >= 0; i--) if (l[i].Pos < a) { JumpTo(l[i].Pos); return; }
            MsgBox.ShowHint("Start of book", MsgBox.enHintType.hint);
        }

        private void ShowContents()
        {
            EnsureScanned();
            List<ContentItem> l;
            if (heads.Count >= 3) l = heads;
            else if (TextLoader.PageBreaks.Count >= 2 && System.IO.Path.GetExtension(path).ToLower() == ".brf") l = Headings.Pages(TextLoader.PageBreaks, text.Length);
            else { if (tenths == null) tenths = Headings.Tenths(text.Length); l = tenths; }
            int a = Abs(), sel = 0;
            for (int i = 0; i < l.Count; i++) if (l[i].Pos <= a) sel = i;
            if (contents == null) contents = new frmContents(this);
            contents.ShowList(l, sel);
        }

        // Called by the contents list: pos is the chosen place, or -1 when backed out.
        internal void ContentsDone(int pos)
        {
            try
            {
                if (pos >= 0) JumpTo(pos);
                BackToBook();
            }
            catch (Exception ex) { Log.E("ContentsDone", ex); }
        }

        private void BackToBook()
        {
            this.Show();
            this.BringToFront();
            box.Focus();
        }

        // ----- command menu -----
        private void OnMenuClick(object sender, EventArgs e)
        {
            try
            {
                if (path == null) return;
                if (object.ReferenceEquals(sender, miBooks)) LeaveBook();
                else if (object.ReferenceEquals(sender, miContents)) ShowContents();
                else if (object.ReferenceEquals(sender, miWhere)) { string h = WhereText(Abs()); pendingHint = h; MsgBox.ShowHint(h, MsgBox.enHintType.hint); }
                else if (object.ReferenceEquals(sender, miStart)) JumpTo(0);
                else if (object.ReferenceEquals(sender, miEnd)) JumpTo(text.Length - 1);
                else if (object.ReferenceEquals(sender, miPercent))
                {
                    object cookie = null;
                    InputBox.Show("Go to percent (0 to 100)", "", false, new InputBox.InputBoxDone(OnPercentDone), ref cookie);
                }
                else if (object.ReferenceEquals(sender, miFind))
                {
                    object cookie = null;
                    InputBox.Show("Find text", "", false, new InputBox.InputBoxDone(OnFindDone), ref cookie);
                }
            }
            catch (Exception ex) { Log.E("MenuClick", ex); }
        }

        private void OnPercentDone(DialogResult r, string input, ref object cookie)
        {
            try
            {
                if (r == DialogResult.OK && input != null)
                {
                    string t = input.Replace("%", "").Trim();
                    int p = -1;
                    try { p = int.Parse(t); } catch (Exception) { p = -1; }
                    if (p >= 0)
                    {
                        if (p > 100) p = 100;
                        JumpTo((int)((long)text.Length * p / 100));
                    }
                    else pendingHint = "Not a number";
                }
                BackToBook();
                if (pendingHint != null) { MsgBox.ShowHint(pendingHint, MsgBox.enHintType.hint); pendingHint = null; }
            }
            catch (Exception ex) { Log.E("PercentDone", ex); }
        }

        private void OnFindDone(DialogResult r, string input, ref object cookie)
        {
            try
            {
                string hint = null;
                if (r == DialogResult.OK)
                {
                    string q = input == null ? "" : input.Trim();
                    if (q.Length == 0) q = lastFind;   // empty search again finds the next one
                    if (q.Length > 0)
                    {
                        lastFind = q;
                        int from = Math.Min(Abs() + 1, text.Length);
                        int idx = text.IndexOf(q, from, StringComparison.OrdinalIgnoreCase);
                        if (idx < 0 && from > 0) { idx = text.IndexOf(q, 0, StringComparison.OrdinalIgnoreCase); if (idx >= 0) hint = "Search wrapped to start"; }
                        if (idx >= 0) JumpTo(idx); else hint = "Not found";
                    }
                }
                BackToBook();
                if (hint != null) MsgBox.ShowHint(hint, MsgBox.enHintType.hint);
            }
            catch (Exception ex) { Log.E("FindDone", ex); }
        }

        private void OnKey(FormReader.clsControl c, Keyboard.clsDeviceKeys ie, ref bool consumed)
        {
            try
            {
                if (ie.IsCommand(Keyboard.Commands.Button_ActivateCancelButton)) { consumed = true; LeaveBook(); }
                else if (ie.IsCommand("B946,B9046")) { consumed = true; NextParagraph(); }
                else if (ie.IsCommand("B913,B9013")) { consumed = true; PrevParagraph(); }
                else if (ie.IsCommand("B91234,B901234")) { consumed = true; WhereAmI(); }
                else if (ie.IsCommand("B956,B9056")) { consumed = true; Goto(Abs() + text.Length / 10); }
                else if (ie.IsCommand("B923,B9023")) { consumed = true; Goto(Abs() - text.Length / 10); }
                else if (ie.IsCommand("B945,B9045")) { consumed = true; NextHeading(); }
                else if (ie.IsCommand("B9145,B90145")) { consumed = true; PrevHeading(); }
                else CheckWindow();
            }
            catch (Exception ex) { Log.E("BookKey", ex); consumed = true; this.Hide(); frmReader.Fail(ex); try { lib.ShowLibrary(); } catch (Exception ex2) { Log.E("ShowLibrary after key", ex2); } }
        }
    }
}
