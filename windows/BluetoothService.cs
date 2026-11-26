using System;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace VoiceBridge
{
    internal sealed class BluetoothRadio : IDisposable
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct RadioInfo
        {
            public int Size;
            public ulong Address;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)] public string Name;
            public uint Class;
            public ushort Subversion, Manufacturer;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DeviceInfo
        {
            public int Size;
            public ulong Address;
            public uint Class;
            public int Connected, Remembered, Authenticated;
            // Two SYSTEMTIMEs (each eight WORDs).
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public ushort[] Times;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)] public string Name;
        }

        [DllImport("bthprops.cpl", SetLastError = true)]
        static extern IntPtr BluetoothFindFirstRadio(ref int parametersSize, out SafeFileHandle radio);
        [DllImport("bthprops.cpl")] static extern bool BluetoothFindNextRadio(IntPtr search, out SafeFileHandle radio);
        [DllImport("bthprops.cpl")] static extern bool BluetoothFindRadioClose(IntPtr search);
        [DllImport("bthprops.cpl")] static extern bool BluetoothIsConnectable(SafeFileHandle radio);
        [DllImport("bthprops.cpl")] static extern uint BluetoothGetRadioInfo(SafeFileHandle radio, ref RadioInfo info);
        [DllImport("bthprops.cpl")] static extern uint BluetoothGetDeviceInfo(SafeFileHandle radio, ref DeviceInfo info);

        readonly SafeFileHandle handle;
        internal readonly ulong Address;
        internal readonly string Name;
        internal bool CanAccept { get { return BluetoothIsConnectable(handle); } }

        BluetoothRadio(SafeFileHandle handle, RadioInfo info)
        {
            this.handle = handle;
            Address = info.Address;
            Name = String.IsNullOrEmpty(info.Name) ? Environment.MachineName : info.Name;
        }

        internal static BluetoothRadio Find()
        {
            int size = sizeof(int);
            SafeFileHandle handle;
            IntPtr search = BluetoothFindFirstRadio(ref size, out handle);
            if (search == IntPtr.Zero)
            {
                if (handle != null) handle.Dispose();
                throw new InvalidOperationException("未找到可用适配器，请打开电脑蓝牙。");
            }
            try
            {
                do
                {
                    var info = new RadioInfo { Size = Marshal.SizeOf(typeof(RadioInfo)) };
                    if (BluetoothIsConnectable(handle) && BluetoothGetRadioInfo(handle, ref info) == 0)
                        return new BluetoothRadio(handle, info);
                    handle.Dispose();
                } while (BluetoothFindNextRadio(search, out handle));
                if (handle != null) handle.Dispose();
            }
            finally { BluetoothFindRadioClose(search); }
            throw new InvalidOperationException("电脑蓝牙已关闭或未允许传入连接。");
        }

        internal bool IsPaired(ulong address)
        {
            var info = new DeviceInfo { Size = Marshal.SizeOf(typeof(DeviceInfo)), Address = address, Times = new ushort[16] };
            return address != 0 && BluetoothGetDeviceInfo(handle, ref info) == 0 && info.Authenticated != 0 && info.Remembered != 0;
        }

        public void Dispose() { handle.Dispose(); }
    }

    internal sealed class BluetoothService : IDisposable
    {
        readonly Action<string, uint> report;
        readonly Action<Socket> accepted;
        readonly ManualResetEvent stop = new ManualResetEvent(false);
        readonly Thread thread;
        readonly object sync = new object();
        Socket active;
        string lastStatus;
        uint lastChannel;

        public BluetoothService(Action<Socket> accepted, Action<string, uint> report)
        {
            this.accepted = accepted;
            this.report = report;
            thread = new Thread(Run) { IsBackground = true, Name = "VoiceBridge Bluetooth RFCOMM" };
            thread.Start();
        }

        void Status(string value, uint channel = 0)
        {
            if (lastStatus == value && lastChannel == channel) return;
            lastStatus = value;
            lastChannel = channel;
            report(value, channel);
        }

        void Run()
        {
            try
            {
                while (!stop.WaitOne(0))
                {
                    try { Listen(); }
                    catch (ObjectDisposedException) { if (stop.WaitOne(0)) return; Status("蓝牙连接已断开，等待恢复。"); }
                    catch (InvalidOperationException e) { if (!stop.WaitOne(0)) Status(e.Message); }
                    catch (SocketException e) { if (!stop.WaitOne(0)) Status("蓝牙监听失败（" + e.ErrorCode + "），请检查电脑蓝牙。"); }
                    catch (Exception) { if (!stop.WaitOne(0)) Status("蓝牙服务不可用，请检查 Windows 蓝牙驱动。"); }
                    if (stop.WaitOne(5000)) return;
                }
            }
            finally { lock (sync) { active = null; } }
        }

        void Listen()
        {
            using (var radio = BluetoothRadio.Find())
            using (var listener = new Socket(BluetoothEndpoint.Family, SocketType.Stream, (ProtocolType)BluetoothEndpoint.Protocol))
            {
                lock (sync)
                {
                    if (stop.WaitOne(0)) return;
                    active = listener;
                }
                BluetoothEndpoint published = null;
                try
                {
                    // Both options are enforced by Windows before accept completes.
                    var security = (SocketOptionLevel)BluetoothEndpoint.Protocol;
                    listener.SetSocketOption(security, (SocketOptionName)unchecked((int)0x80000001), 1);
                    listener.SetSocketOption(security, (SocketOptionName)2, 1);
                    listener.Bind(new BluetoothEndpoint(radio.Address, UInt32.MaxValue));
                    listener.Listen(8);
                    var local = (BluetoothEndpoint)listener.LocalEndPoint;
                    BluetoothSdp.Publish(local, true);
                    published = local;
                    Status(radio.Name, local.Channel);
                    var check = System.Diagnostics.Stopwatch.StartNew();
                    while (!stop.WaitOne(0))
                    {
                        if (check.ElapsedMilliseconds >= 3000)
                        {
                            if (!radio.CanAccept) throw new InvalidOperationException("电脑蓝牙已断开，等待恢复。");
                            check.Restart();
                        }
                        if (!listener.Poll(1000000, SelectMode.SelectRead)) continue;
                        var client = listener.Accept();
                        try
                        {
                            var peer = (BluetoothEndpoint)client.RemoteEndPoint;
                            if (radio.IsPaired(peer.Address)) { accepted(client); client = null; }
                        }
                        finally { if (client != null) client.Dispose(); }
                    }
                }
                finally
                {
                    if (published != null)
                    {
                        try { BluetoothSdp.Publish(published, false); }
                        catch (SocketException) { /* The radio may have disappeared. */ }
                    }
                    lock (sync) { active = null; }
                }
            }
        }

        public void Dispose()
        {
            stop.Set();
            lock (sync) { if (active != null) active.Close(); }
            if (thread.Join(2000)) stop.Dispose();
        }
    }
}
