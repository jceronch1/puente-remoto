// Conexion propia por Internet. Sin opciones, todo ocurre en una red simulada dentro de este equipo. Con "publica" usa la red
// de verdad, con un numero al azar, para ver como responde y como es el router de esta red. Con "movil" llama la aplicacion de
// Android (android\tests\internet.ps1).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Puente.Net;
using Puente.Viewer;

namespace Puente.Pruebas
{
    static class PruebaInternet
    {
        static void Check(string n, bool ok) { PruebaRed.Check(n, ok); }

        public static int Run(string[] args)
        {
            string what = args.Length > 0 ? args[0] : "";
            if (what == "movil")
            {
                java = args[1]; clases = args[2]; args = args.Skip(3).ToArray(); what = args[0];
                if (what == "casos") { MobileCases(args.Length > 1 ? args[1] : ""); return PruebaRed.Finish(); }
            }
            if (what == "publica") Public();
            if (what == "real") Real(args.Contains("6"), args.Contains("4"));
            if (what == "reposo") Resting();
            if (what == "" || what == "enlace") Links(args.Length > 1 ? args[1] : "");
            if (what == "" || what == "encuentro") Meetings(args.Length > 1 ? args[1] : "");
            if (what == "casos") Cases(args.Length > 1 ? args[1] : "");
            return PruebaRed.Finish();
        }

        // ------------------------------------------------------------ transporte

        static string traced = "";
        static void Links(string only)
        {
            Console.WriteLine("Transporte sobre enlaces simulados (Mbps, ms de ida y vuelta, pérdida)");
            var all = new List<Action>
            {
                () => Transfer("fibra", 60, 0.85, 40, c => { c.Subida = 100; c.Bajada = 300; c.Retardo = 5; }),
                () => Transfer("ADSL con cola enorme", 6, 0.75, 70, c => { c.Subida = 10; c.Bajada = 50; c.Retardo = 10; c.Cola = 800; }),
                () => Transfer("wifi mala, 1 % de pérdida", 12, 0.7, 90, c => { c.Subida = 20; c.Bajada = 100; c.Retardo = 15; c.Perdida = 0.01; c.Variacion = 6; }),
                () => Transfer("5 % de pérdida", 10, 0.5, 160, c => { c.Subida = 20; c.Bajada = 100; c.Retardo = 25; c.Perdida = 0.05; }),
                () => Transfer("lejos y con cola corta", 15, 0.55, 340, c => { c.Subida = 30; c.Bajada = 100; c.Retardo = 75; c.Cola = 25; }),
                () => Transfer("muy lento", 0.6, 0.7, 260, c => { c.Subida = 1; c.Bajada = 8; c.Retardo = 40; c.Cola = 400; }),
            };
            if (only != "") { traced = only; all[int.Parse(only)](); return; }
            all.Add(() => Frames("vídeo a 60 fps, 20 Mbps por una línea de 50", 41000, 16, c => { c.Subida = 50; c.Bajada = 100; c.Retardo = 10; }));
            all.Add(() => Frames("vídeo a 30 fps, 6 Mbps por una wifi que pierde un 1 %", 25000, 65, c => { c.Subida = 20; c.Bajada = 100; c.Retardo = 10; c.Perdida = 0.01; c.Variacion = 3; }, 33));
            all.Add(Two);
            all.Add(Raw);
            all.Select(x => Util.Start("prueba", ThreadPriority.Normal, x)).ToList().ForEach(x => x.Join());
            Transfer("sin límite, muy cerca", 200, 0, 30, c => { c.Retardo = 0.3; });
        }

        // Dos extremos ya unidos, cada uno en su casa.
        static void Pair(RedSimulada net, RedSimulada.Casa ca, RedSimulada.Casa cb, ulong n, out UdpLink la, out UdpLink lb)
        {
            ca.Filtro = cb.Filtro = Filtro.Ninguno;
            Datagrams a = net.Abrir(ca), b = net.Abrir(cb); Ep ea = new Ep(), eb = new Ep();
            // Cada uno necesita saber como se ve al otro desde fuera: con unos paquetes de prueba a un equipo publico.
            net.Eco((f, i) => { if (i == 1) ea = f; else eb = f; });
            while (ea.Empty || eb.Empty) { a.Send(RedSimulada.EcoEn, new byte[] { 1 }, 1); b.Send(RedSimulada.EcoEn, new byte[] { 2 }, 1); Thread.Sleep(60); }
            var x = new UdpLink(a, n, n + 1, eb); var y = new UdpLink(b, n + 1, n, ea);
            a.Received = (f, d, s) => x.Receive(d, s); b.Received = (f, d, s) => y.Receive(d, s);
            la = x; lb = y;
        }

        // Un fotograma cada pocos milisegundos: cuanto tarda en llegar entero, aparte de la distancia.
        static void Frames(string name, int size, double maxMs, Action<RedSimulada.Casa> how, int every = 16)
        {
            using (var net = new RedSimulada())
            {
                RedSimulada.Casa ca = net.Nueva("a", how), cb = net.Nueva("b", c => { how(c); c.Perdida = 0; }); UdpLink la, lb; Pair(net, ca, cb, 1, out la, out lb);
                const int count = 300; var at = new double[count]; var late = new List<double>();
                Util.Start("fotogramas", ThreadPriority.AboveNormal, delegate { double t = Clock.Ms; for (int i = 0; i < count; i++) { while (Clock.Ms < t + i * every) Thread.Sleep(1); at[i] = Clock.Ms; la.Write(new byte[size], 0, size); } });
                var b = new byte[size];
                for (int i = 0; i < count; i++) { for (int have = 0; have < size; ) { int n = lb.Read(b, have, size - have); if (n <= 0) return; have += n; } if (i > 20) late.Add(Clock.Ms - at[i] - 2 * ca.Retardo); }
                late.Sort(); double ideal = (size / 1179 + 1) * 1228 * 8 / ca.Subida / 1000;
                Check(string.Format("{0}: cada fotograma tarda {1:0} ms además de la distancia; 9 de cada 10, menos de {2:0}; 99 de cada 100, menos de {3:0} (lo que ocupa en la línea: {4:0})", name, late[late.Count / 2], late[late.Count * 9 / 10], late[late.Count * 99 / 100], ideal), late[late.Count * 9 / 10] <= maxMs);
                la.Dispose(); lb.Dispose();
            }
        }

        // Dos copias a la vez por la misma linea: ninguna debe dejar sin sitio a la otra.
        static void Two()
        {
            using (var net = new RedSimulada())
            {
                RedSimulada.Casa ca = net.Nueva("a", c => { c.Subida = 40; c.Retardo = 10; }), cb = net.Nueva("b", c => c.Retardo = 10); var got = new long[2]; bool stop = false;
                for (int i = 0; i < 2; i++)
                {
                    int k = i; UdpLink la, lb; Pair(net, ca, cb, (ulong)(10 + 10 * i), out la, out lb);
                    Util.Start("escribe", ThreadPriority.Normal, delegate { var b = new byte[32768]; while (!stop && la.Write(b, 0, b.Length)) { } la.Dispose(); lb.Dispose(); });
                    Util.Start("lee", ThreadPriority.Normal, delegate { var b = new byte[65536]; int n; while ((n = lb.Read(b, 0, b.Length)) > 0) got[k] += n; });
                    Thread.Sleep(1500);
                }
                Thread.Sleep(1500); long g0 = got[0], g1 = got[1]; Thread.Sleep(4000); double m0 = (got[0] - g0) * 8 / 4e6, m1 = (got[1] - g1) * 8 / 4e6; stop = true;
                Check(string.Format("dos a la vez por una línea de 40: {0:0.0} y {1:0.0} Mbps", m0, m1), m0 + m1 > 32 && Math.Min(m0, m1) > 0.25 * (m0 + m1));
            }
        }

        // Sin simular nada: dos puertos de verdad de este equipo, para ver lo que da de si el programa.
        static void Raw()
        {
            using (var a = new UdpPort(true)) using (var b = new UdpPort(true))
            {
                Ep ea = new Ep(System.Net.IPAddress.Loopback, a.Port(false)), eb = new Ep(System.Net.IPAddress.Loopback, b.Port(false));
                var la = new UdpLink(a, 1, 2, eb); var lb = new UdpLink(b, 2, 1, ea); a.Received = (f, d, n) => la.Receive(d, n); b.Received = (f, d, n) => lb.Receive(d, n);
                System.Net.Sockets.Socket sa = la.Bridge(), sb = lb.Bridge(); long total = 200L << 20, got = 0; double t = Clock.Ms;
                Util.Start("escribe", ThreadPriority.Normal, delegate { var x = new byte[32768]; for (long left = total; left > 0; left -= x.Length) sa.Send(x); sa.Shutdown(System.Net.Sockets.SocketShutdown.Send); });
                var buffer = new byte[65536]; int c; while ((c = sb.Receive(buffer)) > 0) got += c;
                double ms = Clock.Ms - t; Console.WriteLine("    " + la);
                // Ida y vuelta de un mensaje pequeno, pasando por las conexiones locales
                Check(string.Format("dentro de este equipo: {0:0} MB/s", got / 1048.576 / ms), got == total && got / 1048.576 / ms > 40);
                sb.Close(); sa.Close();
            }
        }

        // Envia megas en un sentido y comprueba que llega lo mismo, a que velocidad y cuanto crecio la espera.
        static void Transfer(string name, double megas, double share, double maxRtt, Action<RedSimulada.Casa> how)
        {
            using (var net = new RedSimulada())
            {
                RedSimulada.Casa ca = net.Nueva("a", how), cb = net.Nueva("b", c => { how(c); c.Perdida = 0; }); UdpLink la, lb; Pair(net, ca, cb, 1, out la, out lb);
                long total = (long)(megas * 1e6); double t = Clock.Ms, worst = 0, firstAt = 0; uint sum = 0, got = 0; long done = 0;
                Util.Start("escribe", ThreadPriority.Normal, delegate
                {
                    var buffer = new byte[32768]; var r = new Random(3); long left = total;
                    while (left > 0) { r.NextBytes(buffer); int n = (int)Math.Min(left, r.Next(1, buffer.Length)); for (int i = 0; i < n; i += 97) sum = sum * 31 + buffer[i]; if (!la.Write(buffer, 0, n)) return; left -= n; }
                    la.Finish();
                });
                var rtts = new List<double>();
                Thread meter = Util.Start("mide", ThreadPriority.Normal, delegate { for (int i = 0; !la.Closed && done < total; i++) { Thread.Sleep(20); if (Clock.Ms - t > 2200) rtts.Add(la.Rtt); if (traced != "" && i % 6 == 0) Console.WriteLine("    {0,5:0} {1}", Clock.Ms - t, la); } });
                var sizes = new Random(3); var check = new byte[32768]; var into = new byte[32768]; int have = 0, want = 0;
                sizes.NextBytes(check); want = (int)Math.Min(total, sizes.Next(1, check.Length));
                while (true)
                {
                    int n = lb.Read(into, have, want - have); if (n <= 0) { if (n < 0) Console.WriteLine("    cortada"); break; }
                    if (firstAt == 0) firstAt = Clock.Ms;
                    have += n; done += n;
                    if (have == want) { for (int i = 0; i < have; i += 97) got = got * 31 + into[i]; have = 0; if (done >= total) { if (lb.Read(into, 0, 1) != 0) got++; break; } sizes.NextBytes(check); want = (int)Math.Min(total - done, sizes.Next(1, check.Length)); }
                }
                double ms = Clock.Ms - t, mbps = done * 8 / ms / 1000; rtts.Sort(); worst = rtts.Count > 0 ? rtts[(int)(rtts.Count * 0.9)] : 0;
                Check(string.Format("{0}: {1:0.0} Mbps ({2:0} %), espera {3:0} ms (9 de cada 10 veces), repetido {4:0.0} %", name, mbps, ca.Subida > 0 ? 100 * mbps / ca.Subida : 100, worst, 100.0 * la.BytesRepeated / Math.Max(1, la.BytesSent)),
                    (ca.Subida == 0 || mbps >= ca.Subida * share) && worst <= maxRtt);
                Check("  " + name + ": llega entero y en orden", done == total && got == sum);
                la.Dispose(); lb.Dispose();
            }
        }

        // ------------------------------------------------------------ encontrarse y abrirse paso

        static void Meetings(string only)
        {
            PruebaSesion.Prepare();
            try { MeetAll(only); } finally { PruebaSesion.CleanUp(); }
        }

        static void MeetAll(string only)
        {
            Action<RedSimulada.Casa> normal = c => { }, pool = c => c.Direcciones = 16, open = c => c.Filtro = Filtro.Ninguno, loose = c => c.Filtro = Filtro.Direccion,
                hard = c => c.PuertoPorDestino = true, slow = c => { c.Subida = 10; c.Bajada = 50; c.Retardo = 40; c.Perdida = 0.03; c.Variacion = 10; };
            Action<RedSimulada.Casa> six = c => { c.PuertoPorDestino = true; c.Ip6 = System.Net.IPAddress.Parse("2001:db8:ffff:" + c.Nombre.Length + "::1"); }, onlySix = c => { six(c); c.Ip4 = null; };
            var all = new List<Action>
            {
                () => Meet("dos routers normales", normal, normal, true),
                () => Meet("la operadora del que recibe reparte sus salidas entre 16 direcciones", pool, normal, true),
                () => Meet("la del que llama", normal, pool, true),
                () => Meet("las dos", pool, pool, true, 27000),
                () => Meet("el que llama cambia de puerto con cada destino", loose, hard, true),
                () => Meet("el que recibe cambia de puerto con cada destino", hard, loose, true),
                () => Meet("líneas lentas que pierden un 3 %", slow, slow, true),
                () => Meet("con IPv6, aunque los dos cambien de puerto en IPv4", six, six, true),
                () => Meet("solo con IPv6", onlySix, onlySix, true),
                () => Meet("cambio de puerto contra un router estricto", normal, hard, false),
            };
            int k; if (int.TryParse(only, out k)) all[k](); else all.ForEach(x => x());
        }

        static void Meet(string name, Action<RedSimulada.Casa> host, Action<RedSimulada.Casa> caller, bool expected, int patience = 15000)
        {
            using (var net = new RedSimulada())
            {
                RedSimulada.Casa h = net.Nueva("recibe", host), c = net.Nueva("llama!", caller);
                Dht.TestEntrances = net.Publica(80, 0.45, false); if (h.Ip6 != null) Dht.TestEntrances = Dht.TestEntrances.Concat(net.Publica(60, 0.45, true)).ToList();
                Doorway.Forget(); Datagrams.TestOpen = side => net.Abrir(side ? h : c);
                using (Host.HostServer s = PruebaSesion.NewHost("internet", x => x.InternetEnabled = true))
                {
                    double t = Clock.Ms;
                    bool ready = PruebaSesion.Until(15000, () => s.Internet.State == InternetHost.Phase.Ready); double up = Clock.Ms - t; t = Clock.Ms;
                    if (java != null)
                    {
                        using (var m = new Movil(() => net.Abrir(c), c.Ip6 != null, Dht.TestEntrances, s, s.TemporaryPassword, expected ? "" : "espera=camino directo"))
                            Check(name + ": " + m.Fin(expected ? patience + 15000 : 30000), ready && m.Bien);
                        Datagrams.TestOpen = null; Dht.TestEntrances = null;
                        return;
                    }
                    using (var v = new PruebaSesion.View(s.Settings.DeviceId, s.TemporaryPassword, a => { a.Internet = true; a.Find = n => null; }))
                    {
                        bool on = v.WaitActive(expected ? patience : 26000);
                        Check(string.Format("{0}: {1}", name, on ? string.Format("listo en {0:0.0} s; conecta en {1:0.0} s", up / 1000, (Clock.Ms - t) / 1000) : v.Client.Detail), ready && on == expected && (!on || (v.Client.RouteText == "Directa por Internet" && !v.Client.Relayed)));
                        if (on) Check("  y llega vídeo", PruebaSesion.Until(5000, () => v.Count > 0));
                    }
                }
                Datagrams.TestOpen = null; Dht.TestEntrances = null;
            }
        }

        // ------------------------------------------------------------ lo que puede pasar despues

        // Dos casas y la red publica, con el equipo que recibe ya listo.
        sealed class Mundo : IDisposable
        {
            public readonly RedSimulada Net = new RedSimulada(); public readonly RedSimulada.Casa Recibe, Llama; public Host.HostServer Host; public readonly List<Ep> Entradas;
            public Mundo(Action<RedSimulada.Casa> recibe = null, Action<RedSimulada.Casa> llama = null, bool six = false)
            {
                Recibe = Net.Nueva("recibe", recibe); Llama = Net.Nueva("llama!", llama);
                Entradas = Net.Publica(80, 0.45, false); if (six) Entradas = Entradas.Concat(Net.Publica(60, 0.45, true)).ToList();
                Dht.TestEntrances = Entradas; Doorway.Forget(); Datagrams.TestOpen = side => Net.Abrir(side ? Recibe : Llama);
            }
            public void Abrir(bool espera = true)
            {
                Host = PruebaSesion.NewHost("internet", x => { x.InternetEnabled = true; if (x.PermanentVerifier == "") { x.SetPermanentPassword("Clave larga 2026"); x.Save(); } });
                if (espera) Check("se deja encontrar", Listo(15000));
            }
            public bool Listo(int ms) { return PruebaSesion.Until(ms, () => Host.Internet.State == InternetHost.Phase.Ready); }
            public PruebaSesion.View Ver(string clave = "Clave larga 2026", Action<RemoteClient.Access> mas = null) { return new PruebaSesion.View(Host.Settings.DeviceId, clave, a => { a.Internet = true; a.Find = n => null; if (mas != null) mas(a); }); }
            public void Dispose() { if (Host != null) Host.Dispose(); Net.Dispose(); Datagrams.TestOpen = null; Dht.TestEntrances = null; Doorway.Folder = null; }
        }

        static bool Images(PruebaSesion.View v, int ms) { int n = v.Count; return PruebaSesion.Until(ms, () => v.Count > n); }
        // Tiempo hasta volver a tener imagenes nuevas.
        static string Back(PruebaSesion.View v, int ms, out bool ok) { double t = Clock.Ms; ok = PruebaSesion.Until(ms, () => v.Active) && Images(v, 5000); return ok ? string.Format("{0:0.0} s", (Clock.Ms - t) / 1000) : v.Client.Phase + ", " + v.Client.Detail; }
        static void Cut(PruebaSesion.View v) { PruebaSesion.Until(15000, () => !v.Active); }

        static void Cases(string only)
        {
            PruebaSesion.Prepare(); Log.Console = Environment.GetEnvironmentVariable("PUENTE_LOG") != null;
            var all = new Action[] { Interrupted, NewAddress, Reopened, Rejected, Nearer, Remembered, OtherNetwork, Copying, Missing };
            try { int k; if (int.TryParse(only, out k)) all[k](); else all.ToList().ForEach(x => x()); } finally { PruebaSesion.CleanUp(); }
        }

        static void Interrupted()
        {
            Console.WriteLine("Se corta la línea durante la sesión"); bool ok;
            using (var m = new Mundo())
            {
                m.Abrir();
                using (var v = m.Ver())
                {
                    Check("conecta", v.WaitActive(15000) && Images(v, 5000));
                    m.Llama.Cortada = true; Thread.Sleep(2500); m.Llama.Cortada = false;
                    string s = Back(v, 15000, out ok); Check("un corte de 2,5 s: vuelve en " + s, ok);
                    m.Recibe.Cortada = true; Cut(v); Thread.Sleep(10000); m.Recibe.Cortada = false;
                    s = Back(v, 40000, out ok); Check("uno de unos 20 s: vuelve en " + s, ok && v.Client.RouteText == "Directa por Internet");
                }
                Check("al cerrar no queda nada abierto", PruebaSesion.Until(8000, () => m.Host.Sessions.Count == 0));
            }
        }

        static void NewAddress()
        {
            Console.WriteLine("El router del otro equipo se reinicia y le toca otra dirección"); bool ok;
            using (var m = new Mundo())
            {
                m.Abrir(); Thread.Sleep(4000);
                using (var v = m.Ver())
                {
                    Check("conecta", v.WaitActive(15000) && Images(v, 5000));
                    m.Recibe.Cortada = true; Thread.Sleep(3000); m.Net.Reiniciar(m.Recibe, "198.18.0.80"); m.Recibe.Cortada = false;
                    string s = Back(v, 60000, out ok); if (ok && !Images(v, 3000)) ok = false; Cut2(v, ref s, ref ok);
                    Check("la sesión vuelve sola en " + s, ok);
                }
                using (var v = m.Ver()) Check("y se puede volver a entrar" + (v.WaitActive(20000) ? "" : ": " + v.Client.Detail), v.Active);
            }
        }
        // La sesion tarda unos segundos en darse por cortada: hasta entonces parece seguir.
        static void Cut2(PruebaSesion.View v, ref string s, ref bool ok) { if (ok) return; double t = Clock.Ms; Cut(v); s = Back(v, 60000, out ok); if (ok) s = string.Format("{0:0.0} s", (Clock.Ms - t) / 1000); }

        static void Reopened()
        {
            Console.WriteLine("Puente se cierra y se abre en el otro equipo"); bool ok;
            using (var m = new Mundo())
            {
                m.Abrir(); string id = m.Host.Settings.DeviceId;
                using (var v = m.Ver())
                {
                    Check("conecta", v.WaitActive(15000) && Images(v, 5000));
                    m.Recibe.Cortada = true; Thread.Sleep(200); m.Host.Dispose(); m.Recibe.Cortada = false; Cut(v); // sin despedirse, como al irse la luz
                    m.Abrir(); Check("con el mismo número", m.Host.Settings.DeviceId == id);
                    string s = Back(v, 40000, out ok); Check("la sesión vuelve sola en " + s, ok);
                }
                m.Host.Settings.InternetEnabled = false; m.Host.Apply();
                Check("al apagarlo deja de atender", PruebaSesion.Until(3000, () => m.Host.Internet == null));
                using (var v = m.Ver()) Check("y quien llama sabe qué comprobar", v.WaitEnd(30000) && (v.Client.Detail.Contains("no aparece ni en esta red ni por Internet") || v.Client.Detail.Contains("no dejan abrir un camino directo")));
            }
        }

        static void Rejected()
        {
            Console.WriteLine("Contraseñas mal puestas desde Internet");
            using (var m = new Mundo())
            {
                m.Abrir(); string last = ""; int tries = 0;
                for (; tries < 12 && !last.Contains("ntentos"); tries++) using (var v = m.Ver("no es " + tries)) { v.WaitEnd(20000); last = v.Client.Detail; if (tries == 0) Check("la rechaza: " + last, v.Client.PasswordRejected); }
                Check("tras " + tries + " fallos, hace esperar: " + last, last.Contains("ntentos"));
                using (var v = m.Ver()) Check("también con la buena, mientras dura", v.WaitEnd(20000) && !v.Active);
            }
        }

        static void Nearer()
        {
            Console.WriteLine("Los dos en la misma red, con los números por Internet activados");
            using (var m = new Mundo())
            {
                m.Abrir();
                using (var v = m.Ver("Clave larga 2026", a => a.Find = n => { Thread.Sleep(80); return "127.0.0.1:" + m.Host.Port; }))
                    Check("va por la red de casa, no por Internet", v.WaitActive(10000) && v.Client.RouteText != "Directa por Internet" && v.Client.RouteText != null);
                // Guardado con la direccion de casa, pero ahora fuera: ahi no contesta nadie, o contesta otro.
                using (var otro = PruebaSesion.NewHost("vecino", null))
                using (var v = new PruebaSesion.View("127.0.0.1:" + otro.Port, "Clave larga 2026", a => { a.Internet = true; a.Find = n => null; a.Tag = Convert.FromBase64String(m.Host.Settings.DeviceTag); a.Others.Add(m.Host.Settings.DeviceId); }))
                    Check("si en su dirección hay ahora otro equipo, lo encuentra por Internet" + (v.WaitActive(20000) ? "" : ": " + v.Client.Detail), v.Active && v.Client.RouteText == "Directa por Internet");
            }
        }

        // Se busca por Internet sin que nadie lo haya pedido: lo que se cuenta cuando no aparece tiene que servirle a cualquiera.
        static void Missing()
        {
            Console.WriteLine("Un equipo que no aparece");
            using (var m = new Mundo())
            {
                m.Abrir(); const string Nobody = "123456789"; var said = new List<string>(); double t = Clock.Ms;
                using (var v = new PruebaSesion.View(Nobody, "x", a => { a.Internet = true; a.Find = n => null; }))
                {
                    v.Client.Changed += delegate { lock (said) said.Add(v.Client.Phase + ": " + v.Client.Detail); };
                    bool end = v.WaitEnd(30000); t = Clock.Ms - t; string why = v.Client.Detail;
                    Check(string.Format("un número que no tiene nadie: lo dice en {0:0.0} s", t / 1000), end && t < 9000 && why.Contains("no aparece ni en esta red ni por Internet"));
                    Check("y qué mirar en el otro equipo", why.Contains("con Puente abierto") && why.Contains("«Usarlo también desde Internet»") && v.Client.Advice == Advice.None);
                    lock (said) Check("mientras, cuenta lo que hace", said.Contains("Connecting: Buscándolo en esta red y por Internet…"));
                }
                // Guardados por su direccion, donde ahora no hay nadie o hay otro.
                using (var v = new PruebaSesion.View("127.0.0.1:1", "x", a => { a.Internet = true; a.Find = n => null; a.Others.Add(Nobody); }))
                    Check("si estaba guardado por su dirección, dice lo mismo", v.WaitEnd(30000) && v.Client.Detail.Contains("no aparece ni en esta red ni por Internet"));
                using (var otro = PruebaSesion.NewHost("vecino", null))
                using (var v = new PruebaSesion.View("127.0.0.1:" + otro.Port, "x", a => { a.Internet = true; a.Find = n => null; a.Tag = Crypto.Random(8); a.Others.Add(Nobody); }))
                    Check("y si allí contesta otro equipo, eso es lo que cuenta", v.WaitEnd(30000) && v.Client.DifferentHost);
                using (var v = new PruebaSesion.View("127.0.0.1:1", "x", a => { a.Find = n => null; a.Others.Add(Nobody); }))
                    Check("con Internet apagado, ofrece buscarlo por su número", v.WaitEnd(30000) && v.Client.Advice == Advice.Internet);
                using (var v = new PruebaSesion.View("127.0.0.1:1", "x", a => a.Find = n => null))
                    Check("si no se sabe su número, no lo ofrece", v.WaitEnd(30000) && v.Client.Advice == Advice.None);
                m.Llama.Cortada = true; t = Clock.Ms;
                using (var v = m.Ver())
                {
                    bool end = v.WaitEnd(30000); t = Clock.Ms - t;
                    Check(string.Format("sin salida a esa red, lo dice en {0:0.0} s", t / 1000), end && t < 12000 && v.Client.Detail.Contains("desde aquí no se le puede buscar por Internet") && v.Client.Advice == Advice.Tailscale);
                }
            }
        }

        static void Remembered()
        {
            Console.WriteLine("Lo que se recuerda de la red pública");
            string folder = Path.Combine(PruebaSesion.Folder, "recuerdo"), file = Path.Combine(folder, "internet.bin"); Directory.CreateDirectory(folder);
            using (var m = new Mundo())
            {
                Doorway.Folder = folder; m.Abrir(); m.Host.Dispose();
                // En esta red de 80 equipos puede no haber ocho encendidos cerca de la clave; se guarda desde cuatro, de 26 bytes cada uno.
                bool saved = PruebaSesion.Until(5000, () => File.Exists(file) && new FileInfo(file).Length > 4 * 26); byte[] good = File.ReadAllBytes(file);
                Check("se guarda al cerrar: " + good.Length / 26 + " equipos", saved);
                Doorway.Forget(); Dht.TestEntrances = new List<Ep>(); double t = Clock.Ms; m.Abrir();
                Check(string.Format("y la próxima vez entra sin las entradas conocidas, en {0:0.0} s", (Clock.Ms - t) / 1000), m.Host.Internet.State == InternetHost.Phase.Ready); m.Host.Dispose(); Thread.Sleep(500);
                Dht.TestEntrances = m.Entradas; var azar = new Random(5); int bad = 0;
                for (int i = 0; i < 4; i++)
                {
                    var b = (byte[])good.Clone(); if (i == 0) b = new byte[0]; else if (i == 1) Array.Resize(ref b, b.Length / 3); else if (i == 2) azar.NextBytes(b); else for (int j = 0; j < 40; j++) b[azar.Next(b.Length)] = (byte)azar.Next(256);
                    File.WriteAllBytes(file, b); Doorway.Forget(); m.Abrir(false); if (!m.Listo(15000)) bad++; m.Host.Dispose(); Thread.Sleep(500);
                }
                Check("un archivo dañado no molesta", bad == 0);
            }
        }

        static void OtherNetwork()
        {
            Console.WriteLine("El otro equipo cambia de red");
            using (var m = new Mundo(null, c => c.Ip6 = IPAddress.Parse("2001:db8:ffff:2::1"), true))
            {
                m.Recibe.Cortada = true; m.Abrir(false);
                Check("sin red, lo dice", PruebaSesion.Until(30000, () => m.Host.Internet.State == InternetHost.Phase.Failed));
                m.Recibe.Cortada = false; double t = Clock.Ms; Moved(m.Host);
                Check("al volver la red " + (m.Listo(20000) ? string.Format("está listo en {0:0.0} s", (Clock.Ms - t) / 1000) : "sigue sin estar"), m.Host.Internet.State == InternetHost.Phase.Ready);
                using (var v = m.Ver())
                {
                    Check("conecta por IPv4", v.WaitActive(15000));
                    // Otra red, con IPv6 y con un router dificil: solo se puede entrar por IPv6.
                    m.Recibe.Ip6 = IPAddress.Parse("2001:db8:ffff:1::1"); m.Net.Reiniciar(m.Recibe, "198.18.0.90"); m.Recibe.PuertoPorDestino = m.Llama.PuertoPorDestino = true; t = Clock.Ms; Moved(m.Host);
                    Cut(v); bool ok; string s = Back(v, 60000, out ok); Check("al pasar a otra red, la sesión vuelve sola en " + s, ok);
                }
            }
        }
        static void Moved(Host.HostServer h) { typeof(InternetHost).GetMethod("Moved", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Invoke(h.Internet, null); }

        static void Copying()
        {
            Console.WriteLine("Copiar archivos por una línea de 40 Mbps de subida");
            using (var m = new Mundo(c => { c.Subida = 40; c.Bajada = 100; c.Retardo = 12; }, c => { c.Subida = 40; c.Bajada = 100; c.Retardo = 8; }))
            {
                m.Abrir(); const int Mb = 40; string big = Path.Combine(PruebaSesion.Folder, "grande.bin"), to = Path.Combine(PruebaSesion.Folder, "llega"); PruebaArchivos.Fill(big, (long)Mb << 20, 1); Directory.CreateDirectory(to);
                var links = new List<UdpLink>(); if (Log.Console) UdpLink.TestNew = l => { lock (links) links.Add(l); };
                using (var c = new PruebaArchivos.Copier(m.Host.Settings.DeviceId, "Clave larga 2026", a => { a.Internet = true; a.Find = n => null; }))
                using (var v = m.Ver())
                {
                    Check("conecta para copiar, y a la vez una sesión", c.WaitActive(15000) && v.WaitActive(15000) && c.Client.RouteText == "Directa por Internet");
                    Thread.Sleep(1000); double before = v.Client.Rtt; if (Environment.GetEnvironmentVariable("PUENTE_SOLA") != null) v.Client.Dispose();
                    double t = Clock.Ms, tick = t; long had = 0; CopyJob j = c.Files.Copy(true, big, to); var rtt = new List<double>(); var line = new System.Text.StringBuilder("  MB/s cada segundo:");
                    while (!PruebaArchivos.Finished(j) && Clock.Ms - t < 40000)
                    {
                        Thread.Sleep(100); rtt.Add(v.Client.Rtt); if (Log.Console && rtt.Count < 110 && rtt.Count % 3 == 0) lock (links) foreach (UdpLink l in links) { string s = l.ToString(); if (!s.Contains(" 0 KB") && !s.StartsWith("Start 1")) Console.WriteLine("    {0,4} {1}", rtt.Count * 100, s); }
                        if (Clock.Ms - tick >= 1000) { long now = j.Done; line.AppendFormat(" {0:0.0}", (now - had) / 1048.576 / (Clock.Ms - tick)); had = now; tick = Clock.Ms; }
                    }
                    Console.WriteLine(line);
                    double speed = Mb / ((Clock.Ms - t) / 1000); rtt.Sort();
                    Check(string.Format("{0} MB a {1:0.0} MB/s", Mb, speed), j.State == CopyState.Done && speed > 2.8 && new FileInfo(Path.Combine(to, "grande.bin")).Length == (long)Mb << 20);
                    Check(string.Format("la sesión sigue ágil mientras: {0:0} ms (sin copiar, {1:0})", rtt[rtt.Count / 2], before), rtt[rtt.Count / 2] < before + 45);
                }
            }
        }

        // ------------------------------------------------------------ la aplicacion de Android

        static string java, clases;

        // La parte de la aplicacion que no depende de Android, ejecutada con Java. Sus datagramas pasan por un puerto local, cada uno
        // con la direccion del otro extremo delante, y salen por la red que se quiera: la simulada o la de verdad.
        sealed class Movil : IDisposable
        {
            readonly Socket local = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp); readonly Func<Datagrams> abrir;
            readonly Dictionary<int, Datagrams> puertos = new Dictionary<int, Datagrams>(); readonly Process p; readonly List<string> dicho = new List<string>();
            volatile bool fin;

            public Movil(Func<Datagrams> abrir, bool six, List<Ep> entradas, Host.HostServer pc, string clave, string mas) : this(abrir, six, entradas, pc.Settings.DeviceId, clave, mas) { }
            public Movil(Func<Datagrams> abrir, bool six, List<Ep> entradas, string numero, string clave, string mas)
            {
                this.abrir = abrir; local.Bind(new IPEndPoint(IPAddress.Loopback, 0)); local.ReceiveBufferSize = 1 << 20;
                Util.Start("pasarela", ThreadPriority.AboveNormal, Salen);
                var i = new ProcessStartInfo(java, string.Format("-Dfile.encoding=UTF-8 -cp \"{0}\" es.puente.Interop internet pasarela={1} numero={2} \"clave={3}\" {4} {5} {6}",
                    clases, ((IPEndPoint)local.LocalEndPoint).Port, numero, clave, six ? "six=1" : "", entradas == null ? "" : "entradas=" + string.Join(",", entradas.Select(e => e.Address + ":" + e.Port)), string.Join(" ", mas.Split('|').Select(x => "\"" + x + "\""))));
                i.UseShellExecute = false; i.CreateNoWindow = true; i.RedirectStandardOutput = i.RedirectStandardError = true; i.StandardOutputEncoding = Encoding.UTF8;
                p = Process.Start(i);
                DataReceivedEventHandler h = (o, e) => { if (!string.IsNullOrEmpty(e.Data)) lock (dicho) dicho.Add(e.Data); };
                p.OutputDataReceived += h; p.ErrorDataReceived += h; p.BeginOutputReadLine(); p.BeginErrorReadLine();
            }

            void Salen()
            {
                var b = new byte[2048]; EndPoint de = new IPEndPoint(IPAddress.Any, 0);
                while (!fin)
                {
                    int n; try { n = local.ReceiveFrom(b, ref de); } catch (SocketException) { continue; } catch (ObjectDisposedException) { return; }
                    var a = (IPEndPoint)de; Datagrams d;
                    if (!puertos.TryGetValue(a.Port, out d))
                    {
                        puertos[a.Port] = d = abrir(); var vuelta = new IPEndPoint(IPAddress.Loopback, a.Port);
                        d.Received = delegate(Ep f, byte[] x, int m)
                        {
                            byte[] at = f.Compact(); var c = new byte[1 + at.Length + m]; c[0] = (byte)at.Length; Buffer.BlockCopy(at, 0, c, 1, at.Length); Buffer.BlockCopy(x, 0, c, 1 + at.Length, m);
                            try { local.SendTo(c, vuelta); } catch (SocketException) { } catch (ObjectDisposedException) { }
                        };
                    }
                    var data = new byte[n - 1 - b[0]]; Buffer.BlockCopy(b, 1 + b[0], data, 0, data.Length);
                    d.Send(Ep.Compact(b, 1, b[0] == 18), data, data.Length);
                }
            }

            public bool Bien { get { return p.HasExited && p.ExitCode == 0; } }
            public bool Dice(string que, int ms) { return PruebaSesion.Until(ms, () => { lock (dicho) return dicho.Exists(x => x.Contains(que)) || p.HasExited; }) && Dicho.Contains(que); }
            public string Dicho { get { lock (dicho) return string.Join("; ", dicho); } }
            public string Fin(int ms) { if (p.WaitForExit(ms)) p.WaitForExit(); else return "no termina. " + Dicho; return Dicho; }
            public void Dispose() { fin = true; if (!p.HasExited) try { p.Kill(); } catch (InvalidOperationException) { } local.Close(); foreach (Datagrams d in puertos.Values) d.Dispose(); }
        }

        // Lo ultimo que escribe la prueba al manejar el equipo ha llegado a su teclado.
        static bool Typed() { return PruebaSesion.TakeInputs().Any(i => i.Type == 1 && (i.Key.Flags & Native.Win32.KEY_UNICODE) != 0 && i.Key.Scan == 0x20AC); }

        static void MobileCases(string only)
        {
            PruebaSesion.Prepare(); Log.Console = Environment.GetEnvironmentVariable("PUENTE_LOG") != null; const string Clave = "Clave larga 2026";
            Action<RedSimulada.Casa> calle = c => { c.Subida = 8; c.Bajada = 25; c.Retardo = 35; c.Variacion = 12; c.Perdida = 0.01; }; // datos moviles
            Func<Mundo, string, string, Movil> desde = (m, clave, mas) => new Movil(() => m.Net.Abrir(m.Llama), false, m.Entradas, m.Host, clave, mas);
            var all = new Action[]
            {
                delegate
                {
                    using (var m = new Mundo(null, calle)) { m.Abrir(); using (var a = desde(m, Clave, "mide=1")) Check("con datos móviles: " + a.Fin(45000), a.Bien && Typed()); }
                },
                delegate
                {
                    using (var m = new Mundo())
                    {
                        m.Abrir();
                        using (var a = desde(m, "no es", "espera=contraseña no es correcta")) Check("contraseña mal puesta: " + a.Fin(30000), a.Bien);
                        using (var a = new Movil(() => m.Net.Abrir(m.Llama), false, m.Entradas, "123456789", "x", "espera=no aparece ni en esta red ni por Internet")) Check("un número que no tiene nadie: " + a.Fin(30000), a.Bien);
                    }
                },
                delegate
                {
                    using (var m = new Mundo())
                    {
                        m.Abrir(); m.Llama.Cortada = true;
                        using (var a = desde(m, Clave, "espera=desde aquí no se le puede buscar")) Check("sin conexión: " + a.Fin(30000), a.Bien);
                    }
                },
                delegate
                {
                    using (var m = new Mundo())
                    {
                        m.Abrir();
                        using (var a = desde(m, Clave, "sigue=1"))
                        {
                            Check("conecta y se queda", a.Dice("DENTRO", 20000)); int n = 0;
                            foreach (int s in new[] { 4, 10 })
                            {
                                m.Llama.Cortada = true; Thread.Sleep(s * 1000); PruebaSesion.TakeInputs(); m.Llama.Cortada = false; double t = Clock.Ms;
                                bool back = a.Dice("VUELVE " + ++n, 20000); t = Clock.Ms - t;
                                Check(string.Format("{0} s sin cobertura: la imagen vuelve sola en {1:0.0} s y se puede manejar. {2}", s, t / 1000, a.Dicho), back && PruebaSesion.Until(2000, Typed));
                            }
                        }
                    }
                },
                delegate
                {
                    using (var m = new Mundo())
                    {
                        m.Abrir();
                        using (var a = desde(m, Clave, "sigue=1|paciencia=3000"))
                        {
                            Check("conecta y se queda", a.Dice("DENTRO", 20000)); m.Llama.Cortada = true; double t = Clock.Ms; bool end = a.Dice("FIN", 45000);
                            Check(string.Format("si la cobertura no vuelve, al final lo dice, en {0:0.0} s: {1}", (Clock.Ms - t) / 1000, a.Dicho), end && a.Dicho.Contains("Se ha perdido la conexión"));
                            Check("y el PC queda libre", PruebaSesion.Until(20000, () => m.Host.Session == null));
                        }
                    }
                },
                delegate
                {
                    using (var m = new Mundo())
                    {
                        m.Abrir();
                        using (var a = desde(m, Clave, "sigue=1"))
                        {
                            Check("conecta y se queda", a.Dice("DENTRO", 20000)); m.Llama.Cortada = true; Thread.Sleep(9000); m.Host.Settings.SetPermanentPassword("Otra larga 2027"); m.Host.Settings.Save(); m.Llama.Cortada = false;
                            bool end = a.Dice("FIN", 20000); Check("si la contraseña cambia durante un corte, no insiste: " + a.Dicho, end && a.Dicho.Contains("La contraseña no es correcta"));
                        }
                    }
                },
                delegate
                {
                    using (var m = new Mundo())
                    {
                        m.Abrir();
                        using (var a = desde(m, Clave, "sigue=1|casa=" + m.Host.Port))
                            Check("al salir de casa pasa de la red local a Internet: " + (a.Dice("VUELVE 1", 30000) ? "" : "no vuelve. ") + a.Dicho, a.Dicho.Contains("VUELVE 1 por otro camino") && PruebaSesion.Until(2000, Typed));
                    }
                },
                delegate
                {
                    using (var m = new Mundo())
                    {
                        m.Abrir();
                        using (var a = desde(m, Clave, "sigue=1"))
                        {
                            Check("conecta y se queda", a.Dice("DENTRO", 20000)); double t = Clock.Ms; m.Host.Disconnect(); bool end = a.Dice("FIN", 8000);
                            Check(string.Format("si se corta desde el PC, se entera en {0:0.0} s: {1}", (Clock.Ms - t) / 1000, a.Dicho), end);
                        }
                    }
                },
                delegate
                {
                    using (var m = new Mundo())
                    {
                        m.Abrir();
                        foreach (int ms in new[] { 900, 1500, 2300 })
                            using (var a = desde(m, Clave, "cancela=" + ms)) Check("cancelar a los " + ms + " ms: " + a.Fin(30000), a.Bien);
                        Check("el PC sigue libre", PruebaSesion.Until(20000, () => m.Host.Session == null && m.Host.Sessions.Count == 0));
                    }
                },
                delegate
                {
                    using (var m = new Mundo())
                    {
                        m.Abrir();
                        using (var a = desde(m, Clave, "red=" + Discovery.TestPort)) Check("si está en la misma red, no sale a Internet: " + a.Fin(30000), a.Bien);
                    }
                },
                delegate
                {
                    using (var m = new Mundo(null, calle))
                    {
                        m.Abrir();
                        using (var a = desde(m, Clave, "mide=1")) { a.Dice("entra", 20000); PruebaSesion.Pattern.Noise = true; Check("con toda la pantalla cambiando sin parar: " + a.Fin(45000), a.Bien); }
                    }
                },
                delegate
                {
                    // Lo recordado de la red publica: la segunda vez entra sin las entradas conocidas.
                    string memoria = Path.Combine(PruebaSesion.Folder, "movil.bin");
                    using (var m = new Mundo())
                    {
                        m.Abrir();
                        using (var a = desde(m, Clave, "memoria=" + memoria)) Check("recuerda equipos de la red pública: " + a.Fin(30000), a.Bien && new FileInfo(memoria).Length > 4 * 26);
                        using (var a = new Movil(() => m.Net.Abrir(m.Llama), false, new List<Ep> { new Ep(IPAddress.Parse("203.9.113.9"), 6881) }, m.Host, Clave, "memoria=" + memoria)) Check("y con ellos basta la próxima vez: " + a.Fin(30000), a.Bien);
                        byte[] roto = File.ReadAllBytes(memoria); new Random(7).NextBytes(roto); File.WriteAllBytes(memoria, roto);
                        using (var a = desde(m, Clave, "memoria=" + memoria)) Check("si el archivo se daña, no molesta: " + a.Fin(30000), a.Bien);
                    }
                },
            };
            try { int k; if (int.TryParse(only, out k)) all[k](); else all.ToList().ForEach(x => x()); } finally { PruebaSesion.CleanUp(); }
        }

        // Un puerto de verdad con una sola clase de direcciones.
        sealed class Family : Datagrams
        {
            readonly UdpPort port = new UdpPort(); readonly bool six;
            public Family(bool six) { this.six = six; port.Received = (f, d, n) => { if (f.Six == six) Received(f, d, n); }; }
            public override bool Has(bool v6) { return v6 == six && port.Has(v6); }
            public override int Port(bool v6) { return port.Port(v6); }
            public override void Send(Ep to, byte[] data, int size) { if (to.Six == six) port.Send(to, data, size); }
            public override void Dispose() { port.Dispose(); }
        }

        // Todo de verdad, con un numero al azar, menos que los dos equipos son este: por IPv4 solo funciona si el router deja volver
        // a entrar lo que sale hacia su propia direccion.
        static void Real(bool six, bool four)
        {
            PruebaSesion.Prepare();
            try
            {
                foreach (bool v6 in new[] { false, true })
                {
                    if (v6 ? !six : !four) continue;
                    bool f = v6; Datagrams.TestOpen = side => new Family(f); Doorway.Forget();
                    using (Host.HostServer s = PruebaSesion.NewHost("real", x => x.InternetEnabled = true))
                    {
                        double t = Clock.Ms; bool ready = PruebaSesion.Until(20000, () => s.Internet.State == InternetHost.Phase.Ready); double up = Clock.Ms - t;
                        for (int i = 0; i < 2 && ready; i++)
                        {
                            t = Clock.Ms;
                            if (java != null) { using (var m = new Movil(() => new Family(f), f, null, s, s.TemporaryPassword, "")) Check("IPv" + (v6 ? 6 : 4) + ": " + m.Fin(45000), m.Bien); continue; }
                            using (var v = new PruebaSesion.View(s.Settings.DeviceId, s.TemporaryPassword, a => { a.Internet = true; a.Find = n => null; }))
                            {
                                bool on = v.WaitActive(25000);
                                Check(string.Format("IPv{0}: {1}", v6 ? 6 : 4, on ? string.Format("listo en {0:0.0} s; conecta en {1:0.0} s", up / 1000, (Clock.Ms - t) / 1000) : v.Client.Detail), on);
                                if (on) Check("  y llega vídeo", PruebaSesion.Until(5000, () => v.Count > 0));
                            }
                            Thread.Sleep(500);
                        }
                        if (!ready) Check("IPv" + (v6 ? 6 : 4) + ": no se llega a la red pública", false);
                    }
                }
            }
            finally { Datagrams.TestOpen = null; PruebaSesion.CleanUp(); }
        }

        // Un puerto de verdad que cuenta lo que pasa por el, cabeceras incluidas.
        sealed class Counted : Datagrams
        {
            readonly UdpPort port = new UdpPort(); public long Sent, Got;
            public Counted() { port.Received = (f, d, n) => { Interlocked.Add(ref Got, n + (f.Six ? 48 : 28)); Action<Ep, byte[], int> h = Received; if (h != null) h(f, d, n); }; }
            public override bool Has(bool v6) { return port.Has(v6); }
            public override int Port(bool v6) { return port.Port(v6); }
            public override void Send(Ep to, byte[] data, int size) { Interlocked.Add(ref Sent, size + (to.Six ? 48 : 28)); port.Send(to, data, size); }
            public override void Dispose() { port.Dispose(); }
        }

        // Lo que cuesta dejarse encontrar sin que llame nadie, en la red publica de verdad y con un numero al azar: es lo que hacen
        // todos los equipos mientras tienen Puente abierto.
        static void Resting()
        {
            PruebaSesion.Prepare(); Counted c = null; const int Seconds = 45; System.Diagnostics.Process p = System.Diagnostics.Process.GetCurrentProcess();
            try
            {
                using (Host.HostServer s = PruebaSesion.NewHost("reposo", null))
                {
                    Thread.Sleep(2000); GC.Collect(); p.Refresh(); long memory = p.PrivateMemorySize64;
                    Datagrams.TestOpen = side => c = new Counted(); Doorway.Forget(); s.Settings.InternetEnabled = true; s.Apply();
                    if (!PruebaSesion.Until(20000, () => s.Internet.State == InternetHost.Phase.Ready)) { Check("se llega a la red pública", false); return; }
                    Thread.Sleep(2500); long search = c.Sent + c.Got, sent = c.Sent, got = c.Got; double t = Clock.Ms;
                    p.Refresh(); TimeSpan cpu = p.TotalProcessorTime;
                    Thread.Sleep(Seconds * 1000); p.Refresh(); t = (Clock.Ms - t) / 1000;
                    double up = (c.Sent - sent) / t, down = (c.Got - got) / t, day = ((up + down) * 86400 + search * 86400.0 / 660) / 1048576;
                    Console.WriteLine("  cada búsqueda, una cada 11 minutos: {0:0} KB; el resto del tiempo: {1:0} bytes/s de subida y {2:0} de bajada; en un día entero, {3:0} MB; procesador, {4:0.00} % de un núcleo; memoria, {5:0.0} MB más", search / 1024.0, up, down, day, (p.TotalProcessorTime - cpu).TotalMilliseconds / (t * 10), (p.PrivateMemorySize64 - memory) / 1048576.0);
                    Check("en reposo apenas gasta", day < 120);
                }
            }
            finally { Datagrams.TestOpen = null; PruebaSesion.CleanUp(); }
        }

        // ------------------------------------------------------------ la red publica de verdad

        static void Public()
        {
            foreach (bool six in new[] { false, true })
            {
                Console.WriteLine(six ? "IPv6" : "IPv4");
                byte[] key = Crypto.Random(20), other = (byte[])key.Clone(); other[19] ^= 1;
                using (Datagrams a = Datagrams.Open(true)) using (Datagrams b = Datagrams.Open(false))
                {
                    if (!a.Has(six)) { Console.WriteLine("  este equipo no tiene"); continue; }
                    var da = new Dht(a, six); var db = new Dht(b, six);
                    a.Received = (f, d, n) => da.Receive(f, d, n); b.Received = (f, d, n) => db.Receive(f, d, n);
                    double t = Clock.Ms;
                    List<DhtNode> near = da.Search(key, 8, () => false, null);
                    Console.WriteLine("  primera búsqueda: {0:0} ms, {1} vecinos, {2} equipos conocidos; coinciden en {3} bits", Clock.Ms - t, near.Count, da.Known, string.Join(" ", near.Select(n => Bits(n.Id, key))));
                    Console.WriteLine("  desde fuera me ven en un puerto {0}; el router {1}", da.Outside.Empty ? "desconocido" : da.Outside.Port == 0 ? "?" : "conocido", da.Hard ? "usa un puerto distinto con cada destino" : "usa siempre el mismo");
                    var places = new List<string>(); var nets = new List<string>();
                    Console.WriteLine("  me han visto en (una letra por dirección, un número por su red): " + string.Join(" ", da.Seen().Select(e => { string h = e.Address.ToString(), w = string.Join(".", e.Address.GetAddressBytes().Take(six ? 8 : 3)); if (!places.Contains(h)) places.Add(h); if (!nets.Contains(w)) nets.Add(w); return (char)('A' + places.IndexOf(h)) + "" + nets.IndexOf(w) + ":" + e.Port; })) + "; puerto propio " + a.Port(six));
                    foreach (DhtNode n in near) da.Announce(n, key, n.Token);
                    Thread.Sleep(400);
                    var found = new List<Ep>(); double first = 0; t = Clock.Ms;
                    List<DhtNode> theirs = db.Search(key, 8, () => false, (n, l) => { lock (found) { if (first == 0) first = Clock.Ms - t; foreach (Ep e in l) if (!found.Contains(e)) found.Add(e); } });
                    Console.WriteLine("  segunda búsqueda, desde otro puerto: {0:0} ms, {1} vecinos, {2} en común; dirección encontrada a los {3:0} ms: {4}", Clock.Ms - t, theirs.Count, theirs.Count(x => near.Any(y => y.At.Equals(x.At))), first, found.Contains(da.Outside) ? "es la mía" : found.Count == 0 ? "no" : "otra");
                    // Cuantos de los vecinos guardan de verdad lo apuntado, y con que clave
                    int kept = 0, answered = 0, permits = 0; object gate = new object();
                    foreach (DhtNode n in near) da.Peers(n, key, (l, token) => { lock (gate) { answered++; if (l != null && l.Any(x => da.Seen().Contains(x))) kept++; } });
                    Thread.Sleep(1200);
                    Console.WriteLine("  de {0} vecinos contestan {1} y lo guardan {2}", near.Count, answered, kept);
                    // Una llamada: apuntarse en otra clave casi igual y ver cuanto tarda en verla quien pregunta
                    t = Clock.Ms;
                    foreach (DhtNode n in theirs) { DhtNode m = n; db.Peers(n, other, (l, token) => { if (token != null) { lock (gate) permits++; db.Announce(m, other, token); } }); }
                    double seen = 0;
                    for (int i = 0; i < 40 && seen == 0; i++) { DhtNode n = near[i % near.Count]; da.Peers(n, other, (l, token) => { if (l != null && l.Any(x => db.Seen().Contains(x))) lock (gate) if (seen == 0) seen = Clock.Ms - t; }); Thread.Sleep(150); }
                    Console.WriteLine("  llamada: permiso de {0} vecinos; se ve a los {1:0} ms (preguntando a uno cada 150 ms)", permits, seen);
                    Check((six ? "IPv6" : "IPv4") + ": se encuentran por la red pública", found.Contains(da.Outside) && seen > 0);
                }
            }
        }

        static int Bits(byte[] a, byte[] b) { for (int i = 0; i < 160; i++) if (((a[i / 8] ^ b[i / 8]) >> (7 - i % 8) & 1) != 0) return i; return 160; }
    }
}
