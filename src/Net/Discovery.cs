// Busqueda en la red local (difusion UDP) y, si la hay, en la de Tailscale (equipo por equipo), y encendido por red
// (Wake-on-LAN). Se puede preguntar tres cosas, siempre con 8 bytes al azar que la respuesta repite:
//   "PNTE?1"             que equipos hay            -> "PNTE!1", azar, etiqueta, puerto, nombre, sistema, numero
//   "PNTE?2" + 9 cifras  quien tiene ese numero     -> lo mismo, y solo contesta ese equipo
//   "PNTE?3"             donde esta el servidor     -> "PNTE!3", azar, puerto y prueba de que tiene la misma clave
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Puente.App;

namespace Puente.Net
{
    public sealed class FoundHost
    {
        public string Name = "", System = "", Tag = "", Id = "";
        public IPAddress Address;
        public int Port;
        /// <summary>Direccion para conectar, con el puerto si no es el habitual.</summary>
        public string Where { get { return Address + (Port == 21900 ? "" : ":" + Port); } }
    }

    public static class Discovery
    {
        const int Usual = 21900;
        /// <summary>Solo para pruebas: otro puerto de busqueda, para no cruzarse con un Puente de verdad.</summary>
        public static int TestPort;
        internal static int Port { get { return TestPort != 0 ? TestPort : Usual; } }
        // En las pruebas todo ocurre dentro de este equipo.
        static IPAddress Any { get { return Host.HostServer.LoopbackOnly ? IPAddress.Loopback : IPAddress.Any; } }

        /// <summary>
        /// Hace que este equipo conteste cuando lo buscan desde su misma red: por su numero, siempre; en la lista de equipos,
        /// solo si se ha elegido aparecer en ella. arrived recibe las conexiones que lleguen por ahi, que son las de quien tiene
        /// el Tailscale de Puente cuando este equipo tiene el de Windows. null si el puerto de busqueda esta ocupado.
        /// </summary>
        public static Responder Announce(Settings s, int port, bool warn, IPAddress at = null, Action<Socket, IPAddress> arrived = null)
        {
            return Responder.Start(at ?? Any, Port, warn, q => Reply(s, port, q), arrived);
        }

        static Packet Reply(Settings s, int port, Reader q)
        {
            string what = Encoding.ASCII.GetString(q.Raw(6)); byte[] nonce = q.Raw(8);
            bool list = what == "PNTE?1" && s.Discoverable && q.Remaining == 0;
            bool number = what == "PNTE?2" && Encoding.ASCII.GetString(q.Raw(9)) == s.DeviceId && q.Remaining == 0;
            if (!list && !number) return null;
            return Say("PNTE!1", nonce).Raw(Convert.FromBase64String(s.DeviceTag), 0, 8).U16(port).Str(s.Discoverable ? Environment.MachineName : "").Str(s.Discoverable ? Host.HostServer.SystemName() : "").Str(s.DeviceId);
        }

        /// <summary>La respuesta a una pregunta que ha llegado por otro camino, o null. port es donde se atiende por el.</summary>
        internal static byte[] Reply(Settings s, int port, byte[] question)
        {
            Packet p;
            try { p = Reply(s, port, new Reader(question, 0, question.Length)); } catch (System.IO.InvalidDataException) { return null; }
            if (p == null) return null;
            using (p) { var b = new byte[p.Size]; Buffer.BlockCopy(p.Data, 0, b, 0, p.Size); return b; }
        }

        static Packet Say(string what, byte[] nonce) { return new Packet(256).Raw(Encoding.ASCII.GetBytes(what), 0, 6).Raw(nonce, 0, 8); }

        /// <summary>Contesta a preguntas que llegan desde la misma red. Lo que dice cada respuesta lo decide quien lo crea.</summary>
        public sealed class Responder : IDisposable
        {
            readonly Datagrams net; readonly PrivateDoor door; readonly Func<Reader, Packet> reply; double window; int count;

            /// <summary>reply devuelve la respuesta, o null si la pregunta no va con este equipo. Da null si el puerto esta ocupado.</summary>
            public static Responder Start(IPAddress at, int port, bool warn, Func<Reader, Packet> reply, Action<Socket, IPAddress> arrived = null)
            {
                try { return new Responder(new UdpPort(at, port), reply, arrived); }
                catch (SocketException e) { if (warn) Log.Warn("No se puede contestar a las búsquedas de la red: " + e.Message); return null; }
            }

            Responder(Datagrams net, Func<Reader, Packet> reply, Action<Socket, IPAddress> arrived)
            {
                this.net = net; this.reply = reply; if (arrived != null) door = new PrivateDoor(net, arrived);
                net.Received = Received;
            }

            void Received(Ep from, byte[] b, int size)
            {
                // Las conexiones, solo desde la red de Tailscale (100.64 a 100.127): para las demas esta el puerto TCP.
                if (door != null && (from.Four >> 22 == 401 || Host.HostServer.LoopbackOnly) && door.Receive(from, b, size)) return;
                if (size > 64 || !IsPrivate(from.Address)) return;
                if (Clock.Ms - window > 1000) { window = Clock.Ms; count = 0; }
                if (++count > 20) return;
                Packet p;
                try { p = reply(new Reader(b, 0, size)); } catch (System.IO.InvalidDataException) { return; }
                if (p != null) using (p) net.Send(from, p.Data, p.Size);
            }

            public void Dispose() { if (door != null) door.Dispose(); net.Dispose(); }
        }

        public static bool IsPrivate(IPAddress a)
        {
            if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
            if (IPAddress.IsLoopback(a)) return true;
            if (a.AddressFamily == AddressFamily.InterNetworkV6) return a.IsIPv6LinkLocal || (a.GetAddressBytes()[0] & 0xFE) == 0xFC;
            byte[] b = a.GetAddressBytes();
            return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] < 32) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] >= 64 && b[1] < 128);
        }

        /// <summary>Direccion que da un router de casa u oficina: puede cambiar. Las de Tailscale (100.64 a 100.127) son fijas.</summary>
        public static bool IsLan(IPAddress a) { return IsPrivate(a) && !Tailscale.InRange(a); }
        /// <summary>Lo mismo con una direccion escrita, con o sin puerto. Un nombre o un numero de equipo no lo son.</summary>
        public static bool IsLan(string address)
        {
            IPAddress a;
            try { return IPAddress.TryParse(Target.Parse(address, 1).Host, out a) && IsLan(a); } catch (FormatException) { return false; }
        }

        /// <summary>Direcciones de difusion de cada red a la que esta conectado este equipo.</summary>
        static List<IPAddress> Broadcasts()
        {
            var list = new List<IPAddress>();
            if (Host.HostServer.LoopbackOnly) { list.Add(IPAddress.Loopback); return list; }
            list.Add(IPAddress.Broadcast);
            try
            {
                foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (UnicastIPAddressInformation u in n.GetIPProperties().UnicastAddresses)
                    {
                        if (u.Address.AddressFamily != AddressFamily.InterNetwork || u.IPv4Mask == null) continue;
                        byte[] a = u.Address.GetAddressBytes(), m = u.IPv4Mask.GetAddressBytes();
                        for (int i = 0; i < 4; i++) a[i] = (byte)(a[i] | ~m[i]);
                        var b = new IPAddress(a);
                        if (!list.Contains(b)) list.Add(b);
                    }
                }
            }
            catch (NetworkInformationException) { }
            return list;
        }

        // ------------------------------------------------------------ preguntas

        /// <summary>
        /// Equipos de esta red y de la de Tailscale que quieren aparecer en la lista, sin contar este. Con Tailscale tarda mas:
        /// soFar recibe los que van contestando.
        /// </summary>
        public static List<FoundHost> Search(int waitMs, string ownTag, Action<List<FoundHost>> soFar = null)
        {
            var found = new List<FoundHost>();
            Ask("PNTE?1", "", waitMs, "PNTE!1", true, delegate(Reader r, IPAddress from, byte[] nonce)
            {
                FoundHost h = Read(r, from);
                if (h.Tag == ownTag) return false;
                int old = found.FindIndex(x => x.Tag == h.Tag);
                // Si contesta por las dos redes, se prefiere la de aqui.
                if (old < 0) found.Add(h); else if (Tailscale.Owns(found[old].Address) && !Tailscale.Owns(from)) found[old] = h; else return false;
                if (soFar != null) soFar(new List<FoundHost>(found));
                return false;
            }, Port);
            return found;
        }

        /// <summary>Direccion actual del equipo con esa etiqueta, en esta red o en la de Tailscale, o null.</summary>
        public static string Locate(string tag) { return First("PNTE?1", "", 1500, h => h.Tag == tag); }

        /// <summary>Direccion del equipo con ese numero, en esta red o en la de Tailscale, o null.</summary>
        public static string Find(string id) { return First("PNTE?2", id, 2500, h => h.Id == id); }

        static string First(string what, string about, int waitMs, Func<FoundHost, bool> wanted)
        {
            string at = null;
            Ask(what, about, waitMs, "PNTE!1", true, delegate(Reader r, IPAddress from, byte[] nonce)
            {
                FoundHost h = Read(r, from);
                if (wanted(h)) at = h.Where;
                return at != null;
            }, Port);
            return at;
        }

        static FoundHost Read(Reader r, IPAddress from)
        {
            var h = new FoundHost();
            h.Tag = Convert.ToBase64String(r.Raw(8)); h.Port = r.U16(); h.Name = r.Str(256); h.System = r.Str(256); h.Address = from;
            if (r.Remaining > 0) h.Id = r.Str(16);
            if (!Target.IsId(h.Id)) h.Id = "";
            return h;
        }

        /// <summary>
        /// El servidor que tiene esa clave, si esta en esta misma red; si no, null. Hace falta porque muchos routers no dejan
        /// llegar desde dentro de casa a la direccion que la casa tiene en Internet.
        /// </summary>
        public static IPEndPoint FindServer(string key, int port)
        {
            IPEndPoint at = null;
            Ask("PNTE?3", "", 1500, "PNTE!3", false, delegate(Reader r, IPAddress from, byte[] nonce)
            {
                int p = r.U16();
                if (Util.Equal(r.Raw(16), ServerProof(key, nonce, p))) at = new IPEndPoint(from, p);
                return at != null;
            }, port, RelayWire.DefaultPort);
            return at;
        }

        static byte[] ServerProof(string key, byte[] nonce, int port)
        {
            var b = new byte[16];
            Buffer.BlockCopy(Crypto.Hmac(Encoding.UTF8.GetBytes(key), Encoding.ASCII.GetBytes("puente-servidor"), nonce, new[] { (byte)port, (byte)(port >> 8) }), 0, b, 0, 16);
            return b;
        }

        /// <summary>El servidor contesta a quien lo busca en su red, y demuestra que tiene la clave sin darla.</summary>
        internal static Responder AnnounceServer(IPAddress at, int port, string key)
        {
            return Responder.Start(at, port, true, delegate(Reader q)
            {
                if (Encoding.ASCII.GetString(q.Raw(6)) != "PNTE?3") return null;
                byte[] nonce = q.Raw(8);
                return q.Remaining != 0 ? null : Say("PNTE!3", nonce).U16(port).Raw(ServerProof(key, nonce, port), 0, 16);
            });
        }

        // Quien ha contestado hace poco a traves del Tailscale de Puente.
        static readonly Dictionary<IPAddress, double> heard = new Dictionary<IPAddress, double>();
        internal static bool Heard(IPAddress a) { double t; lock (heard) return heard.TryGetValue(a, out t) && Clock.Ms - t < 60000; }

        // Envia la pregunta a toda la red, y otra vez cada 400 ms (en una wifi se pierden), y entrega las respuestas a got
        // hasta que diga que ya basta o pase waitMs. Con far, pregunta tambien a cada equipo de Tailscale. A esos se les da mas
        // tiempo, porque la primera vez tienen que abrirse camino por Internet, y se empieza por ellos un poco mas tarde: si el
        // equipo esta tambien en esta red, mejor que conteste por ella.
        static void Ask(string what, string about, int waitMs, string answer, bool far, Func<Reader, IPAddress, byte[], bool> got, params int[] ports)
        {
            byte[] nonce = Crypto.Random(8);
            Tailnet net = null;
            if (far) Util.Start("Tailscale", ThreadPriority.Normal, delegate { Volatile.Write(ref net, Tailscale.Read()); });
            TailscaleGate.Asker asker = null; var arrived = new Queue<KeyValuePair<IPAddress, byte[]>>();
            using (Packet q = Say(what, nonce).Raw(Encoding.ASCII.GetBytes(about), 0, about.Length))
            using (var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            try
            {
                s.EnableBroadcast = true;
                s.Bind(new IPEndPoint(Any, 0));
                double begin = Clock.Ms, limit = begin + waitMs, again = 0;
                List<IPAddress> targets = Broadcasts();
                var buffer = new byte[1024];
                while (true)
                {
                    double now = Clock.Ms;
                    if (far && now >= begin + 400 && (Volatile.Read(ref net) != null || now >= begin + 7000))
                    {
                        far = false;
                        if (net != null && net.Peers.Count > 0)
                        {
                            targets.AddRange(net.Peers); limit = Math.Max(limit, now + 4000); again = 0;
                            // Al Tailscale que lleva Puente dentro no se llega por la red de Windows.
                            TailscaleGate gate = Tailscale.Gateway(net.Peers[0]);
                            if (gate != null) try { asker = gate.Ask((from, data) => { lock (arrived) arrived.Enqueue(new KeyValuePair<IPAddress, byte[]>(from, data)); }); } catch (SocketException) { }
                        }
                    }
                    if (now >= limit && !far) return;
                    if (now >= again)
                    {
                        foreach (IPAddress t in targets)
                            for (int i = 0; i < ports.Length; i++)
                                if (Array.IndexOf(ports, ports[i]) != i) continue;
                                else if (asker != null && Tailscale.InRange(t)) asker.Send(new IPEndPoint(t, Usual), q.Data, q.Size);
                                else try { s.SendTo(q.Data, q.Size, SocketFlags.None, new IPEndPoint(t, ports[i])); } catch (SocketException) { }
                        again = now + 400 < limit - 300 ? now + 400 : double.MaxValue;
                    }
                    double pause = Math.Min(limit, again) - now;
                    if (far || asker != null) pause = pause > 0 ? Math.Min(pause, 50) : 50; // pendiente de lo que diga Tailscale
                    var other = new KeyValuePair<IPAddress, byte[]>();
                    lock (arrived) if (arrived.Count > 0) other = arrived.Dequeue();
                    if (other.Key == null && !s.Poll((int)Math.Max(1, pause * 1000), SelectMode.SelectRead)) continue;
                    try
                    {
                        EndPoint from = new IPEndPoint(other.Key ?? IPAddress.Any, 0);
                        Reader r = other.Key != null ? new Reader(other.Value, 0, other.Value.Length) : new Reader(buffer, 0, s.ReceiveFrom(buffer, ref from));
                        if (Encoding.ASCII.GetString(r.Raw(6)) != answer || !Util.Equal(r.Raw(8), nonce)) continue;
                        if (other.Key != null) lock (heard) heard[other.Key] = Clock.Ms;
                        if (got(r, ((IPEndPoint)from).Address, nonce)) return;
                    }
                    catch (SocketException) { }
                    catch (System.IO.InvalidDataException) { }
                }
            }
            finally { if (asker != null) asker.Dispose(); }
        }

        // ------------------------------------------------------------ encendido

        /// <summary>Envia el paquete magico que enciende un equipo apagado (si su BIOS y su red lo permiten).</summary>
        public static void Wake(IEnumerable<byte[]> macs)
        {
            using (var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                s.EnableBroadcast = true;
                foreach (byte[] mac in macs)
                {
                    var p = new byte[102];
                    for (int i = 0; i < 6; i++) p[i] = 0xFF;
                    for (int i = 0; i < 16; i++) Buffer.BlockCopy(mac, 0, p, 6 + i * 6, 6);
                    foreach (IPAddress t in Broadcasts())
                        for (int k = 0; k < 3; k++) try { s.SendTo(p, new IPEndPoint(t, 9)); } catch (SocketException) { }
                }
            }
        }
    }
}
