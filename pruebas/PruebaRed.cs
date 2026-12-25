// Pruebas de la capa de red: vectores oficiales de cifrado, saludo, suplantacion y canal.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Puente.Net;

namespace Puente.Pruebas
{
    static unsafe class PruebaRed
    {
        static int failures;
        public static void Check(string name, bool ok) { Console.WriteLine((ok ? "  bien   " : "  FALLO  ") + name); if (!ok) failures++; }

        static byte[] Hex(string h) { return Enumerable.Range(0, h.Length / 2).Select(i => Convert.ToByte(h.Substring(i * 2, 2), 16)).ToArray(); }

        /// <summary>Un puerto UDP que ahora no usa nadie.</summary>
        public static int FreeUdpPort()
        {
            using (var u = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)) { u.Bind(new IPEndPoint(IPAddress.Loopback, 0)); return ((IPEndPoint)u.LocalEndPoint).Port; }
        }

        /// <summary>Dos sockets conectados entre si dentro de este equipo.</summary>
        public static void Pair(out Socket a, out Socket b)
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            a = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            a.Connect(l.LocalEndpoint);
            b = l.AcceptSocket();
            l.Stop();
        }

        static void Vectors()
        {
            Check("PBKDF2-SHA256 (1 y 4096 vueltas)", Util.Equal(Crypto.Pbkdf2("password", Encoding.ASCII.GetBytes("salt"), 1, 32), Hex("120fb6cffcf8b32c43e7225256c4f837a86548c92ccc35480805987cb70be17b"))
                && Util.Equal(Crypto.Pbkdf2("password", Encoding.ASCII.GetBytes("salt"), 4096, 32), Hex("c5e478d59288c841aa530db6845c4c8d962893a001ce4e11a4963873aa98134a")));
            Check("HKDF-SHA256 (RFC 5869, caso 1)", Util.Equal(Crypto.Hkdf(Hex("0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b"), Hex("000102030405060708090a0b0c"), Hex("f0f1f2f3f4f5f6f7f8f9"), 42),
                Hex("3cb25f25faacd57a90434f64d0362f2a2d2d0a90cf1a5a4c5db02d56ecc4c5bf34007208d5b887185865")));
            using (var g = new AesGcm(new byte[32]))
            {
                var d = new byte[16]; var t = new byte[16];
                fixed (byte* pd = d, pt = t) g.Encrypt(0, null, 0, pd, 16, pt);
                Check("AES-256-GCM (NIST, caso 14)", Util.Equal(d, Hex("cea7403d4d606b6e074ec5d3baf39d18")) && Util.Equal(t, Hex("d0d1c8a799996bf0265b98b5d48ab919")));
                bool good, bad;
                fixed (byte* pd = d, pt = t) good = g.Decrypt(0, null, 0, pd, 16, pt);
                fixed (byte* pd = d, pt = t) { g.Encrypt(1, null, 0, pd, 16, pt); pd[3] ^= 1; bad = g.Decrypt(1, null, 0, pd, 16, pt); }
                Check("AES-GCM descifra lo bueno y rechaza un bit cambiado", good && !bad);
            }
        }

        static readonly byte[] salt = Crypto.Random(16), tag = Crypto.Random(8);
        static byte[] expected;

        /// <summary>Hace un saludo completo. Devuelve las claves de los dos lados o el error del visor.</summary>
        static Exception Shake(IList<Verifier> verifiers, string password, int locked, AuthStatus answer, Action<Socket, Socket> middle, out SessionKeys host, out SessionKeys viewer)
        {
            Socket a, b;
            Pair(out a, out b);
            Socket toHost = a;
            if (middle != null) { Socket c, d; Pair(out c, out d); toHost = c; Socket up = b, down = d; Pair(out a, out b); Socket hostSide = b; middle(down, hostSide); b = hostSide; }
            SessionKeys h = null, v = null; Exception error = null;
            Socket hs = b, vs = toHost;
            var t = Util.Start("equipo", ThreadPriority.Normal, delegate
            {
                try { AuthStatus st; h = Handshake.Accept(hs, tag, salt, Srp.Iterations, verifiers, locked, ok => ok ? answer : AuthStatus.WrongPassword, out st); }
                catch (Exception) { }
                finally { hs.Close(); }
            });
            try { byte[] got; v = Handshake.Connect(vs, password, expected, out got); if (!Util.Equal(got, tag)) throw new Exception("etiqueta"); }
            catch (Exception e) { error = e; }
            vs.Close();
            t.Join();
            host = h; viewer = v;
            return error;
        }

        static void Auth()
        {
            double t0 = Clock.Ms;
            var temp = new Verifier { Kind = PasswordKind.Temporary, Value = Srp.Verifier("k7m2p9xd", salt, Srp.Iterations) };
            Console.WriteLine("  crear verificador: {0:0} ms", Clock.Ms - t0);
            var perm = new Verifier { Kind = PasswordKind.Permanent, Value = Srp.Verifier(Crypto.NormalizePermanent("Una contraseña ñandú"), salt, Srp.Iterations) };
            var both = new[] { temp, perm };
            SessionKeys h, v;
            t0 = Clock.Ms;
            Exception e = Shake(both, "K7M2-p9xd ", 0, AuthStatus.Ok, null, out h, out v);
            Console.WriteLine("  saludo completo con dos contraseñas: {0:0} ms", Clock.Ms - t0);
            Check("contraseña temporal, con guion y mayúsculas", e == null && h != null && v != null && Util.Equal(h.ToHost, v.ToHost) && Util.Equal(h.ToViewer, v.ToViewer) && h.Used == PasswordKind.Temporary);
            Check("claves distintas en cada sentido", h != null && !Util.Equal(h.ToHost, h.ToViewer));
            SessionKeys first = h;
            e = Shake(both, "Una contraseña ñandú", 0, AuthStatus.Ok, null, out h, out v);
            Check("contraseña permanente", e == null && h != null && h.Used == PasswordKind.Permanent && Util.Equal(h.ToHost, v.ToHost));
            Check("claves nuevas en cada conexión", h != null && first != null && !Util.Equal(h.ToHost, first.ToHost));
            e = Shake(both, "k7m2p9xe", 0, AuthStatus.Ok, null, out h, out v);
            Check("contraseña incorrecta", h == null && v == null && e is AuthException && ((AuthException)e).Status == AuthStatus.WrongPassword);
            e = Shake(both, "", 0, AuthStatus.Ok, null, out h, out v);
            Check("contraseña vacía", h == null && v == null && e is AuthException);
            e = Shake(both, "k7m2p9xd", 90, AuthStatus.Ok, null, out h, out v);
            Check("bloqueado por intentos: " + (e == null ? "" : e.Message), h == null && v == null && e is AuthException && ((AuthException)e).Seconds == 90);
            e = Shake(both, "k7m2p9xd", 0, AuthStatus.Rejected, null, out h, out v);
            Check("rechazado en el otro equipo", h == null && v == null && e is AuthException && ((AuthException)e).Status == AuthStatus.Rejected);
            e = Shake(new Verifier[0], "k7m2p9xd", 0, AuthStatus.Ok, null, out h, out v);
            Check("sin contraseñas activas no se entra", h == null && v == null && e is AuthException && ((AuthException)e).Status == AuthStatus.NoPassword);

            expected = tag;
            e = Shake(both, "k7m2p9xd", 0, AuthStatus.Ok, null, out h, out v);
            Check("equipo esperado en esa dirección", e == null && h != null);
            expected = Crypto.Random(8);
            e = Shake(both, "k7m2p9xd", 0, AuthStatus.Ok, null, out h, out v);
            Check("en esa dirección hay otro equipo", h == null && e is OtherHostException);
            expected = null;

            // Un equipo falso que dice "correcto" sin conocer la contrasena.
            Socket a, b; Pair(out a, out b);
            var fake = Util.Start("falso", ThreadPriority.Normal, delegate
            {
                AuthStatus st;
                try { Handshake.Accept(b, tag, salt, Srp.Iterations, new[] { new Verifier { Kind = PasswordKind.Temporary, Value = Srp.Verifier("otra", salt, Srp.Iterations) } }, 0, ok => AuthStatus.Ok, out st); } catch (Exception) { }
                b.Close();
            });
            v = null; e = null;
            try { byte[] got; v = Handshake.Connect(a, "k7m2p9xd", null, out got); } catch (Exception x) { e = x; }
            a.Close(); fake.Join();
            Check("equipo que se hace pasar por otro", v == null && e != null);

            // A = 0 y A = N: con SRP mal hecho se entraria sin contrasena.
            foreach (byte[] evil in new[] { new byte[Srp.Size], Srp.ToBytes(Srp.N) })
            {
                var srv = new Srp.Server(temp.Value);
                Check("valor trucado del visor rechazado", srv.Key(evil) == null);
            }
            var client = new Srp.Client();
            Check("valor trucado del equipo rechazado", client.Key(new byte[Srp.Size], "x", salt, Srp.Iterations) == null);
        }

        static void Channels()
        {
            Socket a, b; Pair(out a, out b);
            byte[] k1 = Crypto.Random(32), k2 = Crypto.Random(32);
            var ca = new Channel(a, k1, k2); var cb = new Channel(b, k2, k1);
            var order = new List<int>(); int bad = 0, big = 0; long bytes = 0;
            var done = new ManualResetEvent(false); string closedWhy = "?"; var closed = new ManualResetEvent(false);
            var payload = Crypto.Random(3000000);
            const int Total = 24;
            cb.Start("b", delegate(Packet p)
            {
                if (p.Type == 1) { lock (order) order.Add(p.Read().I32()); return; }
                Reader r = p.Read(); int n = r.I32();
                for (int i = 0; i < n; i += 997) if (r.Data[r.Pos + i] != payload[i]) { bad++; break; }
                bytes += p.Size;
                if (++big == Total) done.Set();
            }, delegate(string why) { closedWhy = why; closed.Set(); });
            ca.Start("a", delegate { }, delegate { });
            double t0 = Clock.Ms;
            for (int i = 0; i < Total; i++)
            {
                var p = Packet.Create(2, payload.Length + 16); p.I32(payload.Length).Raw(payload, 0, payload.Length);
                ca.Send(i % 2 == 0 ? Lane.Video : Lane.Files, p);
            }
            for (int i = 0; i < 200; i++) { var p = Packet.Create(1); p.I32(i); ca.Send(Lane.Control, p); if (i % 20 == 0) Thread.Sleep(1); }
            bool ok = done.WaitOne(20000);
            double ms = Clock.Ms - t0;
            Check(string.Format("{0} mensajes de 3 MB por dos vías, {1:0} MB/s cifrados", big, bytes / 1048576.0 / ms * 1000), ok && bad == 0);
            Thread.Sleep(20);
            lock (order) Check("200 mensajes urgentes entregados en orden", order.Count == 200 && order.SequenceEqual(Enumerable.Range(0, 200)));

            // Urgencia: con la cola llena de archivos, cuanto tarda un mensaje de control.
            double worst = 0;
            var got = new AutoResetEvent(false);
            cb.Dispose(); ca.Dispose();
            Check("aviso de cierre en el otro lado", closed.WaitOne(2000));
            Pair(out a, out b);
            ca = new Channel(a, k1, k2); cb = new Channel(b, k2, k1);
            cb.Start("b", delegate(Packet p) { if (p.Type == 1) got.Set(); }, delegate { });
            ca.Start("a", delegate { }, delegate { });
            for (int i = 0; i < 30; i++) { var p = Packet.Create(2, payload.Length + 16); p.I32(payload.Length).Raw(payload, 0, payload.Length); ca.Send(Lane.Files, p); }
            for (int i = 0; i < 20; i++) { t0 = Clock.Ms; ca.Send(Lane.Control, Packet.Create(1)); got.WaitOne(2000); worst = Math.Max(worst, Clock.Ms - t0); Thread.Sleep(2); }
            Check(string.Format("con 90 MB de archivos en cola, un clic tarda como mucho {0:0.0} ms", worst), worst < 60);
            ca.Dispose(); cb.Dispose();

            // Alguien cambia un bit por el camino.
            Pair(out a, out b);
            Socket c, d; Pair(out c, out d);
            ca = new Channel(a, k1, k2); cb = new Channel(d, k2, k1);
            string why2 = null; int delivered = 0; var shut = new ManualResetEvent(false);
            cb.Start("b", delegate { delivered++; }, delegate(string w) { why2 = w; shut.Set(); });
            ca.Start("a", delegate { }, delegate { });
            var m = Packet.Create(9); m.Str("hola"); ca.Send(Lane.Control, m);
            var raw = new byte[4096]; int got2 = b.Receive(raw);
            c.Send(raw, got2, SocketFlags.None);
            m = Packet.Create(9); m.Str("adios"); ca.Send(Lane.Control, m);
            got2 = b.Receive(raw); raw[7] ^= 0x10; c.Send(raw, got2, SocketFlags.None);
            shut.WaitOne(2000);
            Check("dato alterado por el camino: se corta (" + why2 + ")", delivered == 1 && why2 != null);
            ca.Dispose(); cb.Dispose();

            // Repetir un trozo ya enviado tampoco sirve.
            Pair(out a, out b); Pair(out c, out d);
            ca = new Channel(a, k1, k2); cb = new Channel(d, k2, k1);
            delivered = 0; shut.Reset();
            cb.Start("b", delegate { delivered++; }, delegate { shut.Set(); });
            ca.Start("a", delegate { }, delegate { });
            ca.Send(Lane.Control, Packet.Create(9)); got2 = b.Receive(raw);
            c.Send(raw, got2, SocketFlags.None); c.Send(raw, got2, SocketFlags.None);
            shut.WaitOne(2000);
            Check("trozo repetido: se corta", delivered == 1);
            ca.Dispose(); cb.Dispose();
        }

        static void Numbers()
        {
            Func<string, string> read = x => { try { return Target.Parse(x, 21900).Id ?? "-"; } catch (FormatException e) { return e.Message; } };
            Check("reconoce un número escrito de varias maneras", new[] { "482913770", "482 913 770", " 482-913-770 ", "48 29 13 77 0" }.All(x => read(x) == "482913770"));
            Check("y no lo confunde con una dirección", new[] { "192.168.1.5", "pc-482913770", "10.0.0.2:21900", "fe80::1", "482913770.example.com" }.All(x => read(x) == "-"));
            Check("si le faltan o le sobran cifras, lo dice: " + read("1234 5678"), new[] { "1234 5678", "1234567890", "7" }.All(x => read(x).Contains("9 cifras")));
            List<string> some = Enumerable.Range(0, 1000).Select(i => Target.NewId()).ToList();
            Check("los números nuevos tienen 9 cifras y no se repiten", some.All(Target.IsId) && some.Distinct().Count() >= some.Count - 1);

            Func<string, string> code = x => { ServerCode c = ServerCode.Parse(x); return c == null ? null : c.Address + "|" + c.Key; };
            Check("lee el código de un servidor", code("puente://casa.example.com/abc") == "casa.example.com|abc" && code(" PUENTE://83.45.1.2:443/abc\r\n") == "83.45.1.2:443|abc" && code("casa.example.com/abc") == "casa.example.com|abc" && code("puente://[2a01:4f8::1]:443/abc") == "[2a01:4f8::1]:443|abc");
            Check("y no lo confunde con otra cosa", new[] { null, "", "casa.example.com", "puente://", "/abc", "482913770/abc", "hola que tal/abc", "puente://casa:99999/abc", new string('x', 700) + "/a" }.All(x => code(x) == null));
            Check("el puerto de siempre no hace falta ponerlo", new ServerCode("casa.example.com:21910", "k").ToString() == "puente://casa.example.com/k" && new ServerCode("[2a01:4f8::1]:21910", "k").ToString() == "puente://[2a01:4f8::1]/k" && new ServerCode("2a01:4f8::21910", "k").Address == "2a01:4f8::21910" && new ServerCode("83.45.1.2:443", "k").ToString() == "puente://83.45.1.2:443/k");
            // Lo mismo que escribe rele.py.
            Check("claves con cualquier letra o signo", new ServerCode("h", "relé/ñ 1").ToString() == "puente://h/rel%C3%A9%2F%C3%B1%201" && ServerCode.Parse(new ServerCode("h", "a%/ñ €+&?#").ToString()).Key == "a%/ñ €+&?#");
        }

        /// <summary>Hace una pregunta a mano y devuelve cuantas respuestas llegan en medio segundo, y la primera.</summary>
        static int Ask(byte[] question, int times, out byte[] first)
        {
            using (var u = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                u.Bind(new IPEndPoint(IPAddress.Loopback, 0)); u.ReceiveTimeout = 500; first = null; int count = 0;
                for (int i = 0; i < times; i++) u.SendTo(question, new IPEndPoint(IPAddress.Loopback, Discovery.TestPort));
                var b = new byte[500];
                try { while (true) { int n = u.Receive(b); if (first == null) first = b.Take(n).ToArray(); count++; } } catch (SocketException) { }
                return count;
            }
        }
        static byte[] Question(string what, string about) { return Encoding.ASCII.GetBytes(what).Concat(Crypto.Random(8)).Concat(Encoding.ASCII.GetBytes(about)).ToArray(); }

        /// <summary>
        /// Lo que contesta "tailscale status --json", con las mismas claves que usa el programa de verdad. Cada equipo se
        /// escribe como "nombre sistema direccion si|no" (encendido o no).
        /// </summary>
        public static string Status(string state, params string[] peers)
        {
            Func<string, string> computer = delegate(string x)
            {
                string[] p = x.Split(' ');
                return "{\"ID\":\"n1\",\"HostName\":\"" + p[0] + "\",\"DNSName\":\"" + p[0] + ".tail1234.ts.net.\",\"OS\":\"" + p[1] + "\",\"UserID\":12345678901234,\"TailscaleIPs\":[\"fd7a:115c:a1e0::1\",\"" + p[2] + "\"],\"Online\":" + (p[3] == "si" ? "true" : "false") + "}";
            };
            return "{\"Version\":\"1.90.0\",\"BackendState\":\"" + state + "\",\"AuthURL\":\"\",\"TailscaleIPs\":" + (state == "Running" ? "[\"100.101.1.1\"]" : "null") + ",\"Self\":" + (state == "Running" ? computer("ESTE windows 100.101.1.1 si") : "{\"HostName\":\"ESTE\",\"TailscaleIPs\":null,\"Online\":false}")
                + ",\"Peer\":" + (peers.Length == 0 ? "null" : "{" + string.Join(",", peers.Select((x, i) => "\"nodekey:" + i + "\":" + computer(x))) + "}") + ",\"User\":null}";
        }

        static void Tail()
        {
            Tailnet t = Tailscale.Parse(Status("Running", "Sobremesa windows 100.101.1.2 si", "MOVIL android 100.101.1.3 si", "APAGADO windows 100.101.1.4 no", "Portátil Windows 100.101.1.5 si"));
            Check("sabe su dirección y qué equipos con Windows hay encendidos", t.State == TailscaleState.Running && t.Own == "100.101.1.1" && string.Join(" ", t.Peers) == "100.101.1.2 100.101.1.5" && string.Join(" ", t.Names) == "Sobremesa Portátil");
            t = Tailscale.Parse(Status("Running"));
            Check("sin más equipos", t.State == TailscaleState.Running && t.Peers.Count == 0);
            Check("sin instalar, apagado o sin sesión iniciada", Tailscale.Parse(null).State == TailscaleState.Missing && Tailscale.Parse(Status("Stopped", "A windows 100.101.1.2 no")).State == TailscaleState.Stopped && Tailscale.Parse(Status("NoState")).State == TailscaleState.Stopped && Tailscale.Parse(Status("NeedsLogin")).State == TailscaleState.NeedsLogin && Tailscale.Parse(Status("NeedsMachineAuth")).State == TailscaleState.NeedsLogin);
            Check("respuestas que no se entienden", new[] { "", "failed to connect", "[]", "7", "{", "{\"BackendState\":3}", "null" }.All(x => Tailscale.Parse(x).State == TailscaleState.Stopped) && Tailscale.Parse("{\"BackendState\":\"Running\",\"Self\":[],\"Peer\":{\"a\":null,\"b\":3,\"c\":{\"OS\":\"windows\",\"TailscaleIPs\":[null,\"x\",5]}}}").Peers.Count == 0);
            t = Tailscale.Parse(Status("Running", Enumerable.Range(0, 300).Select(i => "PC" + i + " windows 100.102." + i / 250 + "." + (i % 250 + 1) + " si").ToArray()));
            Check("no pregunta a más de 100", t.Peers.Count == 100);
            Check("reconoce sus direcciones", new[] { "100.64.0.1", "100.127.255.254", "::ffff:100.72.4.9", "fd7a:115c:a1e0::53" }.All(x => Tailscale.InRange(IPAddress.Parse(x))) && !new[] { "100.63.0.1", "100.128.0.1", "10.0.0.1", "192.168.1.5", "fd7a:115c:a1e1::1", "::1" }.Any(x => Tailscale.InRange(IPAddress.Parse(x))));
            Check("y las direcciones de casa, escritas de cualquier manera", new[] { "192.168.1.5", "10.0.0.3:21901", "[fe80::1]:5000" }.All(Discovery.IsLan) && !new[] { "100.72.4.9", "100.72.4.9:5000", "83.45.1.2", "482913770", "482 913 770", "casa.example.com", "", "a b", "192.168.1.5:99999" }.Any(Discovery.IsLan));
        }

        static void Search()
        {
            Host.HostServer.LoopbackOnly = true; // las preguntas no salen de este equipo
            Discovery.TestPort = FreeUdpPort();  // ni llegan al Puente que haya abierto en el
            Check("distingue direcciones de casa, de Tailscale y de Internet", new[] { "192.168.1.5", "10.0.0.3", "172.20.0.9" }.All(x => Discovery.IsLan(IPAddress.Parse(x)))
                && !Discovery.IsLan(IPAddress.Parse("100.72.4.9")) && Discovery.IsPrivate(IPAddress.Parse("100.72.4.9")) && !Discovery.IsPrivate(IPAddress.Parse("83.45.1.2")) && !Discovery.IsPrivate(IPAddress.Parse("100.20.1.1")));
            var s = new App.Settings(); s.DeviceTag = Convert.ToBase64String(Crypto.Random(8)); s.DeviceId = Target.NewId();
            using (Discovery.Responder r = Discovery.Announce(s, 12345, true))
            {
                Check("puerto de búsqueda abierto", r != null);
                List<FoundHost> l = Discovery.Search(500, "");
                Check("encuentra un equipo y sabe cómo llegar a él", l.Count == 1 && l[0].Name == Environment.MachineName && l[0].Port == 12345 && l[0].Tag == s.DeviceTag && l[0].Id == s.DeviceId && l[0].System.StartsWith("Windows"));
                Check("no se encuentra a sí mismo", Discovery.Search(300, s.DeviceTag).Count == 0);
                double t = Clock.Ms; string at = Discovery.Find(s.DeviceId); t = Clock.Ms - t;
                Check("encuentra un equipo por su número (" + t.ToString("0") + " ms)", at == "127.0.0.1:12345" && t < 500);
                Check("y por su etiqueta", Discovery.Locate(s.DeviceTag) == "127.0.0.1:12345");
                t = Clock.Ms; at = Discovery.Find(Target.NewId()); t = Clock.Ms - t;
                Check("si nadie tiene ese número, no espera más de la cuenta (" + (t / 1000).ToString("0.0") + " s)", at == null && t < 3000);
                byte[] first;
                Check("no contesta a preguntas mal hechas", new[] { new byte[0], new byte[6], Encoding.ASCII.GetBytes("PNTE?2"), Question("PNTE?2", s.DeviceId.Substring(1)), Question("PNTE?2", s.DeviceId + "0"), Question("PNTE?1", "x"), Question("PNTE?9", ""), Question("PNTE?3", ""), Crypto.Random(300) }.All(q => Ask(q, 1, out first) == 0));
                Thread.Sleep(1100);
                int many = Ask(Question("PNTE?1", ""), 60, out first);
                Check("ni a una avalancha: " + many + " de 60", many > 0 && many <= 20);
                Thread.Sleep(1100);
                s.Discoverable = false;
                Check("si no quiere aparecer en la lista, solo contesta a quien ya sabe su número", Discovery.Search(300, "").Count == 0 && Discovery.Find(s.DeviceId) == "127.0.0.1:12345");
                Check("y ni entonces dice cómo se llama", Ask(Question("PNTE?2", s.DeviceId), 1, out first) == 1 && !Encoding.UTF8.GetString(first).Contains(Environment.MachineName));
                Check("un segundo Puente no puede ocupar el mismo puerto", Discovery.Announce(s, 1, false) == null);
            }
            Check("al cerrarlo deja de contestar", Discovery.Search(300, "").Count == 0);

            // En la red de Tailscale no hay difusion: 127.0.0.2 hace de equipo al que solo se llega preguntandole a el.
            IPAddress far = IPAddress.Parse("127.0.0.2"); s.Discoverable = true;
            Tailscale.TestStatus = () => Status("Running", "LEJOS windows 127.0.0.2 si", "NADIE windows 127.0.0.3 si");
            using (Discovery.Announce(s, 12345, true, far))
            {
                double t = Clock.Ms; string at = Discovery.Find(s.DeviceId); t = Clock.Ms - t;
                Check("encuentra un equipo de Tailscale por su número (" + t.ToString("0") + " ms)", at == "127.0.0.2:12345" && t < 1500);
                Check("y por su etiqueta", Discovery.Locate(s.DeviceTag) == "127.0.0.2:12345");
                int calls = 0; double first = 0; t = Clock.Ms;
                List<FoundHost> l = Discovery.Search(500, "", delegate(List<FoundHost> x) { calls++; first = Clock.Ms - t; });
                Check("sale en la lista en cuanto contesta (" + first.ToString("0") + " ms)", l.Count == 1 && l[0].Address.Equals(far) && calls == 1 && first < 1500 && Tailscale.Owns(l[0].Address));
                using (Discovery.Announce(s, 12346, true))
                {
                    l = Discovery.Search(500, "");
                    Check("si está en las dos redes, sale una vez y por la de aquí", l.Count == 1 && l[0].Address.Equals(IPAddress.Loopback) && Discovery.Find(s.DeviceId) == "127.0.0.1:12346");
                }
                Tailscale.TestStatus = () => { Thread.Sleep(1500); return Status("Running", "LEJOS windows 127.0.0.2 si"); };
                Check("aunque Tailscale tarde en contestar", Discovery.Find(s.DeviceId) == "127.0.0.2:12345");
                Tailscale.TestStatus = () => Status("Stopped", "LEJOS windows 127.0.0.2 no");
                t = Clock.Ms; at = Discovery.Find(s.DeviceId); t = Clock.Ms - t;
                Check("con Tailscale apagado no lo encuentra, y no espera más (" + (t / 1000).ToString("0.0") + " s)", at == null && t < 3000);
            }
            Tailscale.TestStatus = null; Tailscale.Forget();
            string key = ServerCode.NewKey();
            using (var server = new RelayServer(IPAddress.Loopback, 0, key, System.IO.Path.GetTempPath())) // solo escribe cuando se registra un equipo
            {
                IPEndPoint found = Discovery.FindServer(key, server.Port);
                Check("encuentra el servidor que tiene su clave", found != null && found.Port == server.Port);
                Check("pero no el de otro", Discovery.FindServer(ServerCode.NewKey(), server.Port) == null);
            }
            using (var server = new RelayServer(IPAddress.Loopback, 0, "", System.IO.Path.GetTempPath())) Check("un servidor sin clave no se anuncia", Discovery.FindServer("", server.Port) == null);
            using (var u = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                u.Bind(new IPEndPoint(IPAddress.Loopback, 9)); u.ReceiveTimeout = 2000;
                var mac = new byte[] { 1, 2, 3, 4, 5, 6 }; var b = new byte[200];
                Discovery.Wake(new[] { mac });
                int n = u.Receive(b);
                Check("paquete de encendido por red", n == 102 && b.Take(6).All(x => x == 255) && Enumerable.Range(0, 96).All(i => b[6 + i] == mac[i % 6]));
            }
        }

        public static int Run(string[] args)
        {
            Console.WriteLine("Cifrado"); Vectors();
            Console.WriteLine("Contraseñas"); Auth();
            Console.WriteLine("Canal"); Channels();
            Console.WriteLine("Números y códigos"); Numbers();
            Console.WriteLine("Tailscale"); Tail();
            Console.WriteLine("Búsqueda en la red"); Search();
            return Finish();
        }

        public static int Finish()
        {
            Console.WriteLine(failures == 0 ? "RESULTADO: CORRECTO" : "RESULTADO: " + failures + " FALLOS");
            return failures;
        }
    }
}