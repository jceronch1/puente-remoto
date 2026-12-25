// Conectar por el numero de un equipo, sin saber su direccion: en la misma red, desde fuera y con el servidor en uno de los
// equipos. Todo ocurre dentro de este: "la red" es 127.0.0.1 y el router es de mentira.
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Puente.App;
using Puente.Host;
using Puente.Net;
using Puente.Service;
using Puente.Viewer;

namespace Puente.Pruebas
{
    static class PruebaNumero
    {
        static void Check(string n, bool ok) { PruebaRed.Check(n, ok); }
        static bool Until(int ms, Func<bool> f) { return PruebaSesion.Until(ms, f); }
        static string In(string name) { return Path.Combine(PruebaSesion.Folder, name); }

        public static void Run()
        {
            First();
            SameNetwork();
            Tail();
            OwnServer();
            Moving();
        }

        // ------------------------------------------------------------ numero propio

        static void First()
        {
            Console.WriteLine("Número propio");
            string id = Settings.Load(In("nuevo"), false).DeviceId;
            Check("cada equipo tiene el suyo desde el primer arranque: " + Target.FormatId(id), Target.IsId(id));
            Check("y lo conserva", Settings.Load(In("nuevo"), false).DeviceId == id);

            Func<string, Settings> old = delegate(string number)
            {
                Directory.CreateDirectory(In("anterior"));
                File.WriteAllText(Path.Combine(In("anterior"), "ajustes.json"), "{\"Port\": 22000, \"Salt\": \"AAAAAAAAAAAAAAAAAAAAAA==\", \"DeviceTag\": \"AAAAAAAAAAA=\", \"DeviceId\": \"" + number + "\", \"RelayAddress\": \"casa.example.com\"}");
                return Settings.Load(In("anterior"), false);
            };
            Settings s = old("");
            Check("al actualizar desde una versión sin número, el resto sigue igual", Target.IsId(s.DeviceId) && s.Port == 22000 && s.RelayAddress == "casa.example.com" && s.DeviceTag == "AAAAAAAAAAA=");
            Check("y si un servidor ya le había dado uno, lo mantiene", old("731402986").DeviceId == "731402986");
            Factory();
        }

        // Los numeros por Internet vienen encendidos desde la 1.3; hasta entonces, apagados.
        static void Factory()
        {
            Settings s = Settings.Load(In("nuevo"), false);
            Check("recién estrenado, el número vale también por Internet sin activar nada", s.InternetEnabled && !s.InternetChosen);
            s.ChooseInternet(false); s.Save();
            Check("y quien lo apaga lo encuentra apagado la próxima vez", !Settings.Load(In("nuevo"), false).InternetEnabled && !Settings.Load(In("nuevo"), false).InternetEnabled);

            Func<string, bool, bool, Settings> from = delegate(string name, bool on, bool used)
            {
                Directory.CreateDirectory(In(name)); if (used) File.WriteAllBytes(Path.Combine(In(name), Doorway.MemoryName), new byte[300]);
                File.WriteAllText(Path.Combine(In(name), "ajustes.json"), "{\"Salt\": \"AAAAAAAAAAAAAAAAAAAAAA==\", \"DeviceTag\": \"AAAAAAAAAAA=\", \"DeviceId\": \"731402986\", \"InternetEnabled\": " + (on ? "true" : "false") + "}");
                return Settings.Load(In(name), false);
            };
            s = from("sin-usar", false, false); bool lit = s.InternetEnabled && Settings.Load(s.Folder, false).InternetEnabled; s.ChooseInternet(false); s.Save();
            Check("al venir de la 1.2, a quien no lo había usado nunca se le enciende, una sola vez", lit && !Settings.Load(s.Folder, false).InternetEnabled);
            Check("a quien lo usó y lo apagó, no", !from("apagado", false, true).InternetEnabled && !Settings.Load(In("apagado"), false).InternetEnabled);
            Check("y quien lo tenía encendido sigue igual", from("encendido", true, true).InternetEnabled && from("encendido-nuevo", true, false).InternetEnabled);
        }

        // ------------------------------------------------------------ misma red

        static void SameNetwork()
        {
            Console.WriteLine("En la misma red, sin servidor");
            using (HostServer h = PruebaSesion.NewHost("casa", null)) // con "Aparecer en la lista de equipos de la red" apagado
            {
                string id = h.Settings.DeviceId; double t = Clock.Ms;
                using (var v = new PruebaSesion.View(Target.FormatId(id), h.TemporaryPassword, null))
                {
                    Check("basta con el número y la contraseña" + (v.WaitActive(8000) ? "" : ": " + v.Client.Detail), v.Active && !v.Client.Relayed);
                    Console.WriteLine("  en {0:0} ms, ruta: {1}", Clock.Ms - t, v.Client.RouteText);
                    Check("llega vídeo", Until(5000, () => v.Count > 0));
                    Check("el equipo da también su dirección, para otra vez", v.Client.Host.Addresses.SequenceEqual(new[] { "127.0.0.1:" + h.Port, id }));
                }
                using (var v = new PruebaSesion.View(id, "mala", null)) { v.WaitEnd(8000); Check("con otra contraseña no entra: " + v.Client.Detail, v.Client.PasswordRejected); }
                using (var v = new PruebaSesion.View(id, h.TemporaryPassword, a => { a.Relay = "127.0.0.1:1"; a.RelayKey = "x"; })) Check("entra aunque el servidor esté caído", v.WaitActive(8000) && !v.Client.Relayed);
                using (var v = new PruebaSesion.View("127.0.0.1:1", h.TemporaryPassword, a => a.Others.Add(id))) Check("si estaba guardado por una dirección que ya no vale, lo encuentra por su número", v.WaitActive(8000));
                h.Settings.AccessEnabled = false; h.Apply();
                using (var v = new PruebaSesion.View(id, "x", null)) { v.WaitEnd(8000); Check("si no admite conexiones, no contesta", v.Client.Detail.StartsWith("En esta red no hay")); }
            }
            double began = Clock.Ms;
            using (var v = new PruebaSesion.View("123 456 789", "x", null))
            {
                bool end = v.WaitEnd(8000); began = Clock.Ms - began;
                Check("número que no tiene nadie: " + v.Client.Detail, end && v.Client.Detail.StartsWith("En esta red no hay ningún equipo con el número 123 456 789. "));
                Check(string.Format("y lo dice pronto ({0:0.0} s)", began / 1000), began < 4000);
            }

            // El equipo se reinicia y el router le da otra direccion (aqui, otro puerto).
            HostServer one = PruebaSesion.NewHost("reinicio", s => { s.SetPermanentPassword("Clave larga 2026"); s.Save(); }); int port = one.Port;
            using (var v = new PruebaSesion.View(one.Settings.DeviceId, "Clave larga 2026", null))
            {
                bool on = v.WaitActive(8000);
                one.Dispose();
                bool off = Until(5000, () => !v.Active);
                double t = Clock.Ms;
                using (HostServer two = PruebaSesion.NewHost("reinicio", null)) Check("si se reinicia y cambia de dirección, la sesión vuelve sola" + (v.WaitActive(20000) ? "" : ": " + v.Client.Detail), on && off && v.Active && two.Port != port);
                Console.WriteLine("  en {0:0} ms", Clock.Ms - t);
            }
        }

        // ------------------------------------------------------------ Tailscale

        // El otro equipo no esta en esta red: 127.0.0.2 hace de su direccion en Tailscale, y solo contesta si se le pregunta a el.
        static void Tail()
        {
            Console.WriteLine("Por Tailscale, sin servidor");
            IPAddress far = IPAddress.Parse("127.0.0.2");
            using (var busy = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)) // asi no se le encuentra por la red local
            {
                busy.ExclusiveAddressUse = true; busy.Bind(new IPEndPoint(IPAddress.Loopback, Discovery.TestPort));
                using (HostServer h = PruebaSesion.NewHost("lejos", null))
                using (var link = new EnlaceLento(h.Port, 0, 0, far))
                using (Discovery.Announce(h.Settings, link.Port, true, far))
                {
                    string id = h.Settings.DeviceId;
                    Tailscale.TestStatus = () => PruebaRed.Status("Running", "LEJOS windows 127.0.0.2 si");
                    double t = Clock.Ms;
                    using (var v = new PruebaSesion.View(Target.FormatId(id), h.TemporaryPassword, null))
                    {
                        Check("basta con el número y la contraseña" + (v.WaitActive(8000) ? "" : ": " + v.Client.Detail), v.Active && !v.Client.Relayed && v.Client.RouteText == "Por Tailscale");
                        Console.WriteLine("  en {0:0} ms, ruta: {1}", Clock.Ms - t, v.Client.RouteText);
                        Check("llega vídeo", Until(5000, () => v.Count > 0));
                        link.Cortar();
                        Check("tras un corte vuelve solo por el mismo camino", Until(5000, () => !v.Active) && v.WaitActive(12000) && v.Client.RouteText == "Por Tailscale");
                    }
                    using (var v = new PruebaSesion.View("127.0.0.1:1", h.TemporaryPassword, a => { a.Others.Add(id); a.Tag = Convert.FromBase64String(h.Settings.DeviceTag); }))
                        Check("fuera de casa, un equipo guardado por su dirección de casa se encuentra igual", v.WaitActive(12000) && v.Client.RouteText == "Por Tailscale");
                    Tailscale.TestStatus = () => PruebaRed.Status("Stopped");
                    using (var v = new PruebaSesion.View(id, h.TemporaryPassword, null)) Check("sin Tailscale en marcha no se llega", v.WaitEnd(9000) && v.Client.Detail.Contains("instalado pero apagado"));
                }

                // Uno de los dos tiene el Tailscale instalado en Windows y el otro, el de Puente, que dentro de esa red solo usa UDP.
                using (HostServer h = PruebaSesion.NewHost("lejos-udp", null))
                using (Discovery.Announce(h.Settings, 1, true, far, (s, from) => h.Take(s, from, false)))
                {
                    Tailscale.TestStatus = () => PruebaRed.Status("Running", "LEJOS windows 127.0.0.2 si"); double t = Clock.Ms;
                    using (var v = new PruebaSesion.View(h.Settings.DeviceId, h.TemporaryPassword, null))
                    {
                        Check("si uno tiene el Tailscale de Windows y el otro el de Puente, también" + (v.WaitActive(8000) ? "" : ": " + v.Client.Detail), v.Active && v.Client.RouteText == "Por Tailscale"); Console.WriteLine("  en {0:0} ms", Clock.Ms - t);
                        Check("y llega vídeo", Until(5000, () => v.Count > 5));
                    }
                }
            }

            Func<string, string> error = delegate(string status)
            {
                Tailscale.TestStatus = () => status;
                try { RouteFinder.Open(Target.Parse("123456789", 21900), "", "", null, null); return ""; } catch (RelayException e) { return e.Message; }
            };
            const string start = "En esta red no hay ningún equipo con el número 123 456 789. Comprueba el número y que Puente esté abierto en él. ";
            string[] told = { error(null), error(PruebaRed.Status("Stopped")), error(PruebaRed.Status("NeedsLogin")), error(PruebaRed.Status("Running")), error(PruebaRed.Status("Running", "A windows 127.0.0.3 si")) };
            foreach (string x in told) Console.WriteLine("  «" + x.Replace(start, "… ") + "»");
            Check("si no lo encuentra, dice qué falta en cada caso", told.All(x => x.StartsWith(start)) && told.Distinct().Count() == told.Length);
            Tailscale.TestStatus = null; Tailscale.Forget();
        }

        // ------------------------------------------------------------ uno de los equipos es el servidor

        static void OwnServer()
        {
            Console.WriteLine("El servidor en uno de los equipos");
            using (var r = new RouterFalso())
            {
                RouterPort.TestTarget = r.At;
                using (HostServer home = PruebaSesion.NewHost("servidor", s => { s.ServerEnabled = true; s.ServerPort = 0; }))
                {
                    Check("se pone en marcha y abre su puerto en el router", Until(8000, () => home.Invitation() != "") && r.Count == 1 && r.Get(home.Hub.Port) != null && r.Get(home.Hub.Port).Port == home.Hub.Port);
                    int port = home.Hub.Port; string key = home.Settings.OwnKey();
                    ServerCode code = ServerCode.Parse(home.Invitation());
                    Check("su código lleva la dirección que da el router y la clave", code.Address == r.PublicIp + ":" + port && code.Key == key && key.Length == 24);
                    Check("él mismo se deja encontrar en su servidor", Until(8000, () => home.Relay != null && home.Relay.Online));
                    AccessState a = AccessState.Of(home);
                    Check("la ventana lo sabe", a.ServerEnabled && a.ServerOn && a.ServerAddress == code.Address && a.Invitation == home.Invitation() && a.Meeting == "127.0.0.1:" + port && a.MeetingKey == key && a.RelayOnline);

                    // Muchos routers no dejan llegar desde dentro de casa a la direccion que la casa tiene en Internet. Aqui, una
                    // que no existe: el otro equipo tiene que encontrarlo en su propia red.
                    using (HostServer laptop = PruebaSesion.NewHost("portatil", s => { s.RelayEnabled = true; s.RelayAddress = "mi-casa.invalid:" + port; s.RelayKey = s.Protect(key); }))
                    {
                        double t = Clock.Ms;
                        Check("otro equipo de la casa llega a él aunque esa dirección no valga desde dentro", Until(12000, () => laptop.Relay != null && laptop.Relay.Online));
                        Console.WriteLine("  en {0:0} ms", Clock.Ms - t);
                        Action<RemoteClient.Access> away = x => { x.Find = n => null; x.Relay = "127.0.0.1:" + port; x.RelayKey = key; };
                        using (var v = new PruebaSesion.View(laptop.Settings.DeviceId, laptop.TemporaryPassword, away)) Check("desde fuera se entra en ese equipo por su número", v.WaitActive(12000) && v.Client.Relayed);
                        using (var v = new PruebaSesion.View(home.Settings.DeviceId, home.TemporaryPassword, away)) Check("y en el que hace de servidor", v.WaitActive(12000) && v.Client.Relayed);
                        using (var v = new PruebaSesion.View(laptop.Settings.DeviceId, laptop.TemporaryPassword, x => { x.Find = n => null; x.Relay = a.Meeting; x.RelayKey = a.MeetingKey; })) Check("y desde el servidor en los demás", v.WaitActive(12000));

                        RelayServer hub = home.Hub;
                        home.Settings.AllowFiles = false; home.Apply();
                        Check("cambiar otro ajuste no lo reinicia", home.Hub == hub && laptop.Relay.Online && r.Count == 1);
                        home.Settings.AccessEnabled = false; home.Apply();
                        using (var v = new PruebaSesion.View(laptop.Settings.DeviceId, laptop.TemporaryPassword, away)) Check("sigue uniendo a los demás aunque en él no se pueda entrar", v.WaitActive(12000) && home.Hub == hub);
                        using (var v = new PruebaSesion.View(home.Settings.DeviceId, "x", away)) Check("y entonces su número no contesta", v.WaitEnd(12000) && v.Client.Detail.StartsWith("Ese equipo no está"));
                        home.Settings.AccessEnabled = true; home.Apply();

                        home.Settings.OwnKey(true); home.Apply();
                        Check("al cambiar el código, el de antes deja de valer", Until(8000, () => !laptop.Relay.Online) && home.Settings.OwnKey() != key && Until(8000, () => home.Invitation().EndsWith("/" + home.Settings.OwnKey())));
                        int now = home.Hub.Port;
                        using (var v = new PruebaSesion.View(laptop.Settings.DeviceId, "x", x => { away(x); x.Relay = "127.0.0.1:" + now; })) Check("para nadie: " + (v.WaitEnd(12000) ? v.Client.Detail : "?"), v.Client.Detail.StartsWith("La clave del servidor"));
                    }

                    home.Settings.ServerName = "casa.example.com:5000"; home.Apply();
                    Check("se puede dar un nombre fijo en lugar de la dirección del router", home.Invitation() == "puente://casa.example.com:5000/" + home.Settings.OwnKey());
                    home.Settings.ServerName = "casa.example.com"; home.Apply(); string plain = home.Invitation();
                    home.Settings.ServerName = "2a01:4f8::1"; home.Apply();
                    Check("si va sin puerto, se añade el que haya abierto el router", plain == "puente://casa.example.com:" + home.Hub.Port + "/" + home.Settings.OwnKey() && home.Invitation() == "puente://[2a01:4f8::1]:" + home.Hub.Port + "/" + home.Settings.OwnKey());
                    home.Settings.ServerEnabled = false; home.Apply();
                    Check("al apagarlo se cierra en el router", Until(4000, () => r.Count == 0) && home.Hub == null && home.Invitation() == "" && home.Relay == null);

                    var busy = new TcpListener(IPAddress.Loopback, 0); busy.ExclusiveAddressUse = true; busy.Start();
                    home.Settings.ServerPort = ((IPEndPoint)busy.LocalEndpoint).Port; home.Settings.ServerEnabled = true; home.Apply();
                    Check("si otro programa usa su puerto, lo dice: " + home.HubError, home.HubError != "" && home.Hub == null && AccessState.Of(home).ServerError == home.HubError && AccessState.Of(home).Error == "");
                    busy.Stop();
                    Check("y arranca solo cuando queda libre", Until(8000, () => home.Hub != null) && home.HubError == "" && Until(8000, () => home.Relay != null && home.Relay.Online));
                }
                Check("al salir de Puente se cierra también", Until(4000, () => r.Count == 0));
                r.PublicIp = "100.72.4.9"; // la operadora comparte la direccion entre varias casas
                using (HostServer home = PruebaSesion.NewHost("servidor2", s => { s.ServerEnabled = true; s.ServerPort = 0; }))
                {
                    Check("sin dirección pública propia, explica por qué no sirve: " + (Until(8000, () => home.HubRouter.Error != "") ? home.HubRouter.Error : "?"), home.HubRouter.Error.Contains("El servidor tiene que estar en otro sitio") && home.Invitation() == "");
                    Check("y en casa funciona igual", Until(8000, () => home.Relay != null && home.Relay.Online));
                }
                RouterPort.TestTarget = PruebaSesion.NoRouter;
            }
        }

        // ------------------------------------------------------------ ajustes del servicio

        // Al instalar el servicio, los ajustes pasan a su carpeta y los secretos se cifran para el.
        static void Moving()
        {
            Console.WriteLine("Ajustes que pasan al servicio");
            Settings s = Settings.Load(In("invitado"), false); s.RelayEnabled = true; s.RelayAddress = "203.0.113.7:5000"; s.RelayKey = s.Protect("relé");
            string id = s.DeviceId, own = s.OwnKey(), device = Convert.ToBase64String(new byte[] { 1, 2, 3 }); s.DeviceKey = s.Protect(new byte[] { 1, 2, 3 }); s.ServerEnabled = true; s.Save();
            Installer.MoveSettings(s, In("servicio"), true);
            Settings m = Settings.Load(In("servicio"), true); Check("el servicio se estrena también con los números por Internet", m.InternetEnabled);
            Settings no = Settings.Load(In("invitado-sin"), false); no.ChooseInternet(false); Installer.MoveSettings(no, In("servicio-sin"), true);
            Check("salvo que quien lo instala los tenga apagados", !Settings.Load(In("servicio-sin"), true).InternetEnabled);
            Check("el servicio conserva el número, el servidor y las claves", m.DeviceId == id && m.ServerEnabled && m.OwnKey() == own && m.RelayAddress == "203.0.113.7:5000" && m.UnprotectText(m.RelayKey) == "relé" && Convert.ToBase64String(m.Unprotect(m.DeviceKey)) == device);
        }
    }
}
