// Cliente del visor: conecta, vuelve a conectar si se corta y reparte los mensajes.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Puente.Audio;
using Puente.Net;
using Puente.Shared;

namespace Puente.Viewer
{
    public enum Phase { Connecting, Checking, Waiting, Active, Reconnecting, Ended }

    public sealed class RemoteClient : IDisposable
    {
        const double SilenceMs = 8000, GiveUpMs = 15 * 60000;
        static readonly int[] retryMs = { 0, 250, 500, 1000, 2000, 4000, 8000, 10000 };

        public sealed class Access
        {
            public string Address = "";
            public string Password = "";
            public int DefaultPort = 21900;
            public string Relay = "", RelayKey = "";
            /// <summary>Buscarlo tambien por Internet por su numero, sin servidor.</summary>
            public bool Internet;
            public byte[] Tag;
            /// <summary>Otras direcciones suyas, por si en la principal no contesta (por ejemplo, porque estamos fuera de casa).</summary>
            public List<string> Others = new List<string>();
            /// <summary>Lo busca en esta red, por si ha cambiado de direccion. Devuelve null si no esta.</summary>
            public Func<string> Locate;
            /// <summary>Busca en esta red el equipo con ese numero. Devuelve su direccion, o null si no esta.</summary>
            public Func<string, string> Find = Discovery.Find;
        }

        readonly Access access;
        readonly VideoPlayer player; // null si solo se quieren los archivos
        readonly byte[] key = Crypto.Random(8);
        readonly object gate = new object();
        readonly Thread thread;
        ViewOptions options;
        Channel channel;
        AudioPlayer audio;
        ClipboardSync clipboard;
        volatile bool stopping;
        bool everActive, ended, closedByHost;
        string closeReason;
        string working, located; // la direccion que funciono la ultima vez y la encontrada en esta red
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        double rtt = -1, lastTrip = -1, offsetRtt = double.MaxValue;
        long lastReceived; double lastRateAt;

        public Phase Phase { get; private set; }
        public string Detail { get; private set; }
        public HostInfo Host { get; private set; }
        public byte[] HostTag { get; private set; }
        public string RouteText { get; private set; }
        public bool Relayed { get; private set; }
        public List<ScreenInfo> Screens { get; private set; }
        public int CurrentScreen { get; private set; }
        public HostStatus Status { get; private set; }
        /// <summary>Lo que ha dicho el otro equipo al cambiar de estado; casi siempre, nada.</summary>
        public string StatusText { get; private set; }
        /// <summary>El primer intento fallo por la contrasena: conviene pedirla otra vez.</summary>
        public bool PasswordRejected { get; private set; }
        /// <summary>En esa direccion contesta un equipo distinto del guardado.</summary>
        public bool DifferentHost { get; private set; }
        /// <summary>No ha contestado nadie: quiza este apagado.</summary>
        public bool Unreachable { get; private set; }
        /// <summary>Que se puede activar para llegar a el, si no se ha encontrado.</summary>
        public Advice Advice { get; private set; }
        /// <summary>Direccion actual: puede haber cambiado si se ha localizado el equipo en otra.</summary>
        public string Address { get { return access.Address; } }
        public FileClient Files { get; private set; }
        public VideoPlayer Player { get { return player; } }
        public ViewOptions Options { get { return options; } }
        /// <summary>Conexion solo para copiar archivos: ni se ve la pantalla del otro equipo ni se le quita a quien la este viendo.</summary>
        public bool FilesOnly { get { return player == null; } }
        /// <summary>Retardo de ida y vuelta en ms; -1 si aun no se ha medido.</summary>
        public double Rtt { get { return rtt; } }
        public void ResetRtt() { rtt = -1; }
        public int AudioBufferMs { get { AudioPlayer a = audio; return a == null ? 0 : a.BufferedMs; } }

        // Pueden llegar desde cualquier hilo.
        public event Action Changed;
        public event Action<CursorImage> CursorShape;
        public event Action<bool, int, int> CursorMoved;

        public RemoteClient(Access access, ViewOptions options, VideoPlayer player)
        {
            this.access = access; this.options = options; this.player = player;
            Detail = ""; RouteText = ""; StatusText = ""; Screens = new List<ScreenInfo>();
            Files = new FileClient();
            if (player != null) { player.Ack = SendAck; player.NeedKey = delegate { Post(Packet.Create(Msg.NeedKey)); }; }
            else { options.Audio = options.Clipboard = false; options.Fps = 5; options.Quality = QualityMode.Light; } // lo que haria un equipo con una version anterior
            thread = Util.Start("Conexión", ThreadPriority.Normal, Run);
        }

        void Set(Phase p, string detail) { Phase = p; Detail = detail; Raise(); }
        void Raise() { Action h = Changed; if (h != null) h(); }

        // ------------------------------------------------------------ conexion

        void Run()
        {
            int attempt = 0; double lostAt = 0;
            while (!stopping)
            {
                Set(everActive ? Phase.Reconnecting : Phase.Connecting, everActive ? closeReason ?? "" : "");
                string failure = null; bool final = false;
                Unreachable = false; Advice = Advice.None;
                try
                {
                    Channel ch = Connect();
                    lock (gate) channel = ch;
                    attempt = Converse(ch) ? 0 : attempt;
                    failure = closeReason;
                    if (closedByHost) final = true;
                }
                catch (AuthException e)
                {
                    failure = e.Message;
                    PasswordRejected = e.Status == AuthStatus.WrongPassword;
                    final = !everActive || (e.Status != AuthStatus.Locked && e.Status != AuthStatus.Busy);
                    if (everActive && PasswordRejected) failure = "La contraseña del otro equipo ha cambiado.";
                }
                catch (SocketException e)
                {
                    failure = NetText.Describe(e); Unreachable = e.SocketErrorCode != SocketError.ConnectionRefused;
                    // Guardado por su direccion, pero se sabe su numero: con el se le puede buscar fuera de aqui.
                    if (!access.Internet && access.Relay == "" && access.Others.Exists(IsNumber)) Advice = Advice.Internet;
                }
                catch (Exception e)
                {
                    failure = e.Message;
                    DifferentHost = e is OtherHostException;
                    Unreachable = e is RelayException; // no aparece por su numero
                    if (Unreachable) Advice = ((RelayException)e).Advice;
                    if (!(e is IOException) && !(e is InvalidDataException) && !(e is RelayException) && !(e is OldVersionException) && !(e is OtherHostException) && !(e is FormatException) && !(e is ObjectDisposedException)) Log.Error("Conexión", e);
                    if (e is FormatException) final = true;
                }
                finally { Drop(); }

                if (stopping) break;
                closeReason = failure;
                if (final || !everActive) { End(failure ?? "Conexión terminada"); return; }
                if (lostAt == 0 || attempt == 0) lostAt = Clock.Ms;
                if (Clock.Ms - lostAt > GiveUpMs) { End(failure); return; }
                Set(Phase.Reconnecting, failure ?? "");
                wake.WaitOne(retryMs[Math.Min(attempt++, retryMs.Length - 1)]);
            }
            End("");
        }

        /// <summary>Durante una reconexion, prueba ya sin esperar al siguiente turno.</summary>
        public void RetryNow() { wake.Set(); }

        static bool IsNumber(string address) { try { return Target.Parse(address, 1).Id != null; } catch (FormatException) { return false; } }

        const string ByInternet = "internet"; // en lugar de una direccion: buscar su numero en la red publica
        static readonly Func<string> byInternet = () => ByInternet;

        /// <summary>Un sitio donde buscarlo y cuanto esperar para empezar, por si antes contesta en el anterior (ms).</summary>
        sealed class Place { public int Wait; public Func<string> Where; public Place(int wait, Func<string> where) { Wait = wait; Where = where; } }

        List<Place> Places()
        {
            var l = new List<Place>();
            List<string> direct = access.Others.FindAll(x => !IsNumber(x));
            string number = IsNumber(access.Address) ? Target.Parse(access.Address, 1).Id : access.Others.Find(IsNumber);
            bool internet = access.Internet && number != null;
            if (working != null) l.Add(new Place(0, () => working));
            if (IsNumber(access.Address))
            {
                // Un numero: a la vez en esta red y donde estuvo antes, y casi enseguida a traves del servidor, que ademas es
                // quien sabe explicar por que no se llega.
                l.Add(new Place(0, () => access.Find(number)));
                foreach (string o in direct) { string a = o; l.Add(new Place(150, () => a)); }
                if (access.Relay != "" || !internet) l.Insert(Math.Min(l.Count, working != null ? 3 : 2), new Place(direct.Count > 0 ? 300 : 450, () => access.Address));
                if (internet) l.Insert(Math.Min(l.Count, working != null ? 3 : 2), new Place(300, byInternet));
                if (access.Locate != null) l.Add(new Place(150, access.Locate));
                return l;
            }
            // Una direccion: donde estaba la ultima vez, la guardada, donde este ahora en esta red (el router puede haberle dado
            // otra direccion, y la suya a otro) y las demas que dio el mismo.
            l.Add(new Place(600, () => access.Address));
            if (number != null || access.Locate != null) l.Add(new Place(600, () => located = (number == null ? null : access.Find(number)) ?? (access.Locate == null ? null : access.Locate())));
            foreach (string o in direct) { string a = o; l.Add(new Place(600, () => a)); }
            if (number != null && access.Relay != "") l.Add(new Place(600, () => number));
            if (internet) l.Add(new Place(600, byInternet));
            return l;
        }

        /// <summary>
        /// Prueba cada direccion un poco despues de la anterior, o en cuanto esta falla, y se queda con la primera donde
        /// contesta el equipo buscado. Asi uno guardado funciona igual en casa que fuera.
        /// </summary>
        Channel Connect()
        {
            List<Place> places = Places();
            var gate = new object(); var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ready = new Queue<KeyValuePair<string, List<Route>>>();
            int next = 0, pending = 0; double last = 0; bool over = false; string doing = "";
            // Si nada funciona, que contar: lo que ha pasado con quien contestaba en su direccion; si no contestaba nadie, lo que dice
            // haberlo buscado por Internet, que explica que comprobar; si no, lo de su direccion o su servidor, y si no, lo demas.
            Exception answered = null, sought = null, main = null, other = null;
            try
            {
                while (true)
                {
                    KeyValuePair<string, List<Route>> got; bool more;
                    lock (gate)
                    {
                        while (ready.Count == 0)
                        {
                            if (stopping) throw new ObjectDisposedException("RemoteClient");
                            if (next == places.Count && pending == 0) throw answered ?? sought ?? main ?? other ?? new SocketException((int)SocketError.TimedOut);
                            if (next < places.Count && (pending == 0 || Clock.Ms >= last + places[next].Wait))
                            {
                                Func<string> place = places[next++].Where; pending++; last = Clock.Ms;
                                if (place == byInternet && !everActive) Set(Phase.Connecting, doing = "Buscándolo en esta red y por Internet…");
                                Util.Start("Camino", ThreadPriority.Normal, delegate
                                {
                                    string at = null; List<Route> r = null; Exception error = null;
                                    try
                                    {
                                        at = place();
                                        lock (gate) if (at != null && !tried.Add(at)) at = null;
                                        Func<bool> cancelled = () => stopping || over;
                                        if (at == ByInternet) r = RouteFinder.Internet(IsNumber(access.Address) ? Target.Parse(access.Address, 1).Id : access.Others.Find(IsNumber), access.Tag, cancelled);
                                        else if (at != null) r = RouteFinder.Open(Target.Parse(at, access.DefaultPort), access.Relay, access.RelayKey, access.Tag, cancelled);
                                    }
                                    catch (Exception e) { error = e; }
                                    lock (gate)
                                    {
                                        pending--;
                                        if (r != null && over) CloseAll(r); else if (r != null) ready.Enqueue(new KeyValuePair<string, List<Route>>(at, r));
                                        if (error is OldVersionException) answered = error;
                                        else if (error != null) { if (at == ByInternet && access.Relay == "") sought = error; else if (at == access.Address) main = error; else other = other ?? error; }
                                        Monitor.PulseAll(gate);
                                    }
                                });
                                continue;
                            }
                            Monitor.Wait(gate, next < places.Count ? (int)Util.Clamp(last + places[next].Wait - Clock.Ms, 1, 200) : 200);
                        }
                        got = ready.Dequeue(); more = pending > 0 || ready.Count > 0 || next < places.Count;
                    }
                    try
                    {
                        Channel ch = Greet(got.Value, more);
                        working = got.Key;
                        // La nueva sustituye a la guardada solo si las dos son de una red local: las demas haran falta fuera, y la de
                        // Tailscale, si es por la que se le ha encontrado, la da el mismo al entrar.
                        if (got.Key == located && !IsNumber(access.Address) && Discovery.IsLan(access.Address) && Discovery.IsLan(located)) access.Address = located;
                        return ch;
                    }
                    catch (Exception e)
                    {
                        if (stopping || e is AuthException) throw; // una contrasena rechazada no mejora por otro camino
                        lock (gate) if (got.Key == access.Address) answered = answered ?? e; else other = other ?? e;
                        if (!everActive) Set(Phase.Connecting, doing);
                    }
                }
            }
            finally { lock (gate) { over = true; foreach (KeyValuePair<string, List<Route>> r in ready) CloseAll(r.Value); } }
        }

        static void CloseAll(List<Route> routes) { foreach (Route r in routes) r.Socket.Close(); }

        // Se identifica ante el equipo por el mejor de los caminos abiertos hasta esa direccion.
        Channel Greet(List<Route> routes, bool more)
        {
            Exception last = null;
            Channel result = null;
            foreach (Route r in routes)
            {
                if (result != null) { r.Socket.Close(); continue; }
                try
                {
                    if (stopping) throw new ObjectDisposedException("RemoteClient");
                    if (!everActive) Set(Phase.Checking, "");
                    r.Socket.ReceiveTimeout = more ? 7000 : 20000; r.Socket.SendTimeout = 20000; r.Socket.NoDelay = true;
                    byte[] tag;
                    SessionKeys k = Handshake.Connect(r.Socket, access.Password, r.ExpectedTag, out tag);
                    HostTag = tag; RouteText = r.Text; Relayed = r.Relayed;
                    result = new Channel(r.Socket, k.ToHost, k.ToViewer);
                }
                catch (Exception e)
                {
                    r.Socket.Close();
                    last = e;
                    if (e is AuthException) { CloseAll(routes); throw; }
                }
            }
            if (result == null) throw last;
            return result;
        }

        // Mantiene viva la conversacion hasta que se corta. Devuelve verdadero si se llego a entrar.
        bool Converse(Channel ch)
        {
            var closed = new ManualResetEvent(false);
            closedByHost = false; closeReason = null; active = false; offsetRtt = double.MaxValue;
            if (player != null) player.Reset();
            ch.Start("Visor", OnMessage, delegate(string why) { if (closeReason == null) closeReason = why; closed.Set(); });

            var p = Packet.Create(Msg.Start);
            p.Str(Environment.MachineName).U8(FilesOnly ? 5 : 1);
            options.Write(p);
            if (FilesOnly) p.Raw(key, 0, 8);
            ch.Send(Lane.Control, p);

            // Los primeros avisos van seguidos: el otro extremo necesita saber pronto el retardo para elegir la calidad.
            lastTrip = -1;
            int interval = 60, sent = 0;
            while (!closed.WaitOne(interval))
            {
                if (stopping) { ch.Close(); break; }
                var ping = Packet.Create(Msg.Ping, 32);
                ping.F64(Clock.Ms).F64(lastTrip);
                ch.Send(Lane.Control, ping);
                sent++;
                interval = sent < 6 ? 60 : sent < 12 ? 250 : 1000;
                if (Clock.Ms - ch.LastReceive > SilenceMs) { closeReason = "El otro equipo ha dejado de responder."; ch.Close(); }
            }
            return active;
        }
        bool active;

        void Drop()
        {
            Channel ch;
            lock (gate) { ch = channel; channel = null; }
            Files.Detach();
            if (clipboard != null) { clipboard.Dispose(); clipboard = null; }
            if (audio != null) { audio.Dispose(); audio = null; }
            if (ch != null) ch.Dispose();
        }

        void End(string why)
        {
            if (ended) return;
            ended = true;
            Set(Phase.Ended, why ?? "");
        }

        // ------------------------------------------------------------ mensajes recibidos

        void OnMessage(Packet p)
        {
            switch (p.Type)
            {
                case Msg.Display: if (player != null) player.Post(p); break;
                case Msg.Video: case Msg.Exact: if (player != null) player.Post(p); else { Reader r = p.Read(); r.U8(); SendAck(r.U32(), 0); } break;
                case Msg.CursorMove: { Reader r = p.Read(); bool v = r.Bool(); int x = r.I32(), y = r.I32(); Action<bool, int, int> h = CursorMoved; if (h != null) h(v, x, y); break; }
                case Msg.CursorShape: { Action<CursorImage> h = CursorShape; if (h != null) h(CursorImage.From(p.Read())); break; }
                case Msg.Pong: OnPong(p.Read()); break;
                case Msg.Audio: if (audio != null) audio.Add(p.Read()); break;
                case Msg.Clipboard: if (clipboard != null) clipboard.Receive(p); break;
                case Msg.FileReply: case Msg.FileData: Files.Handle(p); break;
                case Msg.Welcome: OnWelcome(HostInfo.Read(p.Read())); break;
                case Msg.Monitors: { int current; Screens = ScreenInfo.ReadList(p.Read(), out current); CurrentScreen = current; Raise(); break; }
                case Msg.Status:
                {
                    Reader r = p.Read(); var s = (HostStatus)r.U8();
                    StatusText = r.Str(512); Status = s;
                    if (s == HostStatus.AwaitingApproval) Set(Phase.Waiting, ""); else Raise();
                    break;
                }
                case Msg.Bye: OnBye((ByeReason)p.Read().U8()); break;
            }
        }

        void OnWelcome(HostInfo h)
        {
            Host = h; everActive = active = true; Status = HostStatus.Normal;
            lock (gate) if (channel != null) Files.Attach(channel); // antes de entrar no atiende a nadie
            ApplyExtras();
            Set(Phase.Active, "");
        }

        void ApplyExtras()
        {
            lock (gate)
            {
                if (channel == null || Host == null) return;
                bool wantAudio = options.Audio && (Host.Permissions & Allow.Audio) != 0;
                if (wantAudio && audio == null) audio = new AudioPlayer();
                if (audio != null) audio.Muted = !wantAudio;
                bool wantClip = options.Clipboard && (Host.Permissions & Allow.Clipboard) != 0;
                if (wantClip && clipboard == null) clipboard = new ClipboardSync(channel, true);
                else if (!wantClip && clipboard != null) { clipboard.Dispose(); clipboard = null; }
            }
        }

        void OnBye(ByeReason why)
        {
            // Si el equipo se apaga o se reinicia, se sigue intentando: volvera.
            closedByHost = why != ByeReason.ShuttingDown;
            closeReason = why == ByeReason.Replaced ? "Otro visor se ha conectado a ese equipo."
                : why == ByeReason.Rejected ? "En el otro equipo no han aceptado la conexión."
                : why == ByeReason.ShuttingDown ? "El otro equipo se está apagando o reiniciando."
                : why == ByeReason.NoFiles ? "En el otro equipo están desactivados los archivos. Se activan allí, en los ajustes de Puente, en «Acceso a este equipo»."
                : "Han terminado la sesión desde el otro equipo.";
        }

        void OnPong(Reader r)
        {
            double sent = r.F64(), remote = r.F64(), now = Clock.Ms, trip = now - sent;
            lastTrip = trip;
            rtt = rtt < 0 ? trip : rtt * 0.5 + trip * 0.5;
            // La muestra con menos retardo es la que mejor alinea los dos relojes.
            offsetRtt *= 1.02;
            Files.Rtt = (int)Math.Min(offsetRtt, trip);
            if (trip <= offsetRtt) { offsetRtt = trip; if (player != null) player.ClockOffset = remote + trip / 2 - now; }
        }

        // ------------------------------------------------------------ envio

        void Post(Packet p) { Channel c; lock (gate) c = channel; if (c == null) p.Dispose(); else c.Send(Lane.Control, p); }

        void SendAck(uint seq, double held)
        {
            var p = Packet.Create(Msg.Ack, 16);
            p.U32(seq).U16(Util.Clamp((int)(held * 20), 0, 65535));
            Post(p);
        }

        public bool CanControl { get { return Phase == Phase.Active && player != null && Host != null && (Host.Permissions & Allow.Control) != 0; } }

        public void MouseMove(int x, int y)
        {
            if (!CanControl) return;
            var p = Packet.Create(Msg.MouseMove, 16); p.I32(x).I32(y);
            Channel c; lock (gate) c = channel;
            if (c == null) p.Dispose(); else c.SendLatest(Lane.Control, p);
        }
        public void MouseButton(int button, bool down, int x, int y) { if (CanControl) Post(Packet.Create(Msg.MouseButton, 32).U8(button).Bool(down).I32(x).I32(y)); }
        public void Wheel(int vertical, int horizontal) { if (CanControl) Post(Packet.Create(Msg.Wheel, 16).I32(vertical).I32(horizontal)); }
        public void Key(int vk, int scan, int flags, int locks) { if (CanControl) Post(Packet.Create(Msg.Key, 16).U8(vk).U16(scan).U8(flags).U8(locks)); }
        public void Text(string s) { if (CanControl) Post(Packet.Create(Msg.Text, 64).Str(s)); }
        public void ReleaseKeys() { if (CanControl) Post(Packet.Create(Msg.ReleaseKeys, 8)); }
        public void Command(HostCommand c) { if (CanControl) Post(Packet.Create(Msg.Command, 8).U8((int)c)); }

        public void SetOptions(ViewOptions o)
        {
            options = o;
            if (Phase != Phase.Active) return;
            var p = Packet.Create(Msg.Options); o.Write(p); Post(p);
            ApplyExtras();
        }

        /// <summary>Megabits por segundo recibidos desde la ultima consulta.</summary>
        public double TakeRate()
        {
            Channel c; lock (gate) c = channel;
            if (c == null) return 0;
            double now = Clock.Ms; long n = c.BytesReceived;
            double r = lastRateAt > 0 && n >= lastReceived ? (n - lastReceived) * 8 / 1000.0 / Math.Max(1, now - lastRateAt) : 0;
            lastReceived = n; lastRateAt = now;
            return r;
        }

        public void Dispose()
        {
            stopping = true;
            wake.Set();
            Channel c; lock (gate) c = channel;
            if (c != null) { c.Flush(200); c.Close(); }
            if (Thread.CurrentThread != thread) thread.Join(3000);
            Files.Dispose();
        }
    }
}
