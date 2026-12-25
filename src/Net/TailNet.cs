// El trafico con los demas equipos de la red de Tailscale. Cada paquete va cifrado con WireGuard por el mejor camino que haya: el
// directo, si los dos consiguen verse a traves de sus routers, o los servidores de reserva mientras tanto. Para abrirse paso
// cada equipo cuenta a los demas por donde se le ve, y se llaman a la vez a todas esas direcciones (disco).
//
//   disco    "TS" y un bocadillo (6), clave de disco de quien envia (32), y cifrado para el otro: clase (1), version (1) y
//            1 llamada: numero (12), clave del equipo (32)
//            2 respuesta: el mismo numero (12), por donde le ha llegado: direccion (16) y puerto (2)
//            3 llamame, por favor: direcciones (16) y puertos (2) de quien lo pide; solo por la reserva
//
// Dentro van paquetes IP como los de cualquier red. Aqui solo hacen falta los UDP, y contestar a un ping.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace Puente.Net
{
    /// <summary>Una clave publica, para buscar por ella.</summary>
    struct TailKey : IEquatable<TailKey>
    {
        readonly ulong a, b, c, d;
        public TailKey(byte[] k, int at = 0) { a = BitConverter.ToUInt64(k, at); b = BitConverter.ToUInt64(k, at + 8); c = BitConverter.ToUInt64(k, at + 16); d = BitConverter.ToUInt64(k, at + 24); }
        public bool Equals(TailKey o) { return a == o.a && b == o.b && c == o.c && d == o.d; }
        public override bool Equals(object o) { return o is TailKey && Equals((TailKey)o); }
        public override int GetHashCode() { return a.GetHashCode(); }
    }

    /// <summary>Un puerto UDP dentro de la red privada.</summary>
    sealed class TailPort : Datagrams
    {
        readonly TailNet net; internal readonly int Number; internal readonly bool Listening;
        readonly Dictionary<Ep, bool> friends = new Dictionary<Ep, bool>(); Ep lately; // a quien se ha enviado algo desde el: puede contestar

        internal TailPort(TailNet net, int number, bool listening) { this.net = net; Number = number; Listening = listening; }

        public override bool Has(bool six) { return !six; }
        public override int Port(bool six) { return six ? 0 : Number; }
        public override void Send(Ep to, byte[] data, int size)
        {
            if (!to.Equals(lately)) { lock (friends) { if (friends.Count > 4096) friends.Clear(); friends[to] = true; } lately = to; }
            net.Send(Number, to, data, size);
        }
        internal bool Expects(Ep from) { if (from.Equals(lately)) return true; lock (friends) return friends.ContainsKey(from); }
        public override void Dispose() { net.Close(this); }
    }

    sealed class TailNet : IDisposable
    {
        const double PingMs = 5000, BeatMs = 3000, TrustMs = 6500, ActiveMs = 45000, FreshMs = 27000, LightMs = 25000, FullMs = 300000, BetterMs = 60000, GoodMs = 5, IdleMs = 60000;
        const int Mtu = 1280, IpHead = 20, UdpHead = 8;
        static readonly byte[] magic = { 0x54, 0x53, 0xF0, 0x9F, 0x92, 0xAC };

        /// <summary>Una direccion por la que quizas se llegue a otro equipo.</summary>
        sealed class Place
        {
            /// <summary>Lo dice el servidor; lo ha dicho el mismo al pedir que se le llame; y ultima vez que ha llamado desde ella.</summary>
            public bool Listed, Offered; public double Heard = double.MinValue, Asked = double.MinValue;
        }
        struct Sent { public Ep To; public double At; }

        sealed class Mate
        {
            public TailPeer Info; public Wire Wire; public Ep Inside; public uint Address;
            public byte[] Disco, Box;
            public readonly Dictionary<Ep, Place> Places = new Dictionary<Ep, Place>(); public readonly Dictionary<ulong, Sent> Pings = new Dictionary<ulong, Sent>();
            public Ep Best; public double BestMs, Trusted = double.MinValue, Explored = double.MinValue, Asked = double.MinValue, Active = double.MinValue, Beat;
            public TailRelay Route; public bool Call; // Route: por donde llega lo suyo; Call: hay que pedirle que llame, en cuanto se sepa por donde
            public bool Direct;
        }

        readonly Datagrams udp; readonly byte[] discoSecret, disco; readonly WireHost wires;
        readonly Action<List<KeyValuePair<Ep, int>>, Dictionary<string, object>> tell;
        readonly object gate = new object();
        readonly Dictionary<TailKey, Mate> byKey = new Dictionary<TailKey, Mate>(), byDisco = new Dictionary<TailKey, Mate>();
        readonly Dictionary<uint, Mate> byAddress = new Dictionary<uint, Mate>();
        readonly Dictionary<int, TailRelay> relays = new Dictionary<int, TailRelay>();
        readonly Dictionary<int, TailPort> ports = new Dictionary<int, TailPort>();
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        volatile TailMap map; volatile bool closed; uint own; int home, count;
        [ThreadStatic] static byte[] outgoing, inside;

        /// <summary>Solo para pruebas: como si los dos equipos no pudieran verse.</summary>
        public static bool TestNoDirect;
        /// <summary>Puerto que el router reenvia a este equipo, si se le ha pedido; vacio si no.</summary>
        public Func<Ep> Mapped;

        /// <summary>tell cuenta al servidor por donde se llega a este equipo y como es su red.</summary>
        public TailNet(byte[] node, byte[] discoSecret, Datagrams udp, Action<List<KeyValuePair<Ep, int>>, Dictionary<string, object>> tell)
        {
            this.udp = udp; this.discoSecret = discoSecret; disco = Curve25519.Public(discoSecret); this.tell = tell;
            wires = new WireHost(node, who => { lock (gate) { Mate m; return byKey.TryGetValue(new TailKey(who), out m) ? m.Wire : null; } });
            udp.Received = Arrived;
            Util.Start("Tailscale red", ThreadPriority.AboveNormal, Run);
        }

        static double Now { get { return Clock.Ms; } }

        // ------------------------------------------------------------ quien hay

        /// <summary>Hay novedades en la red.</summary>
        public void Use(TailMap t)
        {
            var gone = new List<Wire>(); var anew = new List<Wire>(); bool first;
            lock (gate)
            {
                first = map == null || map.Regions.Count == 0; map = t; own = t.Own == null ? 0 : TailRule.Number(t.Own);
                var stay = new HashSet<TailKey>();
                foreach (TailPeer p in t.Peers)
                {
                    var key = new TailKey(p.Key); Mate m; stay.Add(key);
                    if (!byKey.TryGetValue(key, out m))
                    {
                        m = new Mate(); Mate mine = m; byKey[key] = m;
                        m.Wire = new Wire(wires, p.Key, (b, n) => Carry(mine, b, n)); m.Wire.Owner = m;
                    }
                    m.Info = p; m.Inside = new Ep(p.Own, 1); m.Address = TailRule.Number(p.Own);
                    if (p.Disco == null ? m.Disco != null : m.Disco == null || !Util.Equal(m.Disco, p.Disco)) { if (m.Disco != null) anew.Add(m.Wire); m.Disco = p.Disco; m.Box = p.Disco == null ? null : ChaCha.BoxKey(discoSecret, p.Disco); Forget(m); }
                    foreach (Place x in m.Places.Values) x.Listed = false;
                    foreach (Ep e in p.At) At(m, e).Listed = true;
                }
                foreach (KeyValuePair<TailKey, Mate> k in new List<KeyValuePair<TailKey, Mate>>(byKey)) if (!stay.Contains(k.Key)) { byKey.Remove(k.Key); gone.Add(k.Value.Wire); }
                byDisco.Clear(); byAddress.Clear();
                foreach (Mate m in byKey.Values) { if (m.Disco != null) byDisco[new TailKey(m.Disco)] = m; byAddress[m.Address] = m; }
            }
            foreach (Wire w in gone) w.Close(); foreach (Wire w in anew) w.Renew(); // esa clave cambia cada vez que se abre el programa
            if (first && t.Regions.Count > 0) { measureAt = 0; full = true; wake.Set(); }
        }

        static Place At(Mate m, Ep e) { Place p; if (!m.Places.TryGetValue(e, out p)) m.Places[e] = p = new Place(); return p; }
        // Lo que se sabia del camino ya no vale. Con gate.
        static void Forget(Mate m) { m.Best = new Ep(); m.Trusted = double.MinValue; m.Pings.Clear(); m.Direct = false; foreach (Place p in m.Places.Values) p.Asked = double.MinValue; }

        // ------------------------------------------------------------ enviar

        static void Big16(byte[] b, int at, int v) { b[at] = (byte)(v >> 8); b[at + 1] = (byte)v; }
        static int Big16(byte[] b, int at) { return b[at] << 8 | b[at + 1]; }
        static void Big32(byte[] b, int at, uint v) { b[at] = (byte)(v >> 24); b[at + 1] = (byte)(v >> 16); b[at + 2] = (byte)(v >> 8); b[at + 3] = (byte)v; }
        static uint Big32(byte[] b, int at) { return (uint)b[at] << 24 | (uint)b[at + 1] << 16 | (uint)b[at + 2] << 8 | b[at + 3]; }

        // La suma de comprobacion de IP: por parejas de bytes, llevando el acarreo.
        static uint Sum(byte[] b, int at, int n, uint sum) { int end = at + n - 1; for (; at < end; at += 2) sum += (uint)(b[at] << 8 | b[at + 1]); if (at == end) sum += (uint)b[at] << 8; return sum; }
        static int Checksum(uint sum) { while (sum >> 16 != 0) sum = (sum & 0xFFFF) + (sum >> 16); return ~(int)sum & 0xFFFF; }

        internal void Send(int from, Ep to, byte[] data, int size)
        {
            Mate m; if (to.Six || size > Mtu - IpHead - UdpHead) return;
            lock (gate) if (!byAddress.TryGetValue(to.Four, out m)) return;
            byte[] b = outgoing ?? (outgoing = new byte[Wire.Head + Mtu + 32]); int at = Wire.Head, n = IpHead + UdpHead + size, u = at + IpHead;
            b[at] = 0x45; b[at + 1] = 0; Big16(b, at + 2, n); Big16(b, at + 4, Interlocked.Increment(ref count) & 0xFFFF); Big16(b, at + 6, 0); b[at + 8] = 64; b[at + 9] = 17; Big16(b, at + 10, 0);
            Big32(b, at + 12, own); Big32(b, at + 16, m.Address); Big16(b, at + 10, Checksum(Sum(b, at, IpHead, 0)));
            Big16(b, u, from); Big16(b, u + 2, to.Port); Big16(b, u + 4, UdpHead + size); Big16(b, u + 6, 0); Buffer.BlockCopy(data, 0, b, u + UdpHead, size);
            int sum = Checksum(Sum(b, at + 12, 8 + UdpHead + size, (uint)(17 + UdpHead + size))); Big16(b, u + 6, sum == 0 ? 0xFFFF : sum);
            m.Wire.Send(b, n);
        }

        // Lleva un paquete ya cifrado por el mejor camino. Mientras no haya uno directo de fiar, tambien por la reserva.
        void Carry(Mate m, byte[] b, int n)
        {
            double now = Now; Ep best; TailRelay relay = null; bool sure;
            lock (gate)
            {
                if (closed) return;
                best = m.Best; sure = !best.Empty && now <= m.Trusted;
                if (now - m.Active > ActiveMs) { m.Beat = now + BeatMs; busy = true; wake.Set(); }
                m.Active = now;
                if (!sure) { relay = Relay(m); if (now - m.Explored > 200) Explore(m, now, true); }
            }
            if (!best.Empty) udp.Send(best, b, n);
            if (relay != null) relay.Send(m.Info.Key, b, n);
        }

        // El servidor de reserva por el que se llega a un equipo. Con gate.
        TailRelay Relay(Mate m)
        {
            TailRelay r; int region = m.Info.Home;
            if (region != 0 && relays.TryGetValue(region, out r) && r.Ready) return r;
            if (m.Route != null && m.Route.Ready) return m.Route; // si le ha oido por otro, alli esta tambien
            return region == 0 ? null : Open(region);
        }
        TailRelay Open(int region)
        {
            TailRelay r; TailRegion g; if (relays.TryGetValue(region, out r)) return r;
            if (map == null || !map.Regions.TryGetValue(region, out g)) return null;
            return relays[region] = new TailRelay(g, wires.Secret, Relayed);
        }

        // ------------------------------------------------------------ recibir

        void Arrived(Ep from, byte[] b, int n)
        {
            if (n >= 20 && b[0] == 1 && b[1] == 1 && Big32(b, 4) == 0x2112A442) { Stun(b, n); return; }
            if (IsDisco(b, n)) Disco(from, null, null, b, n); else Take(b, n);
        }
        void Relayed(TailRelay r, byte[] who, byte[] b, int n)
        {
            lock (gate) { Mate m; if (closed || !byKey.TryGetValue(new TailKey(who), out m)) return; m.Route = r; }
            r.Used = Now;
            if (IsDisco(b, n)) Disco(new Ep(), r, who, b, n); else Take(b, n);
        }

        void Take(byte[] b, int n)
        {
            int size; Wire w = wires.Receive(b, n, out size); if (w == null) return;
            var m = (Mate)w.Owner; int at = Wire.Head; if (size < IpHead + UdpHead || b[at] >> 4 != 4) return;
            // Cada equipo solo puede hablar en su propio nombre y con este.
            int head = (b[at] & 15) * 4, whole = Big16(b, at + 2); if (head < IpHead || whole > size || whole < head + UdpHead || (b[at + 6] & 0x3F | b[at + 7]) != 0) return;
            if (Big32(b, at + 12) != m.Address || Big32(b, at + 16) != own) return;
            int u = at + head, n2 = whole - head;
            if (b[at + 9] == 1) { if (b[u] == 8 && Welcome(m, 21900)) Echo(m, b, whole, u, n2); return; }
            int length = Big16(b, u + 4); if (b[at + 9] != 17 || length < UdpHead || length > n2) return;
            TailPort p; lock (ports) if (!ports.TryGetValue(Big16(b, u + 2), out p)) return;
            Ep from = m.Inside.With(Big16(b, u)); if (from.Port == 0 || !(p.Expects(from) || (p.Listening && Welcome(m, p.Number)))) return;
            Action<Ep, byte[], int> h = p.Received; if (h == null) return;
            byte[] data = inside ?? (inside = new byte[Datagrams.MaxSize]); length -= UdpHead;
            Buffer.BlockCopy(b, u + UdpHead, data, 0, length); if (length > 0) h(from, data, length);
        }

        /// <summary>Las reglas de la cuenta le dejan entrar en este equipo.</summary>
        bool Welcome(Mate m, int port) { TailMap t = map; return !m.Info.Jailed && t.Rules.Exists(r => r.Allows(m.Address, port)); }

        void Echo(Mate m, byte[] b, int whole, int u, int n)
        {
            var c = new byte[Wire.Head + whole + 32]; Buffer.BlockCopy(b, Wire.Head, c, Wire.Head, whole); int at = Wire.Head;
            Big32(c, at + 12, own); Big32(c, at + 16, m.Address); c[u] = 0; Big16(c, u + 2, 0); Big16(c, u + 2, Checksum(Sum(c, u, n, 0)));
            m.Wire.Send(c, whole);
        }

        // ------------------------------------------------------------ puertos

        /// <summary>Con numero, admite a quien permitan las reglas; con 0, uno cualquiera al que solo pueden contestar.</summary>
        public TailPort Listen(int number)
        {
            lock (ports)
            {
                bool any = number == 0; while (number == 0 || (any && ports.ContainsKey(number))) number = 49152 + (BitConverter.ToUInt16(Crypto.Random(2), 0) & 16383);
                return ports[number] = new TailPort(this, number, !any);
            }
        }
        internal void Close(TailPort p) { lock (ports) { TailPort now; if (ports.TryGetValue(p.Number, out now) && now == p) ports.Remove(p.Number); } }

        // ------------------------------------------------------------ abrirse paso

        static bool IsDisco(byte[] b, int n) { if (n < 6 + 32 + 24 + 16 + 2) return false; for (int i = 0; i < 6; i++) if (b[i] != magic[i]) return false; return true; }

        // A un sitio, o por la reserva si to esta vacio. Con gate.
        void Say(Mate m, Ep to, byte[] what)
        {
            if (m.Box == null) return;
            byte[] box = ChaCha.Box(m.Box, what, what.Length), b = new byte[38 + box.Length];
            Buffer.BlockCopy(magic, 0, b, 0, 6); Buffer.BlockCopy(disco, 0, b, 6, 32); Buffer.BlockCopy(box, 0, b, 38, box.Length);
            if (!to.Empty) udp.Send(to, b, b.Length); else { TailRelay r = Relay(m); if (r != null) r.Send(m.Info.Key, b, b.Length); }
        }

        static void Write(Ep e, byte[] b, int at) { byte[] a = e.Address.GetAddressBytes(); if (a.Length == 4) { b[at + 10] = b[at + 11] = 0xFF; Buffer.BlockCopy(a, 0, b, at + 12, 4); } else Buffer.BlockCopy(a, 0, b, at, 16); Big16(b, at + 16, e.Port); }

        void Ping(Mate m, Ep to, double now)
        {
            if (m.Box == null) return;
            var b = new byte[46]; b[0] = 1; byte[] id = Crypto.Random(12); Buffer.BlockCopy(id, 0, b, 2, 12); Buffer.BlockCopy(wires.Public, 0, b, 14, 32);
            m.Pings[BitConverter.ToUInt64(id, 0)] = new Sent { To = to, At = now }; At(m, to).Asked = now;
            Say(m, to, b);
        }

        // Llama a todas las direcciones conocidas y, si hace falta, le pide que haga lo mismo. Con gate.
        void Explore(Mate m, double now, bool call)
        {
            if (m.Box == null) return;
            bool any = false; m.Explored = now;
            foreach (KeyValuePair<Ep, Place> k in new List<KeyValuePair<Ep, Place>>(m.Places))
            {
                Place p = k.Value;
                if (!p.Listed && !p.Offered && now - p.Heard > ActiveMs) { m.Places.Remove(k.Key); continue; }
                if (now - p.Asked < PingMs) continue;
                any = true; Ping(m, k.Key, now);
            }
            // Si no se conoce ninguna suya, que al menos llame el.
            if (m.Places.Count == 0 && now - m.Asked < PingMs) return;
            if (!call || !(any || m.Places.Count == 0)) return;
            m.Asked = now;
            if (now - placesAt < FreshMs) Invite(m); else { m.Call = true; measureAt = 0; wake.Set(); } // antes hay que saber por donde se ve a este equipo
        }

        void Invite(Mate m)
        {
            m.Call = false; var b = new byte[2 + 18 * places.Count]; b[0] = 3;
            for (int i = 0; i < places.Count; i++) Write(places[i].Key, b, 2 + 18 * i);
            Say(m, new Ep(), b);
        }

        void Disco(Ep from, TailRelay relay, byte[] who, byte[] b, int n)
        {
            double now = Now; Mate m;
            lock (gate)
            {
                if (closed || !byDisco.TryGetValue(new TailKey(b, 6), out m) || m.Box == null || (relay == null && TestNoDirect)) return;
                if (relay != null && !Util.Equal(who, m.Info.Key)) return;
                byte[] c = ChaCha.Unbox(m.Box, b, 38, n - 38); if (c == null || c.Length < 2) return;
                if (c[0] == 1 && c.Length >= 14)
                {
                    var r = new byte[32]; r[0] = 2; Buffer.BlockCopy(c, 2, r, 2, 12);
                    Write(relay == null ? from : new Ep(IPAddress.Parse("127.3.3.40"), relay.Region), r, 14); Say(m, from, r);
                    if (relay != null) return;
                    // Su paquete ha pasado: lo normal es que los de aqui tambien pasen ahora.
                    Place p = At(m, from); p.Heard = now; if (now > m.Trusted && now - p.Asked > 300) Ping(m, from, now);
                }
                else if (c[0] == 2 && c.Length >= 14)
                {
                    Sent s; ulong id = BitConverter.ToUInt64(c, 2); if (!m.Pings.TryGetValue(id, out s) || relay != null) return;
                    m.Pings.Remove(id); double ms = now - s.At;
                    if (now > m.Trusted || Better(s.To, ms, m.Best, m.BestMs))
                    {
                        if (!m.Best.Equals(s.To) || !m.Direct) Log.Info(string.Format("Tailscale llega a {0} directamente, por {1} ({2:0} ms)", m.Info.Name, s.To, ms));
                        m.Best = s.To; m.BestMs = ms; m.Direct = true;
                    }
                    if (m.Best.Equals(s.To)) { m.BestMs = ms; m.Trusted = now + TrustMs; }
                }
                else if (c[0] == 3 && relay != null && (c.Length - 2) % 18 == 0)
                {
                    foreach (Place p in m.Places.Values) p.Offered = false;
                    for (int at = 2; at < c.Length && at < 2 + 18 * 100; at += 18)
                    {
                        Ep e = Ep.Compact(c, at, true); if (e.Port == 0 || (e.Six && c[at] == 0xFE && (c[at + 1] & 0xC0) == 0x80)) continue;
                        At(m, e).Offered = true;
                    }
                    foreach (Place p in m.Places.Values) p.Asked = double.MinValue;
                    Explore(m, now, false);
                }
            }
        }

        // Pesa sobre todo lo que tarda, y algo que sea de la misma red o IPv6, que suele llegar sin router de por medio.
        static bool Better(Ep a, double aMs, Ep b, double bMs)
        {
            if (a.Equals(b)) return false; if (b.Empty) return true;
            int x = Points(a), y = Points(b), faster = 0, slower = 0;
            if (aMs > bMs && aMs > 0) slower = (int)(100 - bMs * 100 / aMs); else if (bMs > 0) faster = (int)(100 - aMs * 100 / bMs);
            x += faster; y += slower;
            return !(x <= 1 && y == 0) && x > y;
        }
        static int Points(Ep e)
        {
            byte[] b = e.Address.GetAddressBytes(); int six = b.Length == 16 ? 10 : 0;
            if (IPAddress.IsLoopback(e.Address)) return 50 + six;
            if (six > 0 ? b[0] == 0xFE && (b[1] & 0xC0) == 0x80 : b[0] == 169 && b[1] == 254) return 30 + six;
            return (six > 0 ? (b[0] & 0xFE) == 0xFC : b[0] == 10 || (b[0] == 172 && b[1] >> 4 == 1) || (b[0] == 192 && b[1] == 168)) ? 20 + six : six;
        }

        // ------------------------------------------------------------ el paso del tiempo

        volatile bool busy, moved, full, doubt; bool measuring; double measureAt = double.MaxValue, movedAt, fullAt = double.MinValue;

        /// <summary>Puede que este equipo haya cambiado de red.</summary>
        public void Moved() { movedAt = Now; moved = true; wake.Set(); }
        /// <summary>Ha cambiado de verdad: las conexiones que hubiera quizas ya no valgan.</summary>
        public Action Relocated;
        /// <summary>Hay que volver a mirar por donde se llega a este equipo.</summary>
        public void Remeasure() { lock (gate) measureAt = 0; wake.Set(); }

        // Windows avisa por cualquier cosa, tambien si aparece una red virtual: solo importa si las direcciones son otras.
        string where = Whole();
        static string Whole() { List<string> l = Local().ConvertAll(a => a.ToString()); l.Sort(StringComparer.Ordinal); return string.Join(" ", l); }
        bool Elsewhere(bool slept)
        {
            if (!slept && (!moved || Now - movedAt < 1500)) return false;
            moved = false; string now = Whole(); bool same = now == where; where = now;
            if (same && !slept) { doubt = true; return false; }
            Log.Info(slept ? "Este equipo ha estado suspendido" : "La red de este equipo ha cambiado"); return true;
        }

        void Run()
        {
            int last = Environment.TickCount;
            while (!closed)
            {
                wake.WaitOne(busy || moved ? 200 : 1000);
                int tick = Environment.TickCount; bool slept = unchecked((uint)(tick - last)) > 10000; last = tick;
                var all = new List<Mate>(); var old = new List<TailRelay>(); bool some = false, measure = false, elsewhere = Elsewhere(slept); double now = Now;
                if (elsewhere) { Action h = Relocated; if (h != null) h(); }
                lock (gate)
                {
                    if (closed) return;
                    if (elsewhere) { full = true; foreach (Mate m in byKey.Values) Forget(m); }
                    if (elsewhere || doubt) { doubt = false; measureAt = 0; foreach (TailRelay r in relays.Values) r.Check(); }
                    foreach (Mate m in byKey.Values)
                    {
                        all.Add(m); if (now - m.Active > ActiveMs) { m.Direct = false; continue; }
                        some = true;
                        foreach (KeyValuePair<ulong, Sent> p in new List<KeyValuePair<ulong, Sent>>(m.Pings)) if (now - p.Value.At > PingMs) m.Pings.Remove(p.Key);
                        if (m.Direct && now > m.Trusted + PingMs) { m.Direct = false; Log.Info("Tailscale llega a " + m.Info.Name + " por la reserva"); }
                        if (now < m.Beat) continue;
                        m.Beat = now + BeatMs;
                        if (!m.Best.Empty) Ping(m, m.Best, now);
                        if (m.Best.Empty || now > m.Trusted || (m.BestMs > GoodMs && now - m.Explored > BetterMs)) Explore(m, now, true);
                    }
                    foreach (TailRelay r in relays.Values) if (!r.Home && now - r.Used > IdleMs) old.Add(r);
                    foreach (TailRelay r in old) relays.Remove(r.Region);
                    if (home != 0) { TailRelay r = Open(home); if (r != null) { r.Home = true; if (r.Fails >= 4 && now - fullAt > 20000) { full = true; measureAt = 0; } } }
                    if (some && now - placesAt > LightMs) measureAt = Math.Min(measureAt, now);
                    if (some && now - fullAt > FullMs) { full = true; measureAt = Math.Min(measureAt, now); }
                    if (!measuring && now >= measureAt && map != null && map.Regions.Count > 0) { measuring = measure = true; measureAt = double.MaxValue; }
                    busy = some;
                }
                foreach (TailRelay r in old) r.Dispose();
                foreach (Mate m in all) m.Wire.Tick(now);
                if (measure) { bool whole = full || home == 0; full = false; Util.Start("Tailscale mide", ThreadPriority.Normal, delegate { try { Measure(whole); } finally { lock (gate) measuring = false; } }); }
            }
        }

        // ------------------------------------------------------------ como es la red de este equipo (STUN)

        sealed class Probe { public int Region; public bool Six; public double At, Ms = -1; public Ep Seen; }
        readonly Dictionary<ulong, Probe> probes = new Dictionary<ulong, Probe>();
        List<KeyValuePair<Ep, int>> places = new List<KeyValuePair<Ep, int>>(); double placesAt = double.MinValue; string told = "";
        readonly Dictionary<int, double> near = new Dictionary<int, double>();
        static uint[] crc;

        // Pregunta desde que direccion se ve a este equipo. El servidor solo contesta a este formato exacto.
        byte[] Question(out ulong id)
        {
            var b = new byte[40]; b[1] = 1; Big16(b, 2, 20); Big32(b, 4, 0x2112A442); byte[] t = Crypto.Random(12); Buffer.BlockCopy(t, 0, b, 8, 12); id = BitConverter.ToUInt64(t, 0);
            Big16(b, 20, 0x8022); Big16(b, 22, 8); Encoding.ASCII.GetBytes("tailnode", 0, 8, b, 24); Big16(b, 32, 0x8028); Big16(b, 34, 4);
            if (crc == null) { var c = new uint[256]; for (uint i = 0; i < 256; i++) { uint v = i; for (int k = 0; k < 8; k++) v = (v & 1) != 0 ? v >> 1 ^ 0xEDB88320 : v >> 1; c[i] = v; } crc = c; }
            uint sum = 0xFFFFFFFF; for (int i = 0; i < 32; i++) sum = crc[(sum ^ b[i]) & 255] ^ sum >> 8;
            Big32(b, 36, ~sum ^ 0x5354554E); return b;
        }

        void Stun(byte[] b, int n)
        {
            double now = Now; Probe p;
            for (int at = 20, end = Math.Min(n, 20 + Big16(b, 2)); at + 4 <= end; )
            {
                int kind = Big16(b, at), size = Big16(b, at + 2), v = at + 4; if (v + size > end) return;
                if ((kind == 0x20 || kind == 0x8020 || kind == 1) && size >= 8)
                {
                    bool six = b[v + 1] == 2; if (six && size < 20) return;
                    byte[] a = ControlChannel.Part(b, v + 4, six ? 16 : 4); int port = Big16(b, v + 2);
                    if (kind != 1) { port ^= 0x2112; for (int i = 0; i < a.Length; i++) a[i] ^= b[4 + i]; }
                    lock (probes) { if (probes.TryGetValue(BitConverter.ToUInt64(b, 8), out p) && p.Ms < 0) { p.Ms = now - p.At; p.Seen = new Ep(new IPAddress(a), port); Monitor.PulseAll(probes); } }
                    return;
                }
                at = v + (size + 3 & ~3);
            }
        }

        static List<IPAddress> Local()
        {
            var l = new List<IPAddress>();
            try
            {
                foreach (NetworkInterface i in NetworkInterface.GetAllNetworkInterfaces())
                    if (i.OperationalStatus == OperationalStatus.Up && i.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                        foreach (UnicastIPAddressInformation u in i.GetIPProperties().UnicastAddresses)
                        {
                            IPAddress a = u.Address; if (a.IsIPv6LinkLocal || a.IsIPv6Multicast || Tailscale.InRange(a)) continue;
                            byte[] b = a.GetAddressBytes(); if (b.Length == 4 && b[0] == 169 && b[1] == 254) continue;
                            l.Add(b.Length == 16 ? new IPAddress(b) : a); // sin el numero de tarjeta
                        }
            }
            catch (NetworkInformationException) { }
            return l;
        }

        static IPAddress Find(string text, string host, bool six)
        {
            IPAddress a; if (text == "none") return null;
            if (text != "") return IPAddress.TryParse(text, out a) ? a : null;
            try { return Array.Find(Dns.GetHostAddresses(host), x => x.AddressFamily == AddressFamily.InterNetworkV6 == six); } catch (SocketException) { return null; }
        }

        void Measure(bool whole)
        {
            TailMap t = map; bool six = udp.Has(true); var mine = new List<Probe>(); var close = new List<int>();
            lock (gate) { if (!whole) { close.AddRange(near.Keys); close.Sort((a, b) => near[a].CompareTo(near[b])); if (close.Count > 3) close.RemoveRange(3, close.Count - 3); if (!close.Contains(home)) close.Add(home); } }
            var targets = new List<KeyValuePair<int, Ep>[]>();
            foreach (TailRegion r in t.Regions.Values)
            {
                if ((r.Avoid && r.Id != home) || (!whole && !close.Contains(r.Id))) continue;
                List<TailServer> some = r.Servers.FindAll(s => s.Stun > 0);
                foreach (bool v6 in six ? new[] { false, true } : new[] { false })
                {
                    // Tres intentos, cada uno a un servidor de la region.
                    var tries = new List<KeyValuePair<int, Ep>>();
                    for (int i = 0; i < Math.Min(3, some.Count); i++)
                    {
                        TailServer s = some[i]; IPAddress a = !v6 && s.TestAddress != "" ? IPAddress.Parse(s.TestAddress) : Find(v6 ? s.Six : s.Four, s.Host, v6);
                        if (a != null) tries.Add(new KeyValuePair<int, Ep>(r.Id, new Ep(a, s.Stun)));
                    }
                    if (tries.Count > 0) targets.Add(tries.ToArray());
                }
            }
            double began = Now; int most = whole ? 3 : 2;
            for (int round = 0; round < most && !closed; round++)
            {
                foreach (KeyValuePair<int, Ep>[] tries in targets)
                {
                    KeyValuePair<int, Ep> to = tries[round % tries.Length]; bool v6 = to.Value.Six;
                    lock (probes) if (mine.Exists(p => p.Region == to.Key && p.Six == v6 && p.Ms >= 0)) continue;
                    ulong id; byte[] q = Question(out id); var probe = new Probe { Region = to.Key, Six = v6, At = Now };
                    lock (probes) probes[id] = probe; mine.Add(probe); udp.Send(to.Value, q, q.Length);
                }
                double until = began + (round + 1) * (whole ? 500 : 350);
                lock (probes) while (Now < until && !targets.TrueForAll(x => mine.Exists(p => p.Region == x[0].Key && p.Six == x[0].Value.Six && p.Ms >= 0))) Monitor.Wait(probes, Math.Max(1, (int)(until - Now)));
                lock (probes) if (targets.TrueForAll(x => mine.Exists(p => p.Region == x[0].Key && p.Six == x[0].Value.Six && p.Ms >= 0))) break;
            }
            List<Probe> good; lock (probes) { good = mine.FindAll(p => p.Ms >= 0); foreach (ulong id in new List<ulong>(probes.Keys)) if (Now - probes[id].At > 10000) probes.Remove(id); }

            var seen = new Dictionary<int, double>(); var four = new List<Ep>(); var at = new List<KeyValuePair<Ep, int>>(); Action<Ep, int> add = (e, kind) => { if (e.Port != 0 && !at.Exists(x => x.Key.Equals(e))) at.Add(new KeyValuePair<Ep, int>(e, kind)); };
            foreach (Probe p in good) { double was; if (!seen.TryGetValue(p.Region, out was) || p.Ms < was) seen[p.Region] = p.Ms; if (!p.Six && !four.Contains(p.Seen)) four.Add(p.Seen); }
            if (good.Count == 0 && whole) seen = Knock(t); // hay redes que no dejan salir UDP: queda la reserva, que parece una web
            Func<Ep> mapped = Mapped; if (mapped != null) add(mapped(), 3);
            foreach (Probe p in good) add(p.Seen, 2);
            bool hard = four.Count > 1; if (hard) add(four[0].With(udp.Port(false)), 4); // por si el router reenvia ese puerto
            if (Host.HostServer.LoopbackOnly) add(new Ep(IPAddress.Loopback, udp.Port(false)), 1);
            else foreach (IPAddress a in Local()) add(new Ep(a, udp.Port(a.AddressFamily == AddressFamily.InterNetworkV6)), 1);
            Report(t, whole, good, seen, at, hard, six);
        }

        // Lo que se tarda en conectar con cada region.
        Dictionary<int, double> Knock(TailMap t)
        {
            var d = new Dictionary<int, double>(); int left = 0;
            foreach (TailRegion r in t.Regions.Values)
            {
                TailServer s = r.Servers.Find(x => !x.OnlyStun); TailRegion g = r; if (r.Avoid || s == null) continue;
                left++; Util.Start("Tailscale mide", ThreadPriority.Normal, delegate
                {
                    try { IPAddress a = Find(s.Four, s.Host, false); double t0 = Now; if (a != null) using (Dialer.Connect(new[] { new IPEndPoint(a, s.Port) }, 3000, () => closed)) lock (d) d[g.Id] = Now - t0; }
                    catch (SocketException) { }
                    finally { lock (d) { left--; Monitor.PulseAll(d); } }
                });
            }
            double limit = Now + 3500;
            lock (d) { while (left > 0 && Now < limit) { if (d.Count > 0) limit = Math.Min(limit, Now + 300); Monitor.Wait(d, 100); } return new Dictionary<int, double>(d); }
        }

        void Report(TailMap t, bool whole, List<Probe> good, Dictionary<int, double> seen, List<KeyValuePair<Ep, int>> at, bool hard, bool six)
        {
            Dictionary<string, object> about = null; string text; double now = Now;
            lock (gate)
            {
                if (closed) return;
                foreach (KeyValuePair<int, double> k in seen) near[k.Key] = k.Value;
                if (whole)
                {
                    fullAt = now; foreach (int r in new List<int>(near.Keys)) if (!seen.ContainsKey(r)) near.Remove(r);
                    int best = 0; foreach (KeyValuePair<int, double> k in near) { TailRelay r; if (relays.TryGetValue(k.Key, out r) && r.Fails >= 4) continue; if (best == 0 || k.Value < near[best]) best = k.Key; }
                    // No se cambia por unos milisegundos: los demas tendrian que enterarse.
                    TailRelay old; bool lost = home != 0 && relays.TryGetValue(home, out old) && old.Fails >= 4;
                    if (best != 0 && best != home && (home == 0 || lost || !near.ContainsKey(home) || (near[home] - near[best] > 10 && near[best] < near[home] * 2 / 3)))
                    {
                        TailRelay r; if (relays.TryGetValue(home, out r)) r.Home = false;
                        home = best; r = Open(best); if (r != null) r.Home = true;
                    }
                }
                places = at; placesAt = now;
                if (home == 0) measureAt = now + 10000; // no hay red: se vuelve a mirar
                foreach (Mate m in byKey.Values) if (m.Call) Invite(m);
                var delays = new Dictionary<string, object>(); foreach (Probe p in good) delays[p.Region.ToString(CultureInfo.InvariantCulture) + (p.Six ? "-v6" : "-v4")] = p.Ms / 1000;
                about = new Dictionary<string, object> { { "PreferredDERP", home }, { "WorkingUDP", good.Count > 0 }, { "WorkingIPv6", good.Exists(p => p.Six) }, { "OSHasIPv6", six }, { "MappingVariesByDestIP", hard }, { "DERPLatency", delays } };
                var list = at.ConvertAll(p => p.Key.ToString()); list.Sort(StringComparer.Ordinal);
                text = string.Join(" ", list) + " región " + home + (good.Count > 0 ? "" : ", sin UDP") + (hard ? ", el router cambia de puerto con cada destino" : "");
                if (text == told) return;
                told = text;
            }
            Log.Info("Tailscale ve a este equipo en " + text);
            tell(at, about);
        }

        /// <summary>Para las pruebas y el registro: por donde se llega a ese equipo, o "" si es por la reserva.</summary>
        public string Path(IPAddress a) { lock (gate) { Mate m; return byAddress.TryGetValue(TailRule.Number(a), out m) && !m.Best.Empty && Now <= m.Trusted ? m.Best.ToString() : ""; } }
        /// <summary>Conectado con la reserva: los demas ya pueden llegar.</summary>
        public bool Reachable { get { lock (gate) { TailRelay r; return home != 0 && relays.TryGetValue(home, out r) && r.Ready; } } }

        public void Dispose()
        {
            List<Mate> all; List<TailRelay> r;
            lock (gate) { if (closed) return; closed = true; all = new List<Mate>(byKey.Values); r = new List<TailRelay>(relays.Values); relays.Clear(); }
            foreach (Mate m in all) m.Wire.Close();
            foreach (TailRelay x in r) x.Dispose();
            udp.Dispose(); wake.Set();
        }
    }
}
