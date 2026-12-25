// Cliente de la red publica de BitTorrent (la DHT, normas BEP 5, 32 y 43): millones de equipos que guardan entre todos una
// lista de "quien tiene tal cosa". Puente la usa solo como punto de encuentro, sin descargar ni compartir nada: apunta ahi su
// direccion bajo una clave que sale de su numero, y otro equipo que conozca el numero la encuentra. No hay ningun servidor
// central, y por esa red no pasa nada de la conexion.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace Puente.Net
{
    /// <summary>Formato de los mensajes: numeros (long), textos (byte[]), listas y diccionarios.</summary>
    public static class Bencode
    {
        sealed class Text { public byte[] B; public int At, End; }

        /// <summary>Devuelve null si no es un diccionario bien escrito.</summary>
        public static Dictionary<string, object> Read(byte[] data, int size)
        {
            var t = new Text(); t.B = data; t.End = size;
            try { return Value(t, 0) as Dictionary<string, object>; } catch (InvalidDataException) { return null; }
        }

        static object Value(Text t, int depth)
        {
            if (t.At >= t.End || depth > 8) throw new InvalidDataException();
            byte c = t.B[t.At];
            if (c == 'i') { t.At++; return Number(t, 'e'); }
            if (c == 'l') { t.At++; var l = new List<object>(); while (More(t)) l.Add(Value(t, depth + 1)); return l; }
            if (c == 'd') { t.At++; var d = new Dictionary<string, object>(); while (More(t)) { byte[] k = Bytes(t); d[Encoding.ASCII.GetString(k)] = Value(t, depth + 1); } return d; }
            return Bytes(t);
        }

        static bool More(Text t) { if (t.At >= t.End) throw new InvalidDataException(); if (t.B[t.At] != 'e') return true; t.At++; return false; }

        static long Number(Text t, char end)
        {
            long v = 0; bool minus = t.At < t.End && t.B[t.At] == '-'; if (minus) t.At++;
            for (int n = 0; ; n++)
            {
                if (t.At >= t.End || n > 18) throw new InvalidDataException();
                byte c = t.B[t.At++];
                if (c == end && n > 0) return minus ? -v : v;
                if (c < '0' || c > '9') throw new InvalidDataException();
                v = v * 10 + c - '0';
            }
        }

        static byte[] Bytes(Text t)
        {
            long n = Number(t, ':');
            if (n < 0 || n > t.End - t.At) throw new InvalidDataException();
            var b = new byte[n]; Buffer.BlockCopy(t.B, t.At, b, 0, b.Length); t.At += b.Length;
            return b;
        }

        /// <summary>Claves y valores seguidos; las claves deben ir ya en orden alfabetico.</summary>
        public static Packet Write(Packet p, params object[] pairs)
        {
            p.U8('d');
            for (int i = 0; i < pairs.Length; i += 2) { if (pairs[i + 1] == null) continue; One(p, pairs[i]); One(p, pairs[i + 1]); }
            return p.U8('e');
        }

        static void One(Packet p, object v)
        {
            var nested = v as object[]; var list = v as List<byte[]>; byte[] b = v as byte[];
            if (nested != null) { Write(p, nested); return; }
            if (list != null) { p.U8('l'); foreach (byte[] x in list) One(p, x); p.U8('e'); return; }
            if (v is int) { Ascii(p, "i" + v + "e"); return; }
            if (b == null) b = Encoding.ASCII.GetBytes((string)v);
            Ascii(p, b.Length + ":"); p.Raw(b, 0, b.Length);
        }
        static void Ascii(Packet p, string s) { byte[] b = Encoding.ASCII.GetBytes(s); p.Raw(b, 0, b.Length); }

        public static byte[] Bytes(Dictionary<string, object> d, string key) { object o; return d != null && d.TryGetValue(key, out o) ? o as byte[] : null; }
        public static Dictionary<string, object> Dict(Dictionary<string, object> d, string key) { object o; return d != null && d.TryGetValue(key, out o) ? o as Dictionary<string, object> : null; }
        public static List<object> List(Dictionary<string, object> d, string key) { object o; return d != null && d.TryGetValue(key, out o) ? o as List<object> : null; }
    }

    /// <summary>Un equipo de la red publica.</summary>
    public sealed class DhtNode
    {
        public byte[] Id;
        public Ep At;
        /// <summary>Permiso que dio para apuntarse en el bajo la ultima clave por la que se le pregunto.</summary>
        public byte[] Token;
        internal double Asked; internal int State; // 0 sin preguntar, 1 preguntado, 2 ha contestado, 3 no sirve
        public int Failures;
    }

    /// <summary>La red publica por IPv4 o por IPv6: son dos separadas, que funcionan igual.</summary>
    public sealed class Dht
    {
        const int Parallel = 12, SlowMs = 300, LateMs = 900;
        static readonly string[] entrances = { "dht.transmissionbt.com:6881", "router.bittorrent.com:6881", "dht.libtorrent.org:25401", "router.utorrent.com:6881" };
        /// <summary>Solo para pruebas: equipos por los que entrar.</summary>
        public static List<Ep> TestEntrances;

        sealed class Pending { public Ep To; public double Sent; public Action<Dictionary<string, object>> Done; }

        readonly Datagrams net;
        public readonly bool Six;
        readonly object gate = new object();
        readonly byte[] id = Crypto.Random(20);
        readonly Dictionary<int, Pending> pending = new Dictionary<int, Pending>();
        readonly Dictionary<Ep, DhtNode> known = new Dictionary<Ep, DhtNode>(); // los que han contestado, para entrar por ellos otra vez
        readonly List<KeyValuePair<Ep, Ep>> seen = new List<KeyValuePair<Ep, Ep>>(); // quien nos ha dicho que direccion nos ve
        int next;

        public Dht(Datagrams net, bool six) { this.net = net; Six = six; next = BitConverter.ToInt32(Crypto.Random(4), 0); }

        // ------------------------------------------------------------ como nos ven desde fuera

        /// <summary>Direccion de este puerto vista desde Internet; vacia si aun no se sabe.</summary>
        public Ep Outside { get { int most; return Most(Seen(), out most); } }

        /// <summary>
        /// El router usa un puerto distinto para cada destino: los demas no pueden saber por cual llegar. Que cambie la direccion
        /// y no el puerto es otra cosa: hay operadoras que reparten a sus clientes entre unas cuantas, y se prueba con todas.
        /// </summary>
        public bool Hard
        {
            get
            {
                List<Ep> l = Seen(); int most, count = l.Count;
                for (int i = 0; i < l.Count; i++) l[i] = new Ep(IPAddress.Any, l[i].Port);
                Most(l, out most);
                return count >= 5 && most * 5 < count * 2; // ni un 40 % coincide; unos pocos se equivocan siempre
            }
        }

        /// <summary>El puerto se mantiene, pero la direccion cambia con el destino: la operadora reparte las salidas entre varias.</summary>
        public bool Spread { get { List<Ep> l = Seen(); int most; Most(l, out most); return l.Count >= 4 && most * 3 < l.Count * 2 && !Hard; } }

        /// <summary>Ya nadie nos ve en esa direccion ni en otra de su misma red.</summary>
        public bool Left(Ep old)
        {
            List<Ep> l = Seen();
            if (l.Count < 4 || old.Empty || Hard) return false;
            l = l.GetRange(l.Count - 4, 4);
            return !l.Exists(e => e.Port == old.Port && (Six ? e.SameHost(old) : Near(e, old)));
        }
        static bool Near(Ep a, Ep b) { byte[] x = a.Address.GetAddressBytes(), y = b.Address.GetAddressBytes(); return x[0] == y[0] && x[1] == y[1]; }

        static Ep Most(List<Ep> l, out int most)
        {
            var votes = new Dictionary<Ep, int>(); Ep best = new Ep(); most = 0;
            foreach (Ep e in l) { int n; votes.TryGetValue(e, out n); votes[e] = ++n; if (n > most) { most = n; best = e; } }
            return best;
        }

        /// <summary>Con que direcciones nos han visto, de la mas antigua a la mas reciente.</summary>
        public List<Ep> Seen() { lock (seen) { var l = new List<Ep>(); foreach (KeyValuePair<Ep, Ep> v in seen) l.Add(v.Value); return l; } }

        void Vote(Ep from, byte[] ip)
        {
            if (ip == null || ip.Length != (Six ? 18 : 6)) return;
            Ep me = Ep.Compact(ip, 0, Six); if (me.Port == 0) return;
            lock (seen)
            {
                seen.RemoveAll(v => v.Key.SameHost(from)); // de cada equipo vale lo ultimo que ha dicho
                seen.Add(new KeyValuePair<Ep, Ep>(from, me));
                if (seen.Count > 14) seen.RemoveAt(0);
            }
        }

        // ------------------------------------------------------------ mensajes

        /// <summary>Atiende un datagrama si es de esta red.</summary>
        public bool Receive(Ep from, byte[] data, int size)
        {
            if (size < 1 || data[0] != 'd' || from.Six != Six) return false;
            Dictionary<string, object> m = Bencode.Read(data, size);
            byte[] t = Bencode.Bytes(m, "t"), y = Bencode.Bytes(m, "y");
            // Solo pregunta, sin guardar nada para los demas (y asi lo avisa), de modo que lo que no sea una respuesta sobra.
            if (t == null || t.Length != 4 || y == null || y.Length != 1 || y[0] == 'q') return true;
            Pending p;
            lock (gate)
            {
                int n = BitConverter.ToInt32(t, 0);
                if (!pending.TryGetValue(n, out p) || !p.To.Equals(from)) return true;
                pending.Remove(n);
            }
            Vote(from, Bencode.Bytes(m, "ip"));
            p.Done(y[0] == 'r' ? Bencode.Dict(m, "r") : null);
            return true;
        }

        // done recibe la respuesta, o null si contesta con un error; si no contesta, no se llama.
        void Ask(Ep to, string what, object[] about, Action<Dictionary<string, object>> done)
        {
            var p = new Pending(); p.To = to; p.Sent = Clock.Ms; p.Done = done;
            int n;
            lock (gate)
            {
                if (pending.Count > 400) foreach (int old in new List<int>(pending.Keys)) if (pending[old].Sent < p.Sent - 10000) pending.Remove(old);
                n = next++; pending[n] = p;
            }
            using (Packet q = Bencode.Write(new Packet(300), "a", about, "q", what, "ro", 1, "t", BitConverter.GetBytes(n), "v", "PNTE", "y", "q")) net.Send(to, q.Data, q.Size);
        }

        void GetPeers(Ep to, byte[] key, Action<Dictionary<string, object>> done) { Ask(to, "get_peers", new object[] { "id", id, "info_hash", key }, done); }

        List<Ep> Values(Dictionary<string, object> r)
        {
            var l = new List<Ep>(); List<object> v = Bencode.List(r, "values");
            if (v != null) foreach (object o in v) { var b = o as byte[]; if (b != null && b.Length == (Six ? 18 : 6) && l.Count < 30) { Ep e = Ep.Compact(b, 0, Six); if ((e.Public || TestEntrances != null) && !l.Contains(e)) l.Add(e); } }
            return l;
        }

        /// <summary>Pregunta a un vecino que direcciones hay bajo esa clave, y de paso obtiene permiso para apuntarse. done recibe null si falla.</summary>
        public void Peers(DhtNode n, byte[] key, Action<List<Ep>, byte[]> done)
        {
            GetPeers(n.At, key, delegate(Dictionary<string, object> r) { if (r == null) done(null, null); else { n.Failures = 0; done(Values(r), Bencode.Bytes(r, "token")); } });
        }

        /// <summary>Apunta la direccion de este puerto bajo esa clave, con el permiso que ese vecino dio para ella.</summary>
        public void Announce(DhtNode n, byte[] key, byte[] token)
        {
            if (token == null) return;
            Ep me = Outside;
            // Con implied_port el vecino apunta el puerto por el que le llega esto, que es justo el que hace falta.
            Ask(n.At, "announce_peer", new object[] { "id", id, "implied_port", 1, "info_hash", key, "port", me.Port == 0 ? 1 : me.Port, "token", token }, delegate { });
        }

        // ------------------------------------------------------------ busqueda

        static int Compare(byte[] a, byte[] b, byte[] target)
        {
            for (int i = 0; i < 20; i++) { int d = (a[i] ^ target[i]) - (b[i] ^ target[i]); if (d != 0) return d; }
            return 0;
        }

        static int Shared(byte[] a, byte[] b) { for (int i = 0; i < 20; i++) { int d = a[i] ^ b[i]; if (d != 0) { int n = i * 8; while ((d & 128) == 0) { d <<= 1; n++; } return n; } } return 160; }

        /// <summary>
        /// Busca los equipos de la red mas cercanos a esa clave, que son los que guardan lo que se apunta en ella. Da a found
        /// las direcciones que ya haya, segun aparecen. Devuelve los cercanos, con permiso para apuntarse; ninguno si no hay red.
        /// </summary>
        public List<DhtNode> Search(byte[] key, int wanted, Func<bool> stop, Action<DhtNode, List<Ep>> found)
        {
            var nodes = new List<DhtNode>(); var hosts = new List<Ep>(); bool over = false;
            Action<DhtNode> ask = null;
            Action<byte[], Ep> add = delegate(byte[] who, Ep at)
            {
                // Hay quien se inventa un nombre pegado a cada clave para espiar lo que se busca: con millones de equipos, ninguno
                // de verdad coincide en tantos bits. Y de cada direccion, uno.
                if (Shared(who, key) > 48 || (!at.Public && TestEntrances == null) || at.Port == 0 || hosts.Exists(at.SameHost)) return;
                int i = 0; while (i < nodes.Count && Compare(nodes[i].Id, who, key) < 0) i++;
                if (i >= 60) return;
                var n = new DhtNode(); n.Id = who; n.At = at; nodes.Insert(i, n); hosts.Add(at);
            };
            Action<DhtNode, Dictionary<string, object>> answer = delegate(DhtNode n, Dictionary<string, object> r)
            {
                List<Ep> values = null;
                lock (nodes)
                {
                    if (over) return;
                    byte[] who = Bencode.Bytes(r, "id"), more = Bencode.Bytes(r, Six ? "nodes6" : "nodes");
                    bool good = who != null && who.Length == 20 && (n.Id == null || Util.Equal(who, n.Id));
                    n.State = good ? 2 : 3;
                    if (good)
                    {
                        n.Token = Bencode.Bytes(r, "token");
                        int size = Six ? 38 : 26;
                        if (more != null) for (int i = 0; i + size <= more.Length && i < 16 * size; i += size) { var b = new byte[20]; Buffer.BlockCopy(more, i, b, 0, 20); add(b, Ep.Compact(more, i + 20, Six)); }
                        values = Values(r);
                        if (n.Id != null) lock (known) { known[n.At] = n; if (known.Count > 300) known.Clear(); }
                    }
                    Monitor.PulseAll(nodes);
                }
                if (values != null && values.Count > 0 && found != null) found(n, values);
            };
            ask = delegate(DhtNode n) { n.State = 1; n.Asked = Clock.Ms; GetPeers(n.At, key, r => answer(n, r)); };

            lock (nodes)
            {
                // Primero por equipos que contestaron hace poco; por las entradas conocidas, solo si no los hay o no responden.
                lock (known) foreach (DhtNode k in known.Values) add(k.Id, k.At);
                double begin = Clock.Ms, entered = double.MinValue; int tries = 0;
                while (!stop())
                {
                    // Mas de la mitad de los equipos de la red no contesta nunca (estan apagados o detras de un router), asi que no se
                    // espera por ninguno: a los 300 ms se pregunta ya al siguiente, y se acaba cuando han contestado los que hacen
                    // falta y a los que estan mas cerca que ellos se les ha dado tiempo de sobra.
                    double now = Clock.Ms; int good = 0, flying = 0, waiting = 0;
                    foreach (DhtNode n in nodes)
                    {
                        if (n.State == 2 && ++good == wanted) break;
                        if (n.State == 0 && flying < Parallel) ask(n);
                        if (n.State == 0 || (n.State == 1 && now - n.Asked < LateMs)) waiting++;
                        if (n.State == 1 && now - n.Asked < SlowMs) flying++;
                    }
                    if (good == wanted && waiting == 0) break;
                    if ((good == 0 || waiting == 0) && now - begin >= (nodes.Count > 0 ? 700 : 0) && now - entered > 1500)
                    {
                        if (++tries > 4 || (tries > 2 && good > 0)) break;
                        entered = now;
                        Enter(delegate(Ep e) { var n = new DhtNode(); n.At = e; GetPeers(e, key, r => answer(n, r)); });
                    }
                    Monitor.Wait(nodes, 25);
                }
                over = true;
                List<DhtNode> near = nodes.FindAll(n => n.State == 2 && n.Token != null);
                return near.GetRange(0, Math.Min(wanted, near.Count));
            }
        }

        void Enter(Action<Ep> ask)
        {
            if (TestEntrances != null) { ThreadPool.QueueUserWorkItem(delegate { TestEntrances.ForEach(ask); }); return; }
            foreach (string s in entrances)
            {
                Target t = Target.Parse(s, 0);
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try { foreach (IPAddress a in Dns.GetHostAddresses(t.Host)) if (a.AddressFamily == (Six ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork)) ask(new Ep(a, t.Port)); }
                    catch (SocketException) { }
                });
            }
        }

        // ------------------------------------------------------------ memoria entre arranques

        /// <summary>Equipos que contestaron, para entrar por ellos la proxima vez sin depender de las entradas conocidas.</summary>
        public void Save(Packet p)
        {
            lock (known)
            {
                var l = new List<DhtNode>(known.Values); if (l.Count > 120) l.RemoveRange(0, l.Count - 120);
                p.U8(l.Count);
                foreach (DhtNode n in l) { byte[] at = n.At.Compact(); p.Raw(n.Id, 0, 20).Raw(at, 0, at.Length); }
            }
        }

        public void Load(Reader r)
        {
            int count = r.U8();
            for (int i = 0; i < count; i++) { var n = new DhtNode(); n.Id = r.Raw(20); n.At = Ep.Compact(r.Raw(Six ? 18 : 6), 0, Six); lock (known) known[n.At] = n; }
        }

        public int Known { get { lock (known) return known.Count; } }
    }
}
