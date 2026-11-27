using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows.Forms;
using AddOnLoader;
using nt;
using nt.StandardDialogs;

[assembly: AssemblyTitle("ntAppsApps")]
[assembly: AssemblyVersion("1.0.0.0")]

// The Apps module: one load-time form with one main-menu entry. Opened, it lists the add-on apps found in the Flashdisk
// root (app_<name>_NNN.dll, the highest number of each name) and opens the one chosen. Nothing is searched or loaded
// at load time; everything is inside try/catch; an app that fails is logged and skipped.
namespace ntAppsApps
{
    internal static class ALog
    {
        const string Dir = "\\Flashdisk\\Apps";
        static string F { get { return Dir + "\\apps_log.txt"; } }

        public static void Trim(int n)
        {
            try
            {
                if (!File.Exists(F)) return;
                List<string> lines = new List<string>();
                using (StreamReader r = new StreamReader(F, Encoding.UTF8))
                {
                    string l;
                    while ((l = r.ReadLine()) != null) lines.Add(l.Replace("﻿", ""));
                }
                if (lines.Count <= n) return;
                string tmp = F + ".tmp";
                using (StreamWriter w = new StreamWriter(tmp, false, new UTF8Encoding(false)))
                    for (int i = lines.Count - n; i < lines.Count; i++) w.WriteLine(lines[i]);
                File.Delete(F);
                File.Move(tmp, F);
            }
            catch (Exception) { }
        }

        public static void W(string m)
        {
            try
            {
                if (!Directory.Exists(Dir)) Directory.CreateDirectory(Dir);
                try { if (File.Exists(F) && new FileInfo(F).Length > 20000) Trim(150); } catch (Exception) { }
                using (StreamWriter w = new StreamWriter(F, true, new UTF8Encoding(false)))
                    w.WriteLine(System.DateTime.Now.ToString("HH:mm:ss") + " " + m);
            }
            catch (Exception) { }
        }
    }

    public class Loader
    {
        public static frmApps Main;
        public static void load()
        {
            try
            {
                if (File.Exists("\\Flashdisk\\apps_off.txt")) return;
                ALog.Trim(150);
                Main = new frmApps();
                ALog.W("loaded Apps 1.0");
            }
            catch (Exception ex) { ALog.W("load: " + ex.GetType().Name + ": " + ex.Message); }
        }
    }

    internal class AppItem
    {
        public string Path, Title; public Type Entry;
        public AppItem(string path, string title, Type entry) { Path = path; Title = title; Entry = entry; }
        public override string ToString() { return Title; }
    }

    public class frmApps : Form
    {
        private AppManager appManager;
        private FormReader formReader;
        private nt.Controls.ListBox list;
        private List<AppItem> items = new List<AppItem>();

        public frmApps()
        {
            this.Text = "frmApps";
            this.WindowState = FormWindowState.Maximized;

            list = new nt.Controls.ListBox();
            list.Name = "AppList";
            list.Location = new Point(0, 0);
            list.Size = new Size(200, 200);
            this.Controls.Add(list);

            appManager = new AppManager(this);
            // "Your apps": the main menu sorts entries with equal rank by their text, and this sorts after "Reader",
            // so the Reader stays first.
            appManager.AddMenuItem("Your apps");
            appManager.On_MenuItemClick += new AppManager.On_MenuItemClickEventHandler(OnMenuItem);

            formReader = new FormReader(this);
            formReader.ON_DeviceKey += new FormReader.ON_DeviceKeyEventHandler(OnKey);
        }

        private void OnMenuItem(MenuItem mi)
        {
            ALog.W("menu click");
            try
            {
                if (!this.Visible) this.Show();
                this.BringToFront();
                FillList();
                formReader.SetInitialFocus(list);
            }
            catch (Exception ex) { ALog.W("OnMenuItem: " + ex.GetType().Name + ": " + ex.Message); }
        }

        private void FillList()
        {
            AddOns.Log = new LogFn(ALog.W);
            items = new List<AppItem>();
            Dictionary<string, string> found = AddOns.Latest("\\Flashdisk", null, "app_");
            List<string> stems = new List<string>(found.Keys);
            stems.Sort();
            foreach (string stem in stems)
            {
                try
                {
                    string path = found[stem];
                    if (AddOns.HasFailed(path)) continue;
                    Type t = AddOns.GetEntry(path);
                    if (t == null) continue;
                    string title = AddOns.Title(path, t);
                    if (title == null || title.Trim().Length == 0) title = stem.Substring(4);
                    items.Add(new AppItem(path, title, t));
                }
                catch (Exception ex) { ALog.W("list " + stem + ": " + ex.GetType().Name + ": " + ex.Message); }
            }
            list.BeginUpdate();
            list.Items.Clear();
            if (items.Count == 0) list.Items.Add("No apps yet");
            foreach (AppItem a in items) list.Items.Add(a);
            list.EndUpdate();
            if (list.Items.Count > 0) list.SelectedIndex = 0;
            ALog.W("list: " + items.Count.ToString() + " app(s)");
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
                    if (i >= 0 && i < items.Count)
                    {
                        AppItem a = items[i];
                        ALog.W("open " + System.IO.Path.GetFileName(a.Path));
                        if (!AddOns.Open(a.Path, a.Entry))
                        {
                            try { MsgBox.ShowHint("Could not open " + a.Title, MsgBox.enHintType.warning); } catch (Exception) { }
                            FillList();
                        }
                    }
                }
            }
            catch (Exception ex) { ALog.W("OnKey: " + ex.GetType().Name + ": " + ex.Message); }
        }
    }
}
