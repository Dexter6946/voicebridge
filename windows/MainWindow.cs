using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyTitle("Vibe 声桥")]
[assembly: System.Reflection.AssemblyProduct("VibeVoidge")]
[assembly: System.Reflection.AssemblyVersion("0.2.36.0")]
[assembly: System.Reflection.AssemblyFileVersion("0.2.36.0")]

namespace VoiceBridge
{
    internal sealed class MainWindow : Form
    {
        const string AppName = "Vibe 声桥";
        static readonly Version ReceiverVersion = typeof(MainWindow).Assembly.GetName().Version;
        static readonly Color PhoneConnectedColor = Color.FromArgb(21, 108, 67);
        readonly Icon appIcon = new Icon(typeof(MainWindow), "App.ico");
        readonly IceCanvas canvas = new IceCanvas();
        readonly ComboBox addresses = new IceSelector();
        readonly TextBox code = new TextBox();
        readonly Label status = new Label();
        readonly Label phoneConnection = new Label();
        readonly Label updateStatus = new Label();
        readonly WindowsUpdater updater;
        readonly ToolTip tips = new ToolTip();
        readonly Timer copyReset = new Timer { Interval = 1600 };
        readonly Timer phoneRefresh = new Timer { Interval = 1000 };
        readonly Button copyCode, copyAddress;
        Receiver receiver;

        [STAThread]
        static void Main(string[] args)
        {
            if (WindowsUpdater.TryRunInstaller(args)) return;
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            try
            {
                if (WindowsUpdater.DeferStartupForInstallation()) return;
            }
            catch (Exception error)
            {
                WindowsUpdater.Log(error);
                MessageBox.Show("接收端更新恢复未完成。请稍后重试。若重复出现，请重新下载并完整解压接收端。",
                    AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            using (var instance = new ReceiverInstance())
            {
                if (!instance.Primary) return;
                using (var window = new MainWindow())
                {
                    window.Shown += (s, e) => instance.OnOpen(() => window.RunOnUi(() =>
                    {
                        if (!window.Visible) window.Show();
                        if (window.WindowState == FormWindowState.Minimized) window.WindowState = FormWindowState.Normal;
                        window.Activate();
                    }));
                    Application.Run(window);
                }
            }
        }

        public MainWindow()
        {
            Text = AppName + " · 电脑接收端 · v" + ReceiverVersion.ToString(3);
            updater = new WindowsUpdater(ReceiverVersion, text => RunOnUi(() => SetUpdateStatus(text)));
            Icon = appIcon;
            Font = new Font("Microsoft YaHei UI", 10);
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            BackColor = Color.FromArgb(18, 53, 84);
            ForeColor = Ice.Ink;
            ClientSize = new Size(528, 369);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            canvas.Dock = DockStyle.Fill;
            Controls.Add(canvas);

            AddIcon(canvas, LinkGlyph.Sound, 29, 23, 46);
            var title = AddLabel(canvas, AppName, 88, 18, 218, 53);
            title.Font = new Font(Font.FontFamily, 23, FontStyle.Bold);
            title.ForeColor = Ice.Snow;
            var connectionBadge = new IceCard { Bounds = new Rectangle(322, 28, 182, 34), TabStop = false };
            canvas.Controls.Add(connectionBadge);
            phoneConnection.Name = "PhoneConnectionStatus";
            phoneConnection.SetBounds(10, 0, 160, 30);
            phoneConnection.BackColor = Color.Transparent;
            phoneConnection.TextAlign = ContentAlignment.MiddleCenter;
            phoneConnection.AutoEllipsis = true;
            connectionBadge.Controls.Add(phoneConnection);
            RefreshPhoneConnection();

            var pairing = new IceCard { Bounds = new Rectangle(24, 85, 480, 108), TabIndex = 0 };
            canvas.Controls.Add(pairing);
            var heading = AddLabel(pairing, "六位配对码 · 填到手机「电脑连接」", 20, 11, 420, 27);
            heading.ForeColor = Ice.Muted;
            code.AccessibleName = "配对码";
            code.AccessibleDescription = "在手机的「电脑连接」页输入这六位数字。";
            code.SetBounds(20, 41, 318, 51);
            code.BorderStyle = BorderStyle.None;
            code.Font = new Font("Consolas", 27, FontStyle.Bold);
            code.ForeColor = Ice.Ink;
            code.BackColor = Ice.Card;
            code.ReadOnly = true;
            code.TabIndex = 0;
            pairing.Controls.Add(code);
            copyCode = AddCopyButton(pairing, "复制配对码", 365, 34, true);
            copyCode.Click += (s, e) => Copy(copyCode, code.Text);

            var wifi = new IceCard { Bounds = new Rectangle(24, 205, 480, 74), TabIndex = 1 };
            canvas.Controls.Add(wifi);
            AddIcon(wifi, LinkGlyph.Wifi, 18, 19, 36);
            AddLabel(wifi, "Wi-Fi", 64, 16, 61, 42).Font = new Font(Font.FontFamily, 11, FontStyle.Bold);
            addresses.AccessibleName = "Wi-Fi 电脑地址";
            addresses.SetBounds(125, 20, 238, 32);
            addresses.TabIndex = 0;
            addresses.AccessibleDescription = "选择手机所在的可信局域网地址。";
            tips.SetToolTip(addresses, addresses.AccessibleDescription);
            wifi.Controls.Add(addresses);
            copyAddress = AddCopyButton(wifi, "复制 Wi-Fi 地址", 374, 17, false);
            copyAddress.Click += (s, e) => Copy(copyAddress, addresses.SelectedItem as string);

            status.SetBounds(33, 285, 462, 48);
            status.BackColor = Color.Transparent;
            status.TextAlign = ContentAlignment.MiddleLeft;
            status.AutoEllipsis = true;
            status.ForeColor = Ice.Snow;
            SetReceiverStatus("正在启动…");
            canvas.Controls.Add(status);
            updateStatus.Name = "UpdateStatus";
            updateStatus.SetBounds(33, 331, 462, 30);
            updateStatus.BackColor = Color.Transparent;
            updateStatus.ForeColor = Ice.Snow;
            updateStatus.TextAlign = ContentAlignment.MiddleLeft;
            updateStatus.AutoEllipsis = true;
            updateStatus.Visible = false;
            canvas.Controls.Add(updateStatus);
            ActiveControl = copyCode;

            copyReset.Tick += (s, e) =>
            {
                copyReset.Stop();
                copyCode.Text = copyAddress.Text = "复制";
            };
            phoneRefresh.Tick += (s, e) => RefreshPhoneConnection();
            Shown += (s, e) => StartReceiver();
            FormClosed += (s, e) =>
            {
                try { if (receiver != null) receiver.Dispose(); }
                finally
                {
                    updater.Stop(e.CloseReason == CloseReason.UserClosing ||
                        e.CloseReason == CloseReason.ApplicationExitCall);
                }
            };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { copyReset.Dispose(); phoneRefresh.Dispose(); tips.Dispose(); }
            base.Dispose(disposing);
            if (disposing) appIcon.Dispose();
        }

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr handle, int attribute, ref int value, int size);

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (Environment.OSVersion.Version.Major < 6 || SystemInformation.HighContrast) return;
            int caption = ColorTranslator.ToWin32(Color.FromArgb(35, 78, 117));
            int text = ColorTranslator.ToWin32(Ice.Snow);
            // Windows builds without caption color support retain system chrome.
            DwmSetWindowAttribute(Handle, 35, ref caption, sizeof(int));
            DwmSetWindowAttribute(Handle, 36, ref text, sizeof(int));
        }

        Label AddLabel(Control parent, string text, int x, int y, int width, int height)
        {
            var label = new Label { Text = text, BackColor = Color.Transparent, TextAlign = ContentAlignment.MiddleLeft,
                Bounds = new Rectangle(x, y, width, height) };
            parent.Controls.Add(label);
            return label;
        }

        static void AddIcon(Control parent, LinkGlyph glyph, int x, int y, int size)
        {
            parent.Controls.Add(new TransportIcon(glyph) { Bounds = new Rectangle(x, y, size, size) });
        }

        Button AddCopyButton(Control parent, string name, int x, int y, bool primary)
        {
            var button = new IceButton { Text = "复制", Primary = primary, AccessibleName = name, TabIndex = 1,
                Bounds = new Rectangle(x, y, primary ? 90 : 80, 42) };
            tips.SetToolTip(button, name);
            parent.Controls.Add(button);
            return button;
        }

        void StartReceiver()
        {
            try
            {
                var pairing = PairingAuth.ForCurrentUser();
                receiver = new Receiver(text => RunOnUi(() => SetReceiverStatus(text)), TextInsertion.Insert,
                    pairing: pairing)
                {
                    OpenCodexChat = id => RunOnUi(() => OpenNewCodexChat(id)),
                    ReadCompletion = CompletionOcr.IsInstalled ? (Func<CompletionHint>)ChatCompletion.Read : null,
                    AcceptCompletion = ChatCompletion.Accept,
                    SubmitCompletion = ChatCompletion.Submit
                };
                code.Text = receiver.Code;
                foreach (var ip in Addresses()) addresses.Items.Add("http://" + ip + ":" + receiver.Port);
                if (addresses.Items.Count == 0)
                {
                    addresses.Items.Add("http://127.0.0.1:" + receiver.Port);
                    SetReceiverStatus("Wi-Fi 暂无局域网地址，请联网后重新打开。");
                }
                else SetReceiverStatus("接收端已就绪");
                addresses.SelectedIndex = 0;
                phoneRefresh.Start();
                if (pairing.IsPersisted) updater.Start();
                else SetUpdateStatus("无法保存手机配对，自动更新已暂停。");
            }
            catch (Exception e)
            {
                copyCode.Enabled = !String.IsNullOrEmpty(code.Text);
                copyAddress.Enabled = addresses.Items.Count > 0;
                SetReceiverStatus("启动失败：" + e.Message + " 请重新打开接收端。");
            }
        }

        static IEnumerable<IPAddress> Addresses()
        {
            var interfaces = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .OrderBy(n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 0 :
                    n.GetIPProperties().GatewayAddresses.Count > 0 ? 1 : 2);
            return interfaces.SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(x => x.Address)
                .Where(ip => ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip) &&
                    !(ip.GetAddressBytes()[0] == 169 && ip.GetAddressBytes()[1] == 254))
                .Distinct();
        }

        void Copy(Button button, string value)
        {
            if (String.IsNullOrEmpty(value)) return;
            try
            {
                Clipboard.SetText(value);
                copyCode.Text = copyAddress.Text = "复制";
                button.Text = "已复制";
                copyReset.Stop();
                copyReset.Start();
            }
            catch (System.Runtime.InteropServices.ExternalException) { SetReceiverStatus("剪贴板正忙，请再次复制。"); }
        }

        void OpenNewCodexChat(Guid id)
        {
            try
            {
                using (System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("codex://threads/" + id.ToString("D"))
                    { UseShellExecute = true })) { }
            }
            catch (System.ComponentModel.Win32Exception)
            {
                SetReceiverStatus("已新建 Codex 聊天。请从 Codex 的最近聊天打开。");
            }
            catch (InvalidOperationException)
            {
                SetReceiverStatus("已新建 Codex 聊天。请从 Codex 的最近聊天打开。");
            }
        }

        void SetReceiverStatus(string message)
        {
            status.Text = message;
            status.AccessibleName = "接收状态：" + message;
            tips.SetToolTip(status, message);
        }

        void SetUpdateStatus(string message)
        {
            updateStatus.Text = message;
            updateStatus.AccessibleName = message;
            updateStatus.Visible = !String.IsNullOrEmpty(message);
            tips.SetToolTip(updateStatus, message);
        }

        void RefreshPhoneConnection()
        {
            bool connected = receiver != null && receiver.PhoneConnected;
            string message = connected ? "手机已连接" : "手机未连接";
            if (phoneConnection.Text == message) return;
            phoneConnection.Text = message;
            phoneConnection.ForeColor = connected ? PhoneConnectedColor : Ice.Muted;
            phoneConnection.AccessibleName = message;
            tips.SetToolTip(phoneConnection, connected ? "已收到手机的连接确认。" : "打开手机上的声桥并连接这台电脑。");
        }

        void RunOnUi(Action update)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(update); }
            catch (InvalidOperationException) { }
        }
    }
}
