// Conexion directa por Internet entre dos equipos que solo comparten un numero, sin cuenta ni servidor propio.
//
//   1. Encontrarse. El equipo que admite conexiones apunta su direccion en la red publica de BitTorrent (Dht.cs) bajo una clave
//      que sale de su numero. Quien quiere entrar la busca, y se apunta el bajo otra clave: es su forma de llamar. El primero
//      mira ahi cada segundo.
//   2. Abrirse paso. Un router solo deja entrar lo que contesta a algo que ha salido. Los dos envian a la vez paquetes a la
//      direccion del otro: cada router ve salir el suyo y deja pasar el que llega. Son pocos y van firmados con una clave que
//      tambien sale del numero, asi que quien no lo sabe no recibe ni respuesta.
//   3. Conectar. Por ese camino, UdpLink da una conexion fiable, y por ella se saluda como siempre: contrasena y cifrado.
//
//   saludo  tipo, clase (0 paso, 1 llamada, 2 respuesta), conexion propia (8), conexion del otro (8), firma (16)
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Puente.Host;

namespace Puente.Net
{
    /// <summary>
    /// Claves que comparten quienes saben un numero. Calcularlas cuesta a proposito casi medio segundo, para que no salga a
    /// cuenta recorrer todos los numeros mirando cuales estan encendidos.
    /// </summary>
    public sealed class Meeting
    {
        public readonly byte[] Presence, Call, Secret;
        static readonly Dictionary<string, Meeting> known = new Dictionary<string, Meeting>();
        /// <summary>Solo para pruebas: menos vueltas.</summary>
        public static int Rounds = 600000;

        Meeting(string id)
        {
            byte[] seed = Crypto.Pbkdf2(id, Encoding.ASCII.GetBytes("puente/encuentro/1"), Rounds, 32);
            // Solo se distinguen en el ultimo byte: asi las guardan los mismos equipos de la red publica.
            Presence = Crypto.Hkdf(seed, new byte[0], "clave", 20); Call = (byte[])Presence.Clone(); Call[19] ^= 1;
            Secret = Crypto.Hkdf(seed, new byte[0], "saludo", 32);
        }

        public static Meeting Of(string id)
        {
            lock (known) { Meeting m; if (!known.TryGetValue(id, out m)) known[id] = m = new Meeting(id); return m; }
        }
    }

    /// <summary>Un puerto que sirve a la vez para la red publica, para los saludos y para las conexiones.</summary>
    sealed class Doorway : IDisposable
    {
        public const byte Hello = 0x50;
        public const int Open = 0, Call = 1, Answer = 2, Size = 34;

        public readonly Datagrams Net;
        /// <summary>Por IPv4 y por IPv6; null si este equipo no tiene.</summary>
        public readonly Dht[] Networks = new Dht[2];
        /// <summary>Saludo con la firma correcta: de donde, clase, conexion del que lo envia y conexion a la que contesta.</summary>
        public Action<Ep, int, ulong, ulong> Greeted;
        /// <summary>Llega algo para una conexion que aun no existe: devuelve la que le corresponde, o null.</summary>
        public Func<ulong, Ep, UdpLink> Unknown;
        readonly byte[] secret;
        readonly Dictionary<ulong, UdpLink> links = new Dictionary<ulong, UdpLink>();

        static readonly object memoryGate = new object();
        static byte[] memory; static double savedAt; static string loadedFrom;
        /// <summary>Donde se recuerdan equipos de la red publica entre un arranque y otro.</summary>
        public static string Folder;
        public const string MemoryName = "internet.bin";

        public Doorway(bool host, byte[] secret)
        {
            this.secret = secret; Net = Datagrams.Open(host);
            Reader r = null;
            lock (memoryGate)
            {
                if (memory == null && Folder != null && loadedFrom != Folder) { loadedFrom = Folder; try { memory = File.ReadAllBytes(Path.Combine(Folder, MemoryName)); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
                if (memory != null) r = new Reader(memory, 0, memory.Length);
            }
            for (int i = 0; i < 2; i++)
            {
                if (!Net.Has(i == 1)) continue;
                Networks[i] = new Dht(Net, i == 1);
            }
            try { if (r != null && r.U8() == 1) for (int i = 0; i < 2; i++) (Networks[i] ?? new Dht(Net, i == 1)).Load(r); } catch (InvalidDataException) { }
            Net.Received = Received;
        }

        /// <summary>Recuerda los equipos que han contestado, para entrar por ellos la proxima vez.</summary>
        public void Remember(bool now)
        {
            using (var p = new Packet(8192))
            {
                p.U8(1); int count = 0;
                foreach (Dht d in Networks) { if (d == null) p.U8(0); else { d.Save(p); count += d.Known; } }
                if (count < 4) return;
                lock (memoryGate)
                {
                    memory = new byte[p.Size]; Buffer.BlockCopy(p.Data, 0, memory, 0, p.Size);
                    if (Folder == null || (!now && Clock.Ms - savedAt < 600000 && savedAt != 0)) return;
                    savedAt = Clock.Ms;
                    try { File.WriteAllBytes(Path.Combine(Folder, MemoryName), memory); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            }
        }
        /// <summary>Solo para pruebas: como recien instalado.</summary>
        public static void Forget() { lock (memoryGate) { memory = null; loadedFrom = null; savedAt = 0; } }

        void Received(Ep from, byte[] b, int size)
        {
            if (b[0] == 'd') { Dht d = Networks[from.Six ? 1 : 0]; if (d != null) d.Receive(from, b, size); return; }
            if (b[0] == Hello)
            {
                Action<Ep, int, ulong, ulong> h = Greeted; int kind; ulong theirs, mine;
                if (h != null && Read(secret, b, size, out kind, out theirs, out mine)) h(from, kind, theirs, mine);
                return;
            }
            if (size < 9 || b[0] < UdpLink.Data || b[0] > UdpLink.End) return;
            ulong id = UdpLink.Id(b, 1); UdpLink l;
            lock (links) links.TryGetValue(id, out l);
            if (l == null) { Func<ulong, Ep, UdpLink> u = Unknown; l = u == null ? null : u(id, from); }
            if (l != null && l.Remote.Equals(from)) l.Receive(b, size);
        }

        static byte[] Cut(byte[] b, int at, int n) { var c = new byte[n]; Buffer.BlockCopy(b, at, c, 0, n); return c; }
        static byte[] Sign(byte[] secret, byte[] b) { return Cut(Crypto.Hmac(secret, Cut(b, 0, 18)), 0, 16); }

        /// <summary>Prepara un saludo, que se puede enviar muchas veces.</summary>
        public byte[] Greeting(int kind, ulong own, ulong other) { return Greeting(secret, kind, own, other); }
        internal static byte[] Greeting(byte[] secret, int kind, ulong own, ulong other)
        {
            var b = new byte[Size]; b[0] = Hello; b[1] = (byte)kind; UdpLink.Id(b, 2, own); UdpLink.Id(b, 10, other);
            Buffer.BlockCopy(Sign(secret, b), 0, b, 18, 16);
            return b;
        }
        /// <summary>Falso si no es un saludo, o no lo ha firmado quien conoce esa clave.</summary>
        internal static bool Read(byte[] secret, byte[] b, int size, out int kind, out ulong theirs, out ulong mine)
        {
            kind = 0; theirs = mine = 0; if (size != Size || b[0] != Hello || !Util.Equal(Sign(secret, b), Cut(b, 18, 16))) return false;
            kind = b[1]; theirs = UdpLink.Id(b, 2); mine = UdpLink.Id(b, 10); return true;
        }

        public UdpLink Link(ulong own, ulong other, Ep to)
        {
            var l = new UdpLink(Net, own, other, to);
            lock (links) links[own] = l;
            l.Finished = delegate { Log.Info("Fin de la conexión por Internet: " + l); lock (links) links.Remove(own); Action g = Gone; if (g != null) g(); };
            return l;
        }
        /// <summary>Una conexion ha terminado.</summary>
        public Action Gone;

        public void Dispose()
        {
            List<UdpLink> all; lock (links) all = new List<UdpLink>(links.Values);
            foreach (UdpLink l in all) l.Dispose();
            Net.Dispose();
        }

        /// <summary>Hay alguien conectado por el.</summary>
        public bool Busy { get { lock (links) return links.Count > 0; } }

        public static ulong NewId() { return BitConverter.ToUInt64(Crypto.Random(8), 0); }
    }

    /// <summary>Direcciones a las que se llama a la vez para abrirse paso, cada una un rato.</summary>
    sealed class Knocker
    {
        sealed class Target { public Ep At; public double Until, Next; public int Count; }
        const int MaxTargets = 16;
        readonly Datagrams net; readonly double lastMs;
        readonly List<Target> targets = new List<Target>();
        readonly Dictionary<Ep, double> seen = new Dictionary<Ep, double>();
        readonly Queue<Ep> wide = new Queue<Ep>();

        public Knocker(Datagrams net, double lastMs) { this.net = net; this.lastMs = lastMs; }
        public int Count { get { lock (targets) return seen.Count; } }
        /// <summary>Alguna de las que se llama esta tras una operadora que reparte sus salidas.</summary>
        public bool Wide { get; private set; }

        /// <summary>Verdadero si alguna es nueva.</summary>
        public bool Add(List<Ep> all)
        {
            bool some = false; double now = Clock.Ms;
            lock (targets)
            {
                foreach (Ep e in all)
                {
                    if (seen.ContainsKey(e)) continue;
                    if (!e.Six && Around(e)) { seen[e] = now; some = true; continue; }
                    if (targets.Count >= MaxTargets) continue;
                    var t = new Target(); t.At = e; t.Until = now + lastMs; targets.Add(t); some = true;
                    seen[e] = now;
                }
                if (seen.Count > 500) foreach (Ep e in new List<Ep>(seen.Keys)) if (now - seen[e] > 2400000) seen.Remove(e);
            }
            return some;
        }

        static byte[] Net(Ep e) { byte[] b = e.Address.GetAddressBytes(); b[3] = 0; return b; }
        static bool SameNet(Ep a, Ep b) { return Util.Equal(Net(a), Net(b)); }

        // Hay operadoras que reparten las salidas de cada cliente entre unas cuantas direcciones seguidas, con el mismo puerto. Si se
        // ha visto en dos, puede llegar desde cualquiera de ellas: se llama a todas, y ya no hace falta insistir en cada una.
        bool Around(Ep e)
        {
            byte[] b = Net(e); var mark = new Ep(new IPAddress(b), e.Port);
            if (seen.ContainsKey(mark)) return true;
            bool two = false; foreach (Ep o in seen.Keys) if (!o.Six && o.Port == e.Port && SameNet(o, e)) { two = true; break; }
            if (!two) return false;
            seen[mark] = Clock.Ms; Wide = true;
            targets.RemoveAll(t => !t.At.Six && t.At.Port == e.Port && SameNet(t.At, e));
            for (int round = 0; round < 3; round++) for (int i = 1; i < 255; i++) { b[3] = (byte)i; wide.Enqueue(new Ep(new IPAddress(b), e.Port)); }
            return true;
        }

        /// <summary>Ya se ha llegado a ese equipo.</summary>
        public void Reached(Ep at) { lock (targets) { targets.RemoveAll(t => t.At.SameHost(at)); wide.Clear(); } }

        /// <summary>Envia lo que toque. Hay que llamarlo a menudo; devuelve falso si no queda nada que enviar.</summary>
        public bool Work(byte[] greeting)
        {
            var now = new List<Ep>(); bool more;
            lock (targets)
            {
                double t0 = Clock.Ms;
                for (int i = targets.Count - 1; i >= 0; i--)
                {
                    Target t = targets[i];
                    if (t0 > t.Until) { targets.RemoveAt(i); continue; }
                    if (t0 < t.Next) continue;
                    t.Next = t0 + (++t.Count < 12 ? 100 : 250); now.Add(t.At);
                }
                for (int i = 0; i < 12 && wide.Count > 0; i++) now.Add(wide.Dequeue());
                more = targets.Count > 0 || wide.Count > 0;
            }
            foreach (Ep e in now) net.Send(e, greeting, greeting.Length);
            return more;
        }
    }

    /// <summary>El lado que admite conexiones: se deja encontrar por su numero y abre paso a quien llama.</summary>
    public sealed class InternetHost : IDisposable
    {
        public enum Phase { Searching, Ready, Failed }
        const double RenewMs = 660000, PollMs = 1000, PunchMs = 10000;

        sealed class Line
        {
            public Dht Net; public List<DhtNode> Near = new List<DhtNode>(); public bool Searching, Tried, Again; public Ep Known;
            public double Next, Poll; public int Turn, Fails;
        }
        sealed class Pending { public ulong Own, Other; public double At; }

        readonly HostServer server; readonly string number; readonly Action changed;
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        readonly List<Pending> pending = new List<Pending>();
        Doorway door; Meeting keys; Knocker knocker;
        volatile bool stopping; volatile int phase; volatile bool hard;

        /// <summary>Como va: buscando sitio en la red publica, listo o sin poder llegar a ella.</summary>
        public Phase State { get { return (Phase)phase; } }
        /// <summary>El router cambia de puerto con cada destino: solo se podra entrar desde redes poco estrictas.</summary>
        public bool Hard { get { return hard; } }
        public string Number { get { return number; } }

        public InternetHost(HostServer server, string number, Action changed)
        {
            this.server = server; this.number = number; this.changed = changed;
            Util.Start("Internet", ThreadPriority.Normal, Run);
        }

        void Run()
        {
            keys = Meeting.Of(number);
            if (stopping) return;
            NetworkAddressChangedEventHandler moved = delegate { Moved(); };
            NetworkChange.NetworkAddressChanged += moved;
            try
            {
                while (!stopping)
                {
                    try { Serve(); }
                    catch (SocketException e) { Log.Warn("No se puede usar la red pública: " + e.Message); Set(Phase.Failed); wake.WaitOne(30000); }
                    finally { if (door != null) { door.Remember(true); door.Dispose(); door = null; } }
                }
            }
            finally { NetworkChange.NetworkAddressChanged -= moved; }
        }

        volatile bool relocated; double relocatedAt;
        void Moved() { relocated = true; relocatedAt = Clock.Ms; wake.Set(); }

        void Set(Phase p) { if (phase == (int)p) return; phase = (int)p; if (changed != null) changed(); }

        void Serve()
        {
            var d = new Doorway(true, keys.Secret); door = d; knocker = new Knocker(d.Net, PunchMs);
            d.Greeted = Greeted; d.Unknown = Arrived;
            var lines = new List<Line>();
            foreach (Dht n in d.Networks) if (n != null) { var l = new Line(); l.Net = n; lines.Add(l); }
            byte[] open = d.Greeting(Doorway.Open, 0, 0); bool reopen = false;
            Log.Info("Dejándose encontrar por Internet");
            while (!stopping)
            {
                double now = Clock.Ms;
                if (relocated && now - relocatedAt > 2500)
                {
                    // Otra red: ninguna de las direcciones apuntadas vale ya.
                    relocated = false; reopen = true;
                    foreach (Line l in lines) { l.Next = 0; l.Fails = 0; l.Again = l.Searching; }
                }
                if (reopen && !d.Busy)
                {
                    // Puede haber aparecido o desaparecido IPv6. Con alguien conectado, se mira cuando acabe.
                    reopen = false;
                    if (d.Net.Has(false) != (d.Networks[0] != null) || d.Net.Has(true) != (d.Networks[1] != null)) return;
                }
                foreach (Line l in lines)
                {
                    if (!l.Searching && now >= l.Next) { l.Searching = true; Line m = l; Util.Start("Internet busca", ThreadPriority.BelowNormal, delegate { Settle(m); }); }
                    if (l.Near.Count > 0 && now >= l.Poll) { l.Poll = now + PollMs / Math.Max(1, lines.FindAll(x => x.Near.Count > 0).Count > 1 ? 0.8 : 1); Listen(l); }
                }
                if (lines.Exists(l => l.Near.Count > 0)) Set(Phase.Ready); else if (lines.TrueForAll(l => l.Tried && l.Near.Count == 0)) Set(Phase.Failed);
                bool h = lines.TrueForAll(l => l.Near.Count == 0 || l.Net.Hard);
                if (h != hard) { hard = h; if (phase == (int)Phase.Ready && changed != null) changed(); }
                lock (pending) pending.RemoveAll(p => now - p.At > 20000);
                wake.WaitOne(knocker.Work(open) ? 25 : 200);
            }
        }

        // Busca a los vecinos de la clave en la red publica y se apunta en ellos.
        void Settle(Line l)
        {
            double t = Clock.Ms;
            List<DhtNode> near = l.Net.Search(keys.Presence, 8, () => stopping, null);
            foreach (DhtNode n in near) l.Net.Announce(n, keys.Presence, n.Token);
            // Si no hay red, se insiste cada vez con mas calma.
            l.Fails = near.Count > 0 ? 0 : Math.Min(l.Fails + 1, 6);
            l.Next = Clock.Ms + (near.Count > 0 ? RenewMs : 4000 << l.Fails);
            l.Known = l.Net.Outside;
            if (near.Count > 0 || Clock.Ms - t > 4000) l.Near = near;
            if (!l.Tried || near.Count == 0) Log.Info(string.Format("Red pública por IPv{0}: {1} vecinos en {2:0} ms{3}", l.Net.Six ? 6 : 4, near.Count, Clock.Ms - t, l.Net.Hard ? "; el router cambia de puerto con cada destino" : ""));
            if (l.Again) { l.Again = false; l.Next = 0; }
            l.Tried = true; l.Searching = false;
            Doorway d = door; if (d != null && near.Count > 0) d.Remember(false);
            wake.Set();
        }

        // Pregunta a un vecino, cada vez a uno, si alguien ha llamado.
        void Listen(Line l)
        {
            List<DhtNode> near = l.Near; DhtNode n = near[l.Turn++ % near.Count];
            if (++n.Failures > 4)
            {
                l.Near = near.FindAll(x => x != n);
                if (l.Near.Count < 5) l.Next = Math.Min(l.Next, Clock.Ms);
                return;
            }
            Knocker k = knocker;
            l.Net.Peers(n, keys.Call, delegate(List<Ep> calls, byte[] token)
            {
                if (calls != null && k.Add(calls)) { Log.Info("Llamada por Internet"); wake.Set(); }
                // El router le ha dado otra salida: lo apuntado ya no sirve.
                if (l.Net.Left(l.Known) && !l.Searching) { l.Known = l.Net.Outside; l.Next = 0; }
            });
        }

        void Greeted(Ep from, int kind, ulong other, ulong own)
        {
            if (kind != Doorway.Call || stopping) return;
            Pending p;
            lock (pending)
            {
                p = pending.Find(x => x.Other == other);
                if (p == null) { if (pending.Count >= 32) pending.RemoveAt(0); p = new Pending(); p.Own = Doorway.NewId(); p.Other = other; pending.Add(p); }
                p.At = Clock.Ms;
            }
            Doorway d = door; if (d == null) return;
            d.Net.Send(from, d.Greeting(Doorway.Answer, p.Own, other), Doorway.Size);
            knocker.Reached(from);
        }

        // Lo primero que llega por una conexion ya respondida: el camino funciona en los dos sentidos.
        UdpLink Arrived(ulong id, Ep from)
        {
            Doorway d = door; Pending p;
            lock (pending) { p = pending.Find(x => x.Own == id); if (p == null || d == null) return null; pending.Remove(p); }
            UdpLink l = d.Link(p.Own, p.Other, from);
            Log.Info("Conexión directa por Internet con " + from);
            ThreadPool.QueueUserWorkItem(delegate { try { server.Take(l.Bridge(), from.Address, false); } catch (SocketException) { l.Dispose(); } });
            return l;
        }

        public void Dispose() { stopping = true; wake.Set(); }
    }

    /// <summary>El lado que quiere entrar.</summary>
    public static class InternetCall
    {
        const double PatienceMs = 14000, TurnMs = 6000;
        static Advice Tail { get { return Tailscale.Last.State == TailscaleState.Running ? Advice.None : Advice.Tailscale; } }

        /// <summary>
        /// Llama a ese numero y devuelve la conexion, lista para saludar. Lanza RelayException si no esta, si no se puede abrir
        /// paso o si no se llega a la red publica.
        /// </summary>
        public static Socket Open(string number, Func<bool> cancelled, out Ep remote)
        {
            // Si las operadoras de los dos reparten las salidas entre varias direcciones, hace falta que alguna de aqui y alguna de alli
            // se elijan una a otra, y es cuestion de suerte: ocurre dos de cada tres veces. Con otro puerto, el reparto es otro.
            for (int left = 2; ; left--) { Socket s = Try(number, cancelled, left > 0, out remote); if (s != null) return s; }
        }

        // Null si no ha podido ser, pero vale la pena probar con otro puerto.
        static Socket Try(string number, Func<bool> cancelled, bool more, out Ep remote)
        {
            Meeting keys = Meeting.Of(number);
            var d = new Doorway(false, keys.Secret); bool done = false; Socket result = null; remote = new Ep();
            try
            {
                ulong own = Doorway.NewId(), other = 0; Ep at = new Ep(); object gate = new object();
                var wake = new AutoResetEvent(false); var knocker = new Knocker(d.Net, 60000);
                byte[] call = d.Greeting(Doorway.Call, own, 0);
                d.Greeted = delegate(Ep from, int kind, ulong theirs, ulong mine)
                {
                    // Un paso abierto: se le contesta por donde ha venido, que puede no ser la direccion que se conocia.
                    if (kind == Doorway.Open) d.Net.Send(from, call, call.Length);
                    if (kind != Doorway.Answer || mine != own) return;
                    lock (gate) if (other == 0) { other = theirs; at = from; }
                    wake.Set();
                };
                Func<bool> stop = () => done || other != 0 || (cancelled != null && cancelled());
                int searching = 0, neighbours = 0; bool difficult = true; double began = Clock.Ms, limit = began + PatienceMs + 6000, found = 0;
                foreach (Dht n in d.Networks)
                {
                    if (n == null) continue;
                    Dht net = n; Interlocked.Increment(ref searching);
                    Util.Start("Internet llama", ThreadPriority.Normal, delegate
                    {
                        try
                        {
                            var told = new List<Ep>(); bool any = false;
                            Action<DhtNode> knock = delegate(DhtNode x)
                            {
                                lock (told) { if (told.Contains(x.At)) return; told.Add(x.At); }
                                net.Peers(x, keys.Call, delegate(List<Ep> l, byte[] token) { net.Announce(x, keys.Call, token); });
                            };
                            // En cuanto un vecino sabe donde esta, se empieza a llamar: por ahi y apuntandose en el.
                            List<DhtNode> near = net.Search(keys.Presence, 8, stop, delegate(DhtNode x, List<Ep> l) { any = true; knocker.Add(l); knock(x); wake.Set(); });
                            Interlocked.Add(ref neighbours, near.Count);
                            if (near.Count > 0) d.Remember(false);
                            // Mientras se llama, se insiste por si se perdio algo; y si ahi no estaba, pero por el otro camino si, puede
                            // que se este apuntando ahora mismo.
                            double end = Clock.Ms + 12000, again = 0;
                            while ((any || knocker.Count > 0) && !stop() && Clock.Ms < end)
                            {
                                if (Clock.Ms >= again)
                                {
                                    if (again > 0) lock (told) told.Clear();
                                    again = Clock.Ms + (any ? 4000 : 1500);
                                    if (any) near.ForEach(knock);
                                    else near.ForEach(x => net.Peers(x, keys.Presence, delegate(List<Ep> l, byte[] token) { if (l == null || l.Count == 0) return; any = true; knocker.Add(l); knock(x); wake.Set(); }));
                                }
                                Thread.Sleep(100);
                            }
                            if (!net.Hard) difficult = false;
                        }
                        finally { Interlocked.Decrement(ref searching); wake.Set(); }
                    });
                }
                while (other == 0)
                {
                    if (cancelled != null && cancelled()) throw new RelayException("Cancelado");
                    double now = Clock.Ms;
                    if (found == 0 && knocker.Count > 0) found = now;
                    if (more && found > 0 && now - found > TurnMs && knocker.Wide && d.Networks[0].Spread) return null;
                    if (knocker.Count == 0 && (searching == 0 || now > limit)) throw neighbours == 0
                        ? new RelayException("El equipo " + Target.FormatId(number) + " no aparece en esta red, y desde aquí no se le puede buscar por Internet: o no hay conexión, o esta red no lo permite.", Tail)
                        : new RelayException("El equipo " + Target.FormatId(number) + " no aparece ni en esta red ni por Internet. Comprueba el número, y que esté encendido y con Puente abierto. Si allí, debajo de su número, pone «Usarlo también desde Internet», púlsalo.");
                    if (now > limit || (searching == 0 && now - began > PatienceMs)) throw new RelayException("Se ha encontrado el equipo " + Target.FormatId(number) + " en Internet, pero los routers no dejan abrir un camino directo" + (difficult && neighbours > 0 ? " (el de esta red cambia de puerto con cada conexión)" : "") + "." + (Tail == Advice.None ? "" : " Con Tailscale en los dos, sí."), Tail);
                    wake.WaitOne(knocker.Work(call) ? 25 : 100);
                }
                knocker.Reached(at);
                UdpLink link = d.Link(own, other, at);
                Log.Info(string.Format("Camino directo por Internet, por IPv{0}, en {1:0} ms", at.Six ? 6 : 4, Clock.Ms - began));
                d.Gone = d.Dispose; remote = at;
                return result = link.Bridge();
            }
            finally { done = true; if (result == null) d.Dispose(); }
        }
    }
}
