using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using nt;
using nt.StandardDialogs;
using BookLink;
using DateTime = System.DateTime;

[assembly: AssemblyTitle("ntAppsBookLink")]
[assembly: AssemblyVersion("2.0.0.0")]

// Book link 2: serves \Flashdisk as WebDAV (DavServer.cs) to the Mac over our own Bluetooth RFCOMM
// service (BtLink.cs), and also on TCP port 8080 if the hotspot already gave BTPAN1 an address. It never
// joins the hotspot itself. One form only (docs/MODULES.md); nothing starts at load.
namespace ntAppsBookLink
{
    public class Loader
    {
        public static frmBookLink Main;
        public static void load()
        {
            try
            {
                BLog.W("load: start v11");
                bool off = File.Exists("\\Flashdisk\\booklink_off.txt");
                BLog.W("load: valve checked");
                if (off) return;
                Main = new frmBookLink();
                BLog.W("load: form built");
            }
            catch (Exception ex) { BLog.W("load failed: " + ex.GetType().Name + ": " + ex.Message); }
        }
    }

    internal delegate void ReportFn(string line, int state); // state 0 progress, 1 ready, 2 failed

    // Worker thread: starts the Bluetooth service, and TCP 8080 if a hotspot address exists.
    internal class Job
    {
        public const int Port = 8080;
        ReportFn report;
        public volatile bool Cancel;
        public DavServer Server;
        public BtService Bt;

        public Job(ReportFn fn) { report = fn; }

        void Say(string s, int state) { BLog.W("say: " + s); try { report(s, state); } catch (Exception) { } }

        public static void Beep(bool ok)
        {
            try
            {
                string f = "\\VarioUltra\\Beep\\" + (ok ? "OK.WAV" : "ERR.WAV");
                bool r = Native.PlaySound(f, IntPtr.Zero, Native.SND_FILENAME | Native.SND_SYNC);
                BLog.W("PlaySound " + f + " -> " + r);
            }
            catch (Exception ex) { BLog.W("playsound: " + ex.GetType().Name); }
        }

        void OnBt(int state, string text)
        {
            if (Cancel) return;
            Say(text, 0);
        }

        public void Run()
        {
            string result = "Book link failed";
            int state = 2;
            BLog.W("run entered");
            try
            {
                BLog.W("---- Book link 2 start, " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                Server = new DavServer("\\Flashdisk", Port);
                if (!Directory.Exists("\\Flashdisk")) { result = "Flashdisk folder missing"; return; }
                Bt = new BtService(Server);
                Bt.OnState = new BtService.StateFn(OnBt);
                bool btOk = Bt.Start();
                if (Cancel) { Bt.Stop(); return; }
                string ip = null;
                try { ip = PanConnector.ExistingAddress(); } catch (Exception ex) { BLog.W("pan address: " + ex.Message); }
                bool tcpOk = false;
                if (ip != null)
                {
                    Server.Host = ip;
                    tcpOk = Server.Start();
                    if (!tcpOk) BLog.W("tcp server did not start: " + Server.LastError);
                }
                else BLog.W("no hotspot address, Bluetooth only");
                if (Cancel) { StopAll(); return; }
                if (btOk)
                {
                    result = "Book link ready for the Mac";
                    if (tcpOk) result += ", also on " + ip + " port " + Port;
                    state = 1;
                }
                else if (tcpOk) { result = "Bluetooth failed: " + Bt.LastError + ". Book link on " + ip + " port " + Port; state = 1; }
                else result = "Bluetooth failed: " + Bt.LastError;
            }
            catch (Exception ex) { BLog.W("run: " + ex.GetType().Name + ": " + ex.Message); result = "Error: " + ex.GetType().Name + ": " + ex.Message; }
            finally
            {
                BLog.W("result: " + result);
                if (!Cancel)
                {
                    try { report(result, state); } catch (Exception) { }
                    Beep(state == 1);
                }
            }
        }

        public void StopAll()
        {
            Cancel = true;
            try { if (Bt != null) Bt.Stop(); } catch (Exception ex) { BLog.W("bt stop: " + ex.Message); }
            try { if (Server != null) Server.Stop(); } catch (Exception ex) { BLog.W("server stop: " + ex.Message); }
        }
    }

    internal class Row
    {
        public string Text;
        public Row(string t) { Text = t; }
        public override string ToString() { return Text; }
    }

    public class frmBookLink : Form
    {
        private AppManager appManager;
        private FormReader formReader;
        private nt.Controls.ListBox list;
        private volatile bool running;   // worker busy
        private bool serving;
        private bool failed;
        private Job job;
        private Queue<string> pending = new Queue<string>();

        public frmBookLink()
        {
            this.Text = "frmBookLink";
            this.WindowState = FormWindowState.Maximized;

            list = new nt.Controls.ListBox();
            list.Name = "BookLinkList";
            list.Location = new Point(0, 0);
            list.Size = new Size(200, 200);
            BLog.W("ctor: list made");
            this.Controls.Add(list);
            BLog.W("ctor: list added");

            appManager = new AppManager(this);
            BLog.W("ctor: AppManager made");
            appManager.AddMenuItem("Book link");
            BLog.W("ctor: menu item added");
            appManager.On_MenuItemClick += new AppManager.On_MenuItemClickEventHandler(OnMenuItem);
            BLog.W("ctor: menu handler attached");

            formReader = new FormReader(this);
            BLog.W("ctor: FormReader made");
            formReader.ON_DeviceKey += new FormReader.ON_DeviceKeyEventHandler(OnKey);
            BLog.W("ctor: key handler attached");
            BLog.W("ctor done");
        }

        private void OnMenuItem(MenuItem mi)
        {
            BLog.W("menu click");
            try
            {
                if (!this.Visible) this.Show();
                this.BringToFront();
                if (!running && !serving) StartJob();
                formReader.SetInitialFocus(list);
                list.Focus();
            }
            catch (Exception ex) { BLog.W("menu: " + ex.GetType().Name + ": " + ex.Message); }
        }

        private void StartJob()
        {
            failed = false;
            running = true;
            list.Items.Clear();
            list.Items.Add(new Row("Book link starting"));
            list.SelectedIndex = 0;
            job = new Job(new ReportFn(FromWorker));
            Thread th = new Thread(new ThreadStart(job.Run));
            th.IsBackground = true;
            th.Start();
        }

        private void StopAll()
        {
            try { if (job != null) job.StopAll(); }
            catch (Exception ex) { BLog.W("stop: " + ex.Message); }
            job = null; serving = false; running = false; failed = false;
        }

        private void OnKey(FormReader.clsControl c, Keyboard.clsDeviceKeys ie, ref bool consumed)
        {
            try
            {
                if (ie.IsCommand(Keyboard.Commands.Button_ActivateCancelButton))
                {
                    consumed = true;
                    StopAll();
                    this.Hide();
                }
                else if (ie.IsCommand(Keyboard.Commands.Button_ActivateDefaultButton))
                {
                    consumed = true;
                    if (running) { MsgBox.ShowHint("Still starting", MsgBox.enHintType.hint); return; }
                    if (serving) { MsgBox.ShowHint("Escape stops Book link", MsgBox.enHintType.hint); return; }
                    if (failed) { StopAll(); StartJob(); return; }
                }
            }
            catch (Exception ex) { BLog.W("key: " + ex.GetType().Name + ": " + ex.Message); }
        }

        // Worker thread.
        private void FromWorker(string line, int state)
        {
            lock (pending) pending.Enqueue(state.ToString() + line);
            try { this.Invoke(new EventHandler(OnPending)); } catch (Exception ex) { BLog.W("invoke: " + ex.Message); }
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
                    int state = s[0] - '0';
                    s = s.Substring(1);
                    if (job == null) continue; // stopped meanwhile
                    if (state != 0) running = false;
                    if (state == 1) serving = true;
                    if (state == 2) { failed = true; s = s + " (Enter: try again)"; }
                    list.Items.Add(new Row(s));
                    list.SelectedIndex = list.Items.Count - 1;
                    if (this.Visible) MsgBox.ShowHint(s, state == 2 ? MsgBox.enHintType.warning : MsgBox.enHintType.hint);
                }
            }
            catch (Exception ex) { BLog.W("pending: " + ex.Message); }
        }
    }
}
