// Datagramas UDP por IPv4 e IPv6 a la vez, sin reservar memoria en cada uno. Un mismo puerto sirve para buscar en la red
// publica, para abrirse paso en los routers y para la conexion: asi la direccion que ven los demas es siempre la misma.
using System;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;

namespace Puente.Net
{
    /// <summary>Direccion y puerto, IPv4 o IPv6. Se compara por su valor.</summary>
    public struct Ep : IEquatable<Ep>
    {
        readonly ulong high, low; // IPv4 va como ::ffff:a.b.c.d
        public readonly int Port;

        Ep(ulong high, ulong low, int port) { this.high = high; this.low = low; Port = port; }

        public Ep(IPAddress a, int port)
        {
            byte[] b = a.GetAddressBytes(); Port = port;
            if (b.Length == 4) { high = 0; low = 0xFFFF00000000UL | Big(b, 0, 4); } else { high = Big(b, 0, 8); low = Big(b, 8, 8); }
        }

        static ulong Big(byte[] b, int at, int n) { ulong v = 0; for (int i = 0; i < n; i++) v = v << 8 | b[at + i]; return v; }
        static void Big(ulong v, byte[] b, int at, int n) { for (int i = n - 1; i >= 0; i--) { b[at + i] = (byte)v; v >>= 8; } }

        public bool Six { get { return high != 0 || low >> 32 != 0xFFFF; } }
        public bool Empty { get { return Port == 0; } }
        /// <summary>La direccion IPv4 como numero.</summary>
        internal uint Four { get { return (uint)low; } }
        public IPAddress Address { get { var b = new byte[Six ? 16 : 4]; if (Six) { Big(high, b, 0, 8); Big(low, b, 8, 8); } else Big(low, b, 0, 4); return new IPAddress(b); } }
        public Ep With(int port) { return new Ep(high, low, port); }
        /// <summary>El mismo equipo, sea cual sea el puerto. En IPv6 cuenta toda su red, que cambia de direccion a menudo.</summary>
        public bool SameHost(Ep o) { return high == o.high && (Six || low == o.low); }

        /// <summary>Se puede llegar a ella desde Internet: ni local, ni reservada, ni de difusion.</summary>
        public bool Public
        {
            get
            {
                if (Port == 0) return false;
                if (Six) return high >> 61 == 1; // 2000::/3
                int a = (int)(low >> 24) & 255, b = (int)(low >> 16) & 255;
                return a != 0 && a != 10 && a != 127 && a < 224 && !(a == 172 && b >= 16 && b < 32) && !(a == 192 && b == 168) && !(a == 169 && b == 254) && !(a == 100 && b >= 64 && b < 128);
            }
        }

        // Forma compacta de la red publica: 4 o 16 bytes de direccion y 2 de puerto.
        public static Ep Compact(byte[] b, int at, bool six) { return six ? new Ep(Big(b, at, 8), Big(b, at + 8, 8), (int)Big(b, at + 16, 2)) : new Ep(0, 0xFFFF00000000UL | Big(b, at, 4), (int)Big(b, at + 4, 2)); }
        public byte[] Compact() { var b = new byte[Six ? 18 : 6]; if (Six) { Big(high, b, 0, 8); Big(low, b, 8, 8); } else Big(low, b, 0, 4); Big((ulong)Port, b, b.Length - 2, 2); return b; }

        // Estructuras sockaddr_in y sockaddr_in6 de Windows. Devuelve lo que ocupan.
        internal int Write(byte[] b)
        {
            int n = Six ? 28 : 16; Array.Clear(b, 0, n);
            b[0] = (byte)(Six ? 23 : 2); Big((ulong)Port, b, 2, 2);
            if (Six) { Big(high, b, 8, 8); Big(low, b, 16, 8); } else Big(low, b, 4, 4);
            return n;
        }
        internal static Ep Read(byte[] b) { int port = (int)Big(b, 2, 2); return b[0] == 23 ? new Ep(Big(b, 8, 8), Big(b, 16, 8), port) : new Ep(0, 0xFFFF00000000UL | Big(b, 4, 4), port); }

        public bool Equals(Ep o) { return high == o.high && low == o.low && Port == o.Port; }
        public override bool Equals(object o) { return o is Ep && Equals((Ep)o); }
        public override int GetHashCode() { return (high ^ low * 31 ^ (ulong)Port << 17).GetHashCode(); }
        public override string ToString() { return new IPEndPoint(Address, Port).ToString(); }
    }

    /// <summary>Un puerto UDP. En las pruebas, el de un equipo de una red simulada.</summary>
    public abstract class Datagrams : IDisposable
    {
        public const int MaxSize = 1500;

        /// <summary>De quien, donde y cuantos bytes. Se llama en el hilo que recibe: hay que volver pronto y no guardar la matriz.</summary>
        public Action<Ep, byte[], int> Received;

        /// <summary>Este equipo tiene red de esa clase.</summary>
        public abstract bool Has(bool six);
        /// <summary>El puerto de este equipo, que desde fuera puede verse como otro.</summary>
        public abstract int Port(bool six);
        public abstract void Send(Ep to, byte[] data, int size);
        public abstract void Dispose();

        /// <summary>Solo para pruebas: abre puertos en una red simulada, para el equipo que admite conexiones o para el que llama.</summary>
        public static Func<bool, Datagrams> TestOpen;
        /// <summary>En las pruebas que no simulan Internet, no se sale a el.</summary>
        public static bool Allowed { get { return TestOpen != null || !Host.HostServer.LoopbackOnly; } }

        public static Datagrams Open(bool host)
        {
            if (!Allowed) throw new SocketException((int)SocketError.NetworkDown);
            return TestOpen != null ? TestOpen(host) : new UdpPort();
        }
    }

    sealed class UdpPort : Datagrams
    {
        const int Reset = -1744830452; // SIO_UDP_CONNRESET: que un destino cerrado no de error al recibir de los demas
        readonly Socket four, six;
        volatile bool closed;
        [ThreadStatic] static byte[] place;

        /// <summary>Uno cualquiera que este libre. loopback, solo para pruebas: que no salga de este equipo.</summary>
        public UdpPort(bool loopback = false)
        {
            four = Open(loopback ? IPAddress.Loopback : IPAddress.Any, 0);
            if (Socket.OSSupportsIPv6 && !loopback) try { six = Open(IPAddress.IPv6Any, 0); } catch (SocketException) { }
            Listen();
        }
        /// <summary>Ese, por IPv4. Lanza SocketException si ya lo usa otro programa.</summary>
        public UdpPort(IPAddress at, int port) { four = Open(at, port); Listen(); }

        void Listen() { foreach (Socket s in new[] { four, six }) { Socket mine = s; if (s != null) Util.Start("UDP", ThreadPriority.AboveNormal, delegate { Loop(mine); }); } }

        static Socket Open(IPAddress at, int port)
        {
            var s = new Socket(at.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                s.IOControl(Reset, new byte[4], null); s.ExclusiveAddressUse = true;
                s.ReceiveBufferSize = 4 << 20; s.SendBufferSize = 1 << 20;
                s.Bind(new IPEndPoint(at, port));
                return s;
            }
            catch { s.Close(); throw; }
        }

        public override bool Has(bool v6)
        {
            if (!v6) return true;
            if (six == null) return false;
            try
            {
                foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
                    if (n.OperationalStatus == OperationalStatus.Up)
                        foreach (UnicastIPAddressInformation u in n.GetIPProperties().UnicastAddresses)
                            if (u.Address.AddressFamily == AddressFamily.InterNetworkV6 && u.Address.GetAddressBytes()[0] >> 5 == 1) return true;
            }
            catch (NetworkInformationException) { }
            return false;
        }

        public override int Port(bool v6) { Socket s = v6 ? six : four; return s == null ? 0 : ((IPEndPoint)s.LocalEndPoint).Port; }

        public override void Send(Ep to, byte[] data, int size)
        {
            Socket s = to.Six ? six : four;
            if (s == null || closed) return;
            byte[] b = place ?? (place = new byte[28]);
            // Si no hay camino hasta alli, es como si se perdiera por el.
            try { sendto(s.Handle, data, size, 0, b, to.Write(b)); } catch (ObjectDisposedException) { }
        }

        void Loop(Socket s)
        {
            var data = new byte[MaxSize]; var from = new byte[28];
            while (!closed)
            {
                int length = from.Length, n;
                try { n = recvfrom(s.Handle, data, data.Length, 0, from, ref length); } catch (ObjectDisposedException) { return; }
                if (closed) return;
                if (n < 0) { if (Marshal.GetLastWin32Error() != 10040) Thread.Sleep(20); continue; } // 10040: mas grande de lo que cabe
                Action<Ep, byte[], int> h = Received;
                if (h != null && n > 0) h(Ep.Read(from), data, n);
            }
        }

        public override void Dispose() { closed = true; four.Close(); if (six != null) six.Close(); }

        [DllImport("ws2_32.dll", SetLastError = true)] static extern int sendto(IntPtr s, byte[] data, int size, int flags, byte[] to, int toSize);
        [DllImport("ws2_32.dll", SetLastError = true)] static extern int recvfrom(IntPtr s, byte[] data, int size, int flags, byte[] from, ref int fromSize);
    }
}
