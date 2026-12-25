// Abre un puerto en el router (UPnP): el de este equipo, para entrar desde Internet sin servidor, o el del servidor si lo es
// este equipo. Solo si el usuario lo activa.
// El permiso se pide por una hora, se renueva mientras Puente este en marcha y se retira al terminar.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml;
using Puente.Host;

namespace Puente.Net
{
    /// <summary>El router ha dicho que no. Code es el numero de error de UPnP, o 0.</summary>
    public sealed class RouterException : Exception { public readonly int Code; public RouterException(int code, string m) : base(m) { Code = code; } }

    public sealed class RouterPort : IDisposable
    {
        const int LeaseSeconds = 3600, RenewMs = 20 * 60000, RetryMs = 3 * 60000;
        const string Mark = "Puente";
        /// <summary>Solo para pruebas: a quien preguntar en lugar de a toda la red, y cada cuanto renovar.</summary>
        public static IPEndPoint TestTarget;
        public static int TestRenewMs;
        static readonly List<Thread> running = new List<Thread>();

        public readonly int Port;
        readonly string advice;  // que hacer si no se puede
        readonly Action changed;
        readonly ManualResetEvent stop = new ManualResetEvent(false);
        Gateway gateway;
        int outside;             // puerto abierto por Puente en el router; 0 si ninguno
        bool forever;            // router antiguo: no admite permisos que caduquen

        /// <summary>Direccion para entrar desde Internet, o "".</summary>
        public string Address { get; private set; }
        /// <summary>Por que no se puede, o "".</summary>
        public string Error { get; private set; }

        readonly string kind;    // "TCP" o "UDP"

        public RouterPort(int port, string advice, Action changed, bool udp = false)
        {
            kind = udp ? "UDP" : "TCP"; Port = port; this.advice = advice; this.changed = changed; Address = ""; Error = "";
            Thread t = Util.Start("Router", ThreadPriority.BelowNormal, Run);
            lock (running) { running.RemoveAll(x => !x.IsAlive); running.Add(t); }
        }

        public void Dispose() { stop.Set(); }

        /// <summary>Antes de terminar el programa: da tiempo a cerrar en el router lo que se abrio.</summary>
        public static void Finish(int ms)
        {
            double limit = Clock.Ms + ms;
            Thread[] all; lock (running) all = running.ToArray();
            foreach (Thread t in all) t.Join((int)Math.Max(0, limit - Clock.Ms));
        }

        void Run()
        {
            int wait = 0;
            while (!stop.WaitOne(wait))
            {
                try { Open(); Error = ""; wait = TestRenewMs > 0 ? TestRenewMs : RenewMs; }
                catch (Exception e)
                {
                    if (stop.WaitOne(0)) break;
                    string text = e is RouterException ? e.Message : "El router no contesta bien a la petición de abrir el puerto.";
                    if (text != Error) Log.Warn("Router: " + e.Message);
                    if (!(e is RouterException) && !(e is WebException) && !(e is IOException) && !(e is SocketException) && !(e is XmlException)) Log.Error("Router", e);
                    Error = text; Address = ""; gateway = null; wait = RetryMs;
                }
                changed();
            }
            Close();
        }

        void Open()
        {
            if (gateway == null) gateway = Gateway.Find(stop);
            IPAddress ip = gateway.PublicAddress();
            if (ip.Equals(IPAddress.Any)) throw new RouterException(0, "El router dice que ahora no tiene conexión a Internet.");
            if (Discovery.IsPrivate(ip))
            {
                Close();
                throw new RouterException(0, "Tu router no tiene una dirección pública propia (la comparte tu operador o hay otro router delante), así que desde fuera no se puede llegar. " + advice);
            }
            // El de siempre y, si en el router ya es de otro equipo de la casa, los siguientes.
            var ports = new List<int>();
            if (outside > 0) ports.Add(outside);
            for (int i = 0; i < 10 && Port + i < 65536; i++) ports.Add(Port + i);
            foreach (int p in ports)
            {
                if (!Map(p)) continue;
                string now = ip + (p == 21900 ? "" : ":" + p);
                if (now != Address) Log.Info("Puerto " + p + " abierto en el router");
                Address = now;
                return;
            }
            outside = 0;
            throw new RouterException(0, "El router ya usa para otra cosa los puertos que Puente intenta abrir.");
        }

        // Falso si ese puerto es de otro equipo o de otro programa.
        bool Map(int p)
        {
            Mapping m = gateway.Existing(p, kind);
            if (m != null)
            {
                if (m.Client != gateway.Local.ToString() || m.Port != Port) return false;
                if (!m.Name.StartsWith(Mark)) return true; // lo abrio el usuario a mano: ni se renueva ni se quita
            }
            while (true)
            {
                try { gateway.Add(p, Port, kind, Mark + " en " + Environment.MachineName, forever ? 0 : LeaseSeconds); outside = p; return true; }
                catch (RouterException e)
                {
                    if (e.Code == 718) return false;
                    if (e.Code == 606) throw new RouterException(606, "El router no deja que los programas abran puertos. Actívalo en sus ajustes (UPnP) o abre tú en él el puerto " + Port + ".");
                    if (forever || (e.Code != 725 && e.Code != 402)) throw;
                    forever = true;
                }
            }
        }

        void Close()
        {
            if (outside == 0 || gateway == null) return;
            try { gateway.Remove(outside, kind); Log.Info("Puerto " + outside + " cerrado en el router"); }
            catch (Exception e) { Log.Warn("No se ha podido cerrar el puerto en el router: " + e.Message); }
            outside = 0;
        }

        sealed class Mapping { public string Client, Name; public int Port; }

        /// <summary>El router, visto a traves de UPnP (Internet Gateway Device).</summary>
        sealed class Gateway
        {
            static readonly string[] kinds = { "urn:schemas-upnp-org:device:InternetGatewayDevice:1", "urn:schemas-upnp-org:device:InternetGatewayDevice:2", "urn:schemas-upnp-org:service:WANIPConnection:1", "urn:schemas-upnp-org:service:WANPPPConnection:1" };

            /// <summary>Direccion de este equipo en la red de ese router.</summary>
            public IPAddress Local;
            Uri control; string service;

            public static Gateway Find(WaitHandle stop)
            {
                Exception last = null;
                foreach (KeyValuePair<Uri, IPAddress> f in Search(stop))
                {
                    try { Gateway g = Describe(f.Key, f.Value); if (g != null) return g; }
                    catch (WebException e) { last = e; }
                    catch (IOException e) { last = e; }
                    catch (XmlException e) { last = e; }
                    catch (RouterException e) { last = e; }
                }
                if (last != null) throw last;
                throw new RouterException(0, "Ningún router de esta red permite abrir puertos automáticamente (UPnP). Actívalo en sus ajustes o abre tú en él el puerto hacia este equipo.");
            }

            // Pregunta en cada red con salida a otras. Solo se cree lo que un equipo de la red dice de si mismo.
            static List<KeyValuePair<Uri, IPAddress>> Search(WaitHandle stop)
            {
                var found = new List<KeyValuePair<Uri, IPAddress>>();
                var sockets = new List<Socket>();
                try
                {
                    foreach (IPAddress a in TestTarget != null ? new List<IPAddress> { IPAddress.Loopback } : HostServer.LocalAddresses(true))
                    {
                        var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                        sockets.Add(s);
                        s.Bind(new IPEndPoint(a, 0));
                        s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 2);
                    }
                    if (sockets.Count == 0) throw new RouterException(0, "Este equipo no está conectado a ningún router.");
                    IPEndPoint to = TestTarget ?? new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900);
                    double start = Clock.Ms, limit = start + 3000; int rounds = 0;
                    var b = new byte[4096];
                    while (Clock.Ms < limit && !stop.WaitOne(0))
                    {
                        if (rounds < 3 && Clock.Ms >= start + rounds * 700)
                        {
                            rounds++;
                            foreach (Socket s in sockets) foreach (string k in kinds)
                            {
                                byte[] q = Encoding.ASCII.GetBytes("M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\nST: " + k + "\r\n\r\n");
                                try { s.SendTo(q, to); } catch (SocketException) { }
                            }
                        }
                        var ready = new List<Socket>(sockets);
                        Socket.Select(ready, null, null, 50000);
                        foreach (Socket s in ready)
                        {
                            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                            int n;
                            try { n = s.ReceiveFrom(b, ref from); } catch (SocketException) { continue; }
                            Uri u = Location(Encoding.ASCII.GetString(b, 0, n));
                            IPAddress host;
                            if (u == null || u.Scheme != "http" || !IPAddress.TryParse(u.Host, out host) || !host.Equals(((IPEndPoint)from).Address) || !Discovery.IsPrivate(host)) continue;
                            if (found.Exists(x => x.Key == u)) continue;
                            found.Add(new KeyValuePair<Uri, IPAddress>(u, ((IPEndPoint)s.LocalEndPoint).Address));
                            limit = Math.Min(limit, Clock.Ms + 400); // ya hay uno; un momento mas por si contestan otros
                        }
                    }
                    return found;
                }
                finally { foreach (Socket s in sockets) s.Close(); }
            }

            static Uri Location(string answer)
            {
                Uri u = null;
                foreach (string line in answer.Split('\n')) if (line.StartsWith("LOCATION:", StringComparison.OrdinalIgnoreCase)) Uri.TryCreate(line.Substring(9).Trim(), UriKind.Absolute, out u);
                return u;
            }

            static Gateway Describe(Uri where, IPAddress local)
            {
                XmlDocument d = Parse(Request(where, null, null));
                Uri root; if (!Uri.TryCreate(Value(d, "URLBase"), UriKind.Absolute, out root)) root = where;
                Gateway idle = null;
                foreach (XmlNode s in d.SelectNodes("//*[local-name()='service']"))
                {
                    string type = Value(s, "serviceType"); Uri u;
                    if (!Regex.IsMatch(type, @"^[\w.:\-]+:WAN(IP|PPP)Connection:\d+$") || !Uri.TryCreate(root, Value(s, "controlURL"), out u) || u.Host != where.Host || u.Scheme != "http") continue;
                    var g = new Gateway(); g.Local = local; g.control = u; g.service = type;
                    // Hay routers con varias conexiones y solo una en uso.
                    try { if (!g.PublicAddress().Equals(IPAddress.Any)) return g; } catch (RouterException) { continue; }
                    idle = idle ?? g;
                }
                return idle;
            }

            public IPAddress PublicAddress()
            {
                IPAddress a;
                return IPAddress.TryParse(Value(Call("GetExternalIPAddress"), "NewExternalIPAddress"), out a) ? a : IPAddress.Any;
            }

            /// <summary>Quien usa ese puerto del router, o null si nadie (o si el router no lo dice).</summary>
            public Mapping Existing(int p, string kind)
            {
                try
                {
                    XmlDocument d = Call("GetSpecificPortMappingEntry", "NewRemoteHost", "", "NewExternalPort", Text(p), "NewProtocol", kind);
                    var m = new Mapping(); m.Client = Value(d, "NewInternalClient"); m.Name = Value(d, "NewPortMappingDescription");
                    int.TryParse(Value(d, "NewInternalPort"), out m.Port);
                    return m.Client == "" ? null : m;
                }
                catch (RouterException) { return null; }
            }

            public void Add(int external, int port, string kind, string name, int seconds)
            {
                Call("AddPortMapping", "NewRemoteHost", "", "NewExternalPort", Text(external), "NewProtocol", kind, "NewInternalPort", Text(port), "NewInternalClient", Local.ToString(),
                    "NewEnabled", "1", "NewPortMappingDescription", name, "NewLeaseDuration", Text(seconds));
            }

            public void Remove(int external, string kind) { Call("DeletePortMapping", "NewRemoteHost", "", "NewExternalPort", Text(external), "NewProtocol", kind); }

            static string Text(int n) { return n.ToString(CultureInfo.InvariantCulture); }

            XmlDocument Call(string action, params string[] pairs)
            {
                var b = new StringBuilder("<?xml version=\"1.0\"?>\r\n<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\"><s:Body><u:" + action + " xmlns:u=\"" + service + "\">");
                for (int i = 0; i < pairs.Length; i += 2) b.Append('<').Append(pairs[i]).Append('>').Append(SecurityElement.Escape(pairs[i + 1])).Append("</").Append(pairs[i]).Append('>');
                b.Append("</u:" + action + "></s:Body></s:Envelope>\r\n");
                return Parse(Request(control, service + "#" + action, b.ToString()));
            }

            static string Request(Uri u, string action, string body)
            {
                var r = (HttpWebRequest)WebRequest.Create(u);
                r.Proxy = null; r.Timeout = r.ReadWriteTimeout = 4000; r.AllowAutoRedirect = false; r.KeepAlive = false;
                if (body != null)
                {
                    byte[] b = Encoding.UTF8.GetBytes(body);
                    r.Method = "POST"; r.ContentType = "text/xml; charset=\"utf-8\""; r.Headers["SOAPAction"] = "\"" + action + "\""; r.ContentLength = b.Length;
                    r.ServicePoint.Expect100Continue = false;
                    using (Stream s = r.GetRequestStream()) s.Write(b, 0, b.Length);
                }
                try { using (WebResponse w = r.GetResponse()) return Read(w); }
                catch (WebException e)
                {
                    if (e.Response == null) throw;
                    int code = 0;
                    using (e.Response) try { int.TryParse(Value(Parse(Read(e.Response)), "errorCode"), out code); } catch (XmlException) { }
                    throw new RouterException(code, "El router ha rechazado la petición (error " + (code > 0 ? code : (int)((HttpWebResponse)e.Response).StatusCode) + ").");
                }
            }

            static string Read(WebResponse w)
            {
                using (Stream s = w.GetResponseStream())
                {
                    var m = new MemoryStream(); var b = new byte[8192];
                    for (int n; (n = s.Read(b, 0, b.Length)) > 0; ) { m.Write(b, 0, n); if (m.Length > 500000) throw new IOException("Respuesta del router demasiado larga"); }
                    return Encoding.UTF8.GetString(m.ToArray());
                }
            }

            static XmlDocument Parse(string text)
            {
                var o = new XmlReaderSettings(); o.DtdProcessing = DtdProcessing.Prohibit; o.XmlResolver = null;
                var d = new XmlDocument(); d.XmlResolver = null;
                using (XmlReader r = XmlReader.Create(new StringReader(text.Trim('\0', '\uFEFF', ' ', '\r', '\n', '\t')), o)) d.Load(r);
                return d;
            }

            static string Value(XmlNode n, string name) { XmlNode v = n.SelectSingleNode(".//*[local-name()='" + name + "']"); return v == null ? "" : v.InnerText.Trim(); }
        }
    }
}
