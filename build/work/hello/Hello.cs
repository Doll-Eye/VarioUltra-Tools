using System;
using System.Drawing;
using System.Reflection;
using System.Windows.Forms;
using nt;

[assembly: AssemblyTitle("ntAppsHello")]
[assembly: AssemblyVersion("1.0.0.0")]

namespace ntAppsHello
{
    // NoteTaker finds ntApp*.dll, loads <module name>.Loader and calls its static load().
    public class Loader
    {
        public static void load()
        {
            frmHello f = new frmHello();
        }
    }

    // The class name is what MainMenuItemOrder in Config.xml refers to.
    public class frmHello : Form
    {
        private AppManager appManager;
        private FormReader formReader;
        private nt.Controls.TextBox box;

        public frmHello()
        {
            this.Text = "frmHello";
            this.WindowState = FormWindowState.Maximized;
            this.Deactivate += new EventHandler(OnDeactivate);

            box = new nt.Controls.TextBox();
            box.Name = "HelloBox";
            box.Location = new Point(0, 0);
            box.Size = new Size(200, 23);
            box.ReadOnly = true;
            box.Text = "Hello from Oliver's reader";
            this.Controls.Add(box);

            appManager = new AppManager(this);
            appManager.AddMenuItem("hello");
            appManager.On_MenuItemClick += new AppManager.On_MenuItemClickEventHandler(OnMenuItem);

            formReader = new FormReader(this);
            formReader.ON_DeviceKey += new FormReader.ON_DeviceKeyEventHandler(OnKey);
            box.Focus();
        }

        private void OnMenuItem(MenuItem mi)
        {
            if (!this.Visible) this.Show();
            this.BringToFront();
            box.Focus();
        }

        // Any key press other than the system's own leaves the module.
        private void OnKey(FormReader.clsControl c, Keyboard.clsDeviceKeys ie, ref bool consumed)
        {
            consumed = true;
            this.Hide();
        }

        private void OnDeactivate(object sender, EventArgs e)
        {
        }
    }
}
