// Apertura del puerto en el router (UPnP) y varias direcciones por equipo. El router es de mentira y vive dentro de este
// equipo: el de verdad no se toca.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Puente.App;
using Puente.Host;
using Puente.Net;
using Puente.Viewer;

namespace Puente.Pruebas
{
    sealed class RouterFalso : IDisposable
    {
        public sealed class Entry { public string Protocol, Client, Name; public int Port, Seconds; }
        const string Kind = "urn:schemas-upnp-org:service:WANIPConnection:1";
        public string PublicIp = "203.0.113.7";
        public bool OnlyForever, Forbidden, Mute;
        public int Adds;
        public readonly Dictionary<int, Entry> Map = new Dictionary<int, Entry>();
        readonly Socket udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        readonly TcpListener tcp = new TcpListener(IPAddress.Loopback, 0);

        public IPEndPoint At { get { return (IPEndPoint)udp.LocalEndPoint; } }

        public RouterFalso()
        {
            udp.Bind(new IPEndPoint(IPAddress.Loopback, 0)); tcp.Start();
            Util.Start("Router falso", ThreadPriority.Normal, Search);
            Util.Start("Router falso: web", ThreadPriority.Normal, Web);
        }

        void Search()
        {
            var b = new byte[2048]; int web = ((IPEndPoint)tcp.LocalEndpoint).Port;
            try
            {
                while (true)
                {
                    EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                    string q = Encoding.ASCII.GetString(b, 0, udp.ReceiveFrom(b, ref from));
                    if (Mute || !q.StartsWith("M-SEARCH") || !q.Contains("InternetGatewayDevice:1")) continue;
                    // Primero, alguien que intenta desviar la peticion a otro sitio.
                    foreach (string where in new[] { "http://192.0.2.1:80/malo.xml", "http://127.0.0.1:" + web + "/desc.xml" })
                        udp.SendTo(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nCACHE-CONTROL: max-age=120\r\nST: urn:schemas-upnp-org:device:InternetGatewayDevice:1\r\nLocation: " + where + "\r\n\r\n"), from);
                }
            }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        }

        void Web()
        {
            try { while (true) using (TcpClient c = tcp.AcceptTcpClient()) try { Serve(c.GetStream()); } catch (System.IO.IOException) { } }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        }

        void Serve(NetworkStream s)
        {
            var text = new StringBuilder(); var b = new byte[4096];
            while (true)
            {
                int n = s.Read(b, 0, b.Length); if (n == 0) return;
                text.Append(Encoding.UTF8.GetString(b, 0, n));
                string all = text.ToString(); int end = all.IndexOf("\r\n\r\n");
                if (end < 0) continue;
                Match len = Regex.Match(all, @"Content-Length: (\d+)", RegexOptions.IgnoreCase);
                if (len.Success && Encoding.UTF8.GetByteCount(all.Substring(end + 4)) < int.Parse(len.Groups[1].Value)) continue;
                string status = "200 OK", body;
                if (all.StartsWith("GET /desc.xml"))
                    body = "<?xml version=\"1.0\"?><root xmlns=\"urn:schemas-upnp-org:device-1-0\"><device><deviceType>urn:schemas-upnp-org:device:InternetGatewayDevice:1</deviceType><serviceList><service><serviceType>urn:schemas-upnp-org:service:Layer3Forwarding:1</serviceType><controlURL>/otro</controlURL></service></serviceList><deviceList><device><serviceList><service><serviceType>" + Kind + "</serviceType><controlURL>/ctl</controlURL></service></serviceList></device></deviceList></device></root>\0";
                else { int error = 0; string r = Act(all, ref error); body = Envelope(error == 0 ? r : "<s:Fault><faultcode>s:Client</faultcode><faultstring>UPnPError</faultstring><detail><UPnPError xmlns=\"urn:schemas-upnp-org:control-1-0\"><errorCode>" + error + "</errorCode></UPnPError></detail></s:Fault>"); if (error != 0) status = "500 Internal Server Error"; }
                byte[] o = Encoding.UTF8.GetBytes("HTTP/1.1 " + status + "\r\nContent-Type: text/xml\r\nContent-Length: " + Encoding.UTF8.GetByteCount(body) + "\r\nConnection: close\r\n\r\n" + body);
                s.Write(o, 0, o.Length);
                return;
            }
        }
        static string Envelope(string x) { return "<?xml version=\"1.0\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body>" + x + "</s:Body></s:Envelope>"; }

        string Act(string q, ref int error)
        {
            string action = Regex.Match(q, "SOAPAction: \"" + Regex.Escape(Kind) + "#(\\w+)\"", RegexOptions.IgnoreCase).Groups[1].Value, extra = "";
            Func<string, string> v = n => Regex.Match(q, "<" + n + ">(.*?)</" + n + ">").Groups[1].Value;
            int p; int.TryParse(v("NewExternalPort"), out p); Entry e;
            lock (Map)
            {
                Map.TryGetValue(p, out e);
                switch (action)
                {
                    case "GetExternalIPAddress": extra = "<NewExternalIPAddress>" + PublicIp + "</NewExternalIPAddress>"; break;
                    case "GetSpecificPortMappingEntry":
                        if (e == null) error = 714;
                        else extra = "<NewInternalPort>" + e.Port + "</NewInternalPort><NewInternalClient>" + e.Client + "</NewInternalClient><NewEnabled>1</NewEnabled><NewPortMappingDescription>" + e.Name + "</NewPortMappingDescription><NewLeaseDuration>" + e.Seconds + "</NewLeaseDuration>";
                        break;
                    case "AddPortMapping":
                        int seconds = int.Parse(v("NewLeaseDuration"));
                        if (Forbidden) error = 606; else if (OnlyForever && seconds != 0) error = 725; else if (e != null && e.Client != v("NewInternalClient")) error = 718;
                        else { Adds++; Map[p] = new Entry { Client = v("NewInternalClient"), Port = int.Parse(v("NewInternalPort")), Name = v("NewPortMappingDescription"), Seconds = seconds, Protocol = v("NewProtocol") }; }
                        break;
                    case "DeletePortMapping": if (!Map.Remove(p)) error = 714; break;
                    default: error = 401; break;
                }
            }
            return "<u:" + action + "Response xmlns:u=\"" + Kind + "\">" + extra + "</u:" + action + "Response>";
        }

        public Entry Get(int p) { lock (Map) { Entry e; return Map.TryGetValue(p, out e) ? e : null; } }
        public int Count { get { lock (Map) return Map.Count; } }
        public void Dispose() { udp.Close(); tcp.Stop(); }
    }

    static class PruebaRouter
    {
        static void Check(string n, bool ok) { PruebaRed.Check(n, ok); }
        static bool Until(int ms, Func<bool> f) { return PruebaSesion.Until(ms, f); }
        static HostServer Host(string name) { return PruebaSesion.NewHost(name, s => s.OpenRouter = true); }

        public static void Run()
        {
            Console.WriteLine("Puerto en el router");
            using (var r = new RouterFalso())
            {
                RouterPort.TestTarget = r.At;
                HostServer h;
                using (h = Host("router"))
                {
                    double t = Clock.Ms; string at = r.PublicIp + ":" + h.Port;
                    Check("lo abre y sabe su dirección desde Internet", Until(6000, () => h.Router.Address == at) && h.Router.Error == "");
                    Console.WriteLine("  {0} en {1:0} ms", h.Router.Address == at ? "abierto" : "«" + h.Router.Error + "»", Clock.Ms - t);
                    RouterFalso.Entry e = r.Get(h.Port);
                    Check("hacia este equipo, con su nombre y solo por una hora", e != null && e.Client == "127.0.0.1" && e.Port == h.Port && e.Name == "Puente en " + Environment.MachineName && e.Seconds == 3600);
                    AccessState a = AccessState.Of(h);
                    Check("la ventana lo sabe", a.RouterEnabled && a.PublicAddress == at);
                    using (var v = new PruebaSesion.View("127.0.0.1:" + h.Port, h.TemporaryPassword, null))
                        Check("el visor recibe todas sus direcciones", v.WaitActive(8000) && v.Client.Host.Addresses.SequenceEqual(new[] { "127.0.0.1:" + h.Port, at, h.Settings.DeviceId }));
                    int adds = r.Adds, port = h.Port;
                    h.Settings.Port = port; h.Settings.AllowFiles = false; h.Apply(); Thread.Sleep(300);
                    Check("cambiar otro ajuste no lo toca", r.Adds == adds && h.Router != null && h.Router.Address == at);
                    h.Settings.AccessEnabled = false; h.Apply();
                    Check("al cerrar el acceso se quita", Until(4000, () => r.Count == 0) && h.Router == null);
                }
                RouterPort.TestRenewMs = 250;
                using (h = Host("router")) { Until(5000, () => h.Router.Address != ""); int adds = r.Adds; Check("se renueva solo", Until(3000, () => r.Adds >= adds + 3) && r.Count == 1); }
                RouterPort.Finish(3000);
                Check("al salir del programa se quita", r.Count == 0);
                RouterPort.TestRenewMs = 0;

                using (h = Host("router2"))
                {
                    // Los puertos se eligen al azar en las pruebas: se ocupa el suyo y se vuelve a pedir.
                    Until(5000, () => h.Router.Address != ""); int p = h.Port;
                    h.Settings.Port = p; h.Settings.OpenRouter = false; h.Apply(); Until(3000, () => r.Count == 0);
                    lock (r.Map) r.Map[p] = new RouterFalso.Entry { Client = "192.168.1.99", Port = 21900, Name = "Otro" };
                    h.Settings.OpenRouter = true; h.Apply();
                    Check("si ese puerto es de otro equipo, usa el siguiente", Until(5000, () => h.Router.Address == r.PublicIp + ":" + (p + 1)) && r.Get(p).Name == "Otro");
                    h.Settings.OpenRouter = false; h.Apply(); Until(3000, () => r.Count == 1);
                    lock (r.Map) r.Map[p] = new RouterFalso.Entry { Client = "127.0.0.1", Port = p, Name = "Abierto a mano" };
                    h.Settings.OpenRouter = true; h.Apply(); Until(5000, () => h.Router.Address != "");
                    string got = h.Router.Address; h.Settings.OpenRouter = false; h.Apply(); Thread.Sleep(400);
                    Check("lo que abrió el usuario a mano se usa, pero no se toca", got == r.PublicIp + ":" + p && r.Count == 1 && r.Get(p).Name == "Abierto a mano");
                    lock (r.Map) r.Map.Clear();
                }
                r.OnlyForever = true;
                using (h = Host("router3")) Check("router que no admite permisos con fecha", Until(5000, () => h.Router.Address != "") && r.Get(h.Port).Seconds == 0);
                Until(3000, () => r.Count == 0); r.OnlyForever = false; r.Forbidden = true;
                using (h = Host("router4")) Check("router que no lo permite: " + (Until(5000, () => h.Router.Error != "") ? h.Router.Error : "?"), h.Router.Error.Contains("no deja"));
                r.Forbidden = false; r.PublicIp = "100.72.4.9";
                using (h = Host("router5")) Check("sin dirección pública propia: " + (Until(5000, () => h.Router.Error != "") ? h.Router.Error : "?"), h.Router.Error.Contains("operador") && r.Count == 0);
                r.Mute = true;
                using (h = Host("router6")) Check("nadie contesta: " + (Until(6000, () => h.Router.Error != "") ? h.Router.Error : "?"), h.Router.Error.Contains("UPnP"));
            }
            RouterPort.TestTarget = PruebaSesion.NoRouter;
            Paths();
        }

        // El mismo equipo por distintas direcciones: la guardada puede no servir desde donde estamos.
        static void Paths()
        {
            Console.WriteLine("Un equipo, varias direcciones");
            using (HostServer h = PruebaSesion.NewHost("caminos", null))
            using (HostServer wrong = PruebaSesion.NewHost("caminos-otro", null))
            using (var home = new EnlaceLento(h.Port, 0, 0))
            using (var away = new EnlaceLento(h.Port, 0, 0))
            {
                string a = "127.0.0.1:" + home.Port, b = "127.0.0.1:" + away.Port, pw = h.TemporaryPassword;
                byte[] tag = Convert.FromBase64String(h.Settings.DeviceTag);
                double t = Clock.Ms;
                using (var v = new PruebaSesion.View("127.0.0.1:1", pw, x => { x.Tag = tag; x.Others.Add("127.0.0.1:2"); x.Others.Add(b); }))
                {
                    Check("la guardada no contesta: entra por otra", v.WaitActive(8000) && v.Client.Address == "127.0.0.1:1");
                    Console.WriteLine("  en {0:0} ms", Clock.Ms - t);
                }
                using (var v = new PruebaSesion.View("127.0.0.1:" + wrong.Port, pw, x => { x.Tag = tag; x.Others.Add(b); }))
                    Check("en la guardada hay ahora otro equipo: no se confunde", v.WaitActive(8000) && Util.Equal(v.Client.HostTag, tag) && wrong.Session == null);
                using (var v = new PruebaSesion.View("127.0.0.1:" + wrong.Port, pw, x => { x.Tag = tag; x.Others.Add("127.0.0.1:1"); }))
                    Check("si no está en ninguna, cuenta lo de la guardada", v.WaitEnd(8000) && v.Client.DifferentHost);
                using (var v = new PruebaSesion.View(a, pw, x => { x.Tag = tag; x.Others.Add(b); }))
                {
                    v.WaitActive(8000);
                    home.Bloqueado = true; t = Clock.Ms; home.Cortar();
                    Until(3000, () => !v.Active);
                    Check("al cambiar de red en plena sesión, sigue por la otra", v.WaitActive(8000));
                    Console.WriteLine("  en {0:0} ms", Clock.Ms - t);
                    home.Bloqueado = false; away.Bloqueado = true; t = Clock.Ms; away.Cortar();
                    Until(3000, () => !v.Active);
                    Check("y puede volver a la primera", v.WaitActive(8000));
                    away.Bloqueado = false;
                }
                // Alguien acepta la conexion pero no dice nada.
                var silent = new TcpListener(IPAddress.Loopback, 0); silent.Start(); t = Clock.Ms;
                using (var v = new PruebaSesion.View("127.0.0.1:" + ((IPEndPoint)silent.LocalEndpoint).Port, pw, x => { x.Tag = tag; x.Others.Add(b); }))
                    Check("la guardada contesta pero se queda callada", v.WaitActive(12000));
                Console.WriteLine("  en {0:0.0} s", (Clock.Ms - t) / 1000);
                silent.Stop();
            }
        }
    }
}
