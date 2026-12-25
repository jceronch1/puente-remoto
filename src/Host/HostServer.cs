// Equipo controlado: escucha conexiones, comprueba contrasenas y mantiene la sesion activa.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using Microsoft.Win32;
using Puente.App;
using Puente.Native;
using Puente.Net;

namespace Puente.Host
{
    /// <summary>Frena a quien prueba contrasenas: cinco fallos y a esperar, cada vez el doble.</summary>
    public sealed class Guard
    {
        sealed class Entry { public int Fails; public double Until, Last; }
        const int Free = 5;
        const double FirstMs = 30000, MaxMs = 3600000;
        readonly Dictionary<string, Entry> entries = new Dictionary<string, Entry>();
        int sinceRenewal;

        /// <summary>En IPv6 cuenta la red /64, porque un solo equipo dispone de toda ella.</summary>
        public static string KeyOf(IPAddress a)
        {
            if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
            if (a.AddressFamily != AddressFamily.InterNetworkV6) return a.ToString();
            byte[] b = a.GetAddressBytes();
            return BitConverter.ToString(b, 0, 8);
        }

        public int LockedFor(string key)
        {
            lock (entries)
            {
                Entry e;
                if (!entries.TryGetValue(key, out e)) return 0;
                double left = e.Until - Clock.Ms;
                return left > 0 ? (int)Math.Ceiling(left / 1000) : 0;
            }
        }

        /// <summary>Apunta un fallo. Devuelve verdadero si conviene cambiar la contrasena temporal.</summary>
        public bool Failed(string key)
        {
            lock (entries)
            {
                double now = Clock.Ms;
                if (entries.Count > 5000) entries.Clear();
                Entry e;
                if (!entries.TryGetValue(key, out e) || now - e.Last > 2 * MaxMs) entries[key] = e = new Entry();
                e.Last = now; e.Fails++;
                if (e.Fails >= Free) e.Until = now + Math.Min(MaxMs, FirstMs * Math.Pow(2, e.Fails - Free));
                if (++sinceRenewal < 10) return false;
                sinceRenewal = 0;
                return true;
            }
        }

        public void Succeeded(string key) { lock (entries) { entries.Remove(key); sinceRenewal = 0; } }
    }

    public sealed class HostServer : IDisposable
    {
        const int MaxPending = 8, MaxPendingPerAddress = 3, MaxCopying = 8;

        /// <summary>Solo para pruebas: escuchar unicamente dentro de este equipo.</summary>
        public static bool LoopbackOnly;

        public readonly Settings Settings;
        public readonly bool Service;
        readonly object gate = new object();
        readonly Guard guard = new Guard();
        Socket listener;
        Discovery.Responder responder;
        RelayHost relay;
        RouterPort router;
        InternetHost internet;
        TailscaleNode tail, tailBefore;
        RelayServer hub;       // el servidor, si lo es este equipo
        RouterPort hubRouter;
        string hubKey = "";
        Timer retry;
        int attempts;
        Verifier temporary;
        HostSession session; // la que ve la pantalla: solo una
        readonly List<HostSession> copying = new List<HostSession>(); // las que solo copian archivos, de la mas antigua a la mas nueva
        readonly Dictionary<string, int> pending = new Dictionary<string, int>();
        int pendingTotal;
        volatile bool stopping;

        public string TemporaryPassword { get; private set; }
        public string Error { get; private set; }
        public int Port { get; private set; }
        /// <summary>La que ve la pantalla, o null.</summary>
        public HostSession Session { get { lock (gate) return session; } }
        /// <summary>Todas: primero la que ve la pantalla, si la hay, y despues las que solo copian archivos.</summary>
        public List<HostSession> Sessions { get { lock (gate) { var l = new List<HostSession>(copying); if (session != null) l.Insert(0, session); return l; } } }
        public RelayHost Relay { get { return relay; } }
        public RouterPort Router { get { return router; } }
        /// <summary>Como se deja encontrar por Internet sin servidor; null si no esta activado.</summary>
        public InternetHost Internet { get { return internet; } }
        /// <summary>El Tailscale que lleva Puente dentro; null si no se usa.</summary>
        public TailscaleNode Tail { get { return tail; } }
        /// <summary>El servidor que hay en este equipo y su puerto en el router; null si no lo es o no ha podido arrancar.</summary>
        public RelayServer Hub { get { return hub; } }
        public RouterPort HubRouter { get { return hubRouter; } }
        public string HubError { get; private set; }
        /// <summary>Algo ha cambiado (sesion, contrasena, errores). Puede llegar desde cualquier hilo.</summary>
        public event Action Changed;
        /// <summary>Pregunta a quien esta delante si acepta la conexion. Se llama en un hilo propio.</summary>
        public Func<HostSession, bool> Approver;

        public HostServer(Settings settings, bool service)
        {
            Settings = settings; Service = service; HubError = "";
            Renew();
        }

        void Raise() { Action h = Changed; if (h != null) h(); }

        // ------------------------------------------------------------ arranque y parada

        /// <summary>Aplica los ajustes actuales: abre o cierra el puerto, el descubrimiento y el servidor.</summary>
        public void Apply()
        {
            lock (gate)
            {
                CloseListeners();
                Error = null; attempts = 0;
                if (!stopping) Listen();
            }
            if (!Settings.AccessEnabled) EndAll(ByeReason.Closed);
            Raise();
        }

        void EndAll(ByeReason why) { foreach (HostSession s in Sessions) s.End(why); }

        /// <summary>Echa a todos los que esten conectados.</summary>
        public void Disconnect() { EndAll(ByeReason.Closed); }

        /// <summary>Han cambiado los permisos: se aplican ya a quien este conectado.</summary>
        public void SettingsChanged() { foreach (HostSession s in Sessions) s.SettingsChanged(); }

        // Abre lo que falte. El puerto puede estar ocupado un momento (el Puente de un usuario mientras se instala el
        // servicio, un programa que se esta cerrando), asi que se vuelve a intentar solo, cada vez mas despacio.
        void Listen()
        {
            bool access = Settings.AccessEnabled, first = attempts == 0;
            if (access && listener == null)
            {
                try { Open(); Error = null; }
                catch (SocketException e) { Error = NetText.Describe(e); if (first) Log.Warn("No se puede escuchar en el puerto " + Settings.Port + ": " + e.Message); }
            }
            UpdateHub(first);
            UpdateRelay();
            UpdateRouter();
            UpdateInternet();
            UpdateTail();
            bool announce = access && (!LoopbackOnly || Discovery.TestPort != 0);
            if (announce && listener != null && responder == null) responder = Discovery.Announce(Settings, Port, first, null, (s, from) => Take(s, from, false));
            if ((!access || listener != null) && (!announce || responder != null) && (!Settings.ServerEnabled || hub != null)) return;
            int pause = Math.Min(2000 << Math.Min(attempts++, 5), 30000);
            retry = new Timer(delegate { Retry(); }, null, pause, Timeout.Infinite);
        }

        void Retry()
        {
            lock (gate)
            {
                if (stopping || retry == null) return;
                retry.Dispose(); retry = null;
                Listen();
            }
            Raise();
        }

        // Lo abierto en el router se conserva mientras no cambie el puerto: rehacerlo con cada ajuste seria lento.
        void UpdateRouter()
        {
            bool want = !stopping && Settings.AccessEnabled && Settings.OpenRouter && listener != null;
            if (router != null && (!want || router.Port != Port)) { router.Dispose(); router = null; }
            if (want && router == null) router = new RouterPort(Port, "Con el número, por Internet, no hace falta.", Raise);
        }

        void UpdateInternet()
        {
            bool want = !stopping && Settings.AccessEnabled && Settings.InternetEnabled && Datagrams.Allowed;
            if (internet != null && (!want || internet.Number != Settings.DeviceId)) { internet.Dispose(); internet = null; }
            if (want && internet == null) internet = new InternetHost(this, Settings.DeviceId, Raise);
        }

        // Sirve tambien para salir hacia otros equipos: no depende de que se pueda entrar en este.
        void UpdateTail()
        {
            bool want = !stopping && Settings.TailscaleEnabled && (!LoopbackOnly || TailscaleNode.TestControl != null);
            if (tail != null && (!want || tail.Router != Settings.OpenRouter))
            {
                // Desactivarlo saca a este equipo de la cuenta; cerrar Puente, no.
                if (stopping || Settings.TailscaleEnabled) tail.Dispose(); else tail.Forget();
                tailBefore = tail; tail = null; Tailscale.Use(null, 0, "");
            }
            if (!want || tail != null) return;
            tail = new TailscaleNode(Settings, Environment.MachineName + TailscaleNode.Suffix, Settings.OpenRouter, tailBefore, delegate
            {
                TailscaleNode t = tail;
                if (t != null) Tailscale.Use(t.Net, t.Gate, t.Secret);
                Raise();
            },
            delegate(Socket s, IPAddress from) { if (stopping || !Settings.AccessEnabled) s.Close(); else Take(s, from, false); },
            question => stopping || !Settings.AccessEnabled ? null : Discovery.Reply(Settings, TailscaleNode.Port, question));
        }

        // El servidor atiende tambien a otros equipos: ni depende de que se pueda entrar en este, ni se corta mientras no
        // cambien su puerto o su clave.
        void UpdateHub(bool warn)
        {
            bool want = !stopping && Settings.ServerEnabled;
            string key = want ? Settings.OwnKey() : "";
            if (hub != null && (!want || hubKey != key || (Settings.ServerPort != 0 && hub.Port != Settings.ServerPort))) { hub.Dispose(); hub = null; }
            HubError = "";
            if (want && hub == null)
            {
                try
                {
                    hub = new RelayServer(LoopbackOnly ? IPAddress.Loopback : Socket.OSSupportsIPv6 ? IPAddress.IPv6Any : IPAddress.Any, Settings.ServerPort, key, Path.Combine(Settings.Folder, "rele"));
                    Log.Info("Este equipo hace de servidor en el puerto " + hub.Port);
                }
                catch (SocketException e) { HubError = NetText.Describe(e); if (warn) Log.Warn("El servidor no puede usar el puerto " + Settings.ServerPort + ": " + e.Message); }
            }
            hubKey = key;
            if (hubRouter != null && (hub == null || hubRouter.Port != hub.Port)) { hubRouter.Dispose(); hubRouter = null; }
            if (hub != null && hubRouter == null) hubRouter = new RouterPort(hub.Port, "El servidor tiene que estar en otro sitio.", Raise);
        }

        void UpdateRelay()
        {
            string key, address = Meeting(out key);
            bool want = !stopping && Settings.AccessEnabled && address != "" && (Settings.ServerEnabled || Settings.RelayEnabled);
            if (relay != null && (!want || !relay.Fits(address, key, Port))) { relay.Dispose(); relay = null; }
            if (want && relay == null) relay = new RelayHost(this, address, key);
        }

        /// <summary>Servidor donde este equipo se deja encontrar y busca a los demas por su numero; "" si no hay.</summary>
        public string Meeting(out string key)
        {
            RelayServer h = hub;
            if (Settings.ServerEnabled) { key = hubKey; return h == null ? "" : "127.0.0.1:" + h.Port; }
            key = Settings.RelayAddress == "" ? "" : Settings.UnprotectText(Settings.RelayKey);
            return Settings.RelayAddress;
        }

        /// <summary>Codigo para que otros equipos usen el servidor de este, o "" si aun no se sabe su direccion desde Internet.</summary>
        public string Invitation()
        {
            RouterPort r = hubRouter; RelayServer h = hub;
            if (!Settings.ServerEnabled || h == null) return "";
            string at = r == null ? "" : r.Address;
            if (Settings.ServerName != "")
            {
                try
                {
                    // Con un nombre sin puerto vale el que haya abierto el router, que puede no ser el mismo.
                    Target name = Target.Parse(Settings.ServerName, 0);
                    int port = name.Port != 0 ? name.Port : at != "" ? Target.Parse(at, RelayWire.DefaultPort).Port : h.Port;
                    at = (name.Host.IndexOf(':') >= 0 ? "[" + name.Host + "]" : name.Host) + ":" + port;
                }
                catch (FormatException) { return ""; }
            }
            return at == "" ? "" : new ServerCode(at, hubKey).ToString();
        }

        void Open()
        {
            bool six = !LoopbackOnly && Socket.OSSupportsIPv6;
            var s = new Socket(six ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                if (six) s.DualMode = true;
                s.ExclusiveAddressUse = true;
                s.Bind(new IPEndPoint(LoopbackOnly ? IPAddress.Loopback : six ? IPAddress.IPv6Any : IPAddress.Any, Settings.Port));
                s.Listen(16);
            }
            catch { s.Close(); throw; }
            listener = s;
            Port = ((IPEndPoint)s.LocalEndPoint).Port;
            Util.Start("Escucha", ThreadPriority.Normal, delegate { AcceptLoop(s); });
            Log.Info("Escuchando en el puerto " + Port);
        }

        void CloseListeners()
        {
            if (listener != null) { listener.Close(); listener = null; }
            if (responder != null) { responder.Dispose(); responder = null; }
            if (retry != null) { retry.Dispose(); retry = null; }
        }

        public void Dispose()
        {
            lock (gate) { stopping = true; CloseListeners(); UpdateRelay(); UpdateHub(false); UpdateRouter(); UpdateInternet(); UpdateTail(); }
            EndAll(ByeReason.ShuttingDown);
        }

        // ------------------------------------------------------------ contrasenas

        /// <summary>Nueva contrasena temporal. No afecta a la sesion en curso.</summary>
        public void Renew()
        {
            string pw = Crypto.ReadablePassword();
            var v = new Verifier();
            v.Kind = PasswordKind.Temporary;
            v.Value = Srp.Verifier(pw, Convert.FromBase64String(Settings.Salt), Settings.Iterations);
            lock (gate) { TemporaryPassword = pw; temporary = v; }
            Raise();
        }

        List<Verifier> Verifiers()
        {
            var list = new List<Verifier>();
            lock (gate) if (temporary != null) list.Add(temporary);
            if (Settings.PermanentVerifier != "")
            {
                var v = new Verifier();
                v.Kind = PasswordKind.Permanent; v.Value = Convert.FromBase64String(Settings.PermanentVerifier);
                list.Add(v);
            }
            return list;
        }

        // ------------------------------------------------------------ conexiones

        void AcceptLoop(Socket s)
        {
            while (true)
            {
                Socket c;
                try { c = s.Accept(); }
                catch (ObjectDisposedException) { return; }
                catch (SocketException e)
                {
                    if (e.SocketErrorCode == SocketError.Interrupted || e.SocketErrorCode == SocketError.NotSocket || e.SocketErrorCode == SocketError.OperationAborted) return;
                    Thread.Sleep(100);
                    continue;
                }
                Take(c, ((IPEndPoint)c.RemoteEndPoint).Address, false);
            }
        }

        /// <summary>Atiende un socket recien llegado, directo o a traves del servidor.</summary>
        public void Take(Socket c, IPAddress address, bool relayed)
        {
            // La direccion que da un rele no se puede comprobar: se cuenta aparte, para que no sirva para bloquear a otro.
            string key = (relayed ? "rele/" : "") + Guard.KeyOf(address);
            lock (pending)
            {
                int n; pending.TryGetValue(key, out n);
                if (pendingTotal >= MaxPending || n >= MaxPendingPerAddress) { c.Close(); return; }
                pending[key] = n + 1; pendingTotal++;
            }
            Util.Start("Saludo", ThreadPriority.Normal, delegate
            {
                try { Greet(c, address, relayed, key); }
                catch (Exception e)
                {
                    if (!(e is IOException) && !(e is SocketException) && !(e is ObjectDisposedException) && !(e is InvalidDataException)) Log.Error("Saludo", e);
                    c.Close();
                }
                finally { lock (pending) { pendingTotal--; if (--pending[key] == 0) pending.Remove(key); } }
            });
        }

        void Greet(Socket c, IPAddress address, bool relayed, string key)
        {
            c.ReceiveTimeout = 15000; c.SendTimeout = 15000;
            AuthStatus status;
            SessionKeys keys;
            // Tiempo maximo para todo el saludo, aunque envien los datos gota a gota.
            using (new Timer(delegate { c.Close(); }, null, 25000, Timeout.Infinite))
            {
                bool renew = false;
                keys = Handshake.Accept(c, Convert.FromBase64String(Settings.DeviceTag), Convert.FromBase64String(Settings.Salt), Settings.Iterations, Verifiers(), guard.LockedFor(key), delegate(bool ok)
                {
                    if (ok) { guard.Succeeded(key); return AuthStatus.Ok; }
                    renew = guard.Failed(key);
                    Log.Warn("Contraseña incorrecta desde " + address + (relayed ? " (por el servidor)" : ""));
                    return AuthStatus.WrongPassword;
                }, out status);
                if (renew) { Log.Warn("Muchos intentos fallidos: se cambia la contraseña temporal"); Renew(); }
            }
            if (keys == null) { c.Close(); return; }
            Log.Info("Conexión aceptada de " + address + (relayed ? " (por el servidor)" : "") + " con contraseña " + (keys.Used == PasswordKind.Temporary ? "temporal" : "permanente"));
            new HostSession(this, new Channel(c, keys.ToViewer, keys.ToHost), address.IsIPv4MappedToIPv6 ? address.MapToIPv4().ToString() : address.ToString(), relayed).Start();
        }

        /// <summary>
        /// Admite una sesion. La pantalla solo la ve uno: el nuevo despide al anterior. Los que solo copian archivos no molestan
        /// a nadie, y pueden ser varios.
        /// </summary>
        internal void Activate(HostSession s)
        {
            HostSession old;
            lock (gate)
            {
                if (!s.FilesOnly) { old = session; session = s; }
                else
                {
                    // Quien vuelve tras un corte sustituye a su conexion anterior, que aqui aun puede no darse por perdida.
                    old = copying.Find(x => x.ViewerKey == s.ViewerKey) ?? (copying.Count >= MaxCopying ? copying[0] : null);
                    copying.Remove(old); copying.Add(s);
                }
            }
            if (old != null && old != s) old.End(ByeReason.Replaced);
            // Alguien que estaba entrando justo cuando se cerraba el acceso, o que se ha ido mientras se le aceptaba.
            if (stopping) s.End(ByeReason.ShuttingDown); else if (!Settings.AccessEnabled) s.End(ByeReason.Closed);
            if (s.Ended) Ended(s); else Raise();
        }

        internal void Ended(HostSession s)
        {
            lock (gate) { if (session == s) session = null; copying.Remove(s); }
            Raise();
        }

        internal void SessionChanged() { Raise(); }

        // ------------------------------------------------------------ datos de este equipo

        public HostInfo Describe()
        {
            var h = new HostInfo();
            h.Computer = Environment.MachineName;
            h.User = Service ? Puente.Service.UserContext.Name() : Environment.UserName;
            h.System = SystemName();
            h.Permissions = Settings.Permissions;
            h.Service = Service;
            int pid;
            h.KeyboardLayout = (int)((long)Win32.GetKeyboardLayout(Win32.GetWindowThreadProcessId(Win32.GetForegroundWindow(), out pid)) & 0xFFFFFFFF);
            h.Macs = PhysicalAddresses();
            foreach (IPAddress a in LoopbackOnly ? new List<IPAddress> { IPAddress.Loopback } : LocalAddresses()) if (h.Addresses.Count < 5) h.Addresses.Add(a + (Port == 21900 ? "" : ":" + Port));
            RouterPort r = router;
            if (r != null && r.Address != "") h.Addresses.Add(r.Address);
            TailscaleNode t = tail;
            if (t != null && t.Net.Own != "") h.Addresses.Add(t.Net.Own);
            h.Addresses.Add(Settings.DeviceId);
            return h;
        }

        public static string SystemName()
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                {
                    string name = k.GetValue("ProductName") as string ?? "Windows";
                    int build; int.TryParse(k.GetValue("CurrentBuildNumber") as string, out build);
                    if (build >= 22000) name = name.Replace("Windows 10", "Windows 11"); // el registro sigue diciendo 10
                    return name;
                }
            }
            catch (Exception) { return "Windows"; }
        }

        public static List<byte[]> PhysicalAddresses()
        {
            var list = new List<byte[]>();
            try
            {
                foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType == NetworkInterfaceType.Loopback || n.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    byte[] m = n.GetPhysicalAddress().GetAddressBytes();
                    if (m.Length != 6 || n.GetIPProperties().GatewayAddresses.Count == 0) continue;
                    if (!list.Exists(x => Util.Equal(x, m))) list.Add(m);
                }
            }
            catch (NetworkInformationException) { }
            return list;
        }

        /// <summary>
        /// Direcciones por las que se puede llegar a este equipo: primero las de su red y luego las de redes privadas como
        /// Tailscale o ZeroTier. Con routed, solo las primeras.
        /// </summary>
        public static List<IPAddress> LocalAddresses(bool routed = false)
        {
            var with = new List<IPAddress>(); var without = new List<IPAddress>();
            try
            {
                foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    IPInterfaceProperties p = n.GetIPProperties();
                    bool gateway = false;
                    foreach (GatewayIPAddressInformation g in p.GatewayAddresses) if (!g.Address.Equals(IPAddress.Any)) gateway = true;
                    // Las redes internas de las maquinas virtuales no llevan a ningun otro equipo.
                    if (!gateway && Array.Exists(new[] { "Hyper-V", "VirtualBox", "VMware" }, x => n.Description.IndexOf(x, StringComparison.OrdinalIgnoreCase) >= 0)) continue;
                    foreach (UnicastIPAddressInformation u in p.UnicastAddresses)
                        if (u.Address.AddressFamily == AddressFamily.InterNetwork && !u.Address.ToString().StartsWith("169.254.")) (gateway ? with : without).Add(u.Address);
                }
            }
            catch (NetworkInformationException) { }
            if (!routed) with.AddRange(without);
            return with;
        }
    }
}
