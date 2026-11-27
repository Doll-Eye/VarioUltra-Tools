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

[assembly: AssemblyTitle("ntAppsReader")]
[assembly: AssemblyVersion("1.0.0.0")]

namespace ntAppsReader
{
    public class Loader
    {
        public static frmReader Main;
        public static void load()
        {
            Main = new frmReader();
        }
    }

    internal static class Store
    {
        public const string Dir = "\\Flashdisk\\Reader";
        public static string PosFile { get { return Dir + "\\positions.txt"; } }
        public static string ShowAll { get { return Dir + "\\showall.txt"; } }

        // path -> [offset, ticks]
        public static Dictionary<string, long[]> Load()
        {
            Dictionary<string, long[]> d = new Dictionary<string, long[]>();
            try
            {
                if (!File.Exists(PosFile)) return d;
                using (StreamReader r = new StreamReader(PosFile, Encoding.UTF8))
                {
                    string line;
                    while ((line = r.ReadLine()) != null)
                    {
                        string[] p = line.Split('\t');
                        if (p.Length < 3) continue;
                        long off, ticks;
                        if (!long.TryParse(p[0], out off)) continue;
                        if (!long.TryParse(p[1], out ticks)) continue;
                        d[p[2]] = new long[] { off, ticks };
                    }
                }
            }
            catch (Exception) { }
            return d;
        }

        public static void Save(Dictionary<string, long[]> d)
        {
            try
            {
                if (!Directory.Exists(Dir)) Directory.CreateDirectory(Dir);
                using (StreamWriter w = new StreamWriter(PosFile, false, Encoding.UTF8))
                {
                    foreach (KeyValuePair<string, long[]> kv in d)
                        w.WriteLine(kv.Value[0].ToString() + "\t" + kv.Value[1].ToString() + "\t" + kv.Key);
                }
            }
            catch (Exception) { }
        }
    }

    internal static class TextLoader
    {
        const string AsciiBraille = " A1B'K2L@CIF/MSP\"E3H9O6R^DJG>NTQ,*5<-U8V.%[$+X!&;:4\\0Z7(_?W]#Y)=";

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
            if (ext == ".brf") s = BrfToUnicode(DecodeBytes(File.ReadAllBytes(path)));
            else if (ext == ".rtf") s = StripRtf(DecodeBytes(File.ReadAllBytes(path)));
            else if (ext == ".docx" || ext == ".doc") s = ConvertWithDoc2Txt(path);
            else s = DecodeBytes(File.ReadAllBytes(path));
            s = s.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\f", "\n").Replace("\0", "");
            return s;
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
            try { return new UTF8Encoding(false, true).GetString(b); }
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
            string tmp = "\\Temp\\reader_conv.txt";
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception) { }
            string p = path.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&apos;");
            Process pr = Process.Start(Strings.Pathes.Local + "\\doc2txt.exe",
                "<doc2txt><open>" + p + "</open><save>" + tmp + "</save></doc2txt>");
            if (pr == null) throw new Exception("converter missing");
            if (!pr.WaitForExit(120000)) throw new Exception("converter timed out");
            if (pr.ExitCode != 0 || !File.Exists(tmp)) throw new Exception("could not convert");
            string s = DecodeBytes(File.ReadAllBytes(tmp));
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
                        if (i + 2 < n) { int v; if (int.TryParse(rtf.Substring(i + 1, 2), System.Globalization.NumberStyles.HexNumber, null, out v) && !skip) sb.Append(Encoding.GetEncoding(1252).GetString(new byte[] { (byte)v }, 0, 1)); }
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
    public class frmReader : Form
    {
        private AppManager appManager;
        private FormReader formReader;
        private nt.Controls.ListBox list;
        private List<string> paths = new List<string>();
        private frmReaderBook book;
        private Timer hideTimer;
        private int hideTicks;
        private bool ordered;

        public frmReader()
        {
            this.Text = "frmReader";
            this.WindowState = FormWindowState.Maximized;

            list = new nt.Controls.ListBox();
            list.Name = "BookList";
            list.Location = new Point(0, 0);
            list.Size = new Size(200, 200);
            this.Controls.Add(list);

            appManager = new AppManager(this);
            appManager.AddMenuItem("Reader");
            appManager.On_MenuItemClick += new AppManager.On_MenuItemClickEventHandler(OnMenuItem);

            formReader = new FormReader(this);
            formReader.ON_DeviceKey += new FormReader.ON_DeviceKeyEventHandler(OnKey);

            book = new frmReaderBook(this);

            hideTimer = new Timer();
            hideTimer.Interval = 2000;
            hideTimer.Tick += new EventHandler(OnHideTick);
            hideTimer.Enabled = true;
        }

        private void OnMenuItem(MenuItem mi)
        {
            try { FillList(); } catch (Exception) { }
            if (!this.Visible) this.Show();
            this.BringToFront();
            list.Focus();
        }

        public void ShowLibrary()
        {
            try { FillList(); } catch (Exception) { }
            this.Show();
            this.BringToFront();
            list.Focus();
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
            catch (Exception) { }
            found.Sort(delegate(string a, string b)
            {
                long ta = pos.ContainsKey(a) ? pos[a][1] : 0, tb = pos.ContainsKey(b) ? pos[b][1] : 0;
                if (ta != tb) return tb.CompareTo(ta);
                return string.Compare(Path.GetFileName(a), Path.GetFileName(b), true);
            });
            paths = found;
            list.BeginUpdate();
            list.Items.Clear();
            if (found.Count == 0) list.Items.Add("No books found in Flashdisk");
            foreach (string f in found) list.Items.Add(Path.GetFileName(f));
            list.EndUpdate();
            if (list.Items.Count > 0) list.SelectedIndex = 0;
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
            catch (Exception) { }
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
                    if (i >= 0 && i < paths.Count) OpenBook(paths[i]);
                }
            }
            catch (Exception ex) { Fail(ex); }
        }

        private void OpenBook(string path)
        {
            try
            {
                if (book.Open(path))
                {
                    book.Show();
                    book.BringToFront();
                    book.Focus();
                }
            }
            catch (Exception ex) { Fail(ex); }
        }

        internal static void Fail(Exception ex)
        {
            try
            {
                string m = ex.Message; if (m == null) m = "error";
                if (m.Length > 30) m = m.Substring(0, 30);
                MsgBox.ShowHint("Cannot open: " + m, MsgBox.enHintType.warning);
            }
            catch (Exception) { }
        }

        // Hides the other apps in the main menu once all modules have loaded.
        private void OnHideTick(object sender, EventArgs e)
        {
            try
            {
                hideTicks++;
                if (hideTicks > 15) { hideTimer.Enabled = false; }
                if (File.Exists(Store.ShowAll)) { hideTimer.Enabled = false; return; }
                HideOthers();
            }
            catch (Exception) { hideTimer.Enabled = false; }
        }

        private void HideOthers()
        {
            BindingFlags nonPublic = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public;
            Type am = typeof(AppManager);
            FieldInfo fi = am.GetField("MyInstances", nonPublic);
            PropertyInfo pi = am.GetProperty("MyMenuItem", nonPublic);
            if (fi == null || pi == null) return;
            ArrayList all = fi.GetValue(null) as ArrayList;
            if (all == null) return;
            ArrayList copy = new ArrayList(all);
            foreach (object inst in copy)
            {
                object md = pi.GetValue(inst, null);
                if (md == null) continue;
                Type mt = md.GetType();
                FieldInfo sec = mt.GetField("section", nonPublic);
                FieldInfo frm = mt.GetField("AppManagerForm", nonPublic);
                if (sec == null || frm == null) continue;
                if (sec.GetValue(md).ToString() != "main") continue;
                Form f = frm.GetValue(md) as Form;
                if (f == null) continue;
                string n = f.GetType().Name;
                if (n.IndexOf("Reader") >= 0 || n.IndexOf("FileManager") >= 0 || n.IndexOf("Manager") >= 0) continue;
                ((AppManager)inst).RemoveMenuItem();
            }
            if (!ordered && hideTicks >= 3)
            {
                ordered = true;
                Type cfg = typeof(AppManager).Assembly.GetType("nt.Config");
                FieldInfo mo = cfg == null ? null : cfg.GetField("MainMenuItemOrder", nonPublic);
                MethodInfo sm = am.GetMethod("SortMenu", nonPublic);
                if (mo != null && sm != null)
                {
                    mo.SetValue(null, "frmReader,FileManager,NewApplications");
                    sm.Invoke(null, null);
                }
            }
        }
    }

    // ----- one open book -----
    public class frmReaderBook : Form
    {
        private const int Window = 3000, Margin = 500, Before = 1200;
        private FormReader formReader;
        private nt.Controls.TextBox box;
        private frmReader lib;
        private string path;
        private string text = "";
        private int wStart, wLen;
        private Timer timer;
        private int saveCounter;
        private int lastSavedAbs = -1;

        public frmReaderBook(frmReader owner)
        {
            lib = owner;
            this.Text = "frmReaderBook";
            this.WindowState = FormWindowState.Maximized;
            box = new nt.Controls.TextBox();
            box.Name = "BookText";
            box.Multiline = true;
            box.ReadOnly = true;
            box.Location = new Point(0, 0);
            box.Size = new Size(200, 200);
            this.Controls.Add(box);
            formReader = new FormReader(this);
            formReader.ON_DeviceKey += new FormReader.ON_DeviceKeyEventHandler(OnKey);
            timer = new Timer();
            timer.Interval = 400;
            timer.Tick += new EventHandler(OnTick);
        }

        public bool Open(string p)
        {
            string t = TextLoader.Read(p);
            if (t.Length == 0) throw new Exception("book is empty");
            path = p; text = t;
            Dictionary<string, long[]> pos = Store.Load();
            int abs = 0;
            if (pos.ContainsKey(p)) abs = (int)Math.Min(pos[p][0], (long)(text.Length - 1));
            if (abs < 0) abs = 0;
            lastSavedAbs = -1;
            SetWindow(abs);
            SavePos();
            timer.Enabled = true;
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
            box.SelectionStart = Math.Min(box.Text.Length, upto + nl);
        }

        private int Abs()
        {
            string w = box.Text;
            int sel = Math.Min(box.SelectionStart, w.Length);
            int local = sel;
            int cr = 0;
            for (int i = 0; i < sel; i++) if (w[i] == '\r') cr++;
            local = sel - cr;
            return Math.Max(0, Math.Min(text.Length - 1, wStart + local));
        }

        private void Goto(int abs)
        {
            abs = Math.Max(0, Math.Min(text.Length - 1, abs));
            if (abs >= wStart + Margin && abs < wStart + wLen - Margin || (abs >= wStart && wStart == 0 && abs < wStart + wLen - Margin)
                || (abs >= wStart && wStart + wLen >= text.Length))
            {
                int local = abs - wStart; int nl = 0;
                string w = text.Substring(wStart, wLen);
                for (int i = 0; i < local && i < w.Length; i++) if (w[i] == '\n') nl++;
                box.SelectionStart = Math.Min(box.Text.Length, local + nl);
            }
            else SetWindow(abs);
        }

        private void OnTick(object sender, EventArgs e)
        {
            try
            {
                if (!this.Visible) return;
                int abs = Abs();
                int local = abs - wStart;
                if ((local < Margin && wStart > 0) || (local > wLen - Margin && wStart + wLen < text.Length))
                    SetWindow(abs);
                saveCounter++;
                if (saveCounter >= 75) { saveCounter = 0; SavePos(); }
            }
            catch (Exception) { }
        }

        private void SavePos()
        {
            if (path == null) return;
            int abs = Abs();
            Dictionary<string, long[]> pos = Store.Load();
            pos[path] = new long[] { abs, System.DateTime.Now.Ticks / 10000000L };
            Store.Save(pos);
            lastSavedAbs = abs;
        }

        private void Leave()
        {
            try { timer.Enabled = false; SavePos(); } catch (Exception) { }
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

        private void WhereAmI()
        {
            int a = Abs();
            int pct = (int)((long)a * 100 / Math.Max(1, text.Length));
            MsgBox.ShowHint(pct.ToString() + " percent, " + System.IO.Path.GetFileName(path), MsgBox.enHintType.hint);
        }

        private void OnKey(FormReader.clsControl c, Keyboard.clsDeviceKeys ie, ref bool consumed)
        {
            try
            {
                if (ie.IsCommand(Keyboard.Commands.Button_ActivateCancelButton)) { consumed = true; Leave(); }
                else if (ie.IsCommand("B946,B9046")) { consumed = true; NextParagraph(); }
                else if (ie.IsCommand("B913,B9013")) { consumed = true; PrevParagraph(); }
                else if (ie.IsCommand("B91234,B901234")) { consumed = true; WhereAmI(); }
                else if (ie.IsCommand("B956,B9056")) { consumed = true; Goto(Abs() + text.Length / 10); }
                else if (ie.IsCommand("B923,B9023")) { consumed = true; Goto(Abs() - text.Length / 10); }
            }
            catch (Exception ex) { consumed = true; try { timer.Enabled = false; } catch (Exception) { } this.Hide(); frmReader.Fail(ex); lib.ShowLibrary(); }
        }
    }
}
