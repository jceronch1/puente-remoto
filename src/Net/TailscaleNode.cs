// Tailscale dentro de Puente, para las redes donde no se puede abrir un camino directo: este equipo aparece en la cuenta del
// usuario como uno mas, sin instalar nada en Windows y sin ningun otro programa. Aqui se unen a Puente sus dos partes, la cuenta
// (TailControl.cs) y el trafico (TailNet.cs): lo que entra, lo que sale y la busqueda de los equipos por su numero.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Puente.App;

namespace Puente.Net
{
    public sealed class TailscaleNode : IDisposable
    {
        /// <summary>Como acaba el nombre de los equipos que entran en la cuenta con el Tailscale de Puente.</summary>
        public const string Suffix = "-puente";
        /// <summary>Solo para pruebas: el servidor de coordinacion que debe usar.</summary>
        public static string TestControl;
        /// <summary>Puerto de Puente en esa red, tanto para buscar como para conectar.</summary>
        public const int Port = 21900;
        const int CallMs = 12000, MaxPeers = 100;

        readonly Settings settings; readonly string folder, name; readonly bool router;
        readonly Action changed; readonly Action<Socket, IPAddress> arrived; readonly Func<byte[], byte[]> answer;
        readonly object gate = new object();
        readonly byte[] secret = Crypto.Random(16), disco = Curve25519.NewPrivate();
        readonly ManualResetEvent gone = new ManualResetEvent(false); // ya no usa su carpeta
        readonly TailscaleNode before;
        TcpListener near; TailIdentity me; TailAccount account; volatile TailNet net; byte[] key; PrivateDoor door; RouterPort mapped;
        volatile bool closed; string shown = "";

        /// <summary>Lo ultimo que se sabe de la red privada.</summary>
        public Tailnet Net { get; private set; }
        /// <summary>Pagina donde iniciar sesion, si hace falta.</summary>
        public string LoginUrl { get; private set; }
        public string Error { get; private set; }
        /// <summary>Puerto local por el que se sale a esa red, y su clave.</summary>
        public int Gate { get; private set; }
        public string Secret { get { return TailBook.Hex(secret); } }
        public bool Router { get { return router; } }
        /// <summary>Solo para pruebas: el trafico.</summary>
        internal TailNet Traffic { get { return net; } }

        /// <summary>
        /// arrived recibe cada conexion que llega y de que direccion; answer, cada pregunta de busqueda, y devuelve la respuesta
        /// o null. Se llaman desde hilos propios. before es el que habia antes, si se esta cerrando: usan la misma carpeta.
        /// </summary>
        public TailscaleNode(Settings settings, string name, bool router, TailscaleNode before, Action changed, Action<Socket, IPAddress> arrived, Func<byte[], byte[]> answer)
        {
            this.settings = settings; this.before = before; folder = Folder(settings); this.name = name; this.router = router; this.changed = changed; this.arrived = arrived; this.answer = answer;
            Net = new Tailnet { State = TailscaleState.Starting, Built = true }; LoginUrl = ""; Error = "";
            Util.Start("Tailscale propio", ThreadPriority.Normal, Start);
        }

        /// <summary>Es una pagina de inicio de sesion de Tailscale, y no otra cosa que abrir en el navegador.</summary>
        public static bool IsLogin(string url) { return url.StartsWith("https://login.tailscale.com/", StringComparison.Ordinal) || (TestControl != null && url.StartsWith(TestControl, StringComparison.Ordinal)); }

        /// <summary>Las licencias del codigo de Tailscale que se ha seguido para escribir esto.</summary>
        public static byte[] Licenses()
        {
            using (Stream s = typeof(TailscaleNode).Assembly.GetManifestResourceStream("LICENCIAS.txt")) { if (s == null) return new byte[0]; using (var m = new MemoryStream()) { s.CopyTo(m); return m.ToArray(); } }
        }

        static string Folder(Settings s) { return Path.Combine(s.Folder, @"tailscale\identidad"); }

        void Start()
        {
            if (before != null) before.gone.WaitOne(20000);
            lock (gate)
            {
                if (closed) return;
                Clean(settings.Folder);
                me = new TailIdentity(settings, folder);
                near = new TcpListener(IPAddress.Loopback, 0); near.ExclusiveAddressUse = true; near.Server.ReceiveBufferSize = 32 * 1024; near.Start(); Gate = ((IPEndPoint)near.LocalEndpoint).Port;
                account = new TailAccount(TestControl ?? TailAccount.Usual, me, name, Curve25519.Public(disco), Update);
            }
            Util.Start("Tailscale puerta", ThreadPriority.Normal, Accept);
            NetworkChange.NetworkAddressChanged += Moved;
            if (closed) NetworkChange.NetworkAddressChanged -= Moved;
        }

        /// <summary>Las versiones 1.0 y 1.1 usaban otro programa, PuenteRed.exe: quita lo que haya dejado aqui.</summary>
        static void Clean(string folder)
        {
            string old = Path.Combine(folder, "tailscale"); if (!Directory.Exists(old)) return;
            foreach (string f in Directory.GetFiles(old, "PuenteRed.*")) try { File.Delete(f); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        void Moved(object o, EventArgs e) { TailNet n = net; if (n != null) n.Moved(); }

        // Novedades de la cuenta: se entra en la red o se sale de ella, o ha cambiado quien hay.
        void Update()
        {
            TailNet old = null; PrivateDoor shut = null; RouterPort unmapped = null; TailMap m; string page, error;
            lock (gate)
            {
                if (closed) return;
                m = account.Map; page = account.Page; error = account.Error; byte[] node = me.Node; if (node == null) m = null;
                if (net != null && (m == null || !Util.Equal(node, key))) { old = net; shut = door; unmapped = mapped; net = null; door = null; mapped = null; }
                if (m != null && net == null)
                {
                    key = node; TailAccount a = account; var udp = new UdpPort(Host.HostServer.LoopbackOnly); var n = new TailNet(node, disco, udp, a.Tell); n.Relocated = a.Moved;
                    if (router) { RouterPort p = mapped = new RouterPort(udp.Port(false), "", n.Remeasure, true); n.Mapped = () => { Ep e; return TailBook.Place(p.Address, out e) ? e : new Ep(); }; }
                    TailPort front = n.Listen(Port); PrivateDoor d = door = new PrivateDoor(front, arrived);
                    front.Received = (from, b, size) => { if (!d.Receive(from, b, size)) Asked(front, from, b, size); };
                    net = n;
                }
                if (net != null) net.Use(m);
            }
            if (shut != null) shut.Dispose(); if (old != null) old.Dispose(); if (unmapped != null) unmapped.Dispose();

            var t = new Tailnet { Built = true, State = TailscaleState.Starting };
            if (m != null && m.Own != null && m.Approved)
            {
                t.State = TailscaleState.Running; t.Own = m.Own.ToString();
                foreach (TailPeer p in m.Peers) if (p.Online && p.System == "windows" && t.Peers.Count < MaxPeers) { t.Peers.Add(p.Own); t.Names.Add(p.Name); }
            }
            else if (m != null) { t.State = TailscaleState.NeedsLogin; t.Approval = !m.Approved; if (m.Own == null) error = "Tailscale no ha dado a este equipo ninguna dirección IPv4."; }
            else if (page != "") t.State = TailscaleState.NeedsLogin;
            else if (error != "") t.State = TailscaleState.Stopped;
            LoginUrl = IsLogin(page) ? page : ""; if (page != LoginUrl) error = "La página de inicio de sesión no es de Tailscale.";
            Error = error; Net = t;
            string now = t.State + "|" + t.Approval + "|" + t.Own + "|" + LoginUrl + "|" + Error + "|" + string.Join(",", t.Peers);
            lock (gate) { if (now == shown) return; if (!shown.StartsWith(t.State + "|", StringComparison.Ordinal)) Log.Info("Tailscale propio: " + t.State); shown = now; }
            changed();
        }

        // Alguien de la red busca un equipo.
        void Asked(TailPort front, Ep from, byte[] b, int size)
        {
            if (size > 64) return;
            byte[] question = ControlChannel.Part(b, 0, size);
            ThreadPool.QueueUserWorkItem(delegate { byte[] reply = answer(question); if (reply != null) front.Send(from, reply, reply.Length); });
        }

        /// <summary>El usuario quiere entrar: que no espere a que toque otro intento.</summary>
        public void Login() { TailAccount a = account; if (a != null) a.Retry(); }

        /// <summary>Lo mismo que Dispose, pero antes saca este equipo de la cuenta, y despues borra su identidad. No espera.</summary>
        public void Forget()
        {
            Util.Start("Tailscale se olvida", ThreadPriority.Normal, delegate
            {
                TailAccount a; lock (gate) a = account;
                if (a != null) a.Leave(6000);
                Close();
                try { Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                gone.Set();
            });
        }

        /// <summary>El servicio empieza con la identidad que ya tenia quien lo instala: no hay que iniciar sesion otra vez.</summary>
        internal static void CopyIdentity(Settings from, Settings to)
        {
            if (!Directory.Exists(Folder(from)) || Directory.Exists(Folder(to))) return;
            var i = new TailIdentity(from, Folder(from)); if (i.Node != null) i.SaveFor(to, Folder(to));
        }

        void Close()
        {
            TailNet n; TailAccount a; PrivateDoor d; RouterPort p;
            lock (gate) { if (closed) return; closed = true; n = net; a = account; d = door; p = mapped; net = null; Gate = 0; if (near != null) near.Stop(); }
            NetworkChange.NetworkAddressChanged -= Moved;
            if (a != null) a.Dispose(); if (d != null) d.Dispose(); if (n != null) n.Dispose(); if (p != null) p.Dispose();
        }

        public void Dispose() { Close(); gone.Set(); }

        // ------------------------------------------------------------ por donde salen los demas procesos de Puente

        internal static byte[] Take(Socket s, int n)
        {
            var b = new byte[n];
            for (int at = 0; at < n; ) { int c = s.Receive(b, at, n - at, SocketFlags.None); if (c <= 0) throw new IOException("Conexión cerrada"); at += c; }
            return b;
        }

        void Accept()
        {
            while (true)
            {
                Socket s;
                try { s = near.AcceptSocket(); } catch (SocketException) { if (closed) return; Thread.Sleep(100); continue; } catch (ObjectDisposedException) { return; } catch (InvalidOperationException) { return; }
                Util.Start("Tailscale sale", ThreadPriority.AboveNormal, delegate
                {
                    bool kept = false;
                    try
                    {
                        s.ReceiveTimeout = 5000; byte[] head = Take(s, 17);
                        if (!Util.Equal(ControlChannel.Part(head, 0, 16), secret)) return;
                        s.ReceiveTimeout = 0; s.NoDelay = true;
                        if (head[16] == 'D') kept = Join(s); else if (head[16] == 'U') Relay(s);
                    }
                    catch (SocketException) { }
                    catch (IOException) { }
                    catch (ObjectDisposedException) { }
                    finally { if (!kept) s.Close(); }
                });
            }
        }

        // Conecta con el Puente de otro equipo.
        bool Join(Socket s)
        {
            string at = Encoding.ASCII.GetString(Take(s, Take(s, 1)[0])), why; Ep to; TailNet n = net; UdpLink l = null;
            if (n == null) why = "no está en marcha"; else if (!TailBook.Place(at, out to)) why = "dirección no válida";
            else { l = PrivateDoor.Call(n.Listen(0), to, CallMs, () => closed || (s.Poll(0, SelectMode.SelectRead) && s.Available == 0)); why = at + " no contesta"; }
            if (l == null) { byte[] t = Encoding.UTF8.GetBytes(why), b = new byte[3 + t.Length]; b[0] = 1; b[1] = (byte)t.Length; Buffer.BlockCopy(t, 0, b, 3, t.Length); s.Send(b); return false; }
            s.Send(new byte[1]); l.Bridge(s);
            return true;
        }

        // Un puerto UDP para preguntar a los demas equipos.
        void Relay(Socket s)
        {
            TailNet n = net; if (n == null) return;
            using (TailPort p = n.Listen(0))
            {
                p.Received = delegate(Ep from, byte[] b, int size)
                {
                    byte[] who = Encoding.ASCII.GetBytes(from.ToString()), f = new byte[3 + who.Length + size]; int all = f.Length - 2; f[0] = (byte)all; f[1] = (byte)(all >> 8); f[2] = (byte)who.Length;
                    Buffer.BlockCopy(who, 0, f, 3, who.Length); Buffer.BlockCopy(b, 0, f, 3 + who.Length, size);
                    try { lock (s) if (s.Poll(0, SelectMode.SelectWrite)) s.Send(f); } catch (SocketException) { } catch (ObjectDisposedException) { } // si no lo lee, se pierde
                };
                while (true)
                {
                    byte[] size = Take(s, 2), f = Take(s, size[0] | size[1] << 8); Ep to; if (f.Length < 1 || f.Length < 1 + f[0]) return;
                    if (!TailBook.Place(Encoding.ASCII.GetString(f, 1, f[0]), out to)) continue;
                    byte[] data = ControlChannel.Part(f, 1 + f[0], f.Length - 1 - f[0]); p.Send(to, data, data.Length);
                }
            }
        }
    }
    /// <summary>
    /// Salida a la red privada por el Tailscale de Puente. Puede tenerlo este mismo proceso o el servicio: basta con saber su
    /// puerto local y su clave.
    /// </summary>
    public sealed class TailscaleGate
    {
        readonly int port; readonly byte[] secret;
        public TailscaleGate(int port, string secret)
        {
            this.port = port; this.secret = new byte[secret.Length / 2];
            for (int i = 0; i < this.secret.Length; i++) this.secret[i] = Convert.ToByte(secret.Substring(2 * i, 2), 16);
        }
        public bool Same(int port, string secret) { return this.port == port && BitConverter.ToString(this.secret).Replace("-", "").ToLowerInvariant() == secret; }

        Socket Knock(char kind, byte[] more)
        {
            var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                s.NoDelay = true; s.Connect(IPAddress.Loopback, port);
                var b = new byte[17 + more.Length]; Buffer.BlockCopy(secret, 0, b, 0, 16); b[16] = (byte)kind; Buffer.BlockCopy(more, 0, b, 17, more.Length);
                s.Send(b);
                return s;
            }
            catch { s.Close(); throw; }
        }

        static byte[] Text(string t) { byte[] b = Encoding.ASCII.GetBytes(t), c = new byte[b.Length + 1]; c[0] = (byte)b.Length; Buffer.BlockCopy(b, 0, c, 1, b.Length); return c; }

        /// <summary>Conecta con un equipo de esa red.</summary>
        public Socket Connect(IPEndPoint to, int timeoutMs, Func<bool> cancelled)
        {
            Socket s = Knock('D', Text(to.ToString()));
            try
            {
                double limit = Clock.Ms + timeoutMs;
                while (!s.Poll(50000, SelectMode.SelectRead))
                {
                    if (cancelled != null && cancelled()) throw new SocketException((int)SocketError.OperationAborted);
                    if (Clock.Ms > limit) throw new SocketException((int)SocketError.TimedOut);
                }
                s.ReceiveTimeout = 5000;
                if (TailscaleNode.Take(s, 1)[0] != 0)
                {
                    byte[] n = TailscaleNode.Take(s, 2); string why = Encoding.UTF8.GetString(TailscaleNode.Take(s, n[0] | n[1] << 8));
                    Log.Warn("Por Tailscale: " + why);
                    throw new SocketException((int)(why.Contains("refused") ? SocketError.ConnectionRefused : SocketError.HostUnreachable));
                }
                s.ReceiveTimeout = 0;
                return s;
            }
            catch (IOException) { s.Close(); throw new SocketException((int)SocketError.ConnectionReset); }
            catch { s.Close(); throw; }
        }

        /// <summary>Un puerto UDP de esa red. got recibe de quien y que, en un hilo propio. Se cierra cerrando lo que devuelve.</summary>
        public Asker Ask(Action<IPAddress, byte[]> got) { return new Asker(Knock('U', new byte[0]), got); }

        public sealed class Asker : IDisposable
        {
            readonly Socket socket;
            internal Asker(Socket s, Action<IPAddress, byte[]> got)
            {
                socket = s;
                Util.Start("Tailscale busca", ThreadPriority.Normal, delegate
                {
                    try
                    {
                        while (true)
                        {
                            byte[] n = TailscaleNode.Take(s, 2), frame = TailscaleNode.Take(s, n[0] | n[1] << 8); IPAddress from;
                            string who = Encoding.ASCII.GetString(frame, 1, frame[0]); int colon = who.LastIndexOf(':');
                            var data = new byte[frame.Length - 1 - frame[0]]; Buffer.BlockCopy(frame, 1 + frame[0], data, 0, data.Length);
                            if (colon > 0 && IPAddress.TryParse(who.Substring(0, colon).Trim('[', ']'), out from)) got(from, data);
                        }
                    }
                    catch (SocketException) { }
                    catch (IOException) { }
                    catch (ObjectDisposedException) { }
                });
            }
            public void Send(IPEndPoint to, byte[] data, int size)
            {
                byte[] who = Text(to.ToString()), b = new byte[2 + who.Length + size]; int n = who.Length + size;
                b[0] = (byte)n; b[1] = (byte)(n >> 8); Buffer.BlockCopy(who, 0, b, 2, who.Length); Buffer.BlockCopy(data, 0, b, 2 + who.Length, size);
                try { lock (this) socket.Send(b); } catch (SocketException) { } catch (ObjectDisposedException) { }
            }
            public void Dispose() { socket.Close(); }
        }
    }
}
