using System;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace VoiceBridge
{
    // ws2bth.h uses one-byte packing for SOCKADDR_BTH.
    internal sealed class BluetoothEndpoint : EndPoint
    {
        internal const AddressFamily Family = (AddressFamily)32;
        internal const int Protocol = 3;
        internal readonly ulong Address;
        internal readonly uint Channel;

        internal BluetoothEndpoint(ulong address, uint channel)
        {
            Address = address;
            Channel = channel;
        }

        public override AddressFamily AddressFamily { get { return Family; } }

        public override SocketAddress Serialize()
        {
            var socketAddress = new SocketAddress(Family, 30);
            var radio = BitConverter.GetBytes(Address);
            var port = BitConverter.GetBytes(Channel);
            for (int i = 0; i < radio.Length; i++) socketAddress[2 + i] = radio[i];
            // The service GUID is unused when binding a local RFCOMM channel.
            for (int i = 0; i < port.Length; i++) socketAddress[26 + i] = port[i];
            return socketAddress;
        }

        public override EndPoint Create(SocketAddress socketAddress)
        {
            if (socketAddress.Family != Family || socketAddress.Size < 30)
                throw new ArgumentException("无效的蓝牙地址。");
            var bytes = new byte[30];
            for (int i = 0; i < bytes.Length; i++) bytes[i] = socketAddress[i];
            return new BluetoothEndpoint(BitConverter.ToUInt64(bytes, 2), BitConverter.ToUInt32(bytes, 26));
        }
    }

    internal static class BluetoothSdp
    {
        internal static readonly Guid ServiceId = new Guid("27af60aa-a4ea-44ac-9819-f7e554bdec7c");
        const int BluetoothNamespace = 16;

        [StructLayout(LayoutKind.Sequential)]
        internal struct NativeAddress
        {
            public IntPtr Pointer;
            public int Size;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct AddressInfo
        {
            public NativeAddress Local, Remote;
            public int Type, Protocol;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct QuerySet
        {
            public int Size;
            public string Name;
            public IntPtr ClassId, Version, Comment;
            public int Namespace;
            public IntPtr Provider, Context;
            public int ProtocolCount;
            public IntPtr Protocols, Query;
            public int AddressCount;
            public IntPtr Addresses;
            public int Flags;
            public IntPtr Blob;
        }

        [DllImport("ws2_32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        static extern int WSASetServiceW(ref QuerySet query, int operation, int flags);

        internal static void Publish(BluetoothEndpoint endpoint, bool register)
        {
            var address = endpoint.Serialize();
            var addressBytes = new byte[address.Size];
            for (int i = 0; i < addressBytes.Length; i++) addressBytes[i] = address[i];
            var id = Marshal.AllocHGlobal(16);
            var nativeAddress = Marshal.AllocHGlobal(addressBytes.Length);
            var info = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(AddressInfo)));
            try
            {
                Marshal.Copy(ServiceId.ToByteArray(), 0, id, 16);
                Marshal.Copy(addressBytes, 0, nativeAddress, addressBytes.Length);
                var item = new AddressInfo
                {
                    Local = new NativeAddress { Pointer = nativeAddress, Size = addressBytes.Length },
                    Remote = new NativeAddress { Pointer = nativeAddress, Size = addressBytes.Length },
                    Type = (int)SocketType.Stream, Protocol = BluetoothEndpoint.Protocol
                };
                Marshal.StructureToPtr(item, info, false);
                var query = new QuerySet
                {
                    Size = Marshal.SizeOf(typeof(QuerySet)), Name = "VoiceBridge",
                    ClassId = id, Namespace = BluetoothNamespace, AddressCount = 1, Addresses = info
                };
                // RNRSERVICE_REGISTER = 0, RNRSERVICE_DELETE = 2.
                if (WSASetServiceW(ref query, register ? 0 : 2, 0) != 0)
                    throw new SocketException(Marshal.GetLastWin32Error());
            }
            finally
            {
                Marshal.FreeHGlobal(info);
                Marshal.FreeHGlobal(nativeAddress);
                Marshal.FreeHGlobal(id);
            }
        }
    }
}
