using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace VoiceBridge
{
    internal sealed class NearLinkPort : IDisposable
    {
        readonly string name;
        readonly Receiver receiver;
        readonly Action<NearLinkPort, bool, string> status;
        volatile bool stopping;

        internal NearLinkPort(string name, Receiver receiver, Action<NearLinkPort, bool, string> status)
        {
            this.name = name;
            this.receiver = receiver;
            this.status = status;
        }

        internal static string[] Ports()
        {
            var list = new List<string>();
            // This is the live kernel device map. Reading it never opens a port.
            using (var map = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM"))
            {
                if (map != null) foreach (string device in map.GetValueNames())
                {
                    if (device.IndexOf("Bth", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    string port = map.GetValue(device) as string;
                    if (port != null && Regex.IsMatch(port, @"^COM[1-9][0-9]{0,3}$", RegexOptions.IgnoreCase))
                        list.Add(port.ToUpperInvariant());
                }
            }
            return list.Distinct().OrderBy(port => Int32.Parse(port.Substring(3))).ToArray();
        }

        internal void Start()
        {
            new Thread(Run) { IsBackground = true, Name = "VoiceBridge NearLink UART" }.Start();
        }

        public void Dispose() { stopping = true; }

        void Run()
        {
            string final = "星闪串口已关闭";
            try
            {
                if (!Ports().Contains(name)) throw new IOException("串口已移除，请重新选择。");
                using (var port = new SerialPort(name, 115200, Parity.None, 8, StopBits.One))
                {
                    port.ReadTimeout = 400;
                    port.WriteTimeout = 2500;
                    port.ReadBufferSize = 32768;
                    port.Open();
                    port.DiscardInBuffer();
                    status(this, false, name + " 数据串口已打开");
                    var frame = new NearLinkFrame(NearLinkFrame.Request);
                    var time = Stopwatch.StartNew();
                    var chunk = new byte[4096];
                    while (!stopping)
                    {
                        int count;
                        try { count = port.Read(chunk, 0, chunk.Length); }
                        catch (TimeoutException) { frame.Expire(time.ElapsedMilliseconds); continue; }
                        if (count == 0) throw new IOException("串口已断开。");
                        frame.Feed(chunk, count, time.ElapsedMilliseconds, (id, request) => {
                            if (stopping) return;
                            using (var reply = new MemoryStream())
                            {
                                receiver.Respond(request, reply);
                                byte[] output = NearLinkFrame.Encode(NearLinkFrame.Response, id, reply.ToArray());
                                for (int offset = 0; !stopping && offset < output.Length; offset += 128)
                                {
                                    port.Write(output, offset, Math.Min(128, output.Length - offset));
                                    if (offset + 128 < output.Length) Thread.Sleep(13);
                                }
                            }
                        });
                    }
                }
            }
            catch (UnauthorizedAccessException) { final = name + " 被占用或没有访问权限，请关闭串口工具后重试。"; }
            catch (Exception e) { final = "星闪串口未连接。请检查 WS53 和串口后重试。"; Debug.WriteLine(e.GetType().Name); }
            finally { status(this, true, final); }
        }
    }
}
