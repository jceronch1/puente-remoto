// La cuenta de Tailscale. Este equipo se presenta al servidor de coordinacion con sus claves, el usuario lo acepta una vez en la
// pagina de Tailscale y, desde entonces, el servidor le cuenta que otros equipos tiene y por donde se llega a ellos. Por el
// servidor no pasan los datos, y las claves secretas no salen de aqui.
//
// Escrito a partir del codigo publicado por Tailscale (vease LICENCIAS.txt).
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32;
using Puente.App;

namespace Puente.Net
{
    /// <summary>Las claves de este equipo en la red, guardadas con la misma proteccion que los demas secretos.</summary>
    sealed class TailIdentity
    {
        sealed class Saved { public string Machine = "", Node = "", Old = "", Log = ""; }
        readonly Settings settings; readonly string path;

        public byte[] Machine;
        /// <summary>La que ha aceptado el usuario, o null si aun no ha entrado; y la anterior a esa.</summary>
        public byte[] Node, Old;
        /// <summary>Solo distingue esta instalacion de otras: no se envian registros a ningun sitio.</summary>
        public readonly string Install;

        public TailIdentity(Settings settings, string folder)
        {
            this.settings = settings; path = Path.Combine(folder, "claves.json");
            Saved s = Json.Load<Saved>(path) ?? new Saved();
            Machine = Read(s.Machine); Install = s.Log; if (Install == null || Install.Length != 64) Install = TailBook.Hex(Crypto.Random(32));
            if (Machine != null) { Node = Read(s.Node); Old = Read(s.Old); } else { Import(Path.Combine(folder, "tailscaled.state")); if (Machine == null) Machine = Curve25519.NewPrivate(); }
        }

        byte[] Read(string s) { byte[] b = settings.Unprotect(s); return b.Length == 32 ? b : null; }

        public void Save() { SaveFor(settings, Path.GetDirectoryName(path)); }
        /// <summary>Las guarda en otra carpeta, para quien las va a leer alli.</summary>
        public void SaveFor(Settings other, string folder)
        {
            Func<byte[], string> write = b => b == null ? "" : other.Protect(b);
            var s = new Saved(); s.Machine = write(Machine); s.Node = write(Node); s.Old = write(Old); s.Log = Install;
            Json.Save(Path.Combine(folder, "claves.json"), s);
        }

        // Las versiones 1.0 y 1.1 usaban el programa de Tailscale, que las guardaba a su manera: asi no hay que volver a entrar.
        void Import(string old)
        {
            try
            {
                if (!File.Exists(old)) return;
                Dictionary<string, object> all = TailAccount.Parse(File.ReadAllBytes(old)), prefs = TailAccount.Parse(Encoding.UTF8.GetBytes(Before(all, Before(all, "_current-profile"))));
                byte[] machine = TailBook.Key(Before(all, "_machinekey"), "privkey"), node = TailBook.Key(RelayWire.Text(TailBook.Part(prefs, "Config") ?? prefs, "PrivateNodeKey"), "privkey");
                if (machine == null || node == null) return;
                Machine = machine; Node = node; Save(); Log.Info("Tailscale sigue con la sesión que ya había iniciado");
                // Alli estaban sin cifrar.
                string folder = Path.GetDirectoryName(old);
                foreach (string f in Directory.GetFiles(folder)) if (!Path.GetFileName(f).StartsWith("claves.json", StringComparison.Ordinal)) File.Delete(f);
                foreach (string d in Directory.GetDirectories(folder)) Directory.Delete(d, true);
            }
            catch (Exception e) { Log.Warn("No se puede leer la sesión anterior de Tailscale: " + e.Message); } // se vuelve a iniciar y ya esta
        }
        static string Before(Dictionary<string, object> d, string k) { return Encoding.UTF8.GetString(RelayWire.Bytes(d, k)); }
    }

    /// <summary>Lo que ha fallado, y cuanto esperar antes de volver a intentarlo.</summary>
    sealed class TailTrouble : IOException { public readonly int Seconds; public TailTrouble(string what, int seconds) : base(what) { Seconds = seconds; } }

    sealed class TailAccount : IDisposable
    {
        public const string Usual = "https://controlplane.tailscale.com";
        /// <summary>
        /// Lo que se declara saber hacer. No es la ultima: asi los demas equipos usan con este el saludo clasico de WireGuard, y no le
        /// proponen caminos que aqui no existen.
        /// </summary>
        public const int Version = 115;
        const int AnswerMs = 30000, SilenceMs = 130000, MaxMap = 64 << 20;

        readonly TailIdentity me; readonly string host, authority, name; readonly int port; readonly bool tls; readonly byte[] disco; readonly Action changed;
        readonly AutoResetEvent wake = new AutoResetEvent(false), tell = new AutoResetEvent(false);
        readonly object gate = new object();
        volatile Http2 link; volatile Socket connecting; volatile bool closed, dirty; byte[] server;

        volatile TailMap map; volatile string page = "", error = "";
        /// <summary>La red, o null mientras no se haya entrado en ella. Si se pierde el servidor, sigue valiendo lo ultimo que dijo.</summary>
        public TailMap Map { get { return map; } }
        /// <summary>Donde se inicia la sesion, o "" si no hace falta.</summary>
        public string Page { get { return page; } }
        /// <summary>Por que no se consigue entrar, o "".</summary>
        public string Error { get { return error; } }

        public TailAccount(string server, TailIdentity me, string name, byte[] disco, Action changed)
        {
            var u = new Uri(server); host = u.Host; port = u.Port; tls = u.Scheme == "https"; authority = u.Authority;
            this.me = me; this.name = name; this.disco = disco; this.changed = changed;
            Util.Start("Tailscale cuenta", ThreadPriority.Normal, Run); Util.Start("Tailscale cuenta avisa", ThreadPriority.Normal, Report);
        }

        // ------------------------------------------------------------ JSON

        /// <summary>Vacio si no se entiende.</summary>
        internal static Dictionary<string, object> Parse(byte[] b)
        {
            var r = new JavaScriptSerializer(); r.MaxJsonLength = int.MaxValue; r.RecursionLimit = 200;
            try { return r.DeserializeObject(Encoding.UTF8.GetString(b)) as Dictionary<string, object> ?? new Dictionary<string, object>(); }
            catch (ArgumentException) { return new Dictionary<string, object>(); }
            catch (InvalidOperationException) { return new Dictionary<string, object>(); }
        }
        static byte[] Write(object o) { var w = new JavaScriptSerializer(); w.MaxJsonLength = int.MaxValue; return Encoding.UTF8.GetBytes(w.Serialize(o)); }

        // ------------------------------------------------------------ conexion

        Stream Dial() { return Web.Connect(Dialer.Resolve(host, port), host, null, tls, 15000, () => closed, s => { connecting = s; if (closed) s.Close(); }); }

        Http2 Connect()
        {
            if (server == null)
            {
                using (Stream s = Dial()) server = TailBook.Key(RelayWire.Text(Parse(Encoding.UTF8.GetBytes(Json(Web.Get(s, authority, "/key?v=" + Version)))), "publicKey"), "mkey");
                if (server == null) throw new IOException("Tailscale no ha dado su clave");
            }
            var greeting = new ControlChannel.Greeting(me.Machine, server, Version);
            Stream stream = Dial();
            try
            {
                Web.Upgrade(stream, authority, "POST /ts2021 HTTP/1.1\r\nHost: " + authority + "\r\nUpgrade: tailscale-control-protocol\r\nConnection: upgrade\r\nX-Tailscale-Handshake: " + Convert.ToBase64String(greeting.Message) + "\r\nContent-Length: 0");
                ControlChannel c = greeting.Finish(stream);
                connecting.ReceiveTimeout = 0; // desde aqui se vigila en cada peticion
                return new Http2(c, stream.Close);
            }
            catch { server = null; stream.Close(); throw; } // puede que haya cambiado de clave
        }
        // La respuesta puede venir partida en trozos con su medida: solo interesa lo que hay entre llaves.
        static string Json(string s) { int a = s.IndexOf('{'), b = s.LastIndexOf('}'); return a < 0 || b < a ? "" : s.Substring(a, b - a + 1); }

        void Run()
        {
            int fails = 0;
            while (!closed)
            {
                int pause = 0; string why = null; bool was = map != null;
                try { using (Http2 h = Connect()) { while (!registered) Enter(h); byte[] node = me.Node; if (node != null) Listen(h, node, ref fails); } }
                catch (TailTrouble e) { why = e.Message; pause = e.Seconds * 1000; }
                catch (IOException e) { why = e.Message; }
                catch (SocketException e) { why = e.Message; }
                catch (InvalidDataException e) { why = e.Message; }
                catch (ObjectDisposedException) { why = "Conexión cerrada"; }
                link = null;
                if (closed) return;
                if (moved) { moved = false; fails = 0; continue; }
                if (pause == 0) pause = (1000 << Math.Min(fails, 6)) * (800 + new Random().Next(400)) / 1000;
                if (fails++ == 0 || pause >= 30000) Log.Warn("Cuenta de Tailscale: " + why);
                // Con la red ya conocida se sigue trabajando mientras vuelve el servidor.
                if (map == null && why != error) { error = why; changed(); }
                wake.WaitOne(pause);
            }
        }

        volatile bool moved;
        /// <summary>Este equipo ha cambiado de red: la conexion que hubiera ya no vale.</summary>
        public void Moved() { moved = true; Http2 h = link; if (h != null) h.Dispose(); else moved = false; wake.Set(); }

        /// <summary>Vuelve a intentarlo ya, sin esperar su turno.</summary>
        public void Retry() { wake.Set(); }

        public void Dispose()
        {
            closed = true; Http2 h = link; if (h != null) h.Dispose();
            Socket s = connecting; if (s != null) s.Close();
            wake.Set(); tell.Set();
        }

        static void Check(Http2.Call c)
        {
            if (c.Status == 200) return;
            string said = Encoding.UTF8.GetString(c.All(65536, 10000)).Trim(); if (said.Length > 200) said = said.Substring(0, 200);
            string what = "Tailscale contesta " + c.Status + (said == "" ? "" : ": " + said);
            if (c.Status == 429 || c.Status == 503) throw new TailTrouble(what, Math.Min(Math.Max(c.RetryAfter, 5), 3600));
            throw new IOException(what);
        }

        // ------------------------------------------------------------ entrar

        volatile bool registered; bool renew; byte[] trying;

        static string Public(byte[] secret) { return TailBook.Key("nodekey", Curve25519.Public(secret)); }

        Dictionary<string, object> Register(Http2 h, byte[] node, byte[] old, string followup, bool leave, int patience)
        {
            var d = new Dictionary<string, object>();
            d["Version"] = Version; d["NodeKey"] = Public(node); if (old != null) d["OldNodeKey"] = Public(old);
            if (followup != "") d["Followup"] = followup;
            if (leave) d["Expiry"] = "1970-01-01T00:02:03Z"; // en el pasado: sale de la red
            d["Hostinfo"] = About();
            using (Http2.Call c = h.Send("POST", authority, "/machine/register", Public(node), Write(d)))
            {
                // Con followup no contesta hasta que el usuario inicie la sesion.
                while (!c.Answered(patience)) { if (followup == "" || closed) throw new IOException("Tailscale no contesta"); h.Ping(); }
                Check(c);
                Dictionary<string, object> r = Parse(c.All(4 << 20, AnswerMs)); string wrong = RelayWire.Text(r, "Error");
                if (wrong != "") throw new TailTrouble("Tailscale: " + wrong, 60);
                return r;
            }
        }

        // Da de alta este equipo, o vuelve a entrar con las claves de la ultima vez.
        void Enter(Http2 h)
        {
            link = h;
            if (renew || (me.Node == null && trying == null)) { renew = false; trying = Curve25519.NewPrivate(); page = ""; }
            byte[] node = trying ?? me.Node; bool fresh = node != me.Node;
            Dictionary<string, object> r;
            try { r = Register(h, node, fresh ? me.Node : me.Old, page, false, AnswerMs); }
            catch (TailTrouble) { page = ""; throw; } // esa pagina ya no sirve
            if (RelayWire.Flag(r, "NodeKeyExpired"))
            {
                if (fresh) throw new TailTrouble("Tailscale da por caducadas unas claves nuevas", 60);
                renew = true; return;
            }
            string url = RelayWire.Text(r, "AuthURL");
            if (url != "") { trying = node; map = null; error = ""; if (url != page) { page = url; Log.Info("Tailscale espera a que se inicie la sesión"); changed(); } return; }
            if (fresh) { me.Old = me.Node; me.Node = node; }
            me.Save(); trying = null; registered = true; page = "";
            Log.Info("Sesión de Tailscale iniciada");
            changed();
        }

        /// <summary>Saca este equipo de la cuenta y termina. Falso si no se ha podido avisar al servidor.</summary>
        public bool Leave(int timeoutMs)
        {
            Http2 h = link; byte[] node = me.Node; bool told = node == null;
            if (node != null && h != null && registered)
                try { Register(h, node, null, "", true, timeoutMs); told = true; Log.Info("Sesión de Tailscale cerrada"); } catch (IOException e) { Log.Warn("No se ha podido avisar a Tailscale: " + e.Message); }
            me.Node = me.Old = null; Dispose();
            return told;
        }

        // ------------------------------------------------------------ la red

        void Listen(Http2 h, byte[] node, ref int fails)
        {
            Dictionary<string, object> d = Question(node); d["KeepAlive"] = true; d["Stream"] = true;
            using (Http2.Call c = h.Send("POST", authority, "/machine/map", Public(node), Write(d)))
            {
                if (!c.Answered(AnswerMs)) throw new IOException("Tailscale no contesta");
                if (c.Status >= 400 && c.Status < 500 && c.Status != 429) registered = false; // lo han quitado de la cuenta: a entrar otra vez
                Check(c);
                link = h; dirty = true; tell.Set();
                var book = new TailBook(); TailMap now = null;
                while (true)
                {
                    int n = BitConverter.ToInt32(c.Take(4, SilenceMs), 0); if (n < 0 || n > MaxMap) throw new IOException("Mensaje no válido de Tailscale");
                    Dictionary<string, object> m = Parse(c.Take(n, SilenceMs));
                    if (m.Count == 0) throw new IOException("Tailscale ha contestado algo que no se entiende");
                    Dictionary<string, object> ping = TailBook.Part(m, "PingRequest"); if (ping != null) Answer(h, node, ping);
                    if (!RelayWire.Flag(m, "KeepAlive"))
                    {
                        now = book.Apply(m); fails = 0;
                        // Sin comprobar las firmas se estaria aceptando lo que esa opcion quiere impedir.
                        if (now.Locked) { map = null; throw new TailTrouble("Tu cuenta de Tailscale exige que los equipos estén firmados (Tailnet Lock), y Puente no lo admite. Puedes instalar Tailscale en Windows: Puente también lo usa.", 600); }
                        map = now; error = ""; changed();
                    }
                    if (now != null && (now.Expired || now.Until < DateTime.UtcNow)) { registered = false; renew = true; map = null; throw new IOException("Hay que volver a iniciar la sesión de Tailscale"); }
                }
            }
        }

        // De vez en cuando pregunta si sigue alguien aqui.
        readonly HashSet<string> pings = new HashSet<string>();
        void Answer(Http2 h, byte[] node, Dictionary<string, object> ping)
        {
            Uri u; string url = RelayWire.Text(ping, "URL");
            if (RelayWire.Text(ping, "Types") != "" || !RelayWire.Flag(ping, "URLIsNoise") || !Uri.TryCreate(url, UriKind.Absolute, out u) || !pings.Add(url)) return;
            ThreadPool.QueueUserWorkItem(delegate { try { using (Http2.Call c = h.Send("HEAD", authority, u.PathAndQuery, Public(node), null)) c.Answered(10000); } catch (IOException) { } });
        }

        // ------------------------------------------------------------ lo que se cuenta de este equipo

        List<KeyValuePair<Ep, int>> places = new List<KeyValuePair<Ep, int>>(); Dictionary<string, object> network = new Dictionary<string, object>();
        /// <summary>Por donde se llega a este equipo, y como es su red.</summary>
        public void Tell(List<KeyValuePair<Ep, int>> at, Dictionary<string, object> about) { lock (gate) { places = at; network = about; } dirty = true; tell.Set(); }

        Dictionary<string, object> Question(byte[] node)
        {
            var d = new Dictionary<string, object>(); d["Version"] = Version; d["NodeKey"] = Public(node); d["DiscoKey"] = TailBook.Key("discokey", disco); d["Hostinfo"] = About();
            lock (gate) { d["Endpoints"] = places.ConvertAll(p => p.Key.ToString()); d["EndpointTypes"] = places.ConvertAll(p => p.Value); }
            return d;
        }

        Dictionary<string, object> About()
        {
            var d = new Dictionary<string, object>();
            d["App"] = "Puente"; d["IPNVersion"] = "1.106.8-puente"; d["BackendLogID"] = me.Install; d["Hostname"] = name;
            d["OS"] = "windows"; d["OSVersion"] = "10.0." + Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuild", "0"); d["GoArch"] = "amd64";
            d["Userspace"] = true; d["NoLogsNoSupport"] = true;
            lock (gate) if (network.Count > 0) d["NetInfo"] = network;
            return d;
        }

        void Report()
        {
            while (true)
            {
                tell.WaitOne(dirty ? 5000 : Timeout.Infinite); if (closed) return;
                Http2 h = link; byte[] node = me.Node; if (h == null || node == null || !registered) { dirty = false; continue; } // al conectar se cuenta todo
                if (!dirty) continue;
                dirty = false;
                try
                {
                    Dictionary<string, object> d = Question(node); d["OmitPeers"] = true;
                    using (Http2.Call c = h.Send("POST", authority, "/machine/map", Public(node), Write(d))) { if (!c.Answered(AnswerMs)) throw new IOException("Tailscale no contesta"); Check(c); c.All(4 << 20, AnswerMs); }
                }
                catch (IOException e) { dirty = true; Log.Warn("No se ha podido contar a Tailscale dónde está este equipo: " + e.Message); }
            }
        }
    }
}
