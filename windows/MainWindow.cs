using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyVersion("0.2.1.0")]
[assembly: System.Reflection.AssemblyFileVersion("0.2.1.0")]

namespace VoiceBridge
{
    internal sealed class MainWindow : Form
    {
        readonly IceCanvas canvas = new IceCanvas();
        readonly IceCard connections = new IceCard();
        readonly Panel portOptions = new Panel();
        readonly IceButton portDisclosure = new IceButton { Expanded = false };
        readonly ComboBox addresses = new IceSelector();
        readonly TextBox code = new TextBox();
        readonly Label status = new Label();
        readonly Label bluetoothStatus = new Label();
        readonly ComboBox serialPorts = new IceSelector { EmptyLabel = "选择串口" };
        readonly Button refreshPorts = new IceButton(), togglePort = new IceButton();
        readonly Label serialStatus = new Label();
        bool portsExpanded;
        readonly ToolTip tips = new ToolTip();
        readonly Timer copyReset = new Timer { Interval = 1600 };
        readonly Button copyCode, copyAddress;
        Receiver receiver;
        BluetoothService bluetooth;
        NearLinkPort nearLink;

        [STAThread]
        static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainWindow());
        }

        public MainWindow()
        {
            Text = "鸿蒙语音输入 · 电脑接收端";
            Font = new Font("Microsoft YaHei UI", 10);
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            BackColor = Color.FromArgb(18, 53, 84);
            ForeColor = Ice.Ink;
            ClientSize = new Size(528, 480);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            canvas.Dock = DockStyle.Fill;
            Controls.Add(canvas);

            AddIcon(canvas, LinkGlyph.Sound, 29, 23, 46);
            var title = AddLabel(canvas, "电脑接收端", 88, 18, 390, 53);
            title.Font = new Font(Font.FontFamily, 23, FontStyle.Bold);
            title.ForeColor = Ice.Snow;

            var pairing = new IceCard { Bounds = new Rectangle(24, 85, 480, 108), TabIndex = 0 };
            canvas.Controls.Add(pairing);
            var heading = AddLabel(pairing, "配对码", 20, 11, 240, 27);
            heading.ForeColor = Ice.Muted;
            code.AccessibleName = "配对码";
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

            connections.SetBounds(24, 205, 480, 212);
            connections.TabIndex = 1;
            canvas.Controls.Add(connections);
            AddTransport(LinkGlyph.Wifi, "Wi-Fi", 16);
            addresses.AccessibleName = "Wi-Fi 电脑地址";
            addresses.SetBounds(125, 20, 238, 32);
            addresses.TabIndex = 0;
            addresses.AccessibleDescription = "选择手机所在的可信局域网地址。";
            tips.SetToolTip(addresses, addresses.AccessibleDescription);
            connections.Controls.Add(addresses);
            copyAddress = AddCopyButton(connections, "复制 Wi-Fi 地址", 374, 17, false);
            copyAddress.Click += (s, e) => Copy(copyAddress, addresses.SelectedItem as string);

            AddSeparator(71);
            AddTransport(LinkGlyph.Bluetooth, "蓝牙", 81);
            bluetoothStatus.SetBounds(125, 76, 329, 56);
            ConfigureStatus(bluetoothStatus);
            SetBluetooth("正在检查…", 0);
            connections.Controls.Add(bluetoothStatus);

            AddSeparator(136);
            AddTransport(LinkGlyph.NearLink, "星闪", 146);
            serialStatus.SetBounds(125, 141, 241, 56);
            ConfigureStatus(serialStatus);
            connections.Controls.Add(serialStatus);
            portDisclosure.Text = "设置";
            portDisclosure.AccessibleName = "展开星闪设置";
            portDisclosure.SetBounds(374, 147, 80, 42);
            portDisclosure.TabIndex = 2;
            portDisclosure.Click += (s, e) => SetPortsExpanded(!portsExpanded);
            connections.Controls.Add(portDisclosure);

            portOptions.SetBounds(18, 201, 438, 58);
            portOptions.BackColor = Color.Transparent;
            portOptions.TabIndex = 3;
            portOptions.Visible = false;
            connections.Controls.Add(portOptions);
            serialPorts.AccessibleName = "WS53 星闪数据串口";
            serialPorts.SetBounds(46, 8, 210, 32);
            serialPorts.SelectionChangeCommitted += (s, e) => togglePort.Enabled = receiver != null && serialPorts.SelectedIndex >= 0;
            portOptions.Controls.Add(serialPorts);
            refreshPorts.Text = "刷新";
            refreshPorts.AccessibleName = "刷新星闪串口列表";
            refreshPorts.SetBounds(264, 4, 80, 42);
            refreshPorts.TabIndex = 1;
            refreshPorts.Click += (s, e) => RefreshPorts();
            portOptions.Controls.Add(refreshPorts);
            togglePort.Text = "开启";
            togglePort.Enabled = false;
            togglePort.AccessibleName = "开启星闪串口";
            togglePort.SetBounds(355, 4, 80, 42);
            togglePort.TabIndex = 2;
            togglePort.Click += (s, e) => TogglePort();
            portOptions.Controls.Add(togglePort);

            status.SetBounds(33, 423, 462, 48);
            ConfigureStatus(status);
            status.ForeColor = Ice.Snow;
            SetReceiverStatus("正在启动…");
            canvas.Controls.Add(status);
            ActiveControl = copyCode;

            copyReset.Tick += (s, e) =>
            {
                copyReset.Stop();
                copyCode.Text = copyAddress.Text = "复制";
            };
            Shown += (s, e) => StartReceiver();
            FormClosed += (s, e) =>
            {
                if (nearLink != null) nearLink.Dispose();
                if (bluetooth != null) bluetooth.Dispose();
                if (receiver != null) receiver.Dispose();
            };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { copyReset.Dispose(); tips.Dispose(); }
            base.Dispose(disposing);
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

        void AddTransport(LinkGlyph glyph, string name, int y)
        {
            AddIcon(connections, glyph, 18, y + 3, 36);
            AddLabel(connections, name, 64, y, 61, 42).Font = new Font(Font.FontFamily, 11, FontStyle.Bold);
        }

        void AddSeparator(int y)
        {
            connections.Controls.Add(new Panel { Bounds = new Rectangle(64, y, 390, 1), BackColor = Color.FromArgb(186, 211, 230) });
        }

        static void ConfigureStatus(Label label)
        {
            label.BackColor = Color.Transparent;
            label.TextAlign = ContentAlignment.MiddleLeft;
            label.ForeColor = Ice.Muted;
            label.AutoEllipsis = true;
        }

        Button AddCopyButton(Control parent, string name, int x, int y, bool primary)
        {
            var button = new IceButton { Text = "复制", Primary = primary, AccessibleName = name, TabIndex = 1,
                Bounds = new Rectangle(x, y, primary ? 90 : 80, 42) };
            tips.SetToolTip(button, name);
            parent.Controls.Add(button);
            return button;
        }

        void SetPortsExpanded(bool expanded)
        {
            if (portsExpanded == expanded) return;
            portsExpanded = expanded;
            int delta = (int)Math.Round(58.0 * ClientSize.Width / 528) * (expanded ? 1 : -1);
            SuspendLayout();
            if (!expanded) portOptions.Visible = false;
            ClientSize = new Size(ClientSize.Width, ClientSize.Height + delta);
            connections.Height += delta;
            status.Top += delta;
            portDisclosure.Expanded = expanded;
            portDisclosure.Text = expanded ? "收起" : "设置";
            portDisclosure.AccessibleName = expanded ? "收起星闪设置" : "展开星闪设置";
            if (expanded)
            {
                portOptions.Visible = true;
                if (nearLink == null) RefreshPorts();
            }
            ResumeLayout(true);
            // Keep the newly revealed controls reachable if the user has placed
            // the compact window near the bottom of their monitor.
            if (expanded && Visible)
            {
                var work = Screen.FromControl(this).WorkingArea;
                if (Bottom > work.Bottom) Top = Math.Max(work.Top, work.Bottom - Height);
            }
        }

        void StartReceiver()
        {
            try
            {
                receiver = new Receiver(text => RunOnUi(() => SetReceiverStatus(text)), TextInsertion.Insert);
                RefreshPorts();
                code.Text = receiver.Code;
                bluetooth = new BluetoothService(receiver.HandleConnection, (name, channel) => RunOnUi(() => SetBluetooth(name, channel)));
                foreach (var ip in Addresses()) addresses.Items.Add("http://" + ip + ":" + receiver.Port);
                if (addresses.Items.Count == 0)
                {
                    addresses.Items.Add("http://127.0.0.1:" + receiver.Port);
                    SetReceiverStatus("Wi-Fi 暂无局域网地址，请联网后重新打开。");
                }
                else SetReceiverStatus("等待手机连接");
                addresses.SelectedIndex = 0;
            }
            catch (Exception e)
            {
                copyCode.Enabled = !String.IsNullOrEmpty(code.Text);
                copyAddress.Enabled = addresses.Items.Count > 0;
                if (bluetooth == null) SetBluetooth("未启动", 0);
                SetReceiverStatus("启动失败：" + e.Message + " 请重新打开接收端。");
            }
        }

        void RefreshPorts()
        {
            string selected = serialPorts.SelectedItem as string;
            serialPorts.Items.Clear();
            try
            {
                serialPorts.Items.AddRange(NearLinkPort.Ports());
                if (selected != null && serialPorts.Items.Contains(selected)) serialPorts.SelectedItem = selected;
                SetSerialStatus(serialPorts.Items.Count > 0 ? "选择 WS53 的 UART1 数据串口" : "接入 WS53 数据串口后刷新");
            }
            catch (Exception) { SetSerialStatus("无法读取串口列表，请检查设备管理器后刷新。"); }
            serialPorts.Enabled = serialPorts.Items.Count != 0;
            togglePort.Enabled = receiver != null && serialPorts.SelectedIndex >= 0;
        }

        void TogglePort()
        {
            if (nearLink != null)
            {
                togglePort.Enabled = false;
                SetSerialStatus("正在关闭串口…");
                nearLink.Dispose();
                return;
            }
            string selected = serialPorts.SelectedItem as string;
            if (selected == null || receiver == null) return;
            serialPorts.Enabled = refreshPorts.Enabled = false;
            togglePort.Text = "关闭";
            togglePort.AccessibleName = "关闭星闪串口";
            SetSerialStatus("正在打开 " + selected);
            nearLink = new NearLinkPort(selected, receiver, (source, closed, message) => RunOnUi(() =>
            {
                if (nearLink != source) return;
                if (closed)
                {
                    nearLink = null;
                    serialPorts.Enabled = refreshPorts.Enabled = true;
                    togglePort.Text = "开启";
                    togglePort.AccessibleName = "开启星闪串口";
                    RefreshPorts();
                }
                SetSerialStatus(message);
            }));
            nearLink.Start();
        }

        void SetSerialStatus(string message)
        {
            serialStatus.Text = message;
            serialStatus.AccessibleName = "星闪：" + message;
            tips.SetToolTip(serialStatus, message);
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

        void SetBluetooth(string name, uint channel)
        {
            bluetoothStatus.Text = channel > 0 ? name + " · 可连接" : name;
            bluetoothStatus.ForeColor = channel > 0 ? Ice.Ink : Ice.Muted;
            bluetoothStatus.AccessibleName = "蓝牙：" + bluetoothStatus.Text;
            string detail = channel > 0 ? "RFCOMM 通道 " + channel : name;
            bluetoothStatus.AccessibleDescription = detail;
            tips.SetToolTip(bluetoothStatus, detail);
        }

        void SetReceiverStatus(string message)
        {
            status.Text = message;
            status.AccessibleName = "接收状态：" + message;
            tips.SetToolTip(status, message);
        }

        void RunOnUi(Action update)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(update); }
            catch (InvalidOperationException) { }
        }
    }
}
